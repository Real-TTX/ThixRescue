using Avalonia;
using Avalonia.Controls;
using MatDesktop;

namespace ThixRescue;

internal static class Program
{
    /// <summary>
    /// One program for everything (App decides): the application, the elevated reader of the disks and - on Windows - its setup.
    /// The application ends through "Beenden" (tray / menu bar) – when its window closes only with "Anwendung ins Tray minimieren" off
    /// (TrayBehavior).
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        args = MatDesktop.MatRestart.WaitForPrevious(args);

        // The elevated helpers (started by the app with administrator rights): no window, no data folder. The reader answers until the app ends; it cannot write.
        // The writer of partition tables makes one change and ends. The one for SMART values asks disks behind docks and controllers, with commands that only read.
        if (args is [ThixRescue.Core.Reading.ReaderHost.Argument, var pipe])
        {
            return ThixRescue.Core.Reading.ReaderHost.Run(pipe);
        }

        if (args is [ThixRescue.Core.Reading.SmartHost.Argument, var smartPipe])
        {
            return ThixRescue.Core.Reading.SmartHost.Run(smartPipe);
        }

        if (args is [ThixRescue.Core.Reading.TableWriterHost.Argument, var tablePipe])
        {
            return ThixRescue.Core.Reading.TableWriterHost.Run(tablePipe);
        }

        if (args is [ThixRescue.Core.Business.GuardService.Argument, .. var guarded] && OperatingSystem.IsWindows())
        {
            return ThixRescue.Core.Business.GuardService.RunElevated(guarded);
        }

        if (args is [ThixRescue.Core.Business.SafeAttachService.Argument, var policy, var automount] && OperatingSystem.IsWindows())
        {
            return ThixRescue.Core.Business.SafeAttachService.RunElevated(policy, automount);
        }

        // First of all: no error ends ThixRescue without a report (and on Windows a message box).
        var isSnapshot = args.Contains(Snapshot.Argument);
        ThixRescue.Core.Infrastructure.ProblemReports.Install(showMessageBox: !args.Contains(SelfTest.Argument) && !isSnapshot);

        // The self test and the snapshots work in a fresh folder of their own (before anything reads the data folder).
        if (args.Contains(SelfTest.Argument) || isSnapshot)
        {
            Environment.SetEnvironmentVariable(ThixRescue.Core.Infrastructure.AppPaths.DataDirectoryVariable,
                Path.Combine(Path.GetTempPath(), isSnapshot ? "thixrescue-snapshot" : "thixrescue-self-test", Guid.NewGuid().ToString("N")));
        }

        // The snapshots draw the windows headless: no screen, no tray, no shortcut, no single-instance check.
        if (isSnapshot)
        {
            return Snapshot.Run(args);
        }

        // A Mac opens no window while its display sleeps (Avalonia cannot start): the start waits until somebody wakes it.
        MatDesktop.MatDisplay.WaitUntilOn(args);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>Also used by the XAML previewer.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .UseMatFonts()
            // "Anwendung ins Tray minimieren" on: it starts in the menu bar only, the Dock shows it while its window is open (TrayBehavior);
            // off: an ordinary app in the Dock.
            // macOS: DisableDefaultApplicationMenuItems leaves out Avalonia's English items of the menu of the program, MatAppMenu gives it its own in German
            // (ausblenden, beenden …); not UseMatAppMenu(): Avalonia keeps only the last options of a type
            .With(new MacOSPlatformOptions { ShowInDock = !ThixRescue.Core.Business.SettingsService.Get().MinimizeToTray, DisableDefaultApplicationMenuItems = true })
            .With(new Win32PlatformOptions { OverlayPopups = true })
            .LogToTrace();
}
