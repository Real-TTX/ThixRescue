using ThixRescue.Core.Reading;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Volumes;

/// <summary>A disk that is needed has gone (unplugged, the dock hangs, the reader ended): reading on makes no sense, what is missing is no defect.</summary>
public sealed class SourceLostException(string message) : IOException(message);

/// <summary>The data of one member of an array: a source and the part of it that belongs to the array.</summary>
/// <param name="IsGone">Asked after several failed reads in a row: is the disk still there?</param>
internal sealed record MemberData(IBlockSource Source, long Start, long Length, Func<bool>? IsGone = null);

/// <summary>
/// An array as one readable disk. What lies on a missing disk or on defective sectors is taken from the copy or computed from the rest of the row, as the array itself
/// would do it. Nothing is written. May be read by several threads.
/// </summary>
internal sealed class VirtualArray : IBlockSource
{
    /// <summary>A piece that cannot be read is tried again in parts of this size, so one defective sector costs 4 KiB and not a whole chunk.</summary>
    private const int Grain = 4096;

    private readonly ArrayGeometry _geometry;
    private readonly MemberReader?[] _members;
    private long _computed;

    /// <param name="members">By their place; null for a missing (or outdated) disk.</param>
    /// <param name="isCached">The members are disks: whole blocks are read and kept. False for what is put together from other cached sources.</param>
    public VirtualArray(ArrayGeometry geometry, IReadOnlyList<MemberData?> members, bool isCached = true)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(members.Count, geometry.Places);
        _geometry = geometry;
        _members = [.. members.Select(member => member is null ? null : new MemberReader(member, isCached))];
        SectorSize = members.OfType<MemberData>().Select(member => member.Source.SectorSize).DefaultIfEmpty(512).Max();
    }

    public long Length => _geometry.Size;

    public int SectorSize { get; }

    public ArrayGeometry Geometry => _geometry;

    /// <summary>The bytes that were not read but computed from parity.</summary>
    public long Computed => Interlocked.Read(ref _computed);

    /// <summary>The places whose disk has gone while the array was open.</summary>
    public IReadOnlyList<int> Lost => [.. Enumerable.Range(0, _members.Length).Where(place => _members[place] is { IsLost: true })];

    public byte[] Read(long offset, int count)
    {
        if (offset < 0 || offset >= Length || count <= 0)
        {
            return [];
        }

        var result = new byte[Math.Min(count, Length - offset)];
        if (result.Length > Grain)
        {
            Prepare(offset, result.Length);
        }

        for (var done = 0; done < result.Length;)
        {
            var piece = _geometry.Locate(offset + done);
            var length = Math.Min(piece.Length, result.Length - done);
            Fill(result.AsSpan(done, length), piece, 0);
            done += length;
        }

        return result;
    }

    /// <summary>The copies of every piece of the range, or the rows with their parity, read by one thread per disk – so all disks work at the same time.</summary>
    private void Prepare(long offset, int count)
    {
        var ranges = new (long Start, long End)[_members.Length];
        void Need(int place, long start, int length)
        {
            var range = ranges[place];
            ranges[place] = range.End == 0 ? (start, start + length) : (Math.Min(range.Start, start), Math.Max(range.End, start + length));
        }

        for (var done = 0; done < count;)
        {
            var piece = _geometry.Locate(offset + done);
            var length = Math.Min(piece.Length, count - done);
            var copy = Array.FindIndex(piece.Copies, candidate => _members[candidate.Place] is { IsLost: false });
            if (copy >= 0)
            {
                Need(piece.Copies[copy].Place, piece.Copies[copy].Offset, length);
            }
            else if (piece.Row is { } row)
            {
                foreach (var place in row.Data.Append(row.P).Where(place => _members[place] is { IsLost: false }))
                {
                    Need(place, piece.Copies[0].Offset, length);
                }
            }

            done += length;
        }

        var needed = Enumerable.Range(0, ranges.Length).Where(place => ranges[place].End > 0 && _members[place]!.IsWorthPreparing(ranges[place].Start, ranges[place].End)).ToList();
        if (needed.Count > 1)
        {
            Parallel.ForEach(needed, new ParallelOptions { MaxDegreeOfParallelism = needed.Count }, place => _members[place]!.Prepare(ranges[place].Start, ranges[place].End));
        }
        else if (needed.Count == 1)
        {
            _members[needed[0]]!.Prepare(ranges[needed[0]].Start, ranges[needed[0]].End);
        }
    }

    private void Fill(Span<byte> target, ArrayPiece piece, int within)
    {
        foreach (var (place, offset) in piece.Copies)
        {
            if (_members[place]?.TryRead(offset + within, target) == true)
            {
                return;
            }
        }

        if (piece.Row is { } row && TryCompute(target, row, piece.Copies[0].Place, piece.Copies[0].Offset + within))
        {
            Interlocked.Add(ref _computed, target.Length);
            return;
        }

        if (target.Length > Grain)
        {
            for (var done = 0; done < target.Length;)
            {
                var length = Math.Min(Grain - (int)((piece.Copies[0].Offset + within + done) % Grain), target.Length - done);
                Fill(target.Slice(done, length), piece, within + done);
                done += length;
            }

            return;
        }

        if (_members.Any(member => member is { IsLost: true }))
        {
            throw new SourceLostException("A disk of the array does not answer any more.");
        }

        throw new IOException("This part of the array cannot be read: too many of its disks are missing or defective here.");
    }

    /// <summary>The data chunk on <paramref name="wanted"/> from the others of its row.</summary>
    private bool TryCompute(Span<byte> target, ParityRow row, int wanted, long offset)
    {
        var length = target.Length;
        var x = Array.IndexOf(row.Data, wanted);
        var y = -1;
        var known = new byte[]?[row.Data.Length];
        for (var index = 0; index < row.Data.Length; index++)
        {
            if (index == x)
            {
                continue;
            }

            known[index] = ReadOf(row.Data[index]);
            if (known[index] is null)
            {
                if (y >= 0 || row.Q < 0)
                {
                    return false;
                }

                y = index;
            }
        }

        // one is missing: P is enough, else Q; two are missing: both are needed
        if (ReadOf(row.P) is { } p)
        {
            foreach (var data in known)
            {
                if (data is not null)
                {
                    ParityMath.Xor(p, data);
                }
            }

            if (y < 0)
            {
                p.CopyTo(target);
                return true;
            }

            if (ReadOf(row.Q) is not { } q)
            {
                return false;
            }

            TakeOut(q);
            ParityMath.SolveTwo(p, q, row.Powers[x], row.Powers[y]);
            p.CopyTo(target);
            return true;
        }

        if (y >= 0 || row.Q < 0 || ReadOf(row.Q) is not { } only)
        {
            return false;
        }

        TakeOut(only);
        ParityMath.Multiply(only, ParityMath.Divide(1, ParityMath.PowerOfTwo(row.Powers[x])));
        only.CopyTo(target);
        return true;

        byte[]? ReadOf(int place)
        {
            var data = new byte[length];
            return place >= 0 && _members[place]?.TryRead(offset, data) == true ? data : null;
        }

        void TakeOut(byte[] sum)
        {
            for (var index = 0; index < known.Length; index++)
            {
                if (known[index] is { } data)
                {
                    ParityMath.AddProduct(sum, data, ParityMath.PowerOfTwo(row.Powers[index]));
                }
            }
        }
    }
}

/// <summary>
/// Reads the data of one member in blocks and keeps the last ones. Remembers defects, so they are not tried again and again, and notices when the disk has gone.
/// </summary>
internal sealed class MemberReader(MemberData member, bool isCached, int keptBlocks = MemberReader.KeptBlocks)
{
    private const int BlockSize = 256 * 1024;
    private const int KeptBlocks = 40;
    private const int MaximumRead = 4 * 1024 * 1024;

    /// <summary>After so many failed reads in a row the system is asked whether the disk is still there.</summary>
    private const int Suspicious = 8;

    private readonly object _gate = new();
    private readonly Dictionary<long, (byte[]? Data, LinkedListNode<long> Use)> _blocks = [];
    private readonly LinkedList<long> _uses = new();
    private readonly HashSet<long> _defects = [];
    private int _failures;
    private volatile bool _isLost;

    public bool IsLost => _isLost;

    public bool IsWorthPreparing(long start, long end) => isCached && !_isLost && end > start;

    /// <summary>Fills the target, or says that the member does not have it (a defect, or the disk is shorter).</summary>
    public bool TryRead(long offset, Span<byte> target)
    {
        if (_isLost || offset < 0 || offset + target.Length > member.Length)
        {
            return false;
        }

        if (!isCached)
        {
            return TryReadSource(offset, target);
        }

        lock (_gate)
        {
            for (var done = 0; done < target.Length;)
            {
                var position = offset + done;
                var number = position / BlockSize;
                var within = (int)(position % BlockSize);
                var length = Math.Min(BlockSize - within, target.Length - done);
                var block = BlockOf(number);
                if (block is not null ? within + length > block.Length : !TryReadDirectly(position, target.Slice(done, length)))
                {
                    return false;
                }

                block?.AsSpan(within, length).CopyTo(target[done..]);
                done += length;
            }
        }

        return true;
    }

    /// <summary>Reads the blocks of a range that are not there yet, in as few and as large reads as possible.</summary>
    public void Prepare(long start, long end)
    {
        end = Math.Min(end, member.Length);
        lock (_gate)
        {
            var first = start / BlockSize;
            var last = Math.Min((end - 1) / BlockSize, first + KeptBlocks - 1);
            for (var number = first; number <= last && !_isLost;)
            {
                if (_blocks.ContainsKey(number))
                {
                    number++;
                    continue;
                }

                var count = 1;
                while (number + count <= last && count < MaximumRead / BlockSize && !_blocks.ContainsKey(number + count))
                {
                    count++;
                }

                if (count > 1 && ReadSource(number * BlockSize, count * BlockSize) is { } data)
                {
                    for (var index = 0; index < count && index * BlockSize < data.Length; index++)
                    {
                        Keep(number + index, data.AsSpan(index * BlockSize, Math.Min(BlockSize, data.Length - index * BlockSize)).ToArray());
                    }
                }
                else
                {
                    for (var index = 0; index < count; index++)
                    {
                        BlockOf(number + index);
                    }
                }

                number += count;
            }
        }
    }

    /// <summary>A block, or null when a part of it cannot be read (then single sectors are tried).</summary>
    private byte[]? BlockOf(long number)
    {
        if (_blocks.TryGetValue(number, out var known))
        {
            _uses.Remove(known.Use);
            _uses.AddLast(known.Use);
            return known.Data;
        }

        var data = ReadSource(number * BlockSize, BlockSize);
        Keep(number, data);
        return data;
    }

    private void Keep(long number, byte[]? data)
    {
        if (_blocks.Count >= keptBlocks && _uses.First is { } oldest)
        {
            _uses.Remove(oldest);
            _blocks.Remove(oldest.Value);
        }

        _blocks[number] = (data, _uses.AddLast(number));
    }

    /// <summary>Around a defect: page by page, and no page twice.</summary>
    private bool TryReadDirectly(long offset, Span<byte> target)
    {
        const int page = 4096;
        for (var done = 0; done < target.Length;)
        {
            var position = offset + done;
            var length = Math.Min(page - (int)(position % page), target.Length - done);
            if (_defects.Contains(position / page))
            {
                return false;
            }

            if (!TryReadSource(position, target.Slice(done, length)))
            {
                _defects.Add(position / page);
                return false;
            }

            done += length;
        }

        return true;
    }

    private bool TryReadSource(long offset, Span<byte> target)
    {
        if (ReadSource(offset, target.Length) is not { } data || data.Length < target.Length)
        {
            return false;
        }

        data.CopyTo(target);
        return true;
    }

    private byte[]? ReadSource(long offset, int count)
    {
        if (_isLost)
        {
            return null;
        }

        try
        {
            var wanted = (int)Math.Min(count, member.Length - offset);
            var data = member.Source.Read(member.Start + offset, wanted);
            _failures = 0;
            return data;
        }
        catch (ReaderLostException)
        {
            _isLost = true;
        }
        catch (SourceLostException)
        {
            _isLost = true;
        }
        catch (IOException)
        {
            if (++_failures % Suspicious == 0 && member.IsGone?.Invoke() == true)
            {
                _isLost = true;
            }
        }

        return null;
    }
}
