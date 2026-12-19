using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Business;

/// <summary>
/// The SMART values of the connected disks. Each one is asked once when it is connected – without any rights, before anything else reads it: the person sees which disk is dying before it is examined –
/// and again when the person wants it. Nothing asks by itself after that: a failing disk is left alone. What an examined disk told stays in its record, also while it is unplugged.
/// </summary>
public static class SmartService
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, SmartReading> Readings = [];
    private static readonly Dictionary<string, Task> Running = [];
    private static bool _isStarted;

    /// <summary>The values of a disk are new, or it did not answer (any thread).</summary>
    public static event EventHandler? Changed;

    /// <summary>Tests and the demo answer for the disks.</summary>
    internal static Func<DiskDevice, HealthReport>? ReadForTests { get; set; }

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
        ReadNew();
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _isStarted = false;
        }

        DiskService.Changed -= OnDisksChanged;
    }

    /// <summary>Asks a disk now. Every disk has a thread of its own: one that is dying may not answer for minutes, and the others do not wait for it.</summary>
    public static Task RefreshAsync(DiskDevice device)
    {
        if (device.IsFile)
        {
            return Task.CompletedTask;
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

    /// <summary>Tests: nothing of the last test stays, and nothing it began goes on.</summary>
    internal static void Reset()
    {
        Stop();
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

    private static void Read(DiskDevice device, string key)
    {
        var health = new HealthReport();
        try
        {
            // a test that lists invented disks never asks the real ones behind their names
            health = ReadForTests is { } read ? read(device) : DiskService.ListForTests is not null ? health : SystemDisks.ReadHealth(device.Id);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.Xml.XmlException)
        {
            Log.Warning($"The SMART values of {device.Id} could not be read: {exception.Message}");
        }

        var reading = new SmartReading(health, AppClock.UtcNow);
        var isThere = DiskService.Connected.Any(other => KeyOf(other) == key);
        lock (Gate)
        {
            Running.Remove(key);
            if (isThere)
            {
                Readings[key] = reading;
            }
        }

        if (isThere)
        {
            DiskService.KeepHealth(device, reading);
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>The same device path may be another disk tomorrow.</summary>
    private static string KeyOf(DiskDevice device) => $"{device.Id}|{device.Serial}|{device.Size}";
}
