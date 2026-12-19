using System.Buffers.Binary;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Volumes;

/// <summary>What was found at a place of a disk.</summary>
internal enum LandmarkKind
{
    /// <summary>The header of a GPT: an array of disks begins one sector before.</summary>
    PartitionTable,

    /// <summary>The label of an LVM volume: it begins one sector before.</summary>
    VolumeLabel,

    ExtSuper,
    XfsSuper,
    BtrfsSuper,
    NtfsBoot,

    /// <summary>A record of the MFT with its number.</summary>
    NtfsRecord,

    /// <summary>An inode of XFS 5 with its number.</summary>
    XfsInode,

    /// <summary>A block of metadata of XFS 5 with its address.</summary>
    XfsBlock,

    /// <summary>The header of an allocation group with its number.</summary>
    XfsGroup,

    /// <summary>A node of a tree of Btrfs with its logical address.</summary>
    BtrfsNode,
}

/// <summary>Something that says itself where it belongs: <see cref="Value"/> is its number or address, <see cref="Content"/> what is needed of it.</summary>
internal sealed record Landmark(LandmarkKind Kind, int Disk, long Position, ulong Value, byte[] Content);

/// <summary>
/// Reads the same part of several disks side by side and collects the structures that carry their own position. The disk that may be missing is read, too: in a RAID 5
/// it is the XOR of all others, in a RAID 6 the XOR of all others but Q – which wanders, so every disk is left out once.
/// </summary>
internal sealed class LandmarkScanner(IReadOnlyList<IBlockSource> disks, bool withRaid5, bool withRaid6)
{
    private const int BlockSize = 1024 * 1024;

    /// <summary>Enough of every kind to tell the order: more only takes time.</summary>
    private const int MaximumPerKind = 40_000;

    private readonly List<Landmark> _found = [];
    private readonly int[] _counts = new int[Enum.GetValues<LandmarkKind>().Length];
    private readonly HashSet<long> _read = [];
    private int _unreadable;

    public IReadOnlyList<Landmark> Found => _found;

    /// <summary>The number of the computed disk: one behind the last real one.</summary>
    public int Computed => disks.Count;

    /// <summary>Blocks that could not be read.</summary>
    public int Unreadable => _unreadable;

    /// <summary>Scans a range of all disks; what was scanned before is left out.</summary>
    public void Scan(long start, long end, Action<long>? progress, CancellationToken cancellationToken)
    {
        for (var number = Math.Max(0, start) / BlockSize; number * BlockSize < end; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_read.Add(number))
            {
                continue;
            }

            var offset = number * BlockSize;
            var blocks = new byte[disks.Count][];
            Parallel.For(0, disks.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, disks.Count) }, index => blocks[index] = Read(disks[index], offset));
            var found = new List<Landmark>[disks.Count * 2 + 1];
            Parallel.For(0, found.Length, index => found[index] = index < disks.Count ? Examine(index, offset, blocks[index]) : Examine(Computed, offset, Compute(blocks, index - disks.Count - 1)));
            foreach (var landmark in found.SelectMany(list => list).DistinctBy(landmark => (landmark.Kind, landmark.Disk, landmark.Position, landmark.Value)))
            {
                if (_counts[(int)landmark.Kind]++ < MaximumPerKind)
                {
                    _found.Add(landmark);
                }
            }

            progress?.Invoke(BlockSize);
        }
    }

    private byte[] Read(IBlockSource disk, long offset)
    {
        try
        {
            return disk.Read(offset, BlockSize);
        }
        catch (SourceLostException)
        {
            throw;
        }
        catch (IOException)
        {
            Interlocked.Increment(ref _unreadable);
            return [];
        }
    }

    /// <param name="without">The disk that is left out, -1 for none.</param>
    private byte[] Compute(byte[][] blocks, int without)
    {
        if (without < 0 ? !withRaid5 : !withRaid6 || blocks.All(block => block.AsSpan().IndexOfAnyExcept((byte)0) < 0))
        {
            return [];
        }

        var sum = new byte[BlockSize];
        for (var index = 0; index < blocks.Length; index++)
        {
            if (index != without)
            {
                if (blocks[index].Length < BlockSize)
                {
                    return [];
                }

                ParityMath.Xor(sum, blocks[index]);
            }
        }

        return sum;
    }

    private static List<Landmark> Examine(int disk, long offset, byte[] block)
    {
        var found = new List<Landmark>();
        for (var at = 0; at + 512 <= block.Length; at += 512)
        {
            var sector = block.AsSpan(at);
            var first = BinaryPrimitives.ReadUInt32BigEndian(sector);
            switch (first)
            {
                case 0:
                    // a super block of ext begins with the number of its inodes, a node of Btrfs with a checksum: both may be zero only by chance
                    continue;
                case 0x45464920 when sector[..8].SequenceEqual("EFI PART"u8) && BinaryPrimitives.ReadUInt64LittleEndian(sector[24..]) == 1:
                    Add(LandmarkKind.PartitionTable, 0, 4096);
                    break;
                case 0x4C414245 when sector[..8].SequenceEqual("LABELONE"u8):
                    Add(LandmarkKind.VolumeLabel, 0, 512);
                    break;
                case 0x58465342: // XFSB
                    Add(LandmarkKind.XfsSuper, 0, 512);
                    break;
                case 0x46494C45 when at % 1024 == 0 && sector.Length >= 1024 && BinaryPrimitives.ReadUInt16LittleEndian(sector[4..]) == 0x30: // FILE
                    Add(LandmarkKind.NtfsRecord, BinaryPrimitives.ReadUInt32LittleEndian(sector[0x2C..]), 1024);
                    break;
                case 0x58414746 or 0x58414749 when BinaryPrimitives.ReadUInt32BigEndian(sector[4..]) == 1: // XAGF, XAGI
                    Add(LandmarkKind.XfsGroup, BinaryPrimitives.ReadUInt32BigEndian(sector[8..]), 4);
                    break;
                case 0x58444233 or 0x58444433 or 0x58444633 when sector.Length >= 64: // XDB3, XDD3, XDF3
                    Add(LandmarkKind.XfsBlock, BinaryPrimitives.ReadUInt64BigEndian(sector[8..]), 48);
                    break;
                case 0x41423342 or 0x41423343 or 0x49414233 or 0x46494233 or 0x524D4233 or 0x52334643: // AB3B, AB3C, IAB3, FIB3, RMB3, R3FC
                    Add(LandmarkKind.XfsBlock, BinaryPrimitives.ReadUInt64BigEndian(sector[16..]), 56);
                    break;
                case 0x424D4133: // BMA3
                    Add(LandmarkKind.XfsBlock, BinaryPrimitives.ReadUInt64BigEndian(sector[24..]), 72);
                    break;
            }

            if (first >> 16 == 0x494E && sector[4] == 3 && sector.Length >= 176 && BinaryPrimitives.ReadUInt64BigEndian(sector[152..]) is > 0 and var inode) // IN
            {
                Add(LandmarkKind.XfsInode, inode, 176);
            }

            if (sector.Slice(3, 8).SequenceEqual("NTFS    "u8))
            {
                Add(LandmarkKind.NtfsBoot, 0, 512);
            }

            if (at % 1024 == 0 && sector.Length >= 1024 && sector[56] == 0x53 && sector[57] == 0xEF && BinaryPrimitives.ReadUInt32LittleEndian(sector[24..]) <= 6 && BinaryPrimitives.ReadUInt32LittleEndian(sector[32..]) > 0)
            {
                Add(LandmarkKind.ExtSuper, BinaryPrimitives.ReadUInt16LittleEndian(sector[90..]), 1024);
            }

            if (at % 4096 != 0 || sector.Length < 4096)
            {
                continue;
            }

            if (sector.Slice(64, 8).SequenceEqual("_BHRfS_M"u8))
            {
                Add(LandmarkKind.BtrfsSuper, BinaryPrimitives.ReadUInt64LittleEndian(sector[48..]), 4096);
            }
            else if (sector[63] == 1 && sector[100] < 8 && BinaryPrimitives.ReadUInt64LittleEndian(sector[48..]) is > 0 and < 1UL << 56 and var address && address % 4096 == 0
                     && BinaryPrimitives.ReadUInt32LittleEndian(sector[96..]) is > 0 and < 2000 && sector[4..32].IndexOfAnyExcept((byte)0) < 0)
            {
                // the nodes of the tree of chunks say where the addresses lie: they are kept whole
                var isChunk = BinaryPrimitives.ReadUInt64LittleEndian(sector[88..]) == 3 && sector[100] == 0;
                Add(LandmarkKind.BtrfsNode, address, isChunk ? Math.Min(65536, sector.Length) : 101);
            }

            void Add(LandmarkKind kind, ulong value, int length) => found.Add(new Landmark(kind, disk, offset + at, value, block.AsSpan(at, Math.Min(length, block.Length - at)).ToArray()));
        }

        return found;
    }

    /// <summary>Whether the fields of an ext superblock make sense together.</summary>
    public static bool IsExt(Fields super) => super.UInt32(24) <= 6 && super.UInt32(32) > 0 && super.UInt32(40) > 0 && super.UInt32(4) > 0;
}
