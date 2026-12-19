using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>
/// File systems whose structures were overwritten at random: reading them may end in an <see cref="IOException"/> or leave entries out, but never in another exception,
/// an endless loop or an enormous allocation.
/// </summary>
public sealed class DamageTests
{
    [Theory]
    [InlineData("md-raid1-090", ContentKind.Ext)]
    [InlineData("ext4-crash", ContentKind.Ext)]
    [InlineData("large-btrfs", ContentKind.Btrfs)]
    [InlineData("large-xfs", ContentKind.Xfs)]
    [InlineData("large-ntfs", ContentKind.Ntfs)]
    public async Task Damaged_structures_never_end_in_more_than_an_io_error(string name, ContentKind kind)
    {
        var volume = VolumeBuilder.Build(FixtureArray.Load(name).Disks).Volumes.First(candidate => candidate.Kind == kind);
        var random = new Random(11);
        var (read, refused) = (0, 0);
        for (var round = 0; round < 60; round++)
        {
            var source = new Scrambled(volume.Devices[0], random.Next(), 1 + round / 6);
            var work = Task.Run(() => ReadAll(kind, source));
            Assert.True(await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(20))) == work, $"round {round} does not end");
            if (await work)
            {
                read++;
            }
            else
            {
                refused++;
            }
        }

        Assert.True(read > 0 && read + refused == 60, $"{read} read, {refused} refused");
    }

    private static bool ReadAll(ContentKind kind, IBlockSource source)
    {
        try
        {
            using var tree = FileTrees.Open(kind, source);
            var open = new Queue<FileEntry>([tree.Root]);
            for (var count = 0; count < 300 && open.TryDequeue(out var folder); count++)
            {
                try
                {
                    foreach (var entry in tree.List(folder))
                    {
                        if (entry.IsFolder)
                        {
                            open.Enqueue(entry);
                        }
                        else if (entry.Kind == FileKind.File)
                        {
                            Read(tree, entry);
                        }
                    }
                }
                catch (IOException)
                {
                }
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void Read(IFileTree tree, FileEntry file)
    {
        try
        {
            using var content = tree.Open(file);
            content.ReadExactly(new byte[Math.Min(file.Size, 300_000)]);
            content.Position = Math.Max(0, file.Size - 1000);
            content.ReadExactly(new byte[Math.Min(file.Size, 1000)]);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Puts random bytes over some places of the blocks that are read, always the same ones for a seed.</summary>
    private sealed class Scrambled(IBlockSource source, int seed, int strength) : IBlockSource
    {
        public long Length => source.Length;

        public int SectorSize => source.SectorSize;

        public byte[] Read(long offset, int count)
        {
            var data = source.Read(offset, count);
            for (var page = offset / 4096; page * 4096 < offset + data.Length; page++)
            {
                var random = new Random(HashCode.Combine(seed, page));
                if (random.Next(100) >= strength * 4)
                {
                    continue;
                }

                for (var change = 0; change < strength; change++)
                {
                    var at = page * 4096 + random.Next(4096) - offset;
                    var value = random.Next(3) switch { 0 => (byte)0xFF, 1 => (byte)random.Next(8), _ => (byte)random.Next(256) };
                    if (at >= 0 && at < data.Length)
                    {
                        data[at] = value;
                    }
                }
            }

            return data;
        }
    }
}
