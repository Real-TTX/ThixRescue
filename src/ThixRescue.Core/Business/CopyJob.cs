using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Business;

/// <summary>How far saving is; <see cref="IsCounting"/> while the files are still counted.</summary>
public sealed record CopyProgress(long Files, long TotalFiles, long Bytes, long TotalBytes, string CurrentFile, double? BytesPerSecond, bool IsCounting)
{
    public double Fraction => IsCounting ? 0 : TotalBytes > 0 ? Math.Min(1, (double)Bytes / TotalBytes) : TotalFiles > 0 ? Math.Min(1, (double)Files / TotalFiles) : 1;

    public TimeSpan? Remaining => BytesPerSecond is > 1 and var speed && TotalBytes > Bytes ? TimeSpan.FromSeconds((TotalBytes - Bytes) / speed) : null;
}

/// <summary>How saving ended. Damaged files are there, with zeros where nothing could be read; they and what is missing are listed in the file <see cref="Report"/>.</summary>
/// <param name="Doubtful">Deleted files whose place may hold something else by now.</param>
public sealed record CopyOutcome(CopyJob Job, bool IsStopped, string? Problem, long Saved, long AlreadyThere, long Damaged, long Failed, string? Report, long Doubtful = 0);

/// <summary>
/// Saves files and folders of a volume. Nothing that exists is overwritten: a file that is already there with the same size and time is left out – so saving can be
/// repeated after a stop –, any other gets a new name. What cannot be read is filled with zeros, and the file is named in a list.
/// </summary>
public sealed class CopyJob
{
    private const int BlockSize = 1024 * 1024;
    private const int BlocksAhead = 4;
    private const int MiddleSize = 64 * 1024;
    private const int SmallSize = 4096;
    private const int MaximumDepth = 200;
    private const string PartExtension = ".part";

    private static readonly HashSet<string> ReservedNames = new(
        [.. new[] { "CON", "PRN", "AUX", "NUL" }, .. Enumerable.Range(1, 9).SelectMany(number => new[] { $"COM{number}", $"LPT{number}" })], StringComparer.OrdinalIgnoreCase);

    private readonly CancellationTokenSource _stop = new();
    private readonly IReadOnlyList<FileEntry> _entries;
    private readonly OpenedSource _opened;
    private readonly bool _isDeleted;
    private readonly List<(string Path, string Reason)> _problems = [];
    private readonly Stopwatch _watch = new();
    private Action _report = () => { };
    private bool _isCounting = true;
    private string _currentFile = "";
    private long _lastReport;
    private long _files;
    private long _totalFiles;
    private long _bytes;
    private long _totalBytes;
    private long _copied;
    private long _saved;
    private long _alreadyThere;
    private long _damaged;
    private long _failed;
    private long _doubtful;

    /// <summary>The drive refuses to write: saving ends, because the next file would fail, too.</summary>
    private sealed class TargetException(Exception inner) : Exception(inner.Message, inner);

    internal CopyJob(Volume volume, IReadOnlyList<FileEntry> entries, string target, OpenedSource opened, bool isDeleted = false, bool isImage = false) =>
        (Volume, _entries, Target, _opened, _isDeleted, IsImage) = (volume, entries, target, opened, isDeleted, isImage);

    public Volume Volume { get; }

    /// <summary>The volume itself is saved as one file.</summary>
    public bool IsImage { get; }

    /// <summary>The folder the files go to.</summary>
    public string Target { get; }

    public RescueSource Source => _opened.Source;

    public CopyProgress? Progress { get; internal set; }

    public bool IsStopping => _stop.IsCancellationRequested;

    internal Task Work { get; set; } = Task.CompletedTask;

    public void Stop() => _stop.Cancel();

    /// <summary>The numbers for the report.</summary>
    internal RescueRun Describe(CopyOutcome outcome) => new()
    {
        Finished = AppClock.UtcNow, DiskIds = _opened.Source.Array?.Members.Select(member => member.DiskId).ToList() ?? (_opened.Source.Disk?.Known is { } disk ? [disk.Id] : []),
        Volume = new[] { Volume.Label, Volume.Name, Volume.Location }.First(name => name.Length > 0 || name == Volume.Location), Kind = Volume.Kind, Target = Target, IsImage = IsImage, Saved = outcome.Saved, AlreadyThere = outcome.AlreadyThere,
        Damaged = outcome.Damaged, Doubtful = outcome.Doubtful, Failed = outcome.Failed, Bytes = _copied, IsStopped = outcome.IsStopped || outcome.Problem is not null,
    };

    internal CopyOutcome Run(Action report)
    {
        _report = report;
        string? problem = null;
        var isStopped = false;
        try
        {
            // everything means everything that is there; deleted files are only saved when they are asked for
            var tree = _entries.Count > 0 || _isDeleted ? Volume.Files : Volume.Present;
            var entries = _entries.Count > 0 ? _entries : _isDeleted ? [.. (Volume.DeletedFiles ?? []).Where(file => file.Condition is not (FileCondition.Overwritten or FileCondition.NameOnly))] : Own(tree.List(tree.Root));
            var target = Target;
            if (_entries.Count == 0)
            {
                var name = new[] { Volume.Label, Volume.Name, T("Gerettete Dateien", "Rescued files") }.First(name => name.Length > 0);
                target = Path.Combine(target, SafeName(Volume.IsFound ? F("{0} - Tiefensuche", "{0} - deep search", name) : _isDeleted ? F("{0} - gelöschte Dateien", "{0} - deleted files", name) : name));
            }

            Count(tree, entries, 0);
            EnsureSpace();
            _isCounting = false;
            _watch.Start();
            Create(target);
            if (_isDeleted)
            {
                CopyToFolders(tree, entries, target);
            }
            else
            {
                CopyAll(tree, entries, target, 0);
            }
        }
        catch (OperationCanceledException)
        {
            isStopped = true;
        }
        catch (TargetException exception)
        {
            problem = F("In den Zielordner lässt sich nicht schreiben: {0}", "The target folder cannot be written to: {0}", exception.Message);
        }
        catch (BusinessException exception)
        {
            problem = exception.Message;
        }
        catch (IOException exception)
        {
            problem = RescueService.ReasonOf(exception);
        }

        _isCounting = false;
        Report(isLast: true);
        return new CopyOutcome(this, isStopped, problem, _saved, _alreadyThere, _damaged, _failed, WriteList(), _doubtful);
    }

    /// <summary>Without older states of the files (snapshots): they are only saved when somebody chooses them.</summary>
    private static IReadOnlyList<FileEntry> Own(IReadOnlyList<FileEntry> entries) => entries.Any(entry => entry.IsAside) ? [.. entries.Where(entry => !entry.IsAside)] : entries;

    // ---- Counting ----------------------------------------------------------------------------------------------------------------

    private void Count(IFileTree tree, IReadOnlyList<FileEntry> entries, int depth)
    {
        foreach (var entry in entries)
        {
            _stop.Token.ThrowIfCancellationRequested();
            if (entry.Kind == FileKind.File)
            {
                _totalFiles++;
                _totalBytes += entry.Size;
            }
            else if (entry.IsFolder && depth < MaximumDepth)
            {
                Report();
                try
                {
                    Count(tree, Own(tree.List(entry)), depth + 1);
                }
                catch (IOException exception) when (exception is not SourceLostException)
                {
                    // it is named when its turn comes
                }
            }
        }
    }

    private void EnsureSpace()
    {
        try
        {
            var full = Path.GetFullPath(Target);
            if (OperatingSystem.IsWindows() && full.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return; // a share does not tell
            }

            var drive = OperatingSystem.IsWindows() ? new DriveInfo(Path.GetPathRoot(full)!) : DriveInfo.GetDrives().Where(drive => ArrayService.IsBelow(full, drive.Name)).MaxBy(drive => drive.Name.Length);
            if (drive is not null && drive.AvailableFreeSpace < _totalBytes)
            {
                throw new BusinessException(F("Dort sind nur {0:0.#} GB frei, die Dateien brauchen {1:0.#} GB.", "Only {0:0.#} GB are free there, the files need {1:0.#} GB.", drive.AvailableFreeSpace / 1e9, _totalBytes / 1e9));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warning($"The free space at the target is not known: {exception.Message}");
        }
    }

    // ---- Copying -----------------------------------------------------------------------------------------------------------------

    private void CopyAll(IFileTree tree, IReadOnlyList<FileEntry> entries, string target, int depth)
    {
        // names that differ only in upper and lower case are one name on Windows and macOS
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            _stop.Token.ThrowIfCancellationRequested();
            var name = Unique(SafeName(entry.Name), used.Contains);
            used.Add(name);
            var path = Path.Combine(target, name);
            switch (entry.Kind)
            {
                case FileKind.Folder:
                    CopyFolder(tree, entry, path, depth);
                    break;
                case FileKind.File:
                    CopyFile(tree, entry, path);
                    break;
            }
        }
    }

    /// <summary>Files from a list: each goes into the folder it was in.</summary>
    private void CopyToFolders(IFileTree tree, IReadOnlyList<FileEntry> entries, string target)
    {
        foreach (var group in entries.Where(entry => entry.Kind == FileKind.File).GroupBy(entry => entry.Path.LastIndexOf('/') is var slash && slash < 0 ? "" : entry.Path[..slash]))
        {
            var folder = group.Key.Split('/', StringSplitOptions.RemoveEmptyEntries).Take(MaximumDepth).Aggregate(target, (path, name) => Path.Combine(path, SafeName(name)));
            Create(folder);
            CopyAll(tree, [.. group], folder, 0);
        }
    }

    private void CopyFolder(IFileTree tree, FileEntry folder, string path, int depth)
    {
        Create(path);
        if (depth >= MaximumDepth)
        {
            Fail(folder, T("Die Ordner sind zu tief verschachtelt", "The folders are nested too deeply"));
            return;
        }

        IReadOnlyList<FileEntry> entries;
        try
        {
            entries = Own(tree.List(folder));
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            Fail(folder, F("Der Ordner lässt sich nicht lesen ({0})", "The folder cannot be read ({0})", exception.Message));
            return;
        }

        CopyAll(tree, entries, path, depth + 1);
        SetTime(() => Directory.SetLastWriteTimeUtc(path, folder.Modified!.Value.UtcDateTime), folder.Modified);
    }

    private void CopyFile(IFileTree tree, FileEntry file, string path)
    {
        _currentFile = file.Path;
        var before = _bytes;
        if (IsSame(path, file))
        {
            _alreadyThere++;
        }
        else
        {
            path = Path.Combine(Path.GetDirectoryName(path)!, Unique(Path.GetFileName(path), name => Path.Exists(Path.Combine(Path.GetDirectoryName(path)!, name))));
            try
            {
                using var content = tree.Open(file);
                var bad = Copy(content, file.Size, path + PartExtension);
                Write(() => File.Move(path + PartExtension, path));
                SetTime(() => File.SetLastWriteTimeUtc(path, file.Modified!.Value.UtcDateTime), file.Modified);
                if (file.Condition is FileCondition.Uncertain or FileCondition.PartlyOverwritten or FileCondition.Overwritten or FileCondition.Cut)
                {
                    _doubtful++;
                    _problems.Add((file.Path, file.Condition == FileCondition.Cut ? T("Am Inhalt erkannt, bricht aber ab: der Rest lag woanders oder ist überschrieben", "Recognised by its content, but it breaks off: the rest lay elsewhere or is overwritten")
                        : file.Condition == FileCondition.Uncertain ? T("Gelöscht, die Lage auf der Platte ist nur erschlossen: bitte prüfen", "Deleted, its place on the disk is only inferred: please check")
                        : T("Gelöscht und zum Teil überschrieben: bitte prüfen", "Deleted and partly overwritten: please check")));
                }
                else if (bad == 0)
                {
                    _saved++;
                }
                else
                {
                    _damaged++;
                    _problems.Add((file.Path, F("{0} KB nicht lesbar, dort stehen Nullen", "{0} KB unreadable, zeros stand there", (bad + 1023) / 1024)));
                }
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                Fail(file, F("Lässt sich nicht öffnen ({0})", "Cannot be opened ({0})", exception.Message));
            }
        }

        _bytes = before + file.Size;
        _files++;
        Report();
    }

    /// <summary>Copies one file; a larger one is read ahead while it is written. Returns the bytes that could not be read.</summary>
    private long Copy(Stream content, long size, string path)
    {
        var isFinished = false;
        FileStream? target = null;
        try
        {
            Write(() => target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1));
            long bad = 0;
            void Take(byte[] block, long unreadable)
            {
                Write(() => target!.Write(block));
                bad += unreadable;
                _bytes += block.Length;
                _copied += block.Length;
                _stop.Token.ThrowIfCancellationRequested();
                Report();
            }

            if (size <= BlockSize)
            {
                var block = new byte[size];
                Take(block, ReadBlock(content, 0, block));
            }
            else
            {
                ReadAhead(content, size, Take);
            }

            isFinished = true;
            return bad;
        }
        finally
        {
            target?.Dispose();
            if (!isFinished)
            {
                TryDelete(path);
            }
        }
    }

    private void ReadAhead(Stream content, long size, Action<byte[], long> take)
    {
        var blocks = Channel.CreateBounded<(byte[] Data, long Bad)>(BlocksAhead);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var reading = Task.Run(async () =>
        {
            try
            {
                for (long offset = 0; offset < size; offset += BlockSize)
                {
                    var block = new byte[Math.Min(BlockSize, size - offset)];
                    var bad = ReadBlock(content, offset, block);
                    await blocks.Writer.WriteAsync((block, bad), stop.Token);
                }

                blocks.Writer.Complete();
            }
            catch (Exception exception)
            {
                blocks.Writer.Complete(exception);
            }
        });
        try
        {
            while (blocks.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (blocks.Reader.TryRead(out var block))
                {
                    take(block.Data, block.Bad);
                }
            }
        }
        finally
        {
            stop.Cancel();
            reading.Wait(); // the stream must not be closed while it is read
        }
    }

    /// <summary>Fills a block; what cannot be read is tried in smaller parts, and the rest becomes zeros. Returns the bytes of the rest.</summary>
    private static long ReadBlock(Stream content, long start, Span<byte> target, int part = MiddleSize)
    {
        if (target.Length == 0)
        {
            return 0;
        }

        try
        {
            content.Position = start;
            content.ReadExactly(target);
            return 0;
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            if (target.Length <= SmallSize)
            {
                target.Clear();
                return target.Length;
            }
        }

        long bad = 0;
        for (var done = 0; done < target.Length; done += part)
        {
            bad += ReadBlock(content, start + done, target.Slice(done, Math.Min(part, target.Length - done)), SmallSize);
        }

        return bad;
    }

    // ---- Names and the drive -----------------------------------------------------------------------------------------------------

    /// <summary>A name every drive takes: no signs Windows forbids, no reserved name, no dot or blank at the end.</summary>
    internal static string SafeName(string name)
    {
        var text = string.Concat(name.Select(character => character < ' ' || character is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' ? '_' : character)).TrimEnd(' ', '.');
        text = text.Length == 0 ? "_" : text.Length > 240 ? text[..200] + (Path.GetExtension(text) is { Length: < 20 } extension ? extension : "") : text;
        return ReservedNames.Contains(text.Split('.')[0]) ? "_" + text : text;
    }

    internal static string Unique(string name, Func<string, bool> isTaken)
    {
        var candidate = name;
        for (var number = 2; isTaken(candidate); number++)
        {
            candidate = $"{Path.GetFileNameWithoutExtension(name)} ({number}){Path.GetExtension(name)}";
        }

        return candidate;
    }

    /// <summary>Saved before: the same size and time (FAT counts in two seconds).</summary>
    private static bool IsSame(string path, FileEntry file)
    {
        var there = new FileInfo(path);
        return there.Exists && there.Length == file.Size && file.Modified is { } modified && Math.Abs((there.LastWriteTimeUtc - modified.UtcDateTime).TotalSeconds) <= 2;
    }

    private static void Create(string path) => Write(() => Directory.CreateDirectory(path));

    private static void Write(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new TargetException(exception);
        }
    }

    private static void SetTime(Action set, DateTimeOffset? time)
    {
        if (time is not { Year: >= 1980 and < 2100 })
        {
            return;
        }

        try
        {
            set();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // the content is what matters
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"{path} could not be deleted: {exception.Message}");
        }
    }

    private void Fail(FileEntry entry, string reason)
    {
        _failed++;
        _problems.Add((entry.Path, reason));
    }

    /// <summary>A list of everything that is not whole, beside the files.</summary>
    private string? WriteList()
    {
        if (_problems.Count == 0)
        {
            return null;
        }

        var path = Path.Combine(Target, Unique(T("ThixRescue - unvollständige Dateien.txt", "ThixRescue - incomplete files.txt"), name => File.Exists(Path.Combine(Target, name))));
        try
        {
            File.WriteAllLines(path, _problems.Select(problem => $"{problem.Path}: {problem.Reason}"), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"The list of incomplete files could not be written: {exception.Message}");
            return null;
        }
    }

    private void Report(bool isLast = false)
    {
        var now = Environment.TickCount64;
        if (isLast || now - _lastReport >= 200)
        {
            _lastReport = now;
            Progress = new CopyProgress(_files, _totalFiles, _bytes, _totalBytes, _currentFile, _watch.Elapsed.TotalSeconds > 1 ? _copied / _watch.Elapsed.TotalSeconds : null, _isCounting);
            _report();
        }
    }
}
