using System.Security.Cryptography;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>
/// Files that were deleted on real file systems (tests/fixtures/deleted, made by the drivers of Linux): they must come back with their names, folders and contents, and what
/// cannot come back must say so.
/// </summary>
public sealed class DeletedTests
{
    [Theory]
    [InlineData("del-ntfs", ContentKind.Ntfs)]
    [InlineData("del-fat32", ContentKind.Fat)]
    [InlineData("del-fat16", ContentKind.Fat)]
    [InlineData("del-exfat", ContentKind.ExFat)]
    [InlineData("del-ext4", ContentKind.Ext)]
    [InlineData("del-ext3", ContentKind.Ext)]
    public void Deleted_files_come_back_with_their_folders_and_contents(string name, ContentKind kind)
    {
        var array = FixtureArray.Load(name);
        var source = array.Disks[0].Source!;
        using var tree = new CombinedTree(FileTrees.Open(kind, source), DeletedFiles.Find(kind, source, FileTrees.Open(kind, source), null, CancellationToken.None));
        var found = tree.All.Where(entry => entry.Condition is not FileCondition.NameOnly).ToList();
        var all = string.Join("\n", tree.All.Select(entry => $"{entry.Path} {entry.Size} {entry.Condition}"));
        foreach (var file in array.Files.Where(file => file.Volume == "deleted"))
        {
            var entry = found.SingleOrDefault(entry => entry.Path == file.Name);
            Assert.True(entry is not null, $"{file.Name} not found in\n{all}");
            using var content = tree.Open(entry);
            Assert.True((file.Size, file.Sha256) == (entry.Size, Convert.ToHexStringLower(SHA256.HashData(content))), $"{file.Name} {file.Size}: {entry.Size} {entry.Condition}");
            // FAT forgets where the rest of a file lay, and on a large FAT32 half of the number it began with
            Assert.Equal(kind == ContentKind.Fat && file.Size > 0 && (name == "del-fat32" || file.Name == "Fotos/stueckweise.bin") ? FileCondition.Uncertain : FileCondition.Deleted, entry.Condition);
        }

        // the files that are still there are not listed as deleted, and the folders that went with them are there again
        Assert.DoesNotContain(tree.All, entry => entry.Name.StartsWith("bleibt", StringComparison.Ordinal));
        var root = tree.List(tree.Root);
        Assert.Equal((FileCondition.Deleted, FileCondition.Present), (root.Single(entry => entry.Name == "Alt").Condition, root.Single(entry => entry.Name == "Fotos").Condition));
        Assert.Equal(["Unterordner", "liste.txt"], tree.List(root.Single(entry => entry.Name == "Alt")).Select(entry => entry.Name));
    }

    [Fact]
    public void Files_whose_name_was_taken_out_of_the_record_come_back_with_a_number()
    {
        // the newer driver of Linux removes the name before it frees the record
        var array = FixtureArray.Load("del-ntfs3");
        var source = array.Disks[0].Source!;
        using var tree = new CombinedTree(NtfsTree.Open(source), new NtfsDeleted(source, CancellationToken.None).Find(null));
        var found = tree.All.Select(entry => (entry.Size, HashOf(tree, entry))).ToHashSet();
        Assert.All(array.Files.Where(file => file.Volume == "deleted" && file.Size > 0), file => Assert.True(found.Contains((file.Size, file.Sha256)), $"{file.Name} of {string.Join("\n", tree.All.Select(entry => $"{entry.Path} {entry.Size} {entry.Condition}"))}"));
        Assert.All(tree.All, entry => Assert.StartsWith($"{tree.Lost}/", entry.Path));
    }

    [Theory]
    [InlineData("del-ntfs", ContentKind.Ntfs)]
    [InlineData("del-ntfs3", ContentKind.Ntfs)]
    [InlineData("del-fat32", ContentKind.Fat)]
    [InlineData("del-fat16", ContentKind.Fat)]
    [InlineData("del-exfat", ContentKind.ExFat)]
    [InlineData("del-ext4", ContentKind.Ext)]
    [InlineData("del-ext3", ContentKind.Ext)]
    [InlineData("del-ext2", ContentKind.Ext)]
    public void What_was_not_deleted_is_as_it_was(string name, ContentKind kind)
    {
        var array = FixtureArray.Load(name);
        using var tree = FileTrees.Open(kind, array.Disks[0].Source!);
        var found = All(tree, tree.Root).Where(entry => entry.Kind == FileKind.File).ToDictionary(entry => entry.Path, entry => (entry.Size, HashOf(tree, entry)));
        Assert.Equal(array.Files.Where(file => file.Volume == "live" && !file.Name.EndsWith('/')).ToDictionary(file => file.Name, file => (file.Size, file.Sha256)), found);
    }

    private static string HashOf(IFileTree tree, FileEntry entry)
    {
        using var content = tree.Open(entry);
        return Convert.ToHexStringLower(SHA256.HashData(content));
    }

    private static IEnumerable<FileEntry> All(IFileTree tree, FileEntry folder) => tree.List(folder).SelectMany(entry => entry.IsFolder && entry.Name != "lost+found" ? All(tree, entry) : [entry]);

    /// <summary>Deleted by Windows itself. What it leaves differs from Linux: FAT32 loses the upper half of the cluster numbers, the recycle bin keeps the old names.</summary>
    [Theory]
    [InlineData("win-ntfs", ContentKind.Ntfs)]
    [InlineData("win-fat32", ContentKind.Fat)]
    [InlineData("win-exfat", ContentKind.ExFat)]
    public void What_Windows_deleted_comes_back(string name, ContentKind kind)
    {
        var array = FixtureArray.Load(name);
        var volume = VolumeBuilder.Build(array.Disks).Volumes.Single(volume => volume.Kind == kind);
        var source = volume.Devices[0];
        using var tree = new CombinedTree(FileTrees.Open(kind, source), DeletedFiles.Find(kind, source, FileTrees.Open(kind, source), null, CancellationToken.None));
        var all = string.Join("\n", tree.All.Select(entry => $"{entry.Path} {entry.Size} {entry.Condition}"));
        var problems = new List<string>();
        foreach (var file in array.Files.Where(file => file.Volume is "deleted" or "bin"))
        {
            // a short name of FAT has lost its first letter
            var slash = file.Name.LastIndexOf('/') + 1;
            var entry = tree.All.FirstOrDefault(entry => entry.Path == file.Name || kind == ContentKind.Fat && entry.Path == $"{file.Name[..slash]}_{file.Name[(slash + 1)..]}") ?? Below(tree, file.Name);
            if (entry is null)
            {
                problems.Add($"{file.Name} not found");
            }
            else if (file.Volume == "bin" != (entry.Condition == FileCondition.InBin) || (entry.Size, HashOf(tree, entry)) != (file.Size, file.Sha256))
            {
                problems.Add($"{file.Name} {file.Size} is {entry.Size} {entry.Condition}");
            }
        }

        Assert.True(problems.Count == 0, $"{string.Join("\n", problems)}\n---\n{all}");

        using var present = FileTrees.Open(kind, source);
        var found = All(present, present.Root).Where(entry => entry.Kind == FileKind.File && !entry.Path.StartsWith("System Volume", StringComparison.Ordinal) && !entry.Path.StartsWith("$RECYCLE", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(array.Files.Where(file => file.Volume == "live").OrderBy(file => file.Name, StringComparer.Ordinal).Select(file => (file.Name, file.Size, file.Sha256)),
            found.OrderBy(entry => entry.Path, StringComparer.Ordinal).Select(entry => (entry.Path, entry.Size, HashOf(present, entry))));
    }

    /// <summary>Goes down the path: what is in a folder of the recycle bin is not listed by itself.</summary>
    private static FileEntry? Below(IFileTree tree, string path) => path.Split('/').Aggregate<string, FileEntry?>(tree.Root, (folder, name) => folder is null ? null : tree.List(folder).FirstOrDefault(entry => entry.Name == name));
}
