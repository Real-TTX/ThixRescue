using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Business;

/// <summary>Everything that is known of a rescue at one moment.</summary>
/// <param name="Title">Whose disks they are, a number: what the person wrote.</param>
/// <param name="Builds">How the arrays are put together, by their letter; without those not known.</param>
/// <param name="Runs">What was saved, the last first.</param>
/// <param name="Changes">What was written to a disk, the last first.</param>
public sealed record RescueReport(DateTimeOffset Created, string Title, string Notes, IReadOnlyList<KnownDisk> Disks, IReadOnlyList<FoundArray> Arrays, IReadOnlyDictionary<string, ArrayBuild> Builds, IReadOnlyList<DiskImage> Images,
    IReadOnlyList<RescueRun> Runs, IReadOnlyList<TableBackup> Changes);

/// <summary>The report of a rescue: which disks there were, how they belong together, what was saved and what was changed.</summary>
public static class ReportService
{
    public const int MaximumTitle = 120;
    public const int MaximumNotes = 4000;

    public static RescueReport Create()
    {
        var settings = SettingsService.Get();
        var arrays = ArrayService.List();
        var builds = arrays.Select(array => (array.Letter, Build: LayoutService.BuildOf(array))).Where(pair => pair.Build is not null).ToDictionary(pair => pair.Letter, pair => pair.Build!);
        return new RescueReport(AppClock.UtcNow, settings.ReportTitle, settings.ReportNotes, DiskService.Known, arrays, builds, ImagingService.List(), RescueService.Runs(), TableService.Changes());
    }

    /// <summary>Keeps what the person wrote for the next time.</summary>
    public static void Remember(string title, string notes) =>
        SettingsService.RememberReport(Cut(title, MaximumTitle), Cut(notes, MaximumNotes));

    private static string Cut(string text, int length) => text.Trim() is var clean && clean.Length > length ? clean[..length] : clean;
}
