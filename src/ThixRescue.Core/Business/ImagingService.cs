using System.Globalization;
using ThixRescue.Core.Imaging;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Platform;
using ThixRescue.Core.Reading;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Business;

/// <summary>An image that is being made or compared right now.</summary>
public sealed class ImagingJob
{
    private readonly CancellationTokenSource _stop = new();

    internal ImagingJob(DiskImage image, bool isComparison) => (Image, IsComparison) = (image, isComparison);

    public DiskImage Image { get; internal set; }

    /// <summary>The image is compared with its disk, nothing is written.</summary>
    public bool IsComparison { get; }

    public ImagingProgress? Progress { get; internal set; }

    /// <summary>"Anhalten" was pressed; a read of a defective spot may still take a while.</summary>
    public bool IsStopping => _stop.IsCancellationRequested;

    internal RescueMap? Map { get; set; }

    internal CancellationToken Token => _stop.Token;

    internal Task Work { get; set; } = Task.CompletedTask;

    /// <summary>The disk as a row of cells (see <see cref="RescueMap.Cells"/>); empty before the map is there.</summary>
    public AreaState[] Cells(int count) => Map?.Cells(count) ?? [];

    public void Stop() => _stop.Cancel();
}

/// <summary>How a job ended: the image as it is now, and the message when something went wrong or a comparison found something.</summary>
public sealed record ImagingOutcome(DiskImage Image, bool IsComparison, bool IsStopped, string? Problem, long DifferentBytes = 0);

/// <summary>
/// Makes images of disks (<see cref="ImagingEngine"/>), several at once. An image may be stopped at any time, also by a lost disk or a full drive, and goes on
/// later where it was; before that the disk must prove that it is the same one.
/// </summary>
public static class ImagingService
{
    private const int ParallelJobs = 4;
    private const int CompareBlock = 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly List<ImagingJob> Running = [];

    /// <summary>An image began, ended or was deleted (any thread).</summary>
    public static event EventHandler? Changed;

    public static event EventHandler<ImagingJob>? ProgressChanged;

    public static event EventHandler<ImagingOutcome>? Finished;

    public static bool IsBusy => Jobs.Count > 0;

    public static IReadOnlyList<ImagingJob> Jobs
    {
        get
        {
            lock (Gate)
            {
                return [.. Running];
            }
        }
    }

    /// <summary>The images, the newest first; one that is being made shows how far it was saved.</summary>
    public static IReadOnlyList<DiskImage> List() => [.. RescueStore.LoadImages().OrderByDescending(image => image.Created)];

    /// <summary>The snapshots: a job that stands still, with its map and its numbers; null takes it away.</summary>
    internal static void ShowSample(ImagingJob? job)
    {
        lock (Gate)
        {
            Running.Clear();
            if (job is not null)
            {
                Running.Add(job);
            }
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>A name for the image of a disk: the model and the serial number, without what no file name may have.</summary>
    public static string SuggestName(DiskDevice disk)
    {
        var name = string.Join(" ", new[] { disk.Model, disk.Serial }.Where(part => part.Length > 0));
        var safe = string.Concat(name.Select(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '-'));
        while (safe.Contains("--", StringComparison.Ordinal))
        {
            safe = safe.Replace("--", "-", StringComparison.Ordinal);
        }

        return (safe.Trim('-', '.') is { Length: > 0 } text ? text : "platte") + ".img";
    }

    /// <summary>What speaks against this target without forbidding it (too little space on a drive that can leave out the empty parts); null: nothing.</summary>
    public static string? WarningFor(ImageRequest request)
    {
        try
        {
            var (free, format) = SpaceAt(request.Path);
            return free is { } bytes && bytes < request.Disk.Size && CanLeaveOutEmptyParts(format)
                ? F("Dort sind nur {0} frei. Leere Bereiche der Platte brauchen keinen Platz, es kann also reichen. Wird es knapp, hält das Image an und du kannst es fortsetzen.",
                    "Only {0} are free there. Empty parts of the disk take no space, so it may be enough. If it gets tight, the image pauses and you can continue it.", SizeText(bytes))
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Begins a new image; returns when it is on its way (for a real disk after the question for administrator rights).</summary>
    public static async Task<ImagingJob> StartAsync(ImageRequest request)
    {
        AccessPolicy.EnsureReadingAllowed();
        var path = Validate(request);
        var known = DiskService.Entries().FirstOrDefault(entry => entry.Device?.Id == request.Disk.Id)?.Known;
        var image = new DiskImage
        {
            Id = Guid.NewGuid(), Path = path, DiskId = known?.Id ?? Guid.Empty, Model = request.Disk.Model, Serial = request.Disk.Serial, Size = request.Disk.Size, SectorSize = request.Disk.SectorSize,
            Retries = request.Retries, Created = AppClock.UtcNow, Updated = AppClock.UtcNow,
        };
        return await BeginAsync(image, request.Disk, isNew: true);
    }

    /// <summary>Goes on with an image that was stopped, or tries the unreadable sectors of a finished one once more.</summary>
    public static async Task<ImagingJob> ResumeAsync(Guid id)
    {
        AccessPolicy.EnsureReadingAllowed();
        var image = Find(id);
        EnsureThere(image);
        return await BeginAsync(image with { Retries = image.State == ImageState.Complete ? Math.Max(1, image.Retries) : image.Retries }, DiskOf(image), isNew: false);
    }

    /// <summary>Compares an image with its disk, byte by byte, as far as it was read.</summary>
    public static async Task<ImagingJob> CompareAsync(Guid id)
    {
        AccessPolicy.EnsureReadingAllowed();
        var image = Find(id);
        EnsureThere(image);
        var device = DiskOf(image);
        var job = Register(image, isComparison: true);
        try
        {
            var disk = await DiskAccess.OpenAsync(device, CancellationToken.None);
            job.Work = Task.Factory.StartNew(() => Compare(job, device, disk), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return job;
        }
        catch (Exception exception)
        {
            Unregister(job);
            throw exception is IOException ? new BusinessException(F("Die Platte lässt sich nicht öffnen: {0}", "The disk cannot be opened: {0}", exception.Message)) : exception;
        }
    }

    /// <summary>Takes an image off the list; with <paramref name="deleteFiles"/> the file and its map go, too.</summary>
    public static void Delete(Guid id, bool deleteFiles)
    {
        var image = Find(id);
        if (Jobs.Any(job => job.Image.Id == id))
        {
            throw new BusinessException(T("Das Image wird gerade gelesen oder geschrieben. Bitte zuerst anhalten.", "The image is in use right now. Please pause it first."));
        }

        if (deleteFiles)
        {
            try
            {
                File.Delete(image.Path);
                File.Delete(RescueMap.PathFor(image.Path));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new BusinessException(F("Das Image lässt sich nicht löschen: {0}", "The image cannot be deleted: {0}", exception.Message));
            }
        }

        RescueStore.DeleteImage(id);
        DiskService.Refresh();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Stops everything and waits until the maps are saved (ThixRescue ends), at most some seconds.</summary>
    public static void StopAll(TimeSpan patience)
    {
        var jobs = Jobs;
        foreach (var job in jobs)
        {
            job.Stop();
        }

        Task.WaitAll([.. jobs.Select(job => job.Work)], patience);
    }

    // ---- The checks --------------------------------------------------------------------------------------------------

    /// <summary>The path of the image as it will be used; throws what the person can change, at its field.</summary>
    private static string Validate(ImageRequest request)
    {
        if (request.Disk.IsFile)
        {
            throw new BusinessException(T("Das ist schon ein Image.", "This is an image already."), "Disk");
        }

        if (DiskService.Connected.All(device => device.Id != request.Disk.Id || device.Size != request.Disk.Size))
        {
            throw new BusinessException(T("Diese Platte ist nicht mehr angeschlossen.", "This disk is no longer connected."), "Disk");
        }

        if (Jobs.Any(job => job.Image.Serial == request.Disk.Serial && job.Image.Model == request.Disk.Model && job.Image.Size == request.Disk.Size && request.Disk.Serial.Length > 0))
        {
            throw new BusinessException(T("Diese Platte wird gerade schon gesichert.", "This disk is being imaged already."), "Disk");
        }

        if (request.Retries is < 0 or > 20)
        {
            throw new BusinessException(T("Zwischen 0 und 20 Versuchen.", "Between 0 and 20 tries."), "Retries");
        }

        var path = request.Path.Trim();
        if (path.Length == 0 || !Path.IsPathFullyQualified(path) || Path.GetFileName(path).Length == 0)
        {
            throw new BusinessException(T("Bitte eine Datei mit vollständigem Pfad angeben.", "Please enter a file with its complete path."), "Path");
        }

        path = Path.GetFullPath(path);
        if (Path.GetExtension(path).Length == 0)
        {
            path += ".img";
        }

        if (ImageSources.IsVirtual(path))
        {
            throw new BusinessException(T("ThixRescue schreibt rohe Images. Bitte die Endung .img verwenden.", "ThixRescue writes raw images. Please use the extension .img."), "Path");
        }

        if (!Directory.Exists(Path.GetDirectoryName(path)))
        {
            throw new BusinessException(T("Diesen Ordner gibt es nicht.", "This folder does not exist."), "Path");
        }

        if (File.Exists(path) || File.Exists(RescueMap.PathFor(path)))
        {
            throw new BusinessException(T("Diese Datei gibt es schon. ThixRescue überschreibt kein Image.", "This file exists already. ThixRescue does not overwrite an image."), "Path");
        }

        if (request.Disk.Volumes.Any(volume => volume.MountPoint.Length > 0 && ArrayService.IsBelow(path, volume.MountPoint)))
        {
            throw new BusinessException(T("Dieser Ordner liegt auf der Platte, die gesichert werden soll.", "This folder is on the disk that is to be imaged."), "Path");
        }

        ArrayService.EnsureNoSource(path, "Path");
        EnsureSpace(path, request.Disk.Size);
        return path;
    }

    private static void EnsureSpace(string path, long size)
    {
        try
        {
            var (free, format) = SpaceAt(path);
            if (format.Equals("FAT32", StringComparison.OrdinalIgnoreCase) || format.Equals("FAT", StringComparison.OrdinalIgnoreCase) || format.Equals("msdos", StringComparison.OrdinalIgnoreCase))
            {
                if (size >= uint.MaxValue)
                {
                    throw new BusinessException(T("Dieses Laufwerk ist mit FAT32 formatiert und nimmt nur Dateien bis 4 GB.", "This drive is formatted with FAT32 and only takes files up to 4 GB."), "Path");
                }
            }

            if (free is { } bytes && bytes < size && !CanLeaveOutEmptyParts(format))
            {
                throw new BusinessException(F("Dort sind nur {0} frei, das Image braucht {1}.", "Only {0} are free there, the image needs {1}.", SizeText(bytes), SizeText(size)), "Path");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Log.Warning($"The free space at {path} is not known: {exception.Message}"); // it shows while writing
        }
    }

    private static bool CanLeaveOutEmptyParts(string format) => format.ToUpperInvariant() is "NTFS" or "REFS" or "APFS" || format.Length == 0;

    /// <summary>Tests: the free space and the file system at a path.</summary>
    internal static Func<string, (long? Free, string Format)>? SpaceForTests { get; set; }

    /// <summary>The free bytes and the file system where a file is to lie; null and nothing for a share, which does not tell everywhere.</summary>
    private static (long? Free, string Format) SpaceAt(string path)
    {
        if (SpaceForTests is { } answer)
        {
            return answer(path);
        }

        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
        {
            var root = Path.GetPathRoot(full) ?? "";
            if (root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return (null, "");
            }

            var drive = new DriveInfo(root);
            return (drive.AvailableFreeSpace, drive.DriveFormat);
        }

        var mounted = DriveInfo.GetDrives().Where(drive => ArrayService.IsBelow(full, drive.Name)).MaxBy(drive => drive.Name.Length);
        return mounted is null ? (null, "") : (mounted.AvailableFreeSpace, mounted.DriveFormat);
    }

    private static string SizeText(long bytes) => bytes >= 1_000_000_000_000 ? $"{(bytes / 1e12).ToString("0.##", CultureInfo.CurrentCulture)} TB" : $"{(bytes / 1e9).ToString("0.#", CultureInfo.CurrentCulture)} GB";

    private static DiskImage Find(Guid id) => RescueStore.LoadImages().FirstOrDefault(image => image.Id == id) ?? throw new BusinessException(T("Dieses Image gibt es nicht mehr.", "This image no longer exists."));

    private static void EnsureThere(DiskImage image)
    {
        if (!image.IsThere || RescueMap.Load(RescueMap.PathFor(image.Path), image.Size) is null)
        {
            throw new BusinessException(F("Das Image oder seine Karte ist nicht mehr da: {0}", "The image or its map is no longer there: {0}", image.Path));
        }
    }

    /// <summary>The connected disk an image was made of.</summary>
    private static DiskDevice DiskOf(DiskImage image)
    {
        var entries = DiskService.Entries().Where(entry => entry.Device is { IsFile: false }).ToList();
        var found = entries.FirstOrDefault(entry => image.DiskId != Guid.Empty && entry.Known?.Id == image.DiskId)
                    ?? entries.FirstOrDefault(entry => entry.Device!.Size == image.Size && entry.Device.Serial == image.Serial && entry.Device.Model == image.Model);
        return found?.Device ?? throw new BusinessException(F("Bitte zuerst die Platte anschließen: {0}", "Please connect the disk first: {0}", $"{image.Model} {image.Serial}".Trim()));
    }

    // ---- The work ----------------------------------------------------------------------------------------------------

    private static async Task<ImagingJob> BeginAsync(DiskImage image, DiskDevice device, bool isNew)
    {
        var job = Register(image, isComparison: false);
        IOpenDisk? disk = null;
        try
        {
            disk = await DiskAccess.OpenAsync(device, CancellationToken.None);
            if (disk.Length != image.Size)
            {
                // the size the system lists and the size the disk gives may differ by a few sectors: the image is as large as what can be read
                image = isNew ? image with { Size = disk.Length } : throw new BusinessException(T("Das ist eine andere Platte als die, von der das Image stammt.", "This is not the disk the image was made of."));
            }

            var map = isNew ? new RescueMap(image.Size) : RescueMap.Load(RescueMap.PathFor(image.Path), image.Size)!;
            if (!isNew)
            {
                await Task.Run(() => EnsureSameDisk(disk, image, map));
            }

            foreach (var (name, value) in new[] { ("model", image.Model), ("serial", image.Serial), ("sector", image.SectorSize.ToString(CultureInfo.InvariantCulture)) })
            {
                map.Facts[name] = value;
            }

            job.Map = map;
            job.Image = image = image with { Obstacle = ImageObstacle.None, State = ImageState.Paused, Updated = AppClock.UtcNow };
            var open = disk;
            var writer = await Task.Run(() => new ImageWriter(image.Path, map));
            writer.SaveMap(); // from now on the file is an image with a map, whatever happens
            RescueStore.SaveImage(image);
            job.Work = Task.Factory.StartNew(() => Run(job, device, open, writer), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Changed?.Invoke(null, EventArgs.Empty);
            return job;
        }
        catch (Exception exception)
        {
            disk?.Dispose();
            Unregister(job);
            if (isNew)
            {
                RemoveBeginning(image.Path);
            }

            throw exception switch
            {
                TargetException target => new BusinessException(F("Das Image lässt sich dort nicht schreiben: {0}", "The image cannot be written there: {0}", target.Message), "Path"),
                UnauthorizedAccessException => new BusinessException(T("Dort darf ThixRescue nicht schreiben.", "ThixRescue must not write there."), "Path"),
                IOException => new BusinessException(F("Die Platte lässt sich nicht öffnen: {0}", "The disk cannot be opened: {0}", exception.Message), "Disk"),
                _ => exception,
            };
        }
    }

    /// <summary>The files of an image that did not get going (they were not there before: Validate).</summary>
    private static void RemoveBeginning(string path)
    {
        try
        {
            File.Delete(path);
            File.Delete(RescueMap.PathFor(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"The beginning of an image stays: {exception.Message}");
        }
    }

    /// <summary>
    /// Some of what is in the image is read from the disk again. Disks look alike, and docks may report one serial number for all of them: going on with another
    /// disk would mix two into one image.
    /// </summary>
    private static void EnsureSameDisk(IOpenDisk disk, DiskImage image, RescueMap map)
    {
        const int piece = 4096;
        using var file = new FileStream(image.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buffer = new byte[piece];
        var compared = 0;
        foreach (var offset in Fingerprint.OffsetsFor(image.Size).ToArray())
        {
            if (!map.IsDone(offset, piece))
            {
                continue;
            }

            file.Position = offset;
            file.ReadExactly(buffer);
            if (buffer.AsSpan().IndexOfAnyExcept(buffer[0]) < 0)
            {
                continue;
            }

            try
            {
                if (!disk.Read(offset, piece).AsSpan().SequenceEqual(buffer))
                {
                    throw new BusinessException(T("Auf dieser Platte steht etwas anderes als im Image. Entweder ist es eine andere Platte, oder sie wurde seitdem verändert.",
                        "This disk holds something else than the image. Either it is another disk, or it was changed since."));
                }
            }
            catch (IOException)
            {
                continue; // it read once and does not now: says nothing
            }

            if (++compared == 24)
            {
                return;
            }
        }
    }

    private static void Run(ImagingJob job, DiskDevice device, IOpenDisk disk, ImageWriter writer)
    {
        var image = job.Image;
        var map = job.Map!;
        string? problem = null;
        var obstacle = ImageObstacle.None;
        using (KeepAwake.Hold())
        {
            try
            {
                var engine = new ImagingEngine(disk, writer, map, () => IsGone(device), progress => Report(job, progress));
                engine.Run(image.Retries, job.Token);
            }
            catch (OperationCanceledException)
            {
                // "Anhalten"
            }
            catch (TargetException exception)
            {
                obstacle = exception.IsFull ? ImageObstacle.TargetFull : ImageObstacle.TargetFailed;
                problem = exception.IsFull ? T("Am Ziel ist kein Platz mehr. Schaffe Platz und setze das Image fort.", "There is no space left at the target. Make space and continue the image.")
                    : F("Das Image lässt sich nicht weiterschreiben: {0}", "The image cannot be written any further: {0}", exception.Message);
            }
            catch (IOException exception) when (exception is DiskGoneException or ReaderLostException)
            {
                obstacle = ImageObstacle.DiskGone;
                problem = exception is ReaderLostException ? T("Der Hilfsprozess mit Administratorrechten wurde beendet. Das Image lässt sich fortsetzen.", "The elevated helper process ended. The image can be continued.")
                    : T("Die Platte antwortet nicht mehr. Prüfe Kabel und Dock und setze das Image danach fort.", "The disk does not answer any more. Check the cable and the dock, then continue the image.");
            }
            catch (Exception exception)
            {
                Log.Error("Making an image failed", exception);
                problem = exception.Message;
            }
            finally
            {
                writer.Dispose();
                disk.Dispose();
            }
        }

        image = image with
        {
            State = map.IsComplete ? ImageState.Complete : ImageState.Paused,
            Obstacle = obstacle,
            DoneBytes = map.Count(AreaState.Done),
            BadBytes = map.Count(AreaState.Bad),
            Updated = AppClock.UtcNow,
        };
        job.Image = image;
        RescueStore.SaveImage(image);
        Log.Info($"Image of {image.Model} {image.Serial}: {image.State}, {image.DoneBytes} of {image.Size} bytes, {image.BadBytes} unreadable{(problem is null ? "" : $" ({obstacle})")}");
        End(job, new ImagingOutcome(image, false, problem is null && image.State != ImageState.Complete, problem));
    }

    private static void Compare(ImagingJob job, DiskDevice device, IOpenDisk disk)
    {
        var image = job.Image;
        string? problem = null;
        long different = 0, unreadable = 0, seen = 0;
        var isStopped = false;
        using (KeepAwake.Hold())
        using (disk)
        {
            try
            {
                var map = RescueMap.Load(RescueMap.PathFor(image.Path), image.Size) ?? throw new IOException("The map is gone.");
                using var file = new FileStream(image.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
                var total = map.Count(AreaState.Done);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                foreach (var area in map.Areas.Where(area => area.State == AreaState.Done))
                {
                    for (var position = area.Start; position < area.End;)
                    {
                        job.Token.ThrowIfCancellationRequested();
                        var length = (int)Math.Min(CompareBlock - position % CompareBlock, area.End - position);
                        var expected = new byte[length];
                        file.Position = position;
                        file.ReadExactly(expected);
                        try
                        {
                            var found = disk.Read(position, length);
                            if (!found.AsSpan().SequenceEqual(expected))
                            {
                                different += Enumerable.Range(0, (length + 511) / 512).Count(sector => !expected.AsSpan(sector * 512, Math.Min(512, length - sector * 512)).SequenceEqual(found.AsSpan(sector * 512, Math.Min(512, found.Length - sector * 512)))) * 512L;
                            }
                        }
                        catch (IOException exception) when (exception is not ReaderLostException && !IsGone(device))
                        {
                            unreadable += length;
                        }

                        position += length;
                        seen += length;
                        Report(job, new ImagingProgress(ImagingPhase.Copying, 1, total, seen, 0, total - seen, watch.ElapsedMilliseconds > 900 ? seen * 1000.0 / watch.ElapsedMilliseconds : null));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                isStopped = true;
            }
            catch (IOException exception)
            {
                problem = F("Der Vergleich ist abgebrochen: {0}", "The comparison broke off: {0}", exception is ReaderLostException or DiskGoneException || IsGone(device)
                    ? T("Die Platte antwortet nicht mehr.", "The disk does not answer any more.") : exception.Message);
            }
        }

        if (problem is null && !isStopped && different + unreadable > 0)
        {
            problem = different > 0
                ? F("{0} Sektoren im Image sind anders als auf der Platte. Wurde die Platte seitdem benutzt?", "{0} sectors in the image differ from the disk. Was the disk used since?", (different / 512).ToString("N0", CultureInfo.CurrentCulture))
                : T("Das Image stimmt, aber einige Stellen liest die Platte inzwischen nicht mehr. Bewahre das Image gut auf.", "The image is right, but the disk no longer reads some places. Keep the image safe.");
        }

        End(job, new ImagingOutcome(image, true, isStopped, problem, different));
    }

    private static bool IsGone(DiskDevice device)
    {
        DiskService.Refresh();
        return DiskService.Connected.All(candidate => candidate.Id != device.Id || candidate.Size != device.Size || candidate.Serial != device.Serial);
    }

    // ---- The list of what runs ---------------------------------------------------------------------------------------

    private static ImagingJob Register(DiskImage image, bool isComparison)
    {
        lock (Gate)
        {
            if (Running.Any(other => other.Image.Id == image.Id || string.Equals(other.Image.Path, image.Path, StringComparison.OrdinalIgnoreCase)))
            {
                throw new BusinessException(T("Dieses Image ist gerade schon in Arbeit.", "This image is being worked on already."));
            }

            if (Running.Count >= ParallelJobs)
            {
                throw new BusinessException(F("Es laufen schon {0} Images. Bitte warten, bis eines fertig ist.", "{0} images are running already. Please wait until one is done.", Running.Count));
            }

            var job = new ImagingJob(image, isComparison);
            Running.Add(job);
            return job;
        }
    }

    private static void Unregister(ImagingJob job)
    {
        lock (Gate)
        {
            Running.Remove(job);
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static void Report(ImagingJob job, ImagingProgress progress)
    {
        job.Progress = progress;
        ProgressChanged?.Invoke(null, job);
    }

    private static void End(ImagingJob job, ImagingOutcome outcome)
    {
        Unregister(job);
        DiskService.Refresh();
        Finished?.Invoke(null, outcome);
    }
}
