using ThixRescue.Core.FileSystems;

namespace ThixRescue.Core.Search;

/// <summary>What a deep search has found, in folders: files of old file systems under the names they had, the others by what they are.</summary>
internal sealed class FoundTree : IFileTree
{
    private readonly Dictionary<string, List<FileEntry>> _folders = new(StringComparer.Ordinal) { [""] = [] };

    public FoundTree(IReadOnlyList<DeletedFile> files)
    {
        // two files with one name in a folder: from two generations of a file system, or two pictures of the same second
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var folder = file.Folder ?? "";
            EnsureFolder(folder);
            var name = file.Name;
            for (var number = 2; !names.Add($"{folder}/{name}") || _folders.ContainsKey(PathOf(folder, name)); number++)
            {
                name = $"{Path.GetFileNameWithoutExtension(file.Name)} ({number}){Path.GetExtension(file.Name)}";
            }

            _folders[folder].Add(new FileEntry { Name = name, Path = PathOf(folder, name), Size = file.Size, Modified = file.Modified, Condition = file.Condition, Handle = file });
        }

        All = [.. _folders.Values.SelectMany(entries => entries).Where(entry => !entry.IsFolder)];
    }

    public FileEntry Root { get; } = new() { Name = "", Kind = FileKind.Folder };

    public IReadOnlyList<FileEntry> All { get; }

    public IReadOnlyList<FileEntry> List(FileEntry folder) => _folders.TryGetValue(folder.Path, out var entries) ? FileTrees.Sorted(entries) : [];

    public Stream Open(FileEntry file) => (file.Handle as DeletedFile)?.Open?.Invoke() ?? throw new IOException("Nothing is left of the content.");

    public void Dispose()
    {
    }

    private static string PathOf(string folder, string name) => folder.Length == 0 ? name : $"{folder}/{name}";

    private void EnsureFolder(string path)
    {
        if (_folders.ContainsKey(path))
        {
            return;
        }

        var slash = path.LastIndexOf('/');
        var above = slash < 0 ? "" : path[..slash];
        EnsureFolder(above);
        _folders[path] = [];
        _folders[above].Add(new FileEntry { Name = path[(slash + 1)..], Path = path, Kind = FileKind.Folder });
    }
}
