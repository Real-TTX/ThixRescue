using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Business;

/// <summary>
/// How an array is put together: from its metadata, from a search (<see cref="LayoutFinder"/>), or as the person sets it. What was found or set is kept with the disks,
/// so the array opens at once the next time and its labels show the places.
/// </summary>
public static class LayoutService
{
    private static readonly object Gate = new();
    private static int _version;

    /// <summary>The chunk sizes the form offers.</summary>
    public static IReadOnlyList<int> ChunkSizes { get; } = [.. new[] { 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 4096 }.Select(size => size * 1024)];

    public static IReadOnlyList<RaidLevel> Levels { get; } = [RaidLevel.Raid0, RaidLevel.Raid1, RaidLevel.Raid5, RaidLevel.Raid6, RaidLevel.Raid10, RaidLevel.Linear, RaidLevel.Unraid];

    /// <summary>Changes with every build that was saved (part of the signature of the arrays).</summary>
    internal static int Version => _version;

    /// <summary>The arrangements of a level, as Linux md numbers them, the usual one first; empty when it has only one.</summary>
    public static IReadOnlyList<int> LayoutsOf(RaidLevel level) => level switch
    {
        RaidLevel.Raid5 => [2, 0, 3, 1, 4, 5],
        RaidLevel.Raid6 => [2, 0, 3, 1, 4, 5, 8, 9, 10, 16, 17, 18, 19, 20],
        RaidLevel.Raid10 => [0x102, 0x10201, 0x201],
        _ => [],
    };

    public static bool HasChunks(RaidLevel level) => level is not (RaidLevel.Raid1 or RaidLevel.Linear or RaidLevel.Unraid);

    /// <summary>The build an array opens with: what was saved for its disks, else what its metadata or its contents say; null when it is not known.</summary>
    public static ArrayBuild? BuildOf(FoundArray array)
    {
        if (SavedFor(array) is { } saved)
        {
            return saved;
        }

        var members = array.Members.Where(member => member.Role == MemberRole.Active).ToList();
        if (array.Key.Length > 0)
        {
            return FromMetadata(array, members);
        }

        return array.Level switch
        {
            RaidLevel.Raid1 => new ArrayBuild { Level = RaidLevel.Raid1, Disks = [.. members.Select(member => (Guid?)member.DiskId)] },
            RaidLevel.Unraid => new ArrayBuild { Level = RaidLevel.Unraid, Disks = [.. members.OrderBy(member => member.Place == 0 ? 0 : 1).Select(member => (Guid?)member.DiskId)] },
            _ => null,
        };
    }

    /// <summary>The build was found by a search or set by hand, not read from metadata.</summary>
    public static bool IsSaved(FoundArray array) => SavedFor(array) is not null;

    /// <summary>The order is open: a search is needed before the array can be opened.</summary>
    public static bool NeedsSearch(FoundArray array) => array.Key.Length == 0 && BuildOf(array) is null;

    /// <summary>A start for the form when nothing is known: the disks in the order they are listed.</summary>
    public static ArrayBuild Draft(FoundArray array)
    {
        var level = Levels.Contains(array.Level) ? array.Level : RaidLevel.Raid5;
        var disks = array.Members.Where(member => member.Role == MemberRole.Active).Select(member => (Guid?)member.DiskId).ToList();
        disks.AddRange(Enumerable.Repeat((Guid?)null, Math.Max(0, array.Places - disks.Count)));
        return new ArrayBuild { Level = level, MdLayout = LayoutsOf(level).DefaultIfEmpty(-1).First(), ChunkSize = array.ChunkSize > 0 ? array.ChunkSize : 65536, Disks = disks };
    }

    /// <summary>Searches for the build; the best fit first. Reads some hundred MB of every disk.</summary>
    public static async Task<IReadOnlyList<LayoutCandidate>> SearchAsync(string letter, Action<double>? report, CancellationToken cancellationToken)
    {
        AccessPolicy.EnsureReadingAllowed();
        var array = ArrayService.Find(letter) ?? throw new BusinessException(T("Diesen Verbund gibt es nicht mehr.", "This array no longer exists."));
        using var disks = await RescueService.OpenDisksAsync(array.Members.Where(member => member.Role != MemberRole.Spare && !member.IsOutdated).Select(member => member.DiskId), cancellationToken);
        var present = disks.Disks.Where(disk => disk.Source is not null).ToList();
        if (present.Count < 2)
        {
            throw new BusinessException(T("Für die Suche müssen mindestens zwei Platten des Verbunds angeschlossen oder als Image da sein.", "For the search, at least two disks of the array must be connected or there as images."));
        }

        var isIncomplete = array.Missing + array.Outdated > 0 || present.Count < array.Active;
        var hint = new LayoutHint(array.Evidence == EvidenceKind.Size ? RaidLevel.Unknown : array.Level, array.Places > present.Count ? array.Places : 0, isIncomplete);
        try
        {
            return await Task.Factory.StartNew(() => LayoutFinder.Find(present, hint, report, cancellationToken), cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (Exception exception) when (exception is SourceLostException or AggregateException { InnerException: SourceLostException })
        {
            throw new BusinessException(T("Eine der Platten antwortet nicht mehr. Bitte prüfen, ob sie noch angeschlossen ist.", "One of the disks does not answer any more. Please check whether it is still connected."));
        }
    }

    /// <summary>Tries a build: which file system it gives and how much of it can be read.</summary>
    public static async Task<LayoutCandidate> CheckAsync(ArrayBuild build, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureReadingAllowed();
        Validate(build);
        using var disks = await RescueService.OpenDisksAsync(build.Disks.OfType<Guid>(), cancellationToken);
        return await Task.Run(() => LayoutFinder.Check(build, disks.Disks), cancellationToken);
    }

    /// <summary>Keeps a build for the disks of an array; null forgets it.</summary>
    public static void Save(string letter, ArrayBuild? build)
    {
        var array = ArrayService.Find(letter) ?? throw new BusinessException(T("Diesen Verbund gibt es nicht mehr.", "This array no longer exists."));
        if (build is not null)
        {
            Validate(build);
        }

        lock (Gate)
        {
            var ids = array.Members.Select(member => member.DiskId).ToHashSet();
            var others = RescueStore.LoadBuilds().Where(saved => !saved.Disks.Any(id => id is { } disk && ids.Contains(disk)));
            RescueStore.SaveBuilds(build is null ? [.. others] : [.. others, build]);
            _version++;
        }

        DiskService.RaiseChanged();
    }

    /// <summary>Throws what does not make an array, at its field.</summary>
    public static void Validate(ArrayBuild build)
    {
        var present = build.Disks.OfType<Guid>().ToList();
        if (present.Count != present.Distinct().Count())
        {
            throw new BusinessException(T("Eine Platte steht auf zwei Plätzen.", "One disk stands in two slots."), "Disks");
        }

        var (least, tolerance) = build.Level switch
        {
            RaidLevel.Raid5 or RaidLevel.Raid4 => (3, 1),
            RaidLevel.Raid6 => (4, 2),
            RaidLevel.Raid10 => (3, build.Places / 2),
            RaidLevel.Raid1 => (2, build.Places - 1),
            RaidLevel.Unraid => (2, 1),
            RaidLevel.Raid50 => (6, 2),
            _ => (2, 0),
        };
        if (build.Places < least)
        {
            throw new BusinessException(F("Dieses Level braucht mindestens {0} Plätze.", "This level needs at least {0} slots.", least), "Disks");
        }

        if (build.Missing > tolerance || present.Count == 0)
        {
            throw new BusinessException(tolerance == 0 ? T("Bei diesem Level darf keine Platte fehlen.", "With this level no disk may be missing.")
                : F("Es fehlen zu viele Platten. Dieses Level verträgt höchstens {0}.", "Too many disks are missing. This level can do without {0} at most.", tolerance), "Disks");
        }

        if (build.DataStart < 0 || build.DataStart % 512 != 0)
        {
            throw new BusinessException(T("Der Datenbeginn ist ein Vielfaches von 512 Bytes.", "The start of the data is a multiple of 512 bytes."), "DataStart");
        }
    }

    /// <summary>The places and values of a saved build on an array that was found by its contents.</summary>
    internal static FoundArray Apply(FoundArray array, IReadOnlyList<ArrayBuild> builds)
    {
        if (array.Key.Length > 0 || Match(array, builds) is not { } build)
        {
            return array;
        }

        var places = build.Disks.ToList();
        var members = array.Members.Select(member => member with { Place = places.IndexOf(member.DiskId) }).OrderBy(member => member.Place < 0 ? int.MaxValue : member.Place).ToList();
        return array with
        {
            Level = build.Level, Places = build.Places, ChunkSize = build.ChunkSize, IsIncomplete = build.Missing > 0, Members = members, Layout = LinuxRaidLayout.Parity(build.Level, build.MdLayout),
        };
    }

    private static ArrayBuild? SavedFor(FoundArray array) => Match(array, RescueStore.LoadBuilds());

    /// <summary>The build of which every disk is in the array.</summary>
    private static ArrayBuild? Match(FoundArray array, IReadOnlyList<ArrayBuild> builds)
    {
        var ids = array.Members.Select(member => member.DiskId).ToHashSet();
        return builds.FirstOrDefault(build => build.Disks.OfType<Guid>().Any() && build.Disks.OfType<Guid>().All(ids.Contains));
    }

    /// <summary>What the metadata of the newest member says, as a build: for the picture, and as a start for changes by hand.</summary>
    private static ArrayBuild? FromMetadata(FoundArray array, List<ArrayMember> members)
    {
        var id = array.Key[(array.Key.IndexOf(':') + 1)..];
        var ids = members.Select(member => member.DiskId).ToHashSet();
        var membership = DiskService.Known.Where(disk => ids.Contains(disk.Id)).SelectMany(disk => disk.Memberships).Where(candidate => candidate.Kind == array.Kind && candidate.ArrayId == id)
            .MaxBy(candidate => candidate.Events);
        if (membership is null || array.Places <= 0 || !ArrayGeometry.IsKnown(array.Level))
        {
            return null;
        }

        return new ArrayBuild
        {
            Level = array.Level, MdLayout = membership.MdLayout, ChunkSize = membership.ChunkSize, DataStart = membership.DataStart, DataLength = membership.DataLength,
            Groups = array.Level is RaidLevel.Raid50 or RaidLevel.Raid60 && membership.MemberIds.Count > 0 ? Math.Max(1, array.Places / membership.MemberIds.Count) : 1,
            Disks = [.. Enumerable.Range(0, array.Places).Select(place => members.Where(member => member.Place == place && !member.IsOutdated).Select(member => (Guid?)member.DiskId).FirstOrDefault())],
        };
    }
}
