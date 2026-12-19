using System.Text;
using ThixRescue.Core.Business;
using ThixRescue.Core.FileSystems;

namespace ThixRescue.Core.Sharing;

/// <summary>An entry of a share under the name it has there.</summary>
internal sealed record SharedEntry(string Name, FileEntry File, long Number)
{
    public bool IsFolder => File.IsFolder;

    public long Size => File.Kind == FileKind.File ? File.Size : 0;

    public long Time => (File.Modified is { Year: >= 1601 } time ? time : DateTimeOffset.UnixEpoch).ToFileTime();
}

/// <summary>
/// The files of a volume as the system sees them: names every system takes, and none twice in a folder when upper and lower case count as the same. Links and devices are left out.
/// </summary>
internal sealed class SharedFolder(string name, string label, IFileTree tree)
{
    private const int KeptFolders = 256;
    private const int MaximumDepth = 250;

    private readonly Dictionary<string, IReadOnlyDictionary<string, SharedEntry>> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _order = new();

    /// <summary>The name of the share.</summary>
    public string Name => name;

    /// <summary>The name of the volume.</summary>
    public string Label => label;

    public SharedEntry Root { get; } = new("", tree.Root, 1);

    /// <summary>What a path leads to ("Fotos\2019\a.jpg"); null when there is nothing.</summary>
    /// <exception cref="IOException">A folder on the way cannot be read.</exception>
    public SharedEntry? Find(string path)
    {
        var entry = Root;
        var at = "";
        foreach (var part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries).Take(MaximumDepth))
        {
            if (!entry.IsFolder || !List(at, entry).TryGetValue(part.Normalize(NormalizationForm.FormC), out var next))
            {
                return null;
            }

            entry = next;
            at = $"{at}\\{next.Name}";
        }

        return entry;
    }

    /// <summary>The entries of a folder by their names here.</summary>
    /// <param name="path">Where it is, as <see cref="Find"/> takes it.</param>
    public IReadOnlyDictionary<string, SharedEntry> List(string path, SharedEntry folder)
    {
        path = path.Trim('\\');
        lock (_folders)
        {
            if (_folders.TryGetValue(path, out var known))
            {
                return known;
            }
        }

        var entries = new Dictionary<string, SharedEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in tree.List(folder.File).Where(file => file.Kind is FileKind.File or FileKind.Folder))
        {
            var own = CopyJob.Unique(CopyJob.SafeName(file.Name).Normalize(NormalizationForm.FormC), entries.ContainsKey);
            entries[own] = new SharedEntry(own, file, NumberOf($"{path}\\{own}"));
        }

        lock (_folders)
        {
            if (_folders.TryAdd(path, entries))
            {
                _order.Enqueue(path);
                if (_order.Count > KeptFolders)
                {
                    _folders.Remove(_order.Dequeue());
                }
            }
        }

        return entries;
    }

    public Stream Open(SharedEntry entry) => tree.Open(entry.File);

    /// <summary>A number that stays the same for a path.</summary>
    private static long NumberOf(string path)
    {
        var hash = 14695981039346656037;
        foreach (var character in path.ToUpperInvariant())
        {
            hash = (hash ^ character) * 1099511628211;
        }

        return (long)(hash >> 1) | 2;
    }
}
