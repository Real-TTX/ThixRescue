using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using MatDesktop;
using ThixRescue.Core.Business;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Platform;

namespace ThixRescue;

/// <summary>
/// "ThixRescue --snapshot &lt;folder&gt;": draws the windows of ThixRescue into PNG files without a screen (Avalonia headless
/// with Skia, the real windows, themes and fonts of the machine), in light and dark, at 1x and their natural size – the
/// pictures of the design system and of docs/images, in MatDesktop's look. It works in a temporary data folder (Program sets it) with the sample
/// disks (SampleData), a pinned clock, version 1.0.0 on the release channel and a fixed computer name: no real disk, tray icon, registry value, network or
/// update check is touched.
/// </summary>
internal static class Snapshot
{
    public const string Argument = "--snapshot";

    /// <summary>"--language en": the English pictures (German without it).</summary>
    public const string LanguageArgument = "--language";

    /// <summary>What every picture shows as version, channel and computer.</summary>
    public const string Version = "1.0.0";

    public const string Channel = "release";

    public const string MachineName = "ANNA-PC";

    /// <summary>"Now" in every picture (local time): Monday, 30 November 2026, 14:32.</summary>
    public static readonly DateTimeOffset Moment = new(new DateTime(2026, 11, 30, 14, 32, 0, DateTimeKind.Local));

    private const string ProgramFolder = @"C:\Users\Anna\AppData\Local\Programs\ThixRescue";
    private const string DataFolder = @"C:\Users\Anna\AppData\Local\ThixRescue";

    private static readonly string[] Themes = ["light", "dark"];

    private static readonly string[] ThemedPictures =
    [
        "setup-welcome", "setup-options", "setup-progress", "setup-finish", "setup-update", "setup-uninstall",
        "main-disks", "main-disk", "main-disk-smart", "main-disk-metadata", "main-disk-assignment", "main-arrays", "main-array", "main-labels", "main-array-build", "main-rescue", "main-rescue-saving", "main-rescue-deleted", "main-rescue-deep", "main-rescue-search", "main-rescue-encrypted", "main-images", "main-image-form", "main-report", "main-settings", "main-about", "main-folded", "deep-search", "toast",
    ];

    /// <summary>Every file a snapshot writes (the tray icons are the same in both themes).</summary>
    public static IReadOnlyList<string> FileNames { get; } =
    [
        .. ThemedPictures.SelectMany(name => Themes.Select(theme => $"{name}-{theme}.png")),
        "tray-icon-windows.png", "tray-icon-macos.png",
    ];

    /// <summary>The command: sets Avalonia up headless, draws every picture into the folder, ends with 0 (all written) or 1.</summary>
    public static int Run(string[] args)
    {
        var index = Array.IndexOf(args, Argument);
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"Usage: ThixRescue {Argument} <folder> [{LanguageArgument} de|en]");
            return 2;
        }

        var folder = Path.GetFullPath(args[index + 1]);
        // the pictures are German (docs/images) unless "--language en" asks for the English ones, whatever the language of the machine
        var language = Array.IndexOf(args, LanguageArgument) is var at and >= 0 && at + 1 < args.Length ? MatDesktop.MatLanguage.Normalize(args[at + 1]) ?? MatDesktop.MatLanguage.German : MatDesktop.MatLanguage.German;
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        AvaloniaSynchronizationContext.InstallIfNeeded();
        App.ApplyLanguage(language);

        int exitCode;
        try
        {
            var report = Render(folder);
            foreach (var file in report.Written)
            {
                Console.WriteLine($"written  {Path.Combine(folder, file)}");
            }

            foreach (var (file, reason) in report.Skipped)
            {
                Console.WriteLine($"skipped  {file}: {reason}");
            }

            exitCode = report.Written.Count + report.Skipped.Count == FileNames.Count ? 0 : 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Snapshot failed: {exception}");
            exitCode = 1;
        }

        // The temporary data folder goes again.
        RescueStore.Close();
        try
        {
            Directory.Delete(AppPaths.DataDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return exitCode;
    }

    /// <summary>
    /// Draws every picture into <paramref name="folder"/> (Avalonia must run headless, the data folder must be a fresh
    /// one: the command and the UI tests take care of both). Existing files of the same names are replaced.
    /// </summary>
    public static SnapshotReport Render(string folder)
    {
        Directory.CreateDirectory(folder);
        var report = new SnapshotReport();
        var previousTheme = Application.Current!.RequestedThemeVariant;
        using (Isolate())
        {
            SampleData.Create();
            DiskService.Refresh();

            SettingsService.Update(settings => settings with
            {
                // the setting Language is the one the pictures are drawn in (the row shows it chosen, without "Restart now")
                Language = MatDesktop.MatLanguage.Setting,
            });
            foreach (var theme in Themes)
            {
                Application.Current.RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
                RenderSetup(folder, theme, report);
                RenderMainWindow(folder, theme, report);
                RenderDeepSearch(folder, theme, report);
                RenderToast(folder, theme, report);
            }

            RenderTrayIcons(folder, report);
        }

        Application.Current.RequestedThemeVariant = previousTheme;
        return report;
    }

    private static void RenderSetup(string folder, string theme, SnapshotReport report)
    {
        foreach (var page in Enum.GetValues<SetupSnapshotPage>())
        {
            var name = $"setup-{page.ToString().ToLowerInvariant()}";
            if (!OperatingSystem.IsWindows())
            {
                report.Skipped.Add(($"{name}-{theme}.png", "the setup assistant exists on Windows only (macOS: the app bundle and the dmg)"));
                continue;
            }

            RenderSetupPage(folder, $"{name}-{theme}.png", page, report);
        }
    }

    /// <summary>
    /// One page of the setup with fixed values (MatSetupWindow, ThixRescueSetup.Create): nothing is installed, removed or asked
    /// from the system. Progress shows the steps of an installation two thirds along (the running bar would show wherever its
    /// animation happens to be), Finish the end of one that worked.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RenderSetupPage(string folder, string file, SetupSnapshotPage page, SnapshotReport report)
    {
        // An update brings 1.0.0 over 0.9.0; the uninstall removes the installed 1.0.0.
        var installed = page == SetupSnapshotPage.Update ? "0.9.0" : Version;
        var hold = new TaskCompletionSource();
        var window = Setup.ThixRescueSetup.Create(page == SetupSnapshotPage.Uninstall, page == SetupSnapshotPage.Update, installed, ProgramFolder, async run =>
        {
            if (page != SetupSnapshotPage.Progress)
            {
                return;
            }

            run.Progress.Report(new MatSetupReport(F("Installiere ThixRescue nach {0}", "Installing ThixRescue to {0}", ProgramFolder), MatSetupStepState.Done));
            run.Progress.Report(new MatSetupReport(T("Programmdatei kopiert", "Program file copied"), MatSetupStepState.Done));
            run.Progress.Report(new MatSetupReport(T("Startmenü-Eintrag angelegt", "Start menu entry created"), MatSetupStepState.Done));
            run.Progress.Report(new MatSetupReport(T("Autostart bei der Windows-Anmeldung eingerichtet", "Autostart at Windows sign-in set up"), MatSetupStepState.Running, 65));
            await hold.Task;
        });
        window.Show();
        Settle(window);
        if (page == SetupSnapshotPage.Options)
        {
            window.GoTo(MatSetupStepKind.Options);
        }
        else if (page is SetupSnapshotPage.Progress or SetupSnapshotPage.Finish)
        {
            _ = window.RunAsync();
        }

        Settle(window);
        Save(window, folder, file, report);
        hold.TrySetResult();
        Settle(window);
        window.Close();
    }

    private static void RenderMainWindow(string folder, string theme, SnapshotReport report)
    {
        var settings = SettingsService.Get();
        var window = new MainWindow();
        window.ShowFromTray();
        window.Width = settings.WindowWidth;
        window.Height = settings.WindowHeight;
        Settle(window, waitLonger: true);

        var nas = DiskService.Known.First(disk => disk.Memberships.Any(membership => membership.Place == 2));
        foreach (var (name, show) in new (string, Action)[]
                 {
                     ("disks", window.ShowDisks),
                     ("disk", () => window.ShowDisk(nas.Id)),
                     ("disk-smart", () => ((Pages.DiskPage)window.CurrentPage!).ShowSmart()),
                     ("disk-metadata", () => ((Pages.DiskPage)window.CurrentPage!).ShowMetadata()),
                     ("disk-assignment", () => ((Pages.DiskPage)window.CurrentPage!).ShowAssignment()),
                     ("arrays", window.ShowArrays),
                     ("array", () => window.ShowArray("A")),
                     ("labels", () => window.ShowLabels()),
                     ("array-build", () =>
                     {
                         window.ShowArray(SampleFiles.OpenArray, showBuild: true);
                         ((Pages.ArrayPage)window.CurrentPage!).Build.ShowSuggestions(SampleFiles.Suggestions());
                     }),
                     ("rescue", () =>
                     {
                         var page = window.RescuePage;
                         RescueService.ShowSample(SampleFiles.Opened());
                         window.ShowRescue();
                         Settle(window);
                         _ = page.EnterAsync(SampleFiles.Folders);
                         Settle(window, waitLonger: true);
                         page.Table.Select([page.Table.Items[3]]);
                     }),
                     ("rescue-saving", () =>
                     {
                         window.RescuePage.Table.Select([]);
                         RescueService.ShowSample(RescueService.Current, SampleFiles.Saving(RescueService.Current!));
                         window.ShowRescue();
                     }),
                     ("rescue-deleted", () =>
                     {
                         RescueService.ShowSample(SampleFiles.OpenedDisk());
                         window.ShowRescue();
                         Settle(window);
                         window.RescuePage.Toolbar.FilterIndex = 3;
                         window.RescuePage.Table.Select([window.RescuePage.Table.Items[1]]);
                     }),
                     ("rescue-deep", () =>
                     {
                         var (opened, found) = SampleFiles.Searched();
                         RescueService.ShowSample(opened);
                         window.ShowRescue();
                         Settle(window);
                         var page = window.RescuePage;
                         page.Toolbar.FilterIndex = 0;
                         _ = page.ChooseVolumeAsync(found);
                         Settle(window, waitLonger: true);
                         _ = page.EnterAsync(SampleFiles.FoundFolders);
                         Settle(window, waitLonger: true);
                         page.Table.Select([page.Table.Items[0]]);
                     }),
                     ("rescue-search", () =>
                     {
                         window.RescuePage.Table.Select([]);
                         window.RescuePage.Toolbar.FilterIndex = 0;
                         SearchService.ShowSample(SampleFiles.Searching);
                         window.ShowRescue();
                     }),
                     ("rescue-encrypted", () =>
                     {
                         SearchService.ShowSample(null);
                         RescueService.ShowSample(SampleFiles.Encrypted());
                         window.ShowRescue();
                     }),
                     ("images", () =>
                     {
                         SearchService.ShowSample(null);
                         RescueService.ShowSample(null);
                         ImagingService.ShowSample(SampleData.RunningImage());
                         window.ShowImages();
                     }),
                     ("image-form", () =>
                     {
                         ImagingService.ShowSample(null);
                         window.ShowImages(SampleData.Connected[^1].Id);
                         window.ImagesPage.Form.PathBox.Text = OperatingSystem.IsMacOS() ? "/Volumes/Rettung/WDC-WD20EZRZ.img" : OperatingSystem.IsLinux() ? "/media/anna/Rettung/WDC-WD20EZRZ.img" : @"R:\Rettung\WDC-WD20EZRZ.img";
                     }),
                     ("report", window.ShowReport),
                     ("settings", () => window.ShowSettings(Pages.SettingsPage.GeneralTab)),
                 })
        {
            show();
            Settle(window, waitLonger: true);
            Save(window, folder, $"main-{name}-{theme}.png", report);
        }

        // The about page tells this machine's system and folder: the pictures show a typical installation instead.
        window.ShowAbout();
        var about = (Pages.AboutPage)window.CurrentPage!;
        about.SystemText.Text = OperatingSystem.IsMacOS()
            ? $"macOS 15.5 ({UpdateService.PlatformKey}), .NET 10.0.0"
            : $"Microsoft Windows 10.0.26100 ({UpdateService.PlatformKey}), .NET 10.0.0";
        about.DataText.Text = OperatingSystem.IsMacOS() ? "/Users/anna/Library/Application Support/ThixRescue" : DataFolder;
        Settle(window);
        Save(window, folder, $"main-about-{theme}.png", report);

        window.ShowDisks();
        window.ToggleSidebar();
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-folded-{theme}.png", report);
        window.ToggleSidebar();
        Settle(window);

        window.IsExiting = true;
        window.Close();
    }

    /// <summary>The question where to search, with an earlier search that can go on.</summary>
    private static void RenderDeepSearch(string folder, string theme, SnapshotReport report)
    {
        var dialog = Dialogs.DeepSearchDialog.Create(SampleFiles.OpenedDisk(), null);
        dialog.ShowEarlier(new EarlierSearch(AppClock.UtcNow.AddHours(-14), 0.38, 8_214));
        dialog.Show();
        Settle(dialog, waitLonger: true);
        dialog.ShowEarlier(new EarlierSearch(AppClock.UtcNow.AddHours(-14), 0.38, 8_214));
        Settle(dialog);
        Save(dialog, folder, $"deep-search-{theme}.png", report);
        dialog.Close();
        Settle(dialog);
    }

    private static void RenderToast(string folder, string theme, SnapshotReport report)
    {
        var toast = MatNotification.Show(T("Platten untersucht", "Disks examined"), F("{0} untersucht, {1} bekannt.", "{0} examined, {1} known.", Texts.Disks(8), Texts.Arrays(4)));
        Settle(toast);
        Save(toast, folder, $"toast-{theme}.png", report);
        toast.Close();
        Settle(toast);
    }

    /// <summary>The tray / menu bar icons at 64 px, as MatDesktop draws them (TRAY-02): the mark with the green dot – and on macOS the template image.</summary>
    private static void RenderTrayIcons(string folder, SnapshotReport report)
    {
        foreach (var (template, platform) in new[] { (false, "windows"), (true, "macos") })
        {
            var name = $"tray-icon-{platform}.png";
            using var mark = Tray.TrayIcon.Mark(template);
            File.WriteAllBytes(Path.Combine(folder, name), MatTrayIcons.Png(mark, MatState.Running, template));
            report.Written.Add(name);
        }
    }

    /// <summary>Lets the dispatcher, the layout and the render timer run; longer for the background image decoding and animations.</summary>
    private static void Settle(TopLevel topLevel, bool waitLonger = false)
    {
        for (var round = 0; round < (waitLonger ? 40 : 8); round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(waitLonger ? 40 : 15);
        }

        Dispatcher.UIThread.RunJobs();
        topLevel.UpdateLayout();
    }

    private static void Save(TopLevel topLevel, string folder, string name, SnapshotReport report)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        // "using" keeps the bitmap alive until Skia has encoded it (otherwise the finalizer may free its pixels mid-encode) and frees it right after
        using var frame = topLevel.CaptureRenderedFrame() ?? throw new InvalidOperationException($"{name}: no frame was rendered");
        frame.Save(Path.Combine(folder, name));
        report.Written.Add(name);
    }

    /// <summary>Pins clock, version and computer name and keeps policies, autostart and the treatment of new disks in memory.</summary>
    private static IDisposable Isolate()
    {
        AppClock.Pin(Moment);
        AppInfo.Pin(Version, Channel, buildNumber: 0, MachineName);
        AutostartService.UseInMemoryEntry(true);
        AccessPolicy.UsePolicyReaderForTests(_ => false);
        DiskService.ListForTests = () => SampleData.Connected;
        SafeAttachService.ReadForTests = () => new SafeAttachService.State(3, false);
        ImagingService.SpaceForTests = _ => (1_400_000_000_000, "NTFS");
        ProcessRunner.ForTests = (_, _) => new ProcessResult(0, "", "");
        Core.Reading.SmartAccess.DeclineForTests = () => true; // the window never starts the real process that asks the disks here
        return new Restore(() =>
        {
            Core.Reading.SmartAccess.DeclineForTests = null;
            ProcessRunner.ForTests = null;
            DiskService.ListForTests = null;
            Core.Models.DiskImage.ExistsForTests = null;
            ImagingService.SpaceForTests = null;
            SafeAttachService.ReadForTests = null;
            AccessPolicy.UsePolicyReaderForTests(null);
            AutostartService.UseInMemoryEntry(null);
            AppInfo.Pin(null);
            AppClock.Pin(null);
        });
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

/// <summary>What a snapshot wrote (file names) and what it left out, with the reason.</summary>
internal sealed class SnapshotReport
{
    public List<string> Written { get; } = [];

    public List<(string File, string Reason)> Skipped { get; } = [];
}

/// <summary>The pages of the setup that "ThixRescue --snapshot" draws (setup-welcome ... setup-uninstall).</summary>
internal enum SetupSnapshotPage
{
    Welcome,
    Options,
    Progress,
    Finish,
    Update,
    Uninstall,
}
