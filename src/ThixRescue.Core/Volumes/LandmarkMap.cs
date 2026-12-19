using System.Buffers.Binary;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Volumes;

/// <summary>
/// A block that was found at a position of one or several disks (a parity or a mirror looks the same) and the places of its file system it can belong to.
/// </summary>
internal sealed record Anchor(long Position, long[] Targets, int[] Disks);

/// <summary>
/// Translates the landmarks of one file system into anchors: which place of the file system every one of them belongs to. What that needs – the size of a group, the
/// runs of the MFT, the chunks of Btrfs – is read from the landmarks themselves, because the order of the disks is not known yet.
/// </summary>
internal sealed class LandmarkMap
{
    /// <summary>So many anchors decide as well as all of them.</summary>
    private const int MaximumAnchors = 1500;

    private LandmarkMap(ContentKind kind, string label, long size, IReadOnlyList<(Landmark Landmark, long[] Targets)> found)
    {
        (Kind, Label, Size) = (kind, label, size);

        // one per 16 KiB of a disk: the records of one chunk all say the same
        var thinned = found.GroupBy(item => (item.Landmark.Position, item.Targets[0])).Select(group => new Anchor(group.Key.Position, group.First().Targets, [.. group.Select(item => item.Landmark.Disk).Distinct()]))
            .GroupBy(anchor => (anchor.Position >> 14, anchor.Disks[0])).Select(group => group.First()).OrderBy(anchor => anchor.Position).ToList();
        var step = Math.Max(1, (thinned.Count + MaximumAnchors - 1) / MaximumAnchors);
        Anchors = [.. thinned.Where((_, index) => index % step == 0 || index < 100)];
    }

    public ContentKind Kind { get; }

    public string Label { get; }

    public long Size { get; }

    public IReadOnlyList<Anchor> Anchors { get; }

    /// <summary>The file systems among the landmarks, with the places worth a look at that were not read yet (ranges in the file system).</summary>
    public static IReadOnlyList<LandmarkMap> Find(IReadOnlyList<Landmark> landmarks)
    {
        var maps = new List<LandmarkMap>();
        maps.AddRange(Ext(landmarks));
        maps.AddRange(Xfs(landmarks));
        maps.AddRange(Btrfs(landmarks));
        maps.AddRange(Ntfs(landmarks));
        return [.. maps.Where(map => map.Anchors.Count > 0).OrderByDescending(map => map.Anchors.Count)];
    }

    /// <summary>Where more landmarks are likely – copies of superblocks, the MFT, the groups –, counted from the start of the file system, which lies near a position of the disks.</summary>
    public static IReadOnlyList<(long Near, long Start, long Length)> PlacesToLook(IReadOnlyList<Landmark> landmarks)
    {
        var places = new List<(long, long, long)>();
        foreach (var super in MainSupers(landmarks, LandmarkKind.ExtSuper, 104))
        {
            var geometry = new ExtNumbers(new Fields(super.Content));
            places.AddRange(geometry.GroupsWithSuper().Skip(1).Take(16).Select(group => (super.Position, geometry.StartOf(group), geometry.TableSize + 65536L)));
        }

        foreach (var main in MainSupers(landmarks, LandmarkKind.XfsSuper, 32))
        {
            var super = new Fields(main.Content, isBigEndian: true);
            var group = super.UInt32(84) * (long)super.UInt32(4);
            places.AddRange(Enumerable.Range(1, (int)Math.Min(super.UInt32(88), 33) - 1).Select(number => (main.Position, number * group, 262_144L)));
        }

        foreach (var boot in landmarks.Where(item => item.Kind == LandmarkKind.NtfsBoot).OrderBy(item => item.Position).DistinctBy(item => Convert.ToHexString(item.Content.AsSpan(0, 84))))
        {
            if (NtfsNumbers.Read(new Fields(boot.Content)) is { } ntfs)
            {
                places.Add((boot.Position, ntfs.Table, 64L << 20));
                places.Add((boot.Position, ntfs.Mirror, 65536));
            }
        }

        return places;
    }

    /// <summary>One landmark for every file system: those with the same UUID are copies.</summary>
    private static IEnumerable<Landmark> MainSupers(IReadOnlyList<Landmark> landmarks, LandmarkKind kind, int uuid) =>
        landmarks.Where(item => item.Kind == kind && (kind != LandmarkKind.ExtSuper || LandmarkScanner.IsExt(new Fields(item.Content))))
            .GroupBy(item => Convert.ToHexString(item.Content.AsSpan(uuid, 16))).Where(group => group.Key.Any(digit => digit != '0')).OrderByDescending(group => group.Count()).Take(4).Select(group => group.OrderBy(item => item.Value).ThenBy(item => item.Position).First());

    // ---- ext -----------------------------------------------------------------------------------------------------------------------

    private static IEnumerable<LandmarkMap> Ext(IReadOnlyList<Landmark> landmarks)
    {
        foreach (var main in MainSupers(landmarks, LandmarkKind.ExtSuper, 104))
        {
            var super = new Fields(main.Content);
            var numbers = new ExtNumbers(super);
            var found = new List<(Landmark, long[])>();
            foreach (var copy in landmarks.Where(item => item.Kind == LandmarkKind.ExtSuper && item.Content.AsSpan(104, 16).SequenceEqual(main.Content.AsSpan(104, 16))))
            {
                found.Add((copy, [numbers.StartOf((long)copy.Value)]));
            }

            yield return new LandmarkMap(ContentKind.Ext, super.Text(120, 16), numbers.Blocks * numbers.BlockSize, found);
        }
    }

    /// <summary>
    /// The descriptions of the groups of an ext file system lie behind every copy of its superblock, and their checksums contain the number of the group: every page
    /// of them is an anchor. They are read once the superblocks are known.
    /// </summary>
    public static IReadOnlyList<Landmark> ExtDescriptors(IReadOnlyList<Landmark> landmarks, Func<int, long, int, byte[]> read, int disks, CancellationToken cancellationToken)
    {
        const int reach = 4 * 1024 * 1024; // the other disks have their part within a chunk of the same position
        var found = new List<Landmark>();
        foreach (var main in MainSupers(landmarks, LandmarkKind.ExtSuper, 104))
        {
            var super = new Fields(main.Content);
            var numbers = new ExtNumbers(super);
            if (ExtChecksum.Create(super, numbers.DescriptorSize) is not { } checksum)
            {
                continue;
            }

            var page = Math.Min(numbers.BlockSize, 4096);
            var copies = landmarks.Where(item => item.Kind == LandmarkKind.ExtSuper && item.Content.AsSpan(104, 16).SequenceEqual(main.Content.AsSpan(104, 16))).DistinctBy(item => item.Value).OrderBy(item => item.Value).Take(8);
            foreach (var copy in copies)
            {
                var start = Math.Max(0, copy.Position - reach) / page * page;
                var length = (int)Math.Min(2 * reach + numbers.TableSize, 16 << 20);
                for (var disk = 0; disk < disks; disk++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var data = read(disk, start, length);
                    for (var at = 0; at + page <= data.Length; at += page)
                    {
                        var entry = new Fields(data.AsSpan(at, page).ToArray());
                        if (entry.UInt32(0) != 0 && checksum.GroupOf(entry, numbers.GroupOf(entry.UInt32(0) | (numbers.DescriptorSize == 64 ? (long)entry.UInt32(32) << 32 : 0)), numbers.Groups) is { } group)
                        {
                            var target = numbers.TableOf((long)copy.Value) + group * numbers.DescriptorSize;
                            found.Add(new Landmark(LandmarkKind.ExtSuper, disk, start + at, (ulong)target, super.Slice(104, 16).ToArray()));
                        }
                    }
                }
            }
        }

        return found;
    }

    /// <summary>The map of an ext file system with the pages of its descriptors added.</summary>
    public static LandmarkMap WithDescriptors(LandmarkMap map, IReadOnlyList<Landmark> landmarks, IReadOnlyList<Landmark> descriptors)
    {
        var main = MainSupers(landmarks, LandmarkKind.ExtSuper, 104).First(item => new ExtNumbers(new Fields(item.Content)) is var numbers && numbers.Blocks * numbers.BlockSize == map.Size);
        var supers = landmarks.Where(item => item.Kind == LandmarkKind.ExtSuper && item.Content.AsSpan(104, 16).SequenceEqual(main.Content.AsSpan(104, 16)))
            .Select(item => (item, new[] { new ExtNumbers(new Fields(main.Content)).StartOf((long)item.Value) }));
        var tables = descriptors.Where(item => item.Content.AsSpan().SequenceEqual(main.Content.AsSpan(104, 16))).Select(item => (item, new[] { (long)item.Value }));
        return new LandmarkMap(ContentKind.Ext, map.Label, map.Size, [.. supers, .. tables]);
    }

    /// <summary>The checksums of group descriptors: CRC-32C or the older CRC-16, both over the UUID, the number of the group and the description.</summary>
    private sealed class ExtChecksum
    {
        private readonly bool _isCrc32;
        private readonly uint _seed;
        private readonly int _size;
        private readonly int _perFlex;

        private ExtChecksum(bool isCrc32, uint seed, int size, int perFlex) => (_isCrc32, _seed, _size, _perFlex) = (isCrc32, seed, size, perFlex);

        public static ExtChecksum? Create(Fields super, int size)
        {
            var features = super.UInt32(100);
            var perFlex = (super.UInt32(96) & 0x200) != 0 ? 1 << Math.Min((int)super.UInt8(372), 16) : 1;
            if ((features & 0x400) != 0)
            {
                return new ExtChecksum(true, (super.UInt32(96) & 0x2000) != 0 ? super.UInt32(624) : Checksums.Crc32C(0xFFFFFFFF, super.Slice(104, 16)), size, perFlex);
            }

            return (features & 0x10) != 0 ? new ExtChecksum(false, Crc16(0xFFFF, super.Slice(104, 16)), size, perFlex) : null;
        }

        /// <summary>The number of the first group described by a page; its bitmaps lie in the first group of its flex group.</summary>
        public long? GroupOf(Fields page, long first, long groups)
        {
            for (var group = Math.Max(0, first); group < Math.Min(groups, first + _perFlex); group++)
            {
                if (Compute(page.Slice(0, _size), (uint)group) == page.UInt16(30))
                {
                    // one match of 16 bits is chance once in a while: the next description must fit, too
                    var next = page.At(_size);
                    return group + 1 >= groups || Compute(next.Slice(0, _size), (uint)group + 1) == next.UInt16(30) ? group : null;
                }
            }

            return null;
        }

        private ushort Compute(ReadOnlySpan<byte> descriptor, uint group)
        {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(number, group);
            if (_isCrc32)
            {
                var crc = Checksums.Crc32C(Checksums.Crc32C(Checksums.Crc32C(_seed, number), descriptor[..30]), [0, 0]);
                return (ushort)Checksums.Crc32C(crc, descriptor[32..]);
            }

            var old = Crc16(Crc16((ushort)_seed, number), descriptor[..30]);
            return _size > 32 ? Crc16(old, descriptor[32..]) : old;
        }

        private static ushort Crc16(ushort crc, ReadOnlySpan<byte> data)
        {
            foreach (var value in data)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
                }
            }

            return crc;
        }
    }

    // ---- XFS -----------------------------------------------------------------------------------------------------------------------

    private static IEnumerable<LandmarkMap> Xfs(IReadOnlyList<Landmark> landmarks)
    {
        foreach (var main in MainSupers(landmarks, LandmarkKind.XfsSuper, 32))
        {
            var super = new Fields(main.Content, isBigEndian: true);
            var (blockSize, groupBlocks, inodeSize) = (super.UInt32(4), super.UInt32(84), super.UInt16(104));
            var (sector, inodeBits, groupBits) = (super.UInt16(102), super.UInt8(123), super.UInt8(124));
            if (blockSize == 0 || groupBlocks == 0)
            {
                continue;
            }

            var found = new List<(Landmark, long[])>();
            foreach (var item in landmarks)
            {
                switch (item.Kind)
                {
                    case LandmarkKind.XfsGroup when item.Value < super.UInt32(88):
                        found.Add((item, [(long)item.Value * groupBlocks * blockSize + (item.Content[3] == (byte)'F' ? 1 : 2) * sector]));
                        break;
                    case LandmarkKind.XfsInode when IsOwn(item, 160):
                        var group = (long)(item.Value >> (groupBits + inodeBits));
                        var block = (long)(item.Value >> inodeBits & ((1UL << groupBits) - 1));
                        found.Add((item, [(group * groupBlocks + block) * blockSize + (long)(item.Value & ((1UL << inodeBits) - 1)) * inodeSize]));
                        break;
                    case LandmarkKind.XfsBlock when IsOwn(item, item.Content.Length switch { 48 => 24, 56 => 32, _ => 40 }) && item.Value < 1UL << 50:
                        found.Add((item, [(long)item.Value * 512]));
                        break;
                }
            }

            yield return new LandmarkMap(ContentKind.Xfs, super.Text(108, 12), (long)super.UInt64(8) * blockSize, found);

            bool IsOwn(Landmark item, int at) => item.Content.AsSpan(at, 16) is var uuid && (uuid.SequenceEqual(main.Content.AsSpan(32, 16)) || uuid.SequenceEqual(main.Content.AsSpan(248, 16)));
        }
    }

    // ---- Btrfs ---------------------------------------------------------------------------------------------------------------------

    private static IEnumerable<LandmarkMap> Btrfs(IReadOnlyList<Landmark> landmarks)
    {
        foreach (var main in MainSupers(landmarks, LandmarkKind.BtrfsSuper, 32))
        {
            var super = new Fields(main.Content);
            var device = super.UInt64(201);
            bool IsOwn(Landmark item) => item.Content.AsSpan(32, 16).SequenceEqual(main.Content.AsSpan(32, 16));
            var chunks = new SortedDictionary<ulong, (ulong Length, long[] Places)>();
            void Add(ulong start, Fields chunk)
            {
                int stripes = chunk.UInt16(44);
                var places = Enumerable.Range(0, stripes).Select(index => chunk.At(48 + index * 32)).Where(stripe => stripe.UInt64(0) == device).Select(stripe => (long)stripe.UInt64(8)).ToArray();
                if (places.Length > 0 && chunk.UInt64(0) > 0 && (chunk.UInt64(24) & (BtrfsChunkTree.Raid0 | BtrfsChunkTree.Raid10 | BtrfsChunkTree.Raid5 | BtrfsChunkTree.Raid6)) == 0)
                {
                    chunks[start] = (chunk.UInt64(0), places);
                }
            }

            for (var offset = 0; offset + 65 < Math.Min(super.UInt32(160), 2048) && super.UInt8(811 + offset + 8) == 228;)
            {
                var item = super.At(811 + offset);
                Add(item.UInt64(9), item.At(17));
                offset += 65 + item.UInt16(17 + 44) * 32;
            }

            var leaves = landmarks.Where(item => item.Kind == LandmarkKind.BtrfsNode && item.Content.Length > 101 && IsOwn(item)).Select(item => new Fields(item.Content)).OrderBy(leaf => leaf.UInt64(80));
            foreach (var leaf in leaves)
            {
                for (var index = 0; index < Math.Min(leaf.UInt32(96), 2000); index++)
                {
                    var item = leaf.At(101 + index * 25);
                    if (item.UInt8(8) == 228)
                    {
                        Add(item.UInt64(9), leaf.At(101 + (int)Math.Min(item.UInt32(17), 65536)));
                    }
                }
            }

            var found = landmarks.Where(item => item.Kind == LandmarkKind.BtrfsSuper && IsOwn(item)).Select(item => (item, new[] { (long)item.Value })).ToList();
            var starts = chunks.Keys.ToArray();
            foreach (var node in landmarks.Where(item => item.Kind == LandmarkKind.BtrfsNode && IsOwn(item)))
            {
                var index = Array.BinarySearch(starts, node.Value);
                index = index < 0 ? ~index - 1 : index;
                if (index >= 0 && chunks[starts[index]] is var chunk && node.Value - starts[index] < chunk.Length)
                {
                    found.Add((node, [.. chunk.Places.Select(place => place + (long)(node.Value - starts[index]))]));
                }
            }

            yield return new LandmarkMap(ContentKind.Btrfs, super.Text(299, 256), (long)super.UInt64(112), found);
        }
    }

    // ---- NTFS ----------------------------------------------------------------------------------------------------------------------

    private sealed record NtfsNumbers(int Cluster, int Record, long Size, long Table, long Mirror)
    {
        public static NtfsNumbers? Read(Fields boot)
        {
            int sector = boot.UInt16(11);
            var perCluster = boot.UInt8(13) is var value && value > 128 ? 1 << Math.Min(256 - value, 12) : value;
            var cluster = sector * perCluster;
            var record = (sbyte)boot.UInt8(64) is var size && size < 0 ? 1 << Math.Min(-size, 16) : size * cluster;
            return sector is < 512 or > 4096 || cluster <= 0 || record is < 512 or > 65536 || boot.UInt64(48) > 1UL << 48 || boot.UInt64(56) > 1UL << 48 ? null
                : new NtfsNumbers(cluster, record, (long)Math.Min(boot.UInt64(40), 1UL << 50) * sector, (long)boot.UInt64(48) * cluster, (long)boot.UInt64(56) * cluster);
        }
    }

    private static IEnumerable<LandmarkMap> Ntfs(IReadOnlyList<Landmark> landmarks)
    {
        foreach (var boot in landmarks.Where(item => item.Kind == LandmarkKind.NtfsBoot).GroupBy(item => Convert.ToHexString(item.Content.AsSpan(0, 84))).Take(4))
        {
            if (NtfsNumbers.Read(new Fields(boot.First().Content)) is not { } numbers)
            {
                continue;
            }

            // several volumes look alike here: the runs of the MFT that begin where the boot sector says
            var runs = landmarks.Where(item => item.Kind == LandmarkKind.NtfsRecord && item.Value == 0).Select(item => RunsOf(item.Content, numbers.Cluster)).FirstOrDefault(found => found is [var first, ..] && first.Start == numbers.Table)
                       ?? [(numbers.Table, 1L << 40)];
            var found = boot.Select(item => (item, new[] { 0L, numbers.Size })).ToList();
            foreach (var record in landmarks.Where(item => item.Kind == LandmarkKind.NtfsRecord))
            {
                var offset = (long)record.Value * numbers.Record;
                var targets = new List<long>();
                foreach (var (start, length) in runs)
                {
                    if (offset < length)
                    {
                        targets.Add(start + offset);
                        break;
                    }

                    offset -= length;
                }

                if (record.Value < (ulong)Math.Max(4, numbers.Cluster / numbers.Record))
                {
                    targets.Add(numbers.Mirror + (long)record.Value * numbers.Record);
                }

                if (targets.Count > 0)
                {
                    found.Add((record, [.. targets]));
                }
            }

            yield return new LandmarkMap(ContentKind.Ntfs, "", numbers.Size, found);
        }
    }

    /// <summary>Where the MFT lies, from its own first record: the runs of its data (bytes); null when the record does not tell.</summary>
    private static List<(long Start, long Length)>? RunsOf(byte[] raw, int cluster)
    {
        var record = (byte[])raw.Clone();
        var fields = new Fields(record);
        int sequence = fields.UInt16(4);
        for (var index = 1; index < fields.UInt16(6) && index * 512 <= record.Length; index++)
        {
            fields.Slice(sequence + index * 2, 2).CopyTo(record.AsSpan(index * 512 - 2)); // the last bytes of every sector are kept apart
        }

        for (int position = fields.UInt16(20); position + 16 < record.Length && fields.UInt32(position) != 0xFFFFFFFF;)
        {
            var length = (int)Math.Min(fields.UInt32(position + 4), (uint)record.Length);
            if (length < 16)
            {
                return null;
            }

            if (fields.UInt32(position) == 0x80 && fields.UInt8(position + 8) == 1)
            {
                var runs = new List<(long, long)>();
                long block = 0;
                for (var at = position + fields.UInt16(position + 32); fields.UInt8(at) is > 0 and var header;)
                {
                    var (sizes, offsets) = (header & 15, header >> 4);
                    if (sizes is 0 or > 8 || offsets is 0 or > 8)
                    {
                        break;
                    }

                    long count = 0, delta = 0;
                    for (var index = sizes - 1; index >= 0; index--)
                    {
                        count = count << 8 | fields.UInt8(at + 1 + index);
                    }

                    for (var index = offsets - 1; index >= 0; index--)
                    {
                        delta = index == offsets - 1 ? (sbyte)fields.UInt8(at + 1 + sizes + index) : delta << 8 | fields.UInt8(at + 1 + sizes + index);
                    }

                    block += delta;
                    runs.Add((block * cluster, count * cluster));
                    at += 1 + sizes + offsets;
                }

                return runs;
            }

            position += length;
        }

        return null;
    }
}

/// <summary>Where the groups of an ext file system lie, with the copies of its superblock and of the descriptions of the groups.</summary>
internal readonly struct ExtNumbers(Fields super)
{
    public int BlockSize { get; } = 1024 << (int)Math.Min(super.UInt32(24), 6);

    private readonly long _first = super.UInt32(20);
    private readonly long _perGroup = super.UInt32(32);

    public int DescriptorSize { get; } = (super.UInt32(96) & 0x80) != 0 && super.UInt16(254) is 64 ? 64 : 32;

    public long Blocks { get; } = super.UInt32(4) | ((super.UInt32(96) & 0x80) != 0 ? (long)super.UInt32(336) << 32 : 0);

    public long Groups => (Blocks - _first + _perGroup - 1) / _perGroup;

    public long TableSize => Math.Min(Groups * DescriptorSize, 64 << 20);

    public long StartOf(long group) => group == 0 ? 1024 : (_first + group * _perGroup) * BlockSize;

    public long TableOf(long group) => (_first + group * _perGroup + 1) * BlockSize;

    public long GroupOf(long block) => (block - _first) / _perGroup;

    public IEnumerable<long> GroupsWithSuper()
    {
        var groups = Groups;
        var found = new SortedSet<long> { 0, 1 };
        foreach (long root in (long[])[3, 5, 7])
        {
            for (var power = root; power < groups; power *= root)
            {
                found.Add(power);
            }
        }

        return found.Where(group => group < groups);
    }
}
