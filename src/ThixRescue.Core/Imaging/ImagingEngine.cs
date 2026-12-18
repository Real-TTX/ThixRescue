using System.Diagnostics;
using ThixRescue.Core.Reading;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Imaging;

public enum ImagingPhase
{
    /// <summary>Everything that reads well, around the defects.</summary>
    Copying = 0,

    /// <summary>From the edges of the defects inwards.</summary>
    Trimming = 1,

    /// <summary>The inside of the defects, piece by piece.</summary>
    Scraping = 2,

    /// <summary>The unreadable sectors once more.</summary>
    Retrying = 3,
}

/// <summary>Where an image stands. <see cref="BytesPerSecond"/>: over the last seconds; null: not known yet.</summary>
public sealed record ImagingProgress(ImagingPhase Phase, int Round, long Total, long Done, long Bad, long Open, double? BytesPerSecond)
{
    public double Fraction => Total == 0 ? 0 : (double)(Done + Bad) / Total;

    /// <summary>For the good parts; how long defects take nobody knows.</summary>
    public TimeSpan? Remaining => Phase == ImagingPhase.Copying && BytesPerSecond is > 1 ? TimeSpan.FromSeconds(Open / BytesPerSecond.Value) : null;
}

/// <summary>The disk went away or stopped answering (unplugged, switched off, a hung dock): no defect, the image waits for it.</summary>
internal sealed class DiskGoneException() : IOException("The disk is gone or does not answer any more.");

/// <summary>
/// Copies a disk into an image like a rescuer does: first everything that reads well, then the surroundings of the defects, at last the defects themselves. A
/// dying disk gives the most in its first hours, and every read of a bad spot wears it. The map says what is done; a later run goes on where this one stopped.
/// </summary>
internal sealed class ImagingEngine(IBlockSource disk, ImageWriter image, RescueMap map, Func<bool> isGone, Action<ImagingProgress> report)
{
    public const int CopyBlock = 1024 * 1024;

    /// <summary>The inside of a defect is read in pieces of a physical sector of today's disks; only the last try goes down to logical sectors.</summary>
    private const int SmallBlock = 4096;

    private const long FirstSkip = 1024 * 1024;

    /// <summary>After so many defects in a row a place that was read before is read again: does it fail, too, the disk does not answer any more.</summary>
    private const int DefectsBeforeProbe = 8;

    /// <summary>A disk of which nothing at all could be read after so many tries.</summary>
    private const int DefectsWithoutAnything = 64;

    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(250);

    private readonly Queue<(long Time, long Done)> _speed = new();
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private ImagingPhase _phase;
    private int _round = 1;
    private long _lastReport = -1_000_000;
    private long _lastSave;

    /// <summary>The defects since the last good read with what the map said before: taken back when it turns out that the disk was gone.</summary>
    private readonly List<MapArea> _defects = [];

    private long _lastGood = -1;

    /// <summary>Runs every pass that is left, and <paramref name="retries"/> more over the unreadable sectors. The map is saved whatever happens.</summary>
    public void Run(int retries, CancellationToken cancellationToken)
    {
        try
        {
            Copy(cancellationToken);
            Trim(cancellationToken);
            Scrape(cancellationToken);
            for (_round = 1; _round <= retries && map.Next(AreaState.Bad, 0) is not null; _round++)
            {
                Retry(cancellationToken);
            }
        }
        finally
        {
            Report(force: true);
            image.SaveMap();
        }
    }

    /// <summary>
    /// Forward with large blocks; after a defect some of the disk is skipped, more with every defect in a row (a scratch, a dead head). Then backward over what
    /// was skipped, and at last what is still open without skipping.
    /// </summary>
    private void Copy(CancellationToken cancellationToken)
    {
        _phase = ImagingPhase.Copying;
        long skip = 0;
        var largest = Math.Max(FirstSkip, Align(map.Length / 100, CopyBlock));
        for (var area = map.Next(AreaState.Untried, 0); area is { } open; area = map.Next(AreaState.Untried, open.Start + open.Length))
        {
            var position = open.Start;
            while (position < open.End)
            {
                var length = (int)Math.Min(CopyBlock - position % CopyBlock, open.End - position);
                if (Transfer(position, length, AreaState.Failed, cancellationToken))
                {
                    skip = 0;
                    position += length;
                }
                else
                {
                    skip = skip == 0 ? FirstSkip : Math.Min(skip * 2, largest);
                    position = Align(position + length + skip, CopyBlock);
                }
            }
        }

        image.Drain();
        skip = 0;
        var end = map.Length;
        while (map.Previous(AreaState.Untried, end) is { } open)
        {
            var start = Math.Max(open.Start, (open.End - 1) / CopyBlock * CopyBlock);
            if (Transfer(start, (int)(open.End - start), AreaState.Failed, cancellationToken))
            {
                skip = 0;
                end = start;
            }
            else
            {
                // up to the defect this gap began with: the rest of it is left for the last round
                skip = skip == 0 ? FirstSkip : Math.Min(skip * 2, largest);
                end = Math.Max(0, start - skip);
            }

            image.Drain();
        }

        while (map.Next(AreaState.Untried, 0) is { } open)
        {
            Transfer(open.Start, (int)Math.Min(CopyBlock - open.Start % CopyBlock, open.Length), AreaState.Failed, cancellationToken);
            image.Drain();
        }
    }

    /// <summary>Every failed block from both edges inwards, up to the first piece that cannot be read.</summary>
    private void Trim(CancellationToken cancellationToken)
    {
        _phase = ImagingPhase.Trimming;
        while (map.Next(AreaState.Failed, 0) is { } area)
        {
            var start = area.Start;
            while (start < area.End && Transfer(start, PieceFrom(start, area.End), AreaState.Bad, cancellationToken))
            {
                start += PieceFrom(start, area.End);
            }

            start = Math.Min(area.End, start + (start < area.End ? PieceFrom(start, area.End) : 0));
            var end = area.End;
            while (end > start)
            {
                var piece = Math.Max(start, (end - 1) / SmallBlock * SmallBlock);
                var isGood = Transfer(piece, (int)(end - piece), AreaState.Bad, cancellationToken);
                end = piece;
                if (!isGood)
                {
                    break;
                }
            }

            image.Drain();
            map.Set(start, end - start, AreaState.Trimmed);
        }
    }

    private void Scrape(CancellationToken cancellationToken)
    {
        _phase = ImagingPhase.Scraping;
        while (map.Next(AreaState.Trimmed, 0) is { } area)
        {
            Transfer(area.Start, PieceFrom(area.Start, area.End), AreaState.Bad, cancellationToken);
            image.Drain();
        }
    }

    /// <summary>Every unreadable sector once more, one by one; every other round from the end: some sectors only read when the head comes from the other side.</summary>
    private void Retry(CancellationToken cancellationToken)
    {
        _phase = ImagingPhase.Retrying;
        var isForward = _round % 2 == 1;
        for (var position = isForward ? 0 : map.Length; (isForward ? map.Next(AreaState.Bad, position) : map.Previous(AreaState.Bad, position)) is { } area;)
        {
            var sector = (int)Math.Min(disk.SectorSize, area.Length);
            var start = isForward ? area.Start : area.End - sector;
            Transfer(start, sector, AreaState.Bad, cancellationToken);
            image.Drain();
            position = isForward ? start + sector : start;
        }
    }

    /// <summary>Reads a piece and hands it to the image; a defect is marked as <paramref name="onDefect"/>.</summary>
    private bool Transfer(long offset, int length, AreaState onDefect, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_watch.ElapsedMilliseconds - _lastSave > SaveInterval.TotalMilliseconds)
        {
            _lastSave = _watch.ElapsedMilliseconds;
            image.SaveMap();
        }

        try
        {
            var data = disk.Read(offset, length);
            if (data.Length != length)
            {
                throw new IOException("The disk gave less than it should.");
            }

            image.Write(offset, data);
            _lastGood = offset;
            _defects.Clear();
            return true;
        }
        catch (IOException exception) when (exception is not (DiskGoneException or ReaderLostException))
        {
            // a read of several pieces fails as a whole: the map had one state for all of it
            _defects.Add(new MapArea(offset, length, map.Next(AreaState.Bad, offset)?.Start == offset ? AreaState.Bad : _phase switch
            {
                ImagingPhase.Copying => AreaState.Untried,
                ImagingPhase.Trimming => AreaState.Failed,
                ImagingPhase.Scraping => AreaState.Trimmed,
                _ => AreaState.Bad,
            }));
            if (isGone() || !IsAnswering())
            {
                foreach (var defect in _defects)
                {
                    map.Set(defect.Start, defect.Length, defect.State);
                }

                throw new DiskGoneException();
            }

            map.Set(offset, length, onDefect);
            return false;
        }
        finally
        {
            Report(force: false);
        }
    }

    private bool IsAnswering()
    {
        if (_lastGood < 0)
        {
            return _defects.Count < DefectsWithoutAnything;
        }

        if (_defects.Count % DefectsBeforeProbe != 0)
        {
            return true;
        }

        try
        {
            return disk.Read(_lastGood, SmallBlock).Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private void Report(bool force)
    {
        var now = _watch.ElapsedMilliseconds;
        if (!force && now - _lastReport < ReportInterval.TotalMilliseconds)
        {
            return;
        }

        _lastReport = now;
        var done = map.Count(AreaState.Done);
        _speed.Enqueue((now, done));
        while (_speed.Count > 2 && now - _speed.Peek().Time > 10_000)
        {
            _speed.Dequeue();
        }

        var (time, before) = _speed.Peek();
        var bad = map.Count(AreaState.Bad);
        report(new ImagingProgress(_phase, _round, map.Length, done, bad, map.Length - done - bad, now - time > 900 ? (done - before) * 1000.0 / (now - time) : null));
    }

    private static int PieceFrom(long start, long end) => (int)Math.Min(SmallBlock - start % SmallBlock, end - start);

    private static long Align(long value, int unit) => (value + unit - 1) / unit * unit;
}
