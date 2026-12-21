using ThixRescue.Core.Imaging;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Business;

/// <summary>A disk as the app shows it: connected now (<see cref="Device"/>), examined before (<see cref="Known"/>), with an image of it, or all of that.</summary>
public sealed record DiskEntry(DiskDevice? Device, KnownDisk? Known, DiskImage? Image = null)
{
    public bool IsConnected => Device is not null;

    /// <summary>
    /// Where the contents are read from: a finished image before the disk itself – it is faster and does not wear the disk –, an unfinished one only while the
    /// disk is away. Null: nothing is at hand.
    /// </summary>
    public DiskDevice? Source => Image is { State: ImageState.Complete } ? AsDevice(Image) : Device ?? (Image is not null ? AsDevice(Image) : null);

    /// <summary>Stays the same while the entry is in the list.</summary>
    public string Key => Known is not null ? Known.Id.ToString("D") : Device!.Id;

    public string Model => Known?.Model ?? Device!.Model;

    public string Serial => Known?.Serial ?? Device!.Serial;

    public long Size => Known?.Size ?? Device!.Size;

    public DiskBus Bus => Device?.Bus ?? Known!.Bus;

    /// <summary>Without moving parts; null: it did not tell.</summary>
    public bool? IsSolidState => Device is { IsFile: false } device ? device.IsSolidState ?? Known?.IsSolidState : Known?.IsSolidState;

    /// <summary>What SMART says: of an examined disk as it is remembered, else as it told when it was connected. Null: it has not answered yet.</summary>
    public SmartReading? Smart => Known?.Smart ?? (Device is { IsFile: false } device ? SmartService.Of(device) : null);

    /// <summary>How the disk does: by SMART, and by what reading it showed.</summary>
    public DiskHealth Verdict => Known?.Verdict ?? Smart?.Health.Verdict ?? DiskHealth.Unknown;

    private static DiskDevice AsDevice(DiskImage image) =>
        new() { Id = image.Path, Model = image.Model, Serial = image.Serial, Size = image.Size, SectorSize = image.SectorSize, Bus = DiskBus.File };
}

/// <summary>
/// The disks: those connected right now – a watcher asks the system every few seconds –, the image files opened like disks, and every disk examined before.
/// A connected disk is known again by its serial number; a dock that reports a number of its own for every disk is recognised by the contents.
/// </summary>
public static class DiskService
{
    private static readonly object Gate = new();

    /// <summary>The known disk behind a device examined while it was plugged in (the same device path may be another disk tomorrow).</summary>
    private static readonly Dictionary<string, Guid> Examined = [];

    private static IReadOnlyList<DiskDevice> _connected = [];

    /// <summary>The images whose file is there (looked after by the watcher: asking a share that is away may take long).</summary>
    private static IReadOnlyList<DiskImage> _images = [];

    /// <summary>Size, model and serial number of an opened image, read again only when the file changed.</summary>
    private static readonly Dictionary<string, (DateTime Changed, DiskDevice Device)> Opened = new(StringComparer.OrdinalIgnoreCase);
    private static List<KnownDisk>? _known;
    private static string? _knownPath;
    private static string _signature = "";
    private static CancellationTokenSource? _stop;

    /// <summary>A disk came, went, was examined or forgotten (any thread).</summary>
    public static event EventHandler? Changed;

    /// <summary>Tests and the snapshots: the connected disks instead of the system's.</summary>
    internal static Func<IReadOnlyList<DiskDevice>>? ListForTests { get; set; }

    public static IReadOnlyList<DiskDevice> Connected => _connected;

    public static IReadOnlyList<KnownDisk> Known
    {
        get
        {
            lock (Gate)
            {
                return [.. KnownList()];
            }
        }
    }

    /// <summary>Everything the page "Platten" lists: the connected disks, then the others that are known.</summary>
    public static IReadOnlyList<DiskEntry> Entries()
    {
        lock (Gate)
        {
            var known = KnownList();
            var entries = new List<DiskEntry>();
            foreach (var device in _connected)
            {
                var disk = KnownOf(device, known);
                entries.Add(new DiskEntry(device, disk, ImageOf(disk, device)));
            }

            var shown = entries.Where(entry => entry.Known is not null).Select(entry => entry.Known!.Id).ToHashSet();
            entries.AddRange(known.Where(disk => !shown.Contains(disk.Id)).Select(disk => new DiskEntry(null, disk, ImageOf(disk, null))));
            return entries;
        }
    }

    public static DiskEntry? Find(Guid id) => Entries().FirstOrDefault(entry => entry.Known?.Id == id);

    /// <summary>Asks the system now (and raises <see cref="Changed"/> when something is different).</summary>
    public static void Refresh()
    {
        var images = RescueStore.LoadImages().Where(image => image.IsThere).ToList();
        var devices = ListAll(images);
        var signature = string.Join("|", devices.Select(device => $"{device.Id};{device.Serial};{device.Size};{device.MountPoints};{device.IsHeldBack};{device.Slot}"))
                        + string.Join("|", images.Select(image => $"{image.Path};{image.State};{image.DiskId:N}"));
        lock (Gate)
        {
            if (signature == _signature)
            {
                return;
            }

            _signature = signature;
            _connected = devices;
            _images = images;
            var present = devices.Select(SessionKey).ToHashSet();
            foreach (var gone in Examined.Keys.Where(key => !present.Contains(key)).ToList())
            {
                Examined.Remove(gone);
            }
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Something else that shows with the disks has changed (the build of an array).</summary>
    internal static void RaiseChanged() => Changed?.Invoke(null, EventArgs.Empty);

    /// <summary>Opens an image file (a raw copy of a whole disk) like a disk.</summary>
    public static void AddImage(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            throw new BusinessException(T("Diese Datei gibt es nicht.", "This file does not exist."), "Image");
        }

        if (ImageSources.SizeOf(full) < 1024 * 1024)
        {
            throw new BusinessException(T("Die Datei ist kein lesbares Image einer Platte.", "The file is no readable image of a disk."), "Image");
        }

        var images = SettingsService.Get().Images;
        if (!images.Contains(full, StringComparer.OrdinalIgnoreCase) && RescueStore.LoadImages().All(image => !string.Equals(image.Path, full, StringComparison.OrdinalIgnoreCase)))
        {
            SettingsService.RememberImages([.. images, full]);
        }

        Refresh();
    }

    /// <summary>Forgets a disk with everything it told (an image file leaves the list; the file itself stays).</summary>
    public static void Forget(DiskEntry entry)
    {
        lock (Gate)
        {
            if (entry.Known is { } known)
            {
                RescueStore.DeleteDisk(known.Id);
                DeepSearchStore.Delete(known.Id);
                KnownList().RemoveAll(disk => disk.Id == known.Id);
                RescueStore.RemoveRunsWithout([.. KnownList().Select(disk => disk.Id)]);
                foreach (var key in Examined.Where(pair => pair.Value == known.Id).Select(pair => pair.Key).ToList())
                {
                    Examined.Remove(key);
                }
            }
        }

        if (entry.Device is { IsFile: true } image)
        {
            SettingsService.RememberImages([.. SettingsService.Get().Images.Where(path => !string.Equals(path, image.Id, StringComparison.OrdinalIgnoreCase))]);
        }

        Refresh();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Where the person says a disk belongs: a letter, "-" for no array, or null to let ThixRescue decide again.</summary>
    public static void Assign(Guid id, string? letter, int? place)
    {
        var normalized = letter?.Trim().ToUpperInvariant();
        if (normalized is { Length: > 0 } && normalized != KnownDisk.NoArray && !(normalized.Length <= 2 && normalized.All(char.IsAsciiLetterUpper)))
        {
            throw new BusinessException(T("Ein Verbund heißt A bis Z oder AA bis ZZ.", "An array is called A to Z or AA to ZZ."), "Array");
        }

        if (place is < 1 or > 128)
        {
            throw new BusinessException(T("Der Platz liegt zwischen 1 und 128.", "The place is between 1 and 128."), "Place");
        }

        lock (Gate)
        {
            var known = KnownList();
            var index = known.FindIndex(disk => disk.Id == id);
            if (index < 0)
            {
                throw new BusinessException(T("Diese Platte ist nicht mehr bekannt.", "This disk is no longer known."));
            }

            var isManual = normalized is { Length: > 0 };
            known[index] = known[index] with { ManualArray = isManual ? normalized : null, ManualPlace = isManual && normalized != KnownDisk.NoArray ? place - 1 : null };
            RescueStore.SaveDisk(known[index]);
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Metadata in partitions that are in no table: the disk can join its array again. Returns how many are new.</summary>
    internal static int AddLostMembers(Guid id, IReadOnlyList<Membership> memberships)
    {
        var count = 0;
        Change(id, disk =>
        {
            var added = memberships.Where(membership => !disk.Memberships.Any(known => known.AreaStart == membership.AreaStart && known.Kind == membership.Kind)).Select(membership => membership with { IsLost = true }).ToList();
            count = added.Count;
            return count == 0 ? disk : disk with { Memberships = [.. disk.Memberships, .. added] };
        });
        return count;
    }

    /// <summary>The partition table was written: what stands there now.</summary>
    internal static async Task ReadTableAsync(Guid id)
    {
        if (Find(id) is not { Device: { } device })
        {
            return;
        }

        try
        {
            using var disk = await Reading.DiskAccess.OpenAsync(device, CancellationToken.None);
            var (table, contents) = await Task.Run(() => Recovery.DiskExaminer.ReadTable(disk));
            Change(id, before => before with { Table = table, Contents = contents });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BusinessException)
        {
            Log.Warning($"The new table of {device.Id} cannot be read: {exception.Message}");
        }
    }

    /// <summary>What an examined disk told of its health now.</summary>
    internal static void KeepHealth(DiskDevice device, SmartReading reading)
    {
        KnownDisk? disk;
        lock (Gate)
        {
            disk = KnownOf(device, KnownList());
        }

        if (disk is not null)
        {
            Change(disk.Id, before => before with { Health = reading.Health.WithLimitsOf(before.Health), HealthRead = reading.Read });
        }
    }

    /// <summary>The health of a disk that was examined. Silence (a dock) never takes the place of values: those it told since it was connected count then, or those it told before.</summary>
    private static SmartReading SmartOf(DiskDevice device, HealthReport health, KnownDisk? before)
    {
        var asked = SmartService.Of(device) is { Health.IsSilent: false } told ? told : before?.Smart;
        return health.IsSilent && asked is not null ? asked : new SmartReading(health.WithLimitsOf(asked?.Health ?? health), AppClock.UtcNow);
    }

    private static void Change(Guid id, Func<KnownDisk, KnownDisk> change)
    {
        lock (Gate)
        {
            var known = KnownList();
            var index = known.FindIndex(disk => disk.Id == id);
            if (index < 0 || change(known[index]) is var changed && changed == known[index])
            {
                return;
            }

            known[index] = changed;
            RescueStore.SaveDisk(changed);
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Something else stands at the place of a lost partition now.</summary>
    private static bool IsReplaced(Membership membership, Recovery.Examination examination) =>
        examination.Memberships.Any(other => other.AreaStart == membership.AreaStart) || examination.Table.Partitions.Any(partition => partition.Start < membership.AreaStart + membership.AreaLength && partition.End > membership.AreaStart);

    /// <summary>Keeps what an examination found – as a new disk, or as the one it was before.</summary>
    internal static KnownDisk Remember(DiskDevice device, HealthReport health, Recovery.Examination examination)
    {
        KnownDisk disk;
        lock (Gate)
        {
            var known = KnownList();
            var image = device.IsFile ? _images.FirstOrDefault(candidate => string.Equals(candidate.Path, device.Id, StringComparison.OrdinalIgnoreCase)) : null;
            var before = Recognize(device, image, examination, known);
            // read from an image, the disk stays what it is: its connection, its SMART values and its name come from the disk itself
            var isCopy = device.IsFile && (image is not null || before is { ImagePath.Length: 0 });
            var smart = isCopy && before is not null ? before.Smart : SmartOf(device, health, before);
            disk = new KnownDisk
            {
                Id = before?.Id ?? Guid.NewGuid(),
                Model = isCopy && before is not null ? before.Model : device.Model,
                Serial = isCopy && before is not null ? before.Serial : device.Serial,
                Size = device.Size,
                SectorSize = device.SectorSize,
                Bus = isCopy ? before?.Bus ?? DiskBus.Unknown : device.Bus,
                IsSolidState = isCopy ? before?.IsSolidState : device.IsSolidState ?? before?.IsSolidState,
                ImagePath = device.IsFile && !isCopy ? device.Id : "",
                FirstSeen = before?.FirstSeen ?? AppClock.UtcNow,
                Examined = AppClock.UtcNow,
                Health = smart.Health,
                HealthRead = smart.Read,
                Table = examination.Table,
                Contents = examination.Contents,
                Memberships = [.. examination.Memberships, .. (before?.Memberships ?? []).Where(membership => membership.IsLost && !IsReplaced(membership, examination))],
                Traces = examination.Traces,
                Fingerprint = before is null ? examination.Fingerprint : examination.Fingerprint.FilledFrom(before.Fingerprint),
                UnreadableSamples = examination.UnreadableSamples,
                ManualArray = before?.ManualArray,
                ManualPlace = before?.ManualPlace,
            };
            if (isCopy)
            {
                LinkImage(device, image, disk);
            }
            RescueStore.SaveDisk(disk);
            known.RemoveAll(other => other.Id == disk.Id);
            known.Add(disk);
            if (!isCopy)
            {
                Examined[SessionKey(device)] = disk.Id;
            }
        }

        Refresh();
        Changed?.Invoke(null, EventArgs.Empty);
        return disk;
    }

    /// <summary>Starts the watcher (every 2 s on Windows, every 4 s on macOS, where diskutil is slower).</summary>
    public static void Start()
    {
        lock (Gate)
        {
            if (_stop is not null)
            {
                return;
            }

            _stop = new CancellationTokenSource();
        }

        var token = _stop.Token;
        var interval = TimeSpan.FromSeconds(OperatingSystem.IsMacOS() ? 4 : 2);
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                Refresh();
                try
                {
                    await Task.Delay(interval, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, token);
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _stop?.Cancel();
            _stop = null;
        }
    }

    /// <summary>Tests: nothing of the last test stays in memory.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            _known = null;
            _connected = [];
            _images = [];
            _signature = "";
            Opened.Clear();
            Examined.Clear();
        }
    }

    private static List<DiskDevice> ListAll(IReadOnlyList<DiskImage> images)
    {
        var devices = new List<DiskDevice>();
        try
        {
            devices.AddRange(ListForTests is { } fake ? fake() : SystemDisks.List());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.Xml.XmlException)
        {
            Log.Warning($"Listing the disks failed: {exception.Message}");
        }

        foreach (var path in SettingsService.Get().Images.Where(File.Exists).Where(path => images.All(image => !string.Equals(image.Path, path, StringComparison.OrdinalIgnoreCase))))
        {
            devices.Add(Describe(path));
        }

        return devices;
    }

    /// <summary>An opened image as a disk; the map of ThixRescue beside it tells which disk it was.</summary>
    private static DiskDevice Describe(string path)
    {
        var changed = File.GetLastWriteTimeUtc(path);
        lock (Opened)
        {
            if (Opened.TryGetValue(path, out var known) && known.Changed == changed)
            {
                return known.Device;
            }
        }

        var size = ImageSources.SizeOf(path);
        var facts = !ImageSources.IsVirtual(path) && size > 0 ? RescueMap.Load(RescueMap.PathFor(path), size)?.Facts : null;
        var device = new DiskDevice
        {
            Id = path, Model = facts?.GetValueOrDefault("model") is { Length: > 0 } model ? model : Path.GetFileName(path), Serial = facts?.GetValueOrDefault("serial") ?? "", Size = size, Bus = DiskBus.File,
        };
        lock (Opened)
        {
            Opened[path] = (changed, device);
        }

        return device;
    }

    private static DiskImage? ImageOf(KnownDisk? disk, DiskDevice? device) => device is { IsFile: true } ? null
        : _images.Where(image => disk is not null && image.DiskId == disk.Id || image.DiskId == Guid.Empty && image.Serial.Length > 0 && image.Serial == (disk?.Serial ?? device?.Serial) && image.Size == (disk?.Size ?? device?.Size))
            .OrderByDescending(image => image.State).ThenByDescending(image => image.Updated).FirstOrDefault();

    /// <summary>Remembers of which disk an image is; an opened image that turned out to be the copy of a known disk becomes one of the images.</summary>
    private static void LinkImage(DiskDevice device, DiskImage? image, KnownDisk disk)
    {
        if (image is null)
        {
            image = new DiskImage
            {
                Id = Guid.NewGuid(), Path = device.Id, Model = disk.Model, Serial = disk.Serial, Size = device.Size, SectorSize = device.SectorSize, Created = AppClock.UtcNow, Updated = AppClock.UtcNow,
                State = ImageState.Complete, DoneBytes = device.Size,
            };
            if (!ImageSources.IsVirtual(device.Id) && RescueMap.Load(RescueMap.PathFor(device.Id), device.Size) is { } map)
            {
                image = image with { State = map.IsComplete ? ImageState.Complete : ImageState.Paused, DoneBytes = map.Count(AreaState.Done), BadBytes = map.Count(AreaState.Bad) };
            }
        }

        if (image.DiskId != disk.Id)
        {
            RescueStore.SaveImage(image with { DiskId = disk.Id });
        }
    }

    private static List<KnownDisk> KnownList()
    {
        if (_known is null || _knownPath != AppPaths.DatabaseFile)
        {
            _known = RescueStore.LoadDisks();
            _knownPath = AppPaths.DatabaseFile;
        }

        return _known;
    }

    private static string SessionKey(DiskDevice device) => $"{device.Id}|{device.Serial}|{device.Size}";

    /// <summary>Which known disk is plugged in there, without reading it: the one examined since it was plugged in, else the only one with its serial number.</summary>
    private static KnownDisk? KnownOf(DiskDevice device, List<KnownDisk> known)
    {
        if (Examined.TryGetValue(SessionKey(device), out var id))
        {
            return known.FirstOrDefault(disk => disk.Id == id);
        }

        var candidates = known.Where(disk => device.IsFile ? string.Equals(disk.ImagePath, device.Id, StringComparison.OrdinalIgnoreCase) : IsSameByName(disk, device)).ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private static bool IsSameByName(KnownDisk disk, DiskDevice device) =>
        device.Serial.Length > 0 && disk.ImagePath.Length == 0 && disk.Size == device.Size && disk.Model == device.Model && string.Equals(disk.Serial, device.Serial, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The known disk that was examined now. The serial number decides for a disk on a port of its own. Behind USB the contents have a say: a dock may report
    /// one number for every disk, or none.
    /// </summary>
    private static KnownDisk? Recognize(DiskDevice device, DiskImage? image, Recovery.Examination examination, List<KnownDisk> known)
    {
        if (device.IsFile)
        {
            // the disk the image was made of; the same file as before; the disk its map names; at last a disk with the same place in the same array – no two
            // disks have that. Two disks of a mirror without metadata cannot be told from a disk and its copy: then the image counts as a disk of its own.
            var members = MemberIds(examination.Memberships);
            return (image is null ? null : known.FirstOrDefault(disk => disk.Id == image.DiskId))
                   ?? known.FirstOrDefault(disk => string.Equals(disk.ImagePath, device.Id, StringComparison.OrdinalIgnoreCase))
                   ?? known.FirstOrDefault(disk => IsSameByName(disk, device))
                   ?? (members.Count == 0 ? null : known.FirstOrDefault(disk => disk.ImagePath.Length == 0 && disk.Size == device.Size && MemberIds(disk.Memberships).SetEquals(members)));
        }

        bool HasSameContents(KnownDisk disk, double least) => (disk.Fingerprint.SimilarityTo(examination.Fingerprint) ?? 1) >= least
                                                              && MemberIds(disk.Memberships).SetEquals(MemberIds(examination.Memberships));
        var sameName = known.Where(disk => IsSameByName(disk, device)).ToList();
        if (sameName.Count > 0)
        {
            return sameName.FirstOrDefault(disk => HasSameContents(disk, 0.5)) ?? (device.Bus == DiskBus.Usb ? null : sameName[0]);
        }

        return device.Serial.Length > 0 ? null
            : known.FirstOrDefault(disk => disk.Serial.Length == 0 && disk.ImagePath.Length == 0 && disk.Size == device.Size && disk.Fingerprint.Count > 0 && HasSameContents(disk, 0.95));
    }

    private static HashSet<string> MemberIds(IEnumerable<Membership> memberships) => [.. memberships.Where(membership => membership.MemberId.Length > 0).Select(membership => $"{membership.ArrayId}/{membership.MemberId}/{membership.Place}")];
}
