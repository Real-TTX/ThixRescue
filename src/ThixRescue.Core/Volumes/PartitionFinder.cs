using System.Buffers.Binary;
using System.Threading.Channels;
using ThixRescue.Core.Encryption;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Volumes;

/// <summary>A disk or array in which partitions may have been lost.</summary>
/// <param name="Taken">What is in use: the partitions of the table and the areas of RAID metadata (start, end).</param>
/// <param name="DiskId">The disk, null for an array.</param>
internal sealed record PartitionContainer(string Name, IBlockSource Source, PartitionTable Table, IReadOnlyList<(long Start, long End)> Taken, Guid? DiskId);

/// <summary>A partition that is in no table, but whose file system is still there.</summary>
/// <param name="FromCopy">The beginning is damaged: it was found by the copy of its boot sector or superblock.</param>
/// <param name="Score">How much of it can be read (<see cref="FileCheck"/>).</param>
internal sealed record LostPartition(ContentKind Kind, long Start, long Size, string Label, bool FromCopy, double Score, IBlockSource Source)
{
    public long End => Start + Size;

    /// <summary>It says itself how large it is; else it goes as far as there is room.</summary>
    public bool HasSize { get; init; } = true;
}

/// <summary>The member of an array or volume group in a lost partition: no files of its own.</summary>
internal sealed record LostMember(MetadataKind Kind, long Start, long Size);

/// <param name="IsStopped">The search was ended early: what it has found until then.</param>
internal sealed record PartitionSearchResult(IReadOnlyList<LostPartition> Partitions, IReadOnlyList<LostMember> Members, long Searched, long Unreadable, bool IsStopped = false);

/// <summary>
/// Looks for partitions that are in no table any more. Every file system has a beginning with a signature, most have a copy of it at a place that tells where the beginning
/// was. The quick search reads where partitions usually begin and end, the thorough one everything. A hit only counts when the file system opens.
/// </summary>
internal sealed class PartitionFinder
{
    private const int BlockSize = 4 * 1024 * 1024;
    private const int Overlap = 4096;
    private const long Mebibyte = 1L << 20;

    /// <summary>A gap smaller than this holds no partition worth a look.</summary>
    private const long SmallestGap = 2 * Mebibyte;

    private const int MaximumFound = 100;
    private const int MaximumTries = 4000;

    /// <summary>Where NAS systems let their large partitions begin (sectors): the disk was "initialised" by a computer, and the first gigabytes say nothing.</summary>
    private static readonly long[] UsualStarts = [.. new long[] { 2048, 4_982_528, 9_437_184, 9_453_280, 21_241_856, 21_257_952, 1_060_296, 2_120_584, 16_992_256, 20_973_568, 4_194_304, 4_194_432 }.Select(sector => sector * 512)];

    /// <summary>Where the first two labels of a member of a ZFS pool describe it (bytes from its beginning).</summary>
    private static readonly long[] PoolLabels = [16 * 1024, 272 * 1024];

    private readonly PartitionContainer _container;
    private readonly IBlockSource _source;
    private readonly Action<double>? _report;
    private readonly CancellationToken _cancellationToken;
    private readonly List<LostPartition> _found = [];
    private readonly List<LostMember> _members = [];
    private readonly HashSet<(ContentKind, long)> _tried = [];
    private readonly List<(long Start, long End)> _read = [];
    private long _searched;
    private long _unreadable;

    private PartitionFinder(PartitionContainer container, Action<double>? report, CancellationToken cancellationToken) =>
        (_container, _source, _report, _cancellationToken) = (container, container.Source, report, cancellationToken);

    /// <summary>
    /// The members of arrays on a disk that lost its table (Windows offers to "initialise" every disk of a NAS): only the places where the partitions of NAS systems begin, so it
    /// takes no time. The examination of every disk without metadata does so.
    /// </summary>
    public static IReadOnlyList<LostMember> UsualMembers(IBlockSource disk, PartitionTable table)
    {
        var container = new PartitionContainer("", disk, table, [.. table.Partitions.Select(partition => (partition.Start, partition.End))], null);
        var finder = new PartitionFinder(container, null, CancellationToken.None);
        foreach (var start in UsualStarts.Where(start => start < disk.Length && !container.Taken.Any(area => start >= area.Start && start < area.End)))
        {
            // md keeps its description at the beginning or behind 4 KiB, LVM in one of the first four sectors
            var data = finder.Read(start, 2 * Overlap);
            foreach (var offset in Signatures(data, data.Length).Where(offset => offset is < 2048 or 4096 && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset)) is 0xA92B4EFC or 0x454C4241))
            {
                finder.Examine(start + offset, data.AsSpan(offset));
            }

            // ZFS: the first label, and the second one in case the first is overwritten
            foreach (var place in PoolLabels.Select(label => start + label))
            {
                if (finder.Read(place, Overlap) is { Length: >= 1024 } label && IsPoolLabel(label))
                {
                    finder.Examine(place, label);
                }
            }
        }

        return finder.Result().Members;
    }

    /// <summary>The parts of a container that belong to no partition.</summary>
    public static IReadOnlyList<(long Start, long End)> Gaps(PartitionContainer container)
    {
        var gaps = new List<(long, long)>();
        long position = 0;
        foreach (var (start, end) in container.Taken.OrderBy(area => area.Start))
        {
            if (start - position >= SmallestGap)
            {
                gaps.Add((position, start));
            }

            position = Math.Max(position, end);
        }

        if (container.Source.Length - position >= SmallestGap)
        {
            gaps.Add((position, container.Source.Length));
        }

        return gaps;
    }

    /// <summary>Some seconds: the beginnings and ends of the gaps, and what follows what was found.</summary>
    public static PartitionSearchResult Quick(PartitionContainer container, Action<double>? report, CancellationToken cancellationToken)
    {
        var finder = new PartitionFinder(container, report, cancellationToken);
        var open = new Queue<(long Start, long End)>();
        foreach (var (start, end) in Gaps(container))
        {
            open.Enqueue((start, Math.Min(end, start + 256 * Mebibyte)));
            open.Enqueue((Math.Max(start, end - 64 * Mebibyte), end));
            foreach (var usual in UsualStarts.Where(usual => usual > start && usual < end))
            {
                open.Enqueue((usual - 64 * 1024, Math.Min(end, usual + Mebibyte)));
            }
        }

        var done = 0;
        while (!cancellationToken.IsCancellationRequested && open.TryDequeue(out var range))
        {
            var before = finder._found.Count;
            finder.Scan(range.Start, range.End, canSkip: false, null);
            foreach (var partition in finder._found.Skip(before).ToList())
            {
                // partitions lie one behind the other: the next one begins at the end of this one, the one before ended here with the copy of its boot sector
                open.Enqueue((Math.Max(0, partition.End - Mebibyte), Math.Min(container.Source.Length, partition.End + 32 * Mebibyte)));
                open.Enqueue((Math.Max(0, partition.Start - 4 * Mebibyte), partition.Start));
            }

            done++;
            report?.Invoke((double)done / (done + open.Count));
        }

        return finder.Result();
    }

    /// <summary>Everything: first the gaps, then the partitions of the table, in which an older file system may still be (formatted over).</summary>
    public static PartitionSearchResult Thorough(PartitionContainer container, Action<double>? report, CancellationToken cancellationToken)
    {
        var finder = new PartitionFinder(container, report, cancellationToken);
        var gaps = Gaps(container);
        var rest = container.Taken.Select(area => (Start: Math.Max(0, area.Start), End: Math.Min(container.Source.Length, area.End))).Where(area => area.End > area.Start).OrderBy(area => area.Start).ToList();
        var total = (double)Math.Max(1, gaps.Sum(gap => gap.End - gap.Start) + rest.Sum(area => area.End - area.Start));
        double done = 0;
        foreach (var (start, end) in gaps.Concat(rest))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            finder.Scan(start, end, canSkip: true, position => report?.Invoke((done + position - start) / total));
            done += end - start;
            report?.Invoke(done / total);
        }

        return finder.Result();
    }

    private PartitionSearchResult Result()
    {
        // an old file system inside of a better one that covers it is a leftover, or the disk of a virtual machine: the plausible ones go first
        var kept = new List<LostPartition>();
        foreach (var partition in _found.OrderByDescending(partition => Math.Round(partition.Score, 1)).ThenByDescending(partition => partition.Size))
        {
            if (!kept.Exists(other => other.Kind == partition.Kind && other.Start == partition.Start))
            {
                kept.Add(partition);
            }
        }

        // members that lie inside of a pool belong to its virtual machines, not to this disk
        return new PartitionSearchResult([.. kept.OrderBy(partition => partition.Start)], [.. _members.Where(member => !_members.Exists(pool => pool.Kind == MetadataKind.Zfs && pool.Start < member.Start && member.Start < pool.Start + pool.Size)).DistinctBy(member => member.Start).OrderBy(member => member.Start)], _searched, _unreadable, _cancellationToken.IsCancellationRequested);
    }

    // ---- Reading ---------------------------------------------------------------------------------------------------------------------

    private void Scan(long start, long end, bool canSkip, Action<long>? progress)
    {
        (start, end) = (Math.Max(0, start) / 512 * 512, Math.Min(end, _source.Length));
        if (end - start < 512 || _read.Exists(range => range.Start <= start && range.End >= end))
        {
            return;
        }

        _read.Add((start, end));
        var position = start;
        while (position < end && !_cancellationToken.IsCancellationRequested)
        {
            position = ScanAhead(position, end, canSkip, progress);
        }
    }

    /// <summary>Reads and looks at the same time; returns where to go on: the end, or behind a partition that was found whole.</summary>
    private long ScanAhead(long start, long end, bool canSkip, Action<long>? progress)
    {
        var blocks = Channel.CreateBounded<(long Offset, byte[] Data)>(3);
        using var stop = new CancellationTokenSource();
        var reading = Task.Run(async () =>
        {
            try
            {
                for (var offset = start; offset < end; offset += BlockSize)
                {
                    // a structure may lie across the end of a block: the next ones overlap
                    await blocks.Writer.WriteAsync((offset, Read(offset, (int)Math.Min(BlockSize + Overlap, _source.Length - offset))), stop.Token);
                }

                blocks.Writer.Complete();
            }
            catch (Exception exception)
            {
                blocks.Writer.Complete(exception);
            }
        });
        try
        {
            while (blocks.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (blocks.Reader.TryRead(out var block))
                {
                    if (_cancellationToken.IsCancellationRequested)
                    {
                        return end;
                    }

                    var length = Math.Min(BlockSize, end - block.Offset);
                    foreach (var offset in Signatures(block.Data, (int)length))
                    {
                        if (Examine(block.Offset + offset, block.Data.AsSpan(offset)) is { } partition && canSkip && partition.Score >= 0.8 && !partition.FromCopy && partition.End > block.Offset + BlockSize && partition.End <= end)
                        {
                            return partition.End / 512 * 512;
                        }
                    }

                    _searched += length;
                    progress?.Invoke(block.Offset + length);
                }
            }

            return end;
        }
        finally
        {
            stop.Cancel();
            reading.Wait();
        }
    }

    private byte[] Read(long offset, int count)
    {
        try
        {
            return _source.Read(offset, count);
        }
        catch (SourceLostException)
        {
            throw;
        }
        catch (IOException) when (count > 65536)
        {
            // around a defect in smaller parts: zeros stand for what cannot be read
            var data = new byte[count];
            for (var done = 0; done < count; done += 65536)
            {
                var part = Read(offset + done, Math.Min(65536, count - done));
                part.CopyTo(data, done);
                _unreadable += part.Length == 0 ? 65536 : 0;
            }

            return data;
        }
        catch (IOException)
        {
            return [];
        }
    }

    /// <summary>The sectors that may begin something, found without looking closer.</summary>
    private static List<int> Signatures(byte[] data, int length)
    {
        var found = new List<int>();
        for (var at = 0; at + 512 <= data.Length && at < length; at += 512)
        {
            var sector = data.AsSpan(at, 512);
            var first = BinaryPrimitives.ReadUInt32LittleEndian(sector);
            var isBoot = sector[510] == 0x55 && sector[511] == 0xAA && sector[0] is 0xEB or 0xE9;
            if (isBoot
                || BinaryPrimitives.ReadUInt32LittleEndian(sector[3..]) is 0x5346544E or 0x41465845 // NTFS, EXFA: also without boot code
                || sector[56] == 0x53 && sector[57] == 0xEF && first != 0 // ext
                || first is 0x42534658 or 0x454C4241 // XFSB, LABELONE
                || first == 0xA92B4EFC // md
                || first is 0x0400_2B48 or 0x0500_5848 // H+ and HX with their versions
                || first is 0x534B554C or 0x4C554B53 && sector[4] == 0xBA && sector[5] == 0xBE // LUKS, and SKUL before the second description of its version 2
                || first == 0x4556462D || BinaryPrimitives.ReadUInt32LittleEndian(sector[3..]) == 0x4556462D // -FVE: a description of BitLocker, or its boot sector
                || BinaryPrimitives.ReadUInt32LittleEndian(sector[32..]) == 0x4253584E // NXSB
                || IsPoolLabel(sector)
                || sector.Slice(64, 8).SequenceEqual("_BHRfS_M"u8))
            {
                found.Add(at);
            }
        }

        return found;
    }

    /// <summary>The head of the list a label of ZFS begins with: its encoding, version 0, every name only once.</summary>
    private static bool IsPoolLabel(ReadOnlySpan<byte> sector) => BinaryPrimitives.ReadUInt32LittleEndian(sector) is 0x0001 or 0x0101 && BinaryPrimitives.ReadUInt64BigEndian(sector[4..]) == 1;

    // ---- What begins there -------------------------------------------------------------------------------------------------------------

    private LostPartition? Examine(long position, ReadOnlySpan<byte> data)
    {
        if (data.Length < 1024)
        {
            return null;
        }

        var bytes = data[..Math.Min(data.Length, 4096)].ToArray();
        if (IsPoolLabel(bytes) && ZfsDetector.FindMember(_source, position) is { } pool)
        {
            AddMember(MetadataKind.Zfs, pool.Start, pool.Length);
            return null;
        }

        var fields = new Fields(bytes);
        switch (fields.UInt32(0))
        {
            case 0x534B554C:
                return TryLocked(ContentKind.Luks, position, new BlockRange(_source, position, EndOfGap(position) - position), fromCopy: false);
            case 0x4C554B53:
                // the second description knows how far from the beginning it stands
                var second = position - (long)Math.Min(new Fields(bytes, isBigEndian: true).UInt64(256), long.MaxValue);
                return second >= 0 && second < position ? TryLocked(ContentKind.Luks, second, new BlockRange(_source, second, EndOfGap(second) - second), fromCopy: true) : null;
            case 0x4556462D:
                return BitLockerVolume.Beginning(_source, position, fields) is var (beginning, made) && VolumeLock.Read(ContentKind.BitLocker, new BlockRange(_source, beginning, _source.Length - beginning)) is null
                    ? TryLocked(ContentKind.BitLocker, beginning, new PatchedSource(new BlockRange(_source, beginning, EndOfGap(beginning) - beginning), 0, made), fromCopy: true) : null;
            case 0x42534658:
                return ExamineXfs(position, bytes);
            case 0x454C4241:
                // the label of an LVM volume stands in one of its first four sectors
                var start = position - (long)Math.Min(fields.UInt64(8), 3) * 512;
                var size = new Fields(bytes).At((int)Math.Min(fields.UInt32(20), 512)).UInt64(32);
                AddMember(MetadataKind.Lvm, start, (long)Math.Min(size, long.MaxValue));
                return null;
            case 0xA92B4EFC when fields.UInt32(4) == 1 && fields.UInt64(144) is 0 or 8:
                // version 1.1 at the beginning, 1.2 behind 4 KiB
                var area = position - Units.Bytes(fields.UInt64(144));
                AddMember(MetadataKind.LinuxRaid, area, Units.Bytes(fields.UInt64(128)) + Units.Bytes(fields.UInt64(136)));
                return null;
            case 0x04002B48 or 0x05005848:
                var big = new Fields(bytes, isBigEndian: true);
                var length = (long)big.UInt32(44) * big.UInt32(40);
                return Try(ContentKind.HfsPlus, position - 1024, length, null) ?? Try(ContentKind.HfsPlus, position + 1024 - length, length, (1024, bytes[..512]));
        }

        if (fields.UInt32(32) == 0x4253584E)
        {
            return ExamineApfs(position, fields);
        }

        if (fields.Slice(64, 8).SequenceEqual("_BHRfS_M"u8))
        {
            var place = fields.UInt64(48);
            return place > 1UL << 50 ? null : Try(ContentKind.Btrfs, position - (long)place, (long)Math.Min(fields.UInt64(112), long.MaxValue / 2), null);
        }

        if (bytes[510] == 0x55 && bytes[511] == 0xAA || fields.UInt32(3) is 0x5346544E or 0x41465845 or 0x4556462D)
        {
            return ExamineBoot(position, bytes, fields);
        }

        return ExamineExt(position, fields);
    }

    private LostPartition? ExamineBoot(long position, byte[] bytes, Fields fields)
    {
        if (ContentReader.Read(new MemorySource(bytes), 0)?.Kind == ContentKind.BitLocker)
        {
            return TryLocked(ContentKind.BitLocker, position, new BlockRange(_source, position, EndOfGap(position) - position), fromCopy: false);
        }

        int sector = fields.UInt16(11);
        var boot = bytes[..512];
        if (fields.Slice(3, 8).SequenceEqual("NTFS    "u8))
        {
            // the count leaves out the last sector of the partition, which holds the copy
            var size = (long)Math.Min(fields.UInt64(40), 1UL << 50) * sector;
            return Try(ContentKind.Ntfs, position, size + sector, null) ?? Try(ContentKind.Ntfs, position - size, size + sector, (0, boot));
        }

        if (fields.Slice(3, 8).SequenceEqual("EXFAT   "u8) && bytes[108] is >= 9 and <= 12)
        {
            var size = (long)Math.Min(fields.UInt64(72), 1UL << 50) << bytes[108];
            return TryBoot(ContentKind.ExFat, position, 12L << bytes[108], size, boot, source => ExFatVolume.HasTable(source, fields));
        }

        var isFat32 = fields.Slice(82, 5).SequenceEqual("FAT32"u8);
        if (sector is 512 or 1024 or 2048 or 4096 && (isFat32 || fields.Slice(54, 4) is var kind && (kind.SequenceEqual("FAT1"u8) || kind.SequenceEqual("FAT "u8))))
        {
            var size = (fields.UInt16(19) is var small and > 0 ? small : (long)fields.UInt32(32)) * sector;
            return TryBoot(ContentKind.Fat, position, isFat32 && fields.UInt16(50) is > 0 and < 64 and var copy ? copy * sector : 0, size, boot, source => FatVolume.HasTable(source, fields));
        }

        return null;
    }

    /// <summary>A boot sector that has its copy close behind it: which of the two this one is says the table, whose place is counted from the beginning.</summary>
    private LostPartition? TryBoot(ContentKind kind, long position, long distance, long size, byte[] boot, Func<IBlockSource, bool> hasTable)
    {
        var isCopy = distance > 0 && position >= distance && hasTable(new BlockRange(_source, position - distance, size)) && !hasTable(new BlockRange(_source, position, size));
        return isCopy ? Try(kind, position - distance, size, (0, boot)) : Try(kind, position, size, null);
    }

    private LostPartition? ExamineExt(long position, Fields super)
    {
        if (!LandmarkScanner.IsExt(super) || super.UInt16(56) != 0xEF53)
        {
            return null;
        }

        var numbers = new ExtNumbers(super);
        long group = super.UInt16(90);
        var start = position - numbers.StartOf(group);
        return Try(ContentKind.Ext, start, numbers.Blocks * numbers.BlockSize, null, isCopy: group != 0, super.Text(120, 16));
    }

    private LostPartition? ExamineXfs(long position, byte[] bytes)
    {
        var super = new Fields(bytes, isBigEndian: true);
        var (blockSize, groupBlocks, sector) = (super.UInt32(4), super.UInt32(84), super.UInt16(102));
        var size = (long)Math.Min(super.UInt64(8), 1UL << 45) * blockSize;

        // every group begins with a copy; which one this is says the header behind it
        var header = new Fields(Read(position + sector, 512), isBigEndian: true);
        long group = header.UInt32(0) == 0x58414746 ? header.UInt32(8) : 0;
        var start = position - group * groupBlocks * blockSize;
        return Try(ContentKind.Xfs, start, size, group == 0 ? null : (0, bytes[..512]));
    }

    /// <summary>The container begins with its superblock, and the last states of it follow in a ring of equal ones: those are no beginning.</summary>
    private LostPartition? ExamineApfs(long position, Fields super)
    {
        var (blockSize, blocks, ring, count) = (super.UInt32(36), super.UInt64(40), super.UInt64(112), super.UInt32(104));
        if (blockSize is < 4096 or > 65536 || blocks > 1UL << 45 || ring is 0 or > 1 << 20 || count is 0 or > 65536)
        {
            return null;
        }

        for (long index = 0; index < count; index++)
        {
            var start = position - ((long)ring + index) * blockSize;
            if (start < 0)
            {
                break;
            }

            if (Read(start, 512) is { Length: 512 } beginning && new Fields(beginning) is var first && first.UInt32(32) == 0x4253584E && first.Slice(72, 16).SequenceEqual(super.Slice(72, 16)))
            {
                return null;
            }
        }

        return Try(ContentKind.Apfs, position, (long)blocks * blockSize, null);
    }

    /// <summary>Where the partition that begins here ends at the latest: at the next one of the table.</summary>
    private long EndOfGap(long position) => _container.Taken.Where(area => area.Start > position).Select(area => area.Start).Append(_source.Length).Min();

    /// <summary>An encrypted partition: nobody can look inside without its key, but its description is whole.</summary>
    private LostPartition? TryLocked(ContentKind kind, long start, IBlockSource source, bool fromCopy)
    {
        if (_found.Count >= MaximumFound || _tried.Count >= MaximumTries || _container.Table.Partitions.Any(partition => partition.Start == start && !IsReplaced(partition, kind)) || _tried.Contains((kind, start)))
        {
            return null;
        }

        _tried.Add((kind, start));
        if (VolumeLock.Read(kind, source) is not { } closed)
        {
            return null;
        }

        var size = closed.Size > 0 && closed.Size <= source.Length ? closed.Size : source.Length;
        var found = new LostPartition(kind, start, size, "", fromCopy, 1, new BlockRange(source, 0, size)) { HasSize = closed.Size > 0 };
        _found.Add(found);
        return found;
    }

    private void AddMember(MetadataKind kind, long start, long size)
    {
        if (start >= 0 && size > 0 && start + size <= _source.Length + Mebibyte && !_container.Taken.Any(area => start >= area.Start && start < area.End))
        {
            _members.Add(new LostMember(kind, start, Math.Min(size, _source.Length - start)));
        }
    }

    /// <summary>The partition, when its file system opens and is not one of the table.</summary>
    /// <param name="patch">The copy that stands in for the damaged beginning: its place and content.</param>
    private LostPartition? Try(ContentKind kind, long start, long size, (int Offset, byte[] Content)? patch, bool isCopy = false, string name = "")
    {
        if (start < 0 || size < 4096 || start >= _source.Length || start + size > _source.Length + Mebibyte || _found.Count >= MaximumFound || _tried.Count >= MaximumTries
            || _container.Table.Partitions.Any(partition => partition.Start == start && !IsReplaced(partition, kind)) || !_tried.Add((kind, start)))
        {
            return null;
        }

        IBlockSource source = new BlockRange(_source, start, size);
        var fromCopy = isCopy || patch is not null;
        if (patch is { } copy)
        {
            source = new PatchedSource(source, copy.Offset, copy.Content);
        }
        else if (ContentReader.Read(source, 0)?.Kind == kind)
        {
            fromCopy = false;
        }

        var label = patch is null && !fromCopy ? ContentReader.Read(source, 0)!.Label : ContentReader.Read(source, 0)?.Label ?? name;
        if (kind == ContentKind.Apfs && VolumeBuilder.ContainerVolumes(source, "", 0, size) is { Count: > 0 } inside)
        {
            // an encrypted one opens on a Mac: its place is worth as much as that of any other
            label = inside[0].Label;
            if (inside.All(other => !other.HasFiles) && inside[0].Problem is OpenProblem.Encrypted or OpenProblem.Unsupported)
            {
                var closed = new LostPartition(kind, start, size, label, fromCopy, 1, source);
                _found.Add(closed);
                return closed;
            }
        }

        var volume = new Volume { Kind = kind, Devices = [source], Size = size, Label = label };
        try
        {
            var score = FileCheck.Score(volume);
            if (score <= 0)
            {
                _tried.Remove((kind, start)); // the same place by another copy may open
                return null;
            }

            var found = new LostPartition(kind, start, size, label, fromCopy, score, source);
            _found.Add(found);
            return found;
        }
        finally
        {
            volume.Close();
        }
    }

    /// <summary>The partition of the table now has another file system: what is found there is the one from before.</summary>
    private bool IsReplaced(PartitionInfo partition, ContentKind kind) =>
        ContentReader.Read(new BlockRange(_source, partition.Start, partition.Length), 0) is { } content && content.Kind != kind;
}

/// <summary>A source of which some bytes are taken from elsewhere: the copy of a boot sector in place of the damaged one.</summary>
internal sealed class PatchedSource(IBlockSource source, long offset, byte[] content) : IBlockSource
{
    public long Length => source.Length;

    public int SectorSize => source.SectorSize;

    public byte[] Read(long start, int count)
    {
        var end = offset + content.Length;
        if (start >= end || start + count <= offset)
        {
            return source.Read(start, count);
        }

        if (start >= offset && start + count <= end)
        {
            return content.AsSpan((int)(start - offset), count).ToArray();
        }

        byte[] data;
        try
        {
            data = source.Read(start, count);
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            // the damaged sector itself is what is replaced: the rest is read around it
            data = new byte[(int)Math.Min(count, Length - start)];
            if (start < offset)
            {
                source.ReadExactly(start, (int)(offset - start)).CopyTo(data, 0);
            }

            if (start + data.Length > end)
            {
                source.ReadExactly(end, (int)(start + data.Length - end)).CopyTo(data, (int)(end - start));
            }
        }

        for (var position = Math.Max(start, offset); position < Math.Min(start + data.Length, end); position++)
        {
            data[position - start] = content[position - offset];
        }

        return data;
    }
}
