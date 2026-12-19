using System.Buffers.Binary;
using System.Globalization;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Search;

/// <summary>What a deep search goes through.</summary>
/// <param name="Source">A volume, or a whole disk or array.</param>
/// <param name="Kind">The file system that is there now; <see cref="ContentKind.Unknown"/> for none that can be read.</param>
/// <param name="Files">Its files, when it can be read.</param>
/// <param name="IsOnlyFree">Only what that file system does not use.</param>
internal sealed record DeepSearchScope(IBlockSource Source, ContentKind Kind, IFileTree? Files, bool IsOnlyFree)
{
    /// <summary>Where the partitions begin, when the whole disk is searched.</summary>
    public IReadOnlyList<long> Partitions { get; init; } = [];
}

/// <summary>What a search has come across, as places: enough to go on from there another day without reading everything again.</summary>
internal sealed record DeepSearchState
{
    /// <summary>The place up to which everything was looked at, in the space that is searched.</summary>
    public long Position { get; init; }

    /// <summary>The length of that space: another one means that the volume was changed since.</summary>
    public long Length { get; init; }

    public IReadOnlyList<FoundContent> Contents { get; init; } = [];

    /// <summary>The places on the source where parts of old file systems lie.</summary>
    public IReadOnlyList<long> Places { get; init; } = [];
}

/// <param name="Files">In folders.</param>
/// <param name="Named">How many of them have their old name.</param>
/// <param name="Unreadable">Bytes that could not be read.</param>
/// <param name="IsStopped">The search was ended early: what it has found until then.</param>
internal sealed record DeepSearchResult(IReadOnlyList<DeletedFile> Files, int Named, long Unreadable, bool IsStopped, DeepSearchState State);

/// <summary>
/// Goes through everything once, sector by sector, and looks for two things at the same time: files that are known by their content, and the records of file systems that are no longer there.
/// The second give names and folders, and they say where files in many pieces lie; the first tell how the old file system counted. At the end both are put together.
/// </summary>
internal sealed class DeepSearch
{
    private const int MaximumContents = 3_000_000;
    private const long SaveEvery = 5 * 60 * 1000;
    private const uint RecordMark = 0x454C4946;
    private const uint IndexMark = 0x58444E49;

    private readonly DeepSearchScope _scope;
    private readonly SearchSpace _space;
    private readonly SearchContent _content;
    private readonly CancellationToken _cancellationToken;
    private readonly List<FoundContent> _contents = [];
    private readonly List<long> _places = [];
    private readonly NtfsRemains _ntfs;
    private readonly FatRemains _fat = new();
    private readonly ExFatRemains _exFat = new();
    private readonly ApfsRemains _apfs = new();
    private readonly List<long> _containers = [];

    private DeepSearch(DeepSearchScope scope, CancellationToken cancellationToken)
    {
        (_scope, _cancellationToken) = (scope, cancellationToken);
        var free = scope.IsOnlyFree ? FreeSpace.Find(scope.Kind, scope.Source, cancellationToken) : null;
        IsOnlyFree = free is not null;
        _space = new SearchSpace(scope.Source, free ?? [(0, scope.Source.Length)]);
        _content = new SearchContent(_space);
        _ntfs = new NtfsRemains(scope.Source);
    }

    private bool IsOnlyFree { get; }

    /// <param name="report">How far it is (0–1), and how many files it has found.</param>
    /// <param name="state">An earlier search of the same place that was not finished.</param>
    /// <param name="save">Called every few minutes with what would be needed to go on from there.</param>
    public static DeepSearchResult Run(DeepSearchScope scope, Action<double, int>? report, CancellationToken cancellationToken, DeepSearchState? state = null, Action<DeepSearchState>? save = null)
    {
        DeepSearch search;
        try
        {
            search = new DeepSearch(scope, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new DeepSearchResult([], 0, 0, IsStopped: true, state ?? new DeepSearchState());
        }

        var position = state is not null && state.Length == search._space.Length ? search.Resume(state) : 0;
        position = search.Scan(position, report, save);
        return search.Result(position);
    }

    /// <summary>How much such a search reads.</summary>
    public static long SizeOf(DeepSearchScope scope, CancellationToken cancellationToken) =>
        scope.IsOnlyFree && FreeSpace.Find(scope.Kind, scope.Source, cancellationToken) is { } free ? free.Sum(range => range.Length) : scope.Source.Length;

    // ---- Going through --------------------------------------------------------------------------------------------------------------------------

    private long Resume(DeepSearchState state)
    {
        _contents.AddRange(state.Contents);
        var content = new SearchContent(_scope.Source);
        foreach (var place in state.Places)
        {
            AddRemains(place, content.Read(place, ApfsRemains.BlockSize));
        }

        _places.AddRange(state.Places);
        return Math.Min(state.Position, _space.Length);
    }

    private DeepSearchState StateAt(long position) => new() { Position = position, Length = _space.Length, Contents = [.. _contents], Places = [.. _places] };

    private long Scan(long position, Action<double, int>? report, Action<DeepSearchState>? save)
    {
        var saved = Environment.TickCount64;
        while (position < _space.Length && !_cancellationToken.IsCancellationRequested)
        {
            if (Environment.TickCount64 - saved > SaveEvery)
            {
                save?.Invoke(StateAt(position));
                saved = Environment.TickCount64;
            }

            try
            {
                position = ScanBlock(position, report);
            }
            catch (SourceLostException)
            {
                save?.Invoke(StateAt(position)); // when the disk is back, it goes on from here
                throw;
            }
        }

        report?.Invoke(1, _contents.Count + _ntfs.Count);
        return Math.Min(position, _space.Length);
    }

    private long ScanBlock(long position, Action<double, int>? report)
    {
        _content.ReadAhead(position);
        report?.Invoke((double)position / _space.Length, _contents.Count + _ntfs.Count);
        var block = _content.From(position);
        var at = 0;
        while (at < block.Length)
        {
            var sector = block[at..];
            if (sector.Length < FileKinds.Step)
            {
                at = block.Length;
                break;
            }

            // empty ones go by at full speed; the head of a film begins with zeros, too, but not with eight of them
            if (BinaryPrimitives.ReadUInt64LittleEndian(sector) == 0 && sector[257] != (byte)'u')
            {
                at += FileKinds.Step;
                continue;
            }

            // what was found may go far beyond this block
            if (Examine(position + at, sector) is > 0 and var length)
            {
                if (at + length >= block.Length)
                {
                    return position + at + length;
                }

                at += (int)length;
            }
            else
            {
                at += FileKinds.Step;
            }
        }

        return position + at;
    }

    /// <returns>How far nothing else can begin; 0 when only this sector is done.</returns>
    private long Examine(long position, ReadOnlySpan<byte> sector)
    {
        if (IsRemain(sector))
        {
            var place = _space.ToSource(position);
            var part = sector.Length >= ApfsRemains.BlockSize ? sector[..ApfsRemains.BlockSize] : _content.Read(position, ApfsRemains.BlockSize);
            if (AddRemains(place, part) is > 0 and var length)
            {
                _places.Add(place);
                return length;
            }
        }

        if (_contents.Count >= MaximumContents || FileKinds.Examine(_content, position, sector) is not { } found)
        {
            return 0;
        }

        _contents.Add(found);
        return found is { IsProven: true, IsCut: false } ? (found.Length + FileKinds.Step - 1) / FileKinds.Step * FileKinds.Step : 0;
    }

    /// <summary>Whether a sector may be a part of an old file system: only a glance.</summary>
    private static bool IsRemain(ReadOnlySpan<byte> sector) => BinaryPrimitives.ReadUInt32LittleEndian(sector) is RecordMark or IndexMark
        || sector[0] == '.' && sector[1] == ' ' && sector[32] == '.' && sector[33] == '.'
        || (sector[0] & 0x7F) is 0x05 or 0x40 or 0x41 && (sector[32] & 0x7F) is 0x05 or 0x40 or 0x41
        || sector[28] == 14 && sector[24] is 2 or 3 && sector[25] == 0
        || sector[32] == 'N' && sector[33] == 'X' && sector[34] == 'S' && sector[35] == 'B'
        || sector[11] is FatVolume.LongName or 0x20 or 0x10 or 0x22 or 0x21 && (sector[12] & 0xE7) == 0;

    /// <returns>Its length; 0 when it is nothing.</returns>
    private int AddRemains(long place, ReadOnlySpan<byte> data)
    {
        if (data.Length < FileKinds.Step)
        {
            return 0;
        }

        switch (BinaryPrimitives.ReadUInt32LittleEndian(data))
        {
            case RecordMark:
                return _ntfs.AddRecord(place, data);
            case IndexMark:
                return _ntfs.AddFolderBlock(data);
        }

        if (data[32] == 'N' && data[33] == 'X' && data[34] == 'S' && data[35] == 'B' && new Fields(data[..64].ToArray()).UInt32(36) is >= 4096 and <= 65536 and var size)
        {
            // the copies of the superblock lie in the first blocks of the container
            _containers.Add(place);
            return (int)Math.Min(size, (uint)data.Length);
        }

        if (_apfs.Add(place, data))
        {
            return ApfsRemains.BlockSize;
        }

        return _fat.Add(place, data) || _exFat.Add(place, data) ? FileKinds.Step : 0;
    }

    // ---- Putting it together ----------------------------------------------------------------------------------------------------------------------

    private DeepSearchResult Result(long position)
    {
        var isStopped = _cancellationToken.IsCancellationRequested;

        // an interrupted search shows what it has: putting that together is not interrupted
        var landmarks = _contents.Select(content => new Landmark(_space.ToSource(content.Start), content.Length, content.Ending, content.IsCut)).ToList();
        var context = new RemainsContext(_scope.Source, landmarks, place => _space.ToSpace(place) is >= 0 and var at && at < position, UsedShare());
        var (cluster, geometry) = PresentGeometry();
        var starts = new List<long>(_scope.Partitions) { 0 };
        starts.AddRange(_containers.Order().Take(4));
        List<DeletedFile> named = [];
        if (_scope.Files is { } present && DeletedFiles.CanFind(_scope.Kind))
        {
            // what was simply deleted is still known to the file system that is there now, with its whole path
            named.AddRange(Try(() => DeletedFiles.Find(_scope.Kind, _scope.Source, present, null, CancellationToken.None)).Where(file => !file.IsFolder && file.Condition != FileCondition.InBin));
        }

        var found = named.Select(file => (file.Name, file.Size, file.Start)).ToHashSet();
        IReadOnlyList<DeletedFile> older =
        [
            .. Try(() => _ntfs.Files(context, cluster)),
            .. Try(() => _fat.Files(context, _scope.Kind == ContentKind.Fat ? geometry : null)),
            .. Try(() => _exFat.Files(context, _scope.Kind == ContentKind.ExFat ? geometry : null)),
            .. Try(() => _apfs.Files(context, _scope.Files as ApfsTree, starts)),
        ];
        named.AddRange(older.Where(file => !found.Contains((file.Name, file.Size, file.Start))));

        // the same file under both: the name wins, the content tells whether it is whole
        var byPlace = _contents.Where(content => !content.IsCut).GroupBy(content => _space.ToSource(content.Start)).ToDictionary(group => group.Key, group => group.First());
        var places = new HashSet<long>();
        for (var index = 0; index < named.Count; index++)
        {
            var file = named[index];
            if (file.Start < 0 || file.Condition is FileCondition.Overwritten or FileCondition.NameOnly)
            {
                continue;
            }

            if (byPlace.TryGetValue(file.Start, out var content) && content.Length == file.Size && file.Condition is FileCondition.Uncertain)
            {
                named[index] = file with { Condition = FileCondition.Deleted, Open = OpenerOf(content) };
            }

            places.Add(file.Start);
        }

        var root = T("Mit alten Namen", "With their old names");
        var files = named.Select(file => file with { Folder = string.IsNullOrEmpty(file.Folder) ? root : $"{root}/{file.Folder}" }).ToList();
        files.AddRange(_contents.Where(content => !places.Contains(_space.ToSource(content.Start))).Select(Describe));
        return new DeepSearchResult(files, named.Count, _content.Unreadable, isStopped, StateAt(position));
    }

    private static IReadOnlyList<DeletedFile> Try(Func<IReadOnlyList<DeletedFile>> find)
    {
        try
        {
            return find();
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return []; // the others may have more
        }
    }

    /// <summary>How the file system that is there now counts: mostly the one before counted the same way.</summary>
    private (int? Cluster, OldGeometry? Geometry) PresentGeometry()
    {
        try
        {
            switch (_scope.Kind)
            {
                case ContentKind.Ntfs:
                    return (new NtfsVolume(_scope.Source).Cluster, null);
                case ContentKind.Fat:
                    var fat = new FatVolume(_scope.Source);
                    return (null, new OldGeometry(fat.PlaceOf(0), fat.Cluster, IsSure: false));
                case ContentKind.ExFat:
                    var exFat = new ExFatVolume(_scope.Source);
                    return (null, new OldGeometry(exFat.PlaceOf(0), exFat.Cluster, IsSure: false));
            }
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            // damaged: found out otherwise
        }

        return (null, null);
    }

    /// <summary>How much of a place is in use by the file system that is there now; null when nobody knows.</summary>
    private Func<long, long, double>? UsedShare()
    {
        if (!IsOnlyFree)
        {
            return null;
        }

        return (start, length) => length <= 0 ? 0 : 1 - (double)_space.OverlapWith(start, length) / length;
    }

    private Func<Stream> OpenerOf(FoundContent content)
    {
        var runs = _space.RunsOf(content.Start, content.Length);
        return () => ClusterStream.Open(_scope.Source, runs, content.Length, content.Length);
    }

    /// <summary>A file without a name gets one from what is in it: the time and the camera, the title, else its place.</summary>
    private DeletedFile Describe(FoundContent content)
    {
        var place = _space.ToSource(content.Start);
        var folder = content.Group switch
        {
            FoundGroup.Photo => T("Fotos", "Photos") + (content.Time is { } taken ? $"/{taken.ToLocalTime().Year}" : ""),
            FoundGroup.Picture => T("Bilder", "Pictures"),
            FoundGroup.SmallPicture => T("Bilder/Kleine Bilder", "Pictures/Small pictures"),
            FoundGroup.Film => T("Filme", "Films"),
            FoundGroup.Sound => T("Musik und Ton", "Music and sound"),
            FoundGroup.Document => $"{T("Dokumente", "Documents")}/{content.Ending[1..].ToUpperInvariant()}",
            FoundGroup.Archive => T("Archive", "Archives"),
            _ => T("Sonstiges", "Other"),
        };
        var title = string.Concat(content.Title.Where(character => !char.IsControl(character) && character is not ('/' or '\\'))).Trim();
        title = title.Length > 80 ? title[..80].Trim() : title;
        var name = content.Group == FoundGroup.Photo && content.Time is { } time ? $"{time.ToLocalTime().ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture)} {title}".Trim() : title;
        name = name.Length > 0 ? name : F("Datei {0}", "File {0}", (place / 512).ToString(CultureInfo.InvariantCulture));
        return new DeletedFile(name + content.Ending, $"{T("Am Inhalt erkannt", "Recognised by their content")}/{folder}", content.Length, content.Time, content.IsCut ? FileCondition.Cut : FileCondition.ByContent, OpenerOf(content)) { Start = place };
    }
}
