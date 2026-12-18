using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Reading;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Business;

/// <summary>How far the examination is: the finished disks, all of them, and the part done (0 … 1).</summary>
public sealed record ExaminationProgress(int Finished, int Total, double Fraction, string CurrentDisk);

/// <summary>What an examination brought: the disks that are known now, and those that could not be read with the reason.</summary>
public sealed record ExaminationResult(IReadOnlyList<KnownDisk> Examined, IReadOnlyList<(DiskDevice Disk, string Reason)> Failed, bool IsCancelled);

/// <summary>
/// Examines disks: reads what tells where they belong and keeps it (<see cref="DiskService"/>). Several disks at once, each read from its beginning to its
/// end; one examination at a time.
/// </summary>
public static class ExaminationService
{
    private const int ParallelDisks = 16;

    private static readonly object Gate = new();
    private static CancellationTokenSource? _cancel;

    public static event EventHandler? Started;

    public static event EventHandler<ExaminationProgress>? ProgressChanged;

    public static event EventHandler<ExaminationResult>? Finished;

    public static bool IsBusy => _cancel is not null;

    public static ExaminationProgress? LastProgress { get; private set; }

    /// <summary>Examining these disks will bring up the question for administrator rights.</summary>
    public static bool WillAskForRights(IEnumerable<DiskDevice> disks) => DiskAccess.NeedsRights && disks.Any(disk => !disk.IsFile);

    public static void Cancel() => _cancel?.Cancel();

    public static async Task<ExaminationResult> RunAsync(IReadOnlyList<DiskDevice> disks)
    {
        AccessPolicy.EnsureReadingAllowed();
        if (disks.Count == 0)
        {
            throw new BusinessException(T("Keine angeschlossene Platte ausgewählt.", "No connected disk selected."));
        }

        CancellationTokenSource cancel;
        lock (Gate)
        {
            if (_cancel is not null)
            {
                throw new BusinessException(T("Es werden gerade schon Platten untersucht.", "Disks are being examined already."));
            }

            _cancel = cancel = new CancellationTokenSource();
        }

        ExaminationResult? result = null;
        try
        {
            LastProgress = new ExaminationProgress(0, disks.Count, 0, "");
            Started?.Invoke(null, EventArgs.Empty);
            return result = await ExamineAsync(disks, cancel.Token);
        }
        finally
        {
            lock (Gate)
            {
                _cancel = null;
                LastProgress = null;
            }

            cancel.Dispose();
            Finished?.Invoke(null, result ?? new ExaminationResult([], [], true));
        }
    }

    private static async Task<ExaminationResult> ExamineAsync(IReadOnlyList<DiskDevice> disks, CancellationToken cancellationToken)
    {
        var fractions = new double[disks.Count];
        var examined = new List<KnownDisk>();
        var failed = new List<(DiskDevice, string)>();
        var finished = 0;
        void Report(int index, double fraction)
        {
            fractions[index] = fraction;
            var progress = new ExaminationProgress(finished, disks.Count, fractions.Sum() / disks.Count, disks[index].Model);
            LastProgress = progress;
            ProgressChanged?.Invoke(null, progress);
        }

        // the rights are asked for once, before the disks run side by side; declined, nothing starts
        if (disks.FirstOrDefault(disk => !disk.IsFile) is { } first && DiskAccess.NeedsRights)
        {
            try
            {
                (await DiskAccess.OpenAsync(first, cancellationToken)).Dispose();
            }
            catch (IOException)
            {
                // this disk has gone or cannot be opened: its own turn says why
            }
        }

        var options = new ParallelOptions { MaxDegreeOfParallelism = ParallelDisks, CancellationToken = cancellationToken };
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, disks.Count), options, async (index, token) =>
            {
                var device = disks[index];
                try
                {
                    using var disk = await DiskAccess.OpenAsync(device, token);
                    var known = await Task.Factory.StartNew(() =>
                    {
                        var health = disk.ReadHealth();
                        var examination = DiskExaminer.Examine(disk, new InlineProgress(fraction => Report(index, fraction)), token, device.Serial);
                        return DiskService.Remember(device, health, examination);
                    }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    lock (examined)
                    {
                        examined.Add(known);
                    }
                }
                catch (IOException exception)
                {
                    Log.Warning($"{device.Id} could not be examined: {exception.Message}");
                    lock (examined)
                    {
                        failed.Add((device, exception is ReaderLostException
                            ? T("Der Hilfsprozess mit Administratorrechten wurde beendet.", "The elevated helper process ended.")
                            : F("Lässt sich nicht lesen ({0})", "Cannot be read ({0})", exception.Message)));
                    }
                }

                Interlocked.Increment(ref finished);
                Report(index, 1);
            });
        }
        catch (OperationCanceledException)
        {
            return new ExaminationResult(examined, failed, true);
        }

        return new ExaminationResult(examined, failed, false);
    }

    /// <summary>An IProgress that reports on the calling thread, in order.</summary>
    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
