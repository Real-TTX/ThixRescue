using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Business;

/// <summary>A disk as the app shows it: connected now (<see cref="Device"/>), examined before (<see cref="Known"/>), or both.</summary>
public sealed record DiskEntry(DiskDevice? Device, KnownDisk? Known)
{
    public bool IsConnected => Device is not null;

    /// <summary>Stays the same while the entry is in the list.</summary>
    public string Key => Known is not null ? Known.Id.ToString("D") : Device!.Id;

    public string Model => Known?.Model ?? Device!.Model;

    public string Serial => Known?.Serial ?? Device!.Serial;

    public long Size => Known?.Size ?? Device!.Size;

    public DiskBus Bus => Device?.Bus ?? Known!.Bus;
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
            var entries = _connected.Select(device => new DiskEntry(device, KnownOf(device, known))).ToList();
            var shown = entries.Where(entry => entry.Known is not null).Select(entry => entry.Known!.Id).ToHashSet();
            entries.AddRange(known.Where(disk => !shown.Contains(disk.Id)).Select(disk => new DiskEntry(null, disk)));
            return entries;
        }
    }

    public static DiskEntry? Find(Guid id) => Entries().FirstOrDefault(entry => entry.Known?.Id == id);

    /// <summary>Asks the system now (and raises <see cref="Changed"/> when something is different).</summary>
    public static void Refresh()
    {
        var devices = ListAll();
        var signature = string.Join("|", devices.Select(device => $"{device.Id};{device.Serial};{device.Size};{device.MountPoints}"));
        lock (Gate)
        {
            if (signature == _signature)
            {
                return;
            }

            _signature = signature;
            _connected = devices;
            var present = devices.Select(SessionKey).ToHashSet();
            foreach (var gone in Examined.Keys.Where(key => !present.Contains(key)).ToList())
            {
                Examined.Remove(gone);
            }
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Opens an image file (a raw copy of a whole disk) like a disk.</summary>
    public static void AddImage(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            throw new BusinessException(T("Diese Datei gibt es nicht.", "This file does not exist."), "Image");
        }

        if (new FileInfo(full).Length < 1024 * 1024)
        {
            throw new BusinessException(T("Die Datei ist zu klein für ein Image einer Platte.", "The file is too small for an image of a disk."), "Image");
        }

        var images = SettingsService.Get().Images;
        if (!images.Contains(full, StringComparer.OrdinalIgnoreCase))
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
                KnownList().RemoveAll(disk => disk.Id == known.Id);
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

    /// <summary>Keeps what an examination found – as a new disk, or as the one it was before.</summary>
    internal static KnownDisk Remember(DiskDevice device, HealthReport health, Recovery.Examination examination)
    {
        KnownDisk disk;
        lock (Gate)
        {
            var known = KnownList();
            var before = Recognize(device, examination, known);
            disk = new KnownDisk
            {
                Id = before?.Id ?? Guid.NewGuid(),
                Model = device.Model,
                Serial = device.Serial,
                Size = device.Size,
                SectorSize = device.SectorSize,
                Bus = device.Bus,
                ImagePath = device.IsFile ? device.Id : "",
                FirstSeen = before?.FirstSeen ?? AppClock.UtcNow,
                Examined = AppClock.UtcNow,
                Health = health,
                Table = examination.Table,
                Contents = examination.Contents,
                Memberships = examination.Memberships,
                Traces = examination.Traces,
                Fingerprint = examination.Fingerprint,
                UnreadableSamples = examination.UnreadableSamples,
                ManualArray = before?.ManualArray,
                ManualPlace = before?.ManualPlace,
            };
            RescueStore.SaveDisk(disk);
            known.RemoveAll(other => other.Id == disk.Id);
            known.Add(disk);
            Examined[SessionKey(device)] = disk.Id;
        }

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
            _signature = "";
            Examined.Clear();
        }
    }

    private static List<DiskDevice> ListAll()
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

        foreach (var path in SettingsService.Get().Images.Where(File.Exists))
        {
            devices.Add(new DiskDevice { Id = path, Model = Path.GetFileName(path), Size = new FileInfo(path).Length, Bus = DiskBus.File });
        }

        return devices;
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
    private static KnownDisk? Recognize(DiskDevice device, Recovery.Examination examination, List<KnownDisk> known)
    {
        if (device.IsFile)
        {
            return known.FirstOrDefault(disk => string.Equals(disk.ImagePath, device.Id, StringComparison.OrdinalIgnoreCase));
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

    private static HashSet<string> MemberIds(IEnumerable<Membership> memberships) => [.. memberships.Select(membership => $"{membership.ArrayId}/{membership.MemberId}")];
}
