using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;
using ThixRescue.Core.Reading;

namespace ThixRescue.Core.Business;

/// <summary>How asking the disks directly ended: how many told something, and how many keep silent even so.</summary>
public sealed record DirectOutcome(int Told, int Silent);

/// <summary>
/// The SMART values of the connected disks. Each one is asked once when it is connected – without any rights, before anything else reads it: the person sees which disk is dying before it is examined –
/// and again when the person wants it. Nothing asks by itself after that: a failing disk is left alone. What an examined disk told stays in its record, also while it is unplugged.
/// Disks behind docks and SAS controllers keep silent that way, and the limits of the maker are not told. Once the window is on the screen (<see cref="AskWithRights"/>), such a disk starts the
/// process that asks them directly by itself (one question of Windows); from then on every disk is asked that way, until ThixRescue ends. Said no: nothing asks by itself again, only "SMART neu lesen".
/// </summary>
public static class SmartService
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, SmartReading> Readings = [];
    private static readonly Dictionary<string, Task<HealthReport>> Running = [];
    private static bool _isStarted;
    private static volatile bool _mayAskWithRights;
    private static volatile bool _isDeclined;
    private static int _isConnecting;

    /// <summary>The values of a disk are new, or it did not answer (any thread).</summary>
    public static event EventHandler? Changed;

    /// <summary>Tests and the demo answer for the disks.</summary>
    internal static Func<DiskDevice, HealthReport>? ReadForTests { get; set; }

    /// <summary>ThixRescue reads from disks: nobody is asked directly now (<see cref="IsReadingDisks"/>).</summary>
    public static bool IsBusyReading => IsReadingDisks;

    /// <summary>A dock that hangs at a question is reset by Windows, with every disk in it: nobody is asked directly while ThixRescue reads.</summary>
    private static bool IsReadingDisks => ExaminationService.IsBusy || ImagingService.IsBusy || SearchService.IsBusy || RescueService.IsBusy;

    /// <summary>What a connected disk told last; null: it was not asked yet, or has not answered yet.</summary>
    public static SmartReading? Of(DiskDevice device)
    {
        lock (Gate)
        {
            return Readings.GetValueOrDefault(KeyOf(device));
        }
    }

    public static bool IsReading(DiskDevice device)
    {
        lock (Gate)
        {
            return Running.ContainsKey(KeyOf(device));
        }
    }

    /// <summary>Begins to look after the disks.</summary>
    public static void Start()
    {
        lock (Gate)
        {
            if (_isStarted)
            {
                return;
            }

            _isStarted = true;
        }

        DiskService.Changed += OnDisksChanged;
        ExaminationService.Finished += OnExaminationFinished;
        ReadNew();
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _isStarted = false;
        }

        DiskService.Changed -= OnDisksChanged;
        ExaminationService.Finished -= OnExaminationFinished;
    }

    /// <summary>The system keeps back what the disk could tell, and asking the disk itself may help.</summary>
    public static bool CanAskDirectly(DiskDevice device) =>
        SmartAccess.IsSupported && !AccessPolicy.IsReadingDisabled && SmartReader.MayAskDirectly(device) && Of(device) is { WasAskedDirectly: false, Health.Source: not SmartSource.Nvme };

    /// <summary>The process that asks the disks directly is starting (Windows is asking the person).</summary>
    public static bool IsAskingWithRights => Volatile.Read(ref _isConnecting) == 1;

    /// <summary>The person did not give the rights: nothing asks for them again by itself, only "SMART neu lesen".</summary>
    public static bool IsDeclined => _isDeclined;

    /// <summary>
    /// The window is on the screen: from now on a disk that keeps something back is asked directly, without a button. Before that (a start into the tray) no question of Windows comes out of nowhere.
    /// </summary>
    public static void AskWithRights()
    {
        _mayAskWithRights = true;
        AskWhatIsKeptBack();
    }

    /// <summary>
    /// "SMART neu lesen": asks the disk again, directly when it would tell more that way – also after the person said no once. Said no again, it is asked the usual way (<see cref="IsDeclined"/>).
    /// </summary>
    public static async Task<HealthReport> ReadAgainAsync(DiskDevice device)
    {
        if (CanAskDirectly(device) && !SmartAccess.IsRunning && !IsReadingDisks)
        {
            try
            {
                await ConnectAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (BusinessException exception)
            {
                Log.Info($"The disk is asked the usual way: {exception.Message}");
            }
        }

        return await RefreshAsync(device).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks every disk directly that allows it: past docks and controllers, also for the limits of the maker. This starts a process with administrator rights that only knows how to read SMART values
    /// (<see cref="SmartHost"/>; Windows asks once).
    /// </summary>
    public static async Task<DirectOutcome> AskDirectlyAsync(CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureReadingAllowed();
        if (IsReadingDisks)
        {
            throw new BusinessException(T("ThixRescue liest gerade von Platten. Frag sie danach direkt: Hängt ein Dock bei der Frage, verliert es kurz alle seine Platten.",
                "ThixRescue is reading from disks. Ask them directly afterwards: a dock that hangs at the question loses all its disks for a moment."));
        }

        await ConnectAsync(cancellationToken).ConfigureAwait(false);
        var devices = DiskService.Connected.Where(CanAskDirectly).ToList();
        var told = await Task.WhenAll(devices.Select(async device =>
        {
            var health = await RefreshAsync(device).ConfigureAwait(false);
            return Of(device) is { WasAskedDirectly: false } ? await RefreshAsync(device).ConfigureAwait(false) : health; // it was just being asked the usual way
        })).ConfigureAwait(false);
        return new DirectOutcome(told.Count(health => !health.IsSilent), told.Count(health => health.IsSilent));
    }

    /// <summary>
    /// Asks a disk now and returns what it told. Every disk has a thread of its own: one that is dying may not answer for minutes, and the others do not wait for it.
    /// </summary>
    public static Task<HealthReport> RefreshAsync(DiskDevice device)
    {
        if (device.IsFile)
        {
            return Task.FromResult(new HealthReport());
        }

        var key = KeyOf(device);
        lock (Gate)
        {
            if (!Running.TryGetValue(key, out var task))
            {
                Running[key] = task = Task.Factory.StartNew(() => Read(device, key), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            return task;
        }
    }

    /// <exception cref="BusinessException">The person did not give the rights.</exception>
    private static async Task ConnectAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SmartAccess.ConnectAsync(cancellationToken).ConfigureAwait(false);
            _isDeclined = false;
        }
        catch (BusinessException)
        {
            _isDeclined = true;
            Changed?.Invoke(null, EventArgs.Empty);
            throw;
        }
    }

    /// <summary>
    /// Disks that keep something back: the process that asks them directly starts (once; when the person says no, not again by itself), and they are asked. Called after every reading without it,
    /// when the window comes and when an examination ends. Never while ThixRescue reads from disks.
    /// </summary>
    private static void AskWhatIsKeptBack()
    {
        if (!_mayAskWithRights || _isDeclined || IsReadingDisks || !DiskService.Connected.Any(CanAskDirectly))
        {
            return;
        }

        if (SmartAccess.IsRunning)
        {
            foreach (var device in DiskService.Connected.Where(CanAskDirectly))
            {
                _ = RefreshAsync(device);
            }

            return;
        }

        if (Interlocked.Exchange(ref _isConnecting, 1) == 1)
        {
            return;
        }

        Changed?.Invoke(null, EventArgs.Empty);
        _ = Task.Run(async () =>
        {
            try
            {
                await ConnectAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (BusinessException exception)
            {
                Log.Info($"The disks are not asked directly: {exception.Message}");
                return;
            }
            finally
            {
                Volatile.Write(ref _isConnecting, 0);
                Changed?.Invoke(null, EventArgs.Empty);
            }

            // a disk that is being asked the usual way right now asks once more by itself when it is done
            foreach (var device in DiskService.Connected.Where(CanAskDirectly))
            {
                _ = RefreshAsync(device);
            }
        });
    }

    private static void OnExaminationFinished(object? sender, ExaminationResult result) => AskWhatIsKeptBack();

    /// <summary>Tests: nothing of the last test stays, and nothing it began goes on.</summary>
    internal static void Reset()
    {
        Stop();
        _mayAskWithRights = false;
        _isDeclined = false;
        Volatile.Write(ref _isConnecting, 0);
        SmartAccess.Close();
        Task[] running;
        lock (Gate)
        {
            running = [.. Running.Values];
        }

        Task.WaitAll(running, TimeSpan.FromSeconds(10));
        lock (Gate)
        {
            Readings.Clear();
            Running.Clear();
        }
    }

    private static void OnDisksChanged(object? sender, EventArgs e) => ReadNew();

    /// <summary>Asks the disks that have come since the last time and forgets those that are gone.</summary>
    private static void ReadNew()
    {
        var connected = DiskService.Connected.Where(device => !device.IsFile).ToList();
        List<DiskDevice> fresh;
        lock (Gate)
        {
            var keys = connected.Select(KeyOf).ToHashSet();
            foreach (var gone in Readings.Keys.Where(key => !keys.Contains(key)).ToList())
            {
                Readings.Remove(gone);
            }

            fresh = [.. connected.Where(device => !Readings.ContainsKey(KeyOf(device)))];
        }

        foreach (var device in fresh)
        {
            _ = RefreshAsync(device);
        }
    }

    private static HealthReport Read(DiskDevice device, string key)
    {
        // a test that lists invented disks never asks the real ones behind their names
        var health = Try(device, () => ReadForTests is { } read ? read(device) : DiskService.ListForTests is not null ? new HealthReport() : SystemDisks.ReadHealth(device.Id)) ?? new HealthReport();
        var mayAskDirectly = SmartAccess.IsRunning && !IsReadingDisks;
        var direct = mayAskDirectly && SmartReader.MayAskDirectly(device) && health.Source != SmartSource.Nvme ? Try(device, () => SmartAccess.Ask(device)) : null;
        if (direct is { IsSilent: false })
        {
            health = (direct with { PredictsFailure = direct.PredictsFailure || health.PredictsFailure }).Judge();
        }

        var reading = new SmartReading(health, AppClock.UtcNow, direct is not null);
        var isThere = DiskService.Connected.Any(other => KeyOf(other) == key);
        lock (Gate)
        {
            Running.Remove(key);
            if (isThere)
            {
                Readings[key] = reading = Readings.GetValueOrDefault(key) is not { } before ? reading
                    : (health.IsSilent ? before : reading with { Health = health.WithLimitsOf(before.Health) }) with { WasAskedDirectly = before.WasAskedDirectly || reading.WasAskedDirectly };
            }
        }

        if (isThere && !health.IsSilent)
        {
            DiskService.KeepHealth(device, reading);
        }

        Changed?.Invoke(null, EventArgs.Empty);

        // asked the usual way only: the process came meanwhile, or may be started for it (never twice for one reading: a process that does not answer would be asked for ever)
        if (isThere && !mayAskDirectly && CanAskDirectly(device))
        {
            if (SmartAccess.IsRunning && !IsReadingDisks)
            {
                _ = RefreshAsync(device);
            }
            else
            {
                AskWhatIsKeptBack();
            }
        }

        return health;
    }

    private static HealthReport? Try(DiskDevice device, Func<HealthReport> read)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.Xml.XmlException or System.Text.Json.JsonException)
        {
            Log.Warning($"The SMART values of {device.Id} could not be read: {exception.Message}");
            return null;
        }
    }

    /// <summary>The same device path may be another disk tomorrow.</summary>
    private static string KeyOf(DiskDevice device) => $"{device.Id}|{device.Serial}|{device.Size}";
}
