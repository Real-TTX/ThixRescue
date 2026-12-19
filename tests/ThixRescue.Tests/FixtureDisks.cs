using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>An image in memory of which only the blocks that are not empty take space; parts of it can be made unreadable.</summary>
internal sealed class SparseImage : IBlockSource
{
    private const int BlockSize = 16384;

    private readonly Dictionary<long, byte[]> _blocks = [];

    public long Length { get; private set; }

    public int SectorSize => 512;

    /// <summary>Places that cannot be read (bytes).</summary>
    public List<(long Start, long Length)> Defects { get; } = [];

    /// <summary>The disk is unplugged: nothing can be read any more.</summary>
    public bool IsGone { get; set; }

    public long BytesRead { get; private set; }

    public static SparseImage Unpack(string file)
    {
        using Stream packed = file.EndsWith(".gz", StringComparison.Ordinal) ? new GZipStream(File.OpenRead(file), CompressionMode.Decompress) : new BrotliStream(File.OpenRead(file), CompressionMode.Decompress);
        var image = new SparseImage();
        var block = new byte[BlockSize];
        var head = new byte[16];
        packed.ReadExactly(head);
        if (head.AsSpan(0, 8).SequenceEqual("SPARSE\0\0"u8))
        {
            // a disk of terabytes: only the blocks that hold something, each behind its offset
            image.Length = BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(8));
            var part = new byte[8 + 4096];
            while (packed.ReadAtLeast(part, part.Length, throwOnEndOfStream: false) == part.Length)
            {
                image.Write(BinaryPrimitives.ReadInt64LittleEndian(part), part.AsSpan(8));
            }

            return image;
        }

        image.Write(0, head);
        while (packed.ReadAtLeast(block, BlockSize, throwOnEndOfStream: false) is var count and > 0)
        {
            image.Write(image.Length, block.AsSpan(0, count));
        }

        return image;
    }

    public SparseImage Copy()
    {
        var copy = new SparseImage { Length = Length };
        foreach (var (number, block) in _blocks)
        {
            copy._blocks[number] = (byte[])block.Clone();
        }

        return copy;
    }

    /// <summary>The place of some bytes, -1 when they are not there.</summary>
    public long IndexOf(ReadOnlySpan<byte> bytes)
    {
        foreach (var (number, block) in _blocks)
        {
            if (block.AsSpan().IndexOf(bytes) is >= 0 and var index)
            {
                return number * BlockSize + index;
            }
        }

        return -1;
    }

    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        Length = Math.Max(Length, offset + data.Length);
        while (data.Length > 0)
        {
            var within = (int)(offset % BlockSize);
            var count = Math.Min(BlockSize - within, data.Length);
            if (_blocks.TryGetValue(offset / BlockSize, out var block) || data[..count].IndexOfAnyExcept((byte)0) >= 0)
            {
                block ??= _blocks[offset / BlockSize] = new byte[BlockSize];
                data[..count].CopyTo(block.AsSpan(within));
            }

            data = data[count..];
            offset += count;
        }
    }

    public byte[] Read(long offset, int count)
    {
        if (offset < 0 || offset >= Length || count <= 0)
        {
            return [];
        }

        var data = new byte[Math.Min(count, Length - offset)];
        if (IsGone || Defects.Exists(defect => offset < defect.Start + defect.Length && offset + data.Length > defect.Start))
        {
            throw new IOException("I/O device error");
        }

        BytesRead += data.Length;
        for (var done = 0; done < data.Length;)
        {
            var within = (int)((offset + done) % BlockSize);
            var length = Math.Min(BlockSize - within, data.Length - done);
            if (_blocks.TryGetValue((offset + done) / BlockSize, out var block))
            {
                block.AsSpan(within, length).CopyTo(data.AsSpan(done));
            }

            done += length;
        }

        return data;
    }
}

/// <summary>A file the fixture script wrote and what it must look like when it is read again.</summary>
internal sealed record ExpectedFile(string Volume, string Name, long Size, string Sha256);

/// <summary>The images of a real array (tests/fixtures/data and volumes), as disks that were examined.</summary>
internal sealed class FixtureArray
{
    private static readonly Dictionary<string, FixtureArray> Loaded = [];

    private FixtureArray(string folder)
    {
        using var expected = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "expected.json")));
        Files = [.. expected.RootElement.GetProperty("files").EnumerateArray().Select(file => new ExpectedFile(
            file.TryGetProperty("volume", out var volume) ? volume.GetString()! : "", file.GetProperty("name").GetString()!, file.GetProperty("size").GetInt64(), file.GetProperty("sha256").GetString()!))];
        if (expected.RootElement.TryGetProperty("reports", out var reports) && reports.ValueKind == JsonValueKind.Object)
        {
            Reports = reports.EnumerateObject().Where(report => report.Value.ValueKind == JsonValueKind.String).ToDictionary(report => report.Name, report => report.Value.GetString()!);
        }

        Disks = [.. expected.RootElement.GetProperty("members").EnumerateArray().Select((member, index) =>
        {
            var serial = member.GetProperty("serial").GetString()!;
            return Examine(SparseImage.Unpack(Path.Combine(folder, member.GetProperty("file").GetString()!)), index, serial);
        })];
    }

    public IReadOnlyList<ExpectedFile> Files { get; }

    /// <summary>What the tools said, and the keys of the encrypted disks.</summary>
    public IReadOnlyDictionary<string, string> Reports { get; } = new Dictionary<string, string>();

    /// <summary>The disks with their images as sources; take copies of an image before changing it.</summary>
    public IReadOnlyList<VolumeDisk> Disks { get; }

    /// <summary>A folder with disks that are too large to keep: only there while .github/workflows/crypt-check.yml runs.</summary>
    public static string? Large => Environment.GetEnvironmentVariable("THIXRESCUE_LARGE_FIXTURES") is { Length: > 0 } folder ? folder : null;

    public static FixtureArray Load(string name)
    {
        lock (Loaded)
        {
            if (!Loaded.TryGetValue(name, out var array))
            {
                var root = Path.Combine(Repository.Root, "tests", "fixtures");
                Loaded[name] = array = new FixtureArray(new[] { "volumes", "large", "data", "deleted", "windows", "zfs", "search", "formatted", "apfs", "crypt", "bitlocker" }.Select(set => Path.Combine(root, set, name)).Append(Path.Combine(Large ?? root, name)).First(Directory.Exists));
            }

            return array;
        }
    }

    public static VolumeDisk Examine(SparseImage image, int index, string serial = "")
    {
        var table = PartitionReader.Read(image);
        var memberships = Core.Recovery.Metadata.MetadataScanner.Scan(image, [.. table.Partitions.Select(partition => (partition.Start, partition.Length))], serial);
        return new VolumeDisk(new Guid(index + 1, 0, 0, new byte[8]), $"Disk {index + 1}", image, memberships, table, () => image.IsGone);
    }
}
