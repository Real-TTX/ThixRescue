using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using MatDesktop;
using ThixRescue.Core.Business;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using TrayIcon = ThixRescue.Tray.TrayIcon;

namespace ThixRescue;

/// <summary>
/// Start-up and end of ThixRescue.
///  - Windows: the published ThixRescue.exe is also its setup (RunSetupIfRequested).
///  - The look is MatDesktop's theme with ThixRescue's accent (DESK-02).
///  - One instance per user and data folder (MatSingleInstance, DESK-05): a second start opens the window of the first one.
///  - "--autostart" (sign-in) and "--tray" (after an update) start hidden in the tray / menu bar – only with "Anwendung ins Tray minimieren"
///    (TrayBehavior), else the window shows. After an update asked for in the window (or with the window open) the window shows again
///    (UpdateService.TakeShowWindowAfterUpdate).
///  - "Anwendung ins Tray minimieren" off: no tray icon, closing the window ends ThixRescue like "Beenden" (MainWindow.ExitRequested).
/// </summary>
public partial class App : Application
{
    public const string TrayArgument = "--tray";

    /// <summary>ThixRescue's accent (IDENT-01, the colour of its icon, Matthix.Apps docs/ICONS.md): MatDesktop derives every accent token of light and dark from it.</summary>
    public const string Accent = "#15803D";

    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private MatSingleInstance? _instance;
    private TrayIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private bool _isExiting;

    /// <summary>The program file; the autostart entry points to it.</summary>
    public static string ExecutablePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ThixRescue");

    public static App Instance => (App)Current!;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // German or English (the system, or the setting Language): MatDesktop's texts, the windows and the core library follow this one choice.
        ApplyLanguage(LanguageForTests ?? SettingsService.Get().Language);
        // the icon of every window (MatWindow.DefaultIcon): the main window, the dialogs, the setup
        MatTheme.Install(this, new MatThemeOptions(Accent) { Icon = Ui.AppIcon });
        // the menu of the program on macOS (instead of "About Avalonia"): Über ThixRescue = the About page, Einstellungen … = the settings page, ThixRescue beenden = the tray's Beenden
        MatAppMenu.Install(this, "ThixRescue",
            about: () => ShowMainWindow(window => window.ShowAbout()),
            settings: () => ShowMainWindow(window => window.ShowSettings()),
            quit: () => _ = RequestExitAsync());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        _desktop = desktop;
        var args = desktop.Args ?? [];

        var selfTest = Array.IndexOf(args, SelfTest.Argument);
        if (selfTest >= 0)
        {
            var report = selfTest + 1 < args.Length ? args[selfTest + 1] : Path.Combine(AppPaths.DataDirectory, "self-test.txt");
            Dispatcher.UIThread.Post(async () => EndProcess(await SelfTest.RunAsync(report)));
            return;
        }

        if (RunSetupIfRequested(args))
        {
            return;
        }

        if (!TakeSingleInstance())
        {
            EndProcess(0);
            return;
        }

        Start(args);
    }

    /// <summary>The main window (null during setup).</summary>
    public MainWindow? MainWindow => _mainWindow;

    /// <summary>The main window is on the screen (not only in the tray).</summary>
    public bool IsMainWindowShown => _mainWindow is { IsVisible: true };

    /// <summary>
    /// Ends the process through the main loop. Shutting down straight from OnFrameworkInitializationCompleted (update,
    /// quiet uninstall, second instance) throws "Dispatcher shut down" because the loop has not started yet.
    /// </summary>
    private void EndProcess(int exitCode) => Dispatcher.UIThread.Post(() => _desktop?.Shutdown(exitCode));

    private void Start(string[] args)
    {
        Dispatcher.UIThread.UnhandledException += OnUnhandledException;
        ReleaseAtExitOf(_desktop!);
        UiWatchdog.Start();
        Log.Info($"ThixRescue {AppInfo.Version} starting on {UpdateService.PlatformKey} ({string.Join(' ', args)})");

        ApplyTheme(SettingsService.Get().Theme);
        SettingsService.Changed += (_, settings) => Ui.Post(() => ApplyTheme(settings.Theme));

        _mainWindow = new MainWindow();
        _mainWindow.ExitRequested += (_, _) => Dispatcher.UIThread.Post(() => _ = RequestExitAsync());
        _trayIcon = new TrayIcon(this);
        // "Anwendung ins Tray minimieren": the icon only while it is on (Einstellungen › Allgemein changes it at once)
        TrayBehavior.ApplyTrayIcon();
        SettingsService.Changed += (_, _) => Ui.Post(TrayBehavior.ApplyTrayIcon);

        DiskService.Start();
        SmartService.Start();
        _ = Task.Run(MountService.CleanUp);
        ExaminationService.Finished += OnExamined;
        ImagingService.Finished += OnImaged;
        RescueService.Finished += OnSaved;

        // After an update asked for in the window (or with the window open) the window comes back, even though the restart says "--tray".
        // Without the tray a start in the background would leave nothing to see: then the window shows.
        var startHidden = (args.Contains(TrayArgument) || args.Contains(AutostartService.StartupArgument)) && !UpdateService.TakeShowWindowAfterUpdate()
                          && TrayBehavior.MinimizeToTray;
        if (!startHidden)
        {
            _mainWindow.ShowFromTray();
        }

        // Crashed or hung last time: say so, with the report.
        Dispatcher.UIThread.Post(() => Dialogs.ProblemReportDialog.ShowUnseen(), DispatcherPriority.Background);

        // macOS: opening the app again (Finder, Spotlight, Dock) shows the window.
        if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
        {
            activatable.Activated += (_, activation) =>
            {
                if (activation.Kind == ActivationKind.Reopen)
                {
                    ShowMainWindow();
                }
            };
        }

        UpdateCoordinator.Checked += (_, result) =>
        {
            _trayIcon?.SetUpdateAvailable(result.IsUpdateAvailable);
            if (result is { IsUpdateAvailable: true, Manifest: { } manifest } && (!SettingsService.Get().InstallUpdatesAutomatically || !UpdateService.MayInstallAutomatically(manifest)))
            {
                _trayIcon?.ShowNotification(T("Update verfügbar", "Update available"), F("ThixRescue {0} kann installiert werden (Einstellungen › Updates).", "ThixRescue {0} can be installed (Settings › Updates).", manifest.Version));
            }
        };
        UpdateCoordinator.Start();
    }

    /// <summary>
    /// The examination ended (TRAY-04): a notification when the window is not in front – a pile of disks takes some minutes. In front, the page shows the
    /// result itself.
    /// </summary>
    private void OnExamined(object? sender, ExaminationResult result) => Ui.Post(() =>
    {
        if (!SettingsService.Get().NotifyWhenDone || result.IsCancelled || _mainWindow is { IsVisible: true, IsActive: true })
        {
            return;
        }

        var text = F("{0} untersucht, {1} bekannt.", "{0} examined, {1} known.", Texts.Disks(result.Examined.Count), Texts.Arrays(ArrayService.List().Count));
        _trayIcon?.ShowNotification(T("Platten untersucht", "Disks examined"), result.Failed.Count == 0 ? text
            : F("{0} {1} nicht lesbar.", "{0} {1} not readable.", text, Texts.Disks(result.Failed.Count)), isWarning: result.Failed.Count > 0, navigate: window => window.ShowArrays());
    });

    /// <summary>An image is done, stopped by itself or was compared: hours later nobody sits in front of the window.</summary>
    private void OnImaged(object? sender, ImagingOutcome outcome) => Ui.Post(() =>
    {
        if (!SettingsService.Get().NotifyWhenDone || outcome.IsStopped || _mainWindow is { IsVisible: true, IsActive: true })
        {
            return;
        }

        var title = outcome.Problem is null ? outcome.IsComparison ? T("Image geprüft", "Image checked") : T("Image fertig", "Image finished") : T("Image braucht dich", "Image needs you");
        _trayIcon?.ShowNotification(title, $"{outcome.Image.Model}: {outcome.Problem ?? Texts.ImageState(outcome.Image).Text}", isWarning: outcome.Problem is not null, navigate: window => window.ShowImages());
    });

    /// <summary>The files are saved (or it ended early).</summary>
    private void OnSaved(object? sender, CopyOutcome outcome) => Ui.Post(() =>
    {
        if (!SettingsService.Get().NotifyWhenDone || outcome.IsStopped || _mainWindow is { IsVisible: true, IsActive: true })
        {
            return;
        }

        var (text, isGood) = Texts.Outcome(outcome);
        _trayIcon?.ShowNotification(outcome.Problem is null ? T("Dateien gespeichert", "Files saved") : T("Speichern braucht dich", "Saving needs you"), text, isWarning: !isGood, navigate: window => window.ShowRescue());
    });

    /// <summary>
    /// "Beenden" from the tray or the menu – and closing the window with "Anwendung ins Tray minimieren" off. A running examination just ends: it only reads,
    /// and the disks that are done are kept. While an image is made it asks first; ending pauses the image.
    /// </summary>
    public async Task RequestExitAsync()
    {
        if (ImagingService.Jobs.FirstOrDefault(job => !job.IsComparison) is { } job
            && !await Dialogs.ConfirmDialog.AskAsync(_mainWindow is { IsVisible: true } ? _mainWindow : null, T("Image anhalten und beenden?", "Pause the image and quit?"),
                F("Das Image von „{0}“ ist noch nicht fertig. Beenden hält es an, du kannst es später fortsetzen.", "The image of “{0}” is not finished yet. Quitting pauses it, you can continue it later.", job.Image.Model),
                T("Anhalten und beenden", "Pause and quit")))
        {
            return;
        }

        if (RescueService.IsBusy
            && !await Dialogs.ConfirmDialog.AskAsync(_mainWindow is { IsVisible: true } ? _mainWindow : null, T("Speichern abbrechen und beenden?", "Cancel saving and quit?"),
                T("Es werden noch Dateien gespeichert. Speicherst du sie später noch einmal in denselben Ordner, geht es dort weiter.", "Files are still being saved. When you save them to the same folder again later, it goes on there."),
                T("Abbrechen und beenden", "Cancel and quit")))
        {
            return;
        }

        ExitApplication();
    }

    /// <summary>A notification of ThixRescue (a click opens the window).</summary>
    public void Notify(string title, string text, bool isWarning = false, Action<MainWindow>? navigate = null) =>
        _trayIcon?.ShowNotification(title, text, isWarning, navigate);

    /// <summary>Opens the main window (tray, second start, Dock) and optionally navigates.</summary>
    public void ShowMainWindow(Action<MainWindow>? navigate = null)
    {
        if (_mainWindow is null || _isExiting)
        {
            return;
        }

        _mainWindow.ShowFromTray();
        navigate?.Invoke(_mainWindow);
    }

    /// <summary>The setting "Erscheinungsbild": Wie das System, Hell, Dunkel (DESK-02).</summary>
    public static void ApplyTheme(ThemeChoice theme) => MatTheme.SetAppearance(theme switch
    {
        ThemeChoice.Light => MatAppearance.Light,
        ThemeChoice.Dark => MatAppearance.Dark,
        _ => MatAppearance.System,
    });

    /// <summary>The language the tests run in, whatever the system and the settings say (set before the test app starts; else an English runner of CI starts the app in English).</summary>
    internal static string? LanguageForTests { get; set; }

    /// <summary>Sets the language of the process (null = the system); at the start, and in the tests and the snapshots.</summary>
    public static string ApplyLanguage(string? setting) => MatLanguage.Apply(setting);

    /// <summary>"Jetzt neu starten" of the setting Language: a new process waits for this one, which ends as Beenden does.</summary>
    public void Restart()
    {
        if (MatRestart.Start())
        {
            ExitApplication();
        }
    }

    /// <summary>
    /// Ends the application (<paramref name="forUpdate"/>: the update of the window or the automatic one, the setup that asks a running
    /// ThixRescue to end). The elevated reader sees the pipe close and ends, too.
    /// </summary>
    public void ExitApplication(bool forUpdate = false)
    {
        if (_isExiting)
        {
            return;
        }

        Release(forUpdate);
        _desktop?.Shutdown(0);
    }

    /// <summary>Logging off, a restart of the computer and "Beenden" in the Dock end ThixRescue without <see cref="ExitApplication"/>: what it holds goes there too.</summary>
    internal void ReleaseAtExitOf(IControlledApplicationLifetime lifetime) => lifetime.Exit += (_, _) => Release();

    private void Release(bool forUpdate = false)
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        UiWatchdog.Stop();
        Log.Info(forUpdate ? "ThixRescue exiting for an update" : "ThixRescue exiting");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        void Step(string name, Action action)
        {
            var started = watch.ElapsedMilliseconds;
            action();
            if (watch.ElapsedMilliseconds - started > 300)
            {
                Log.Warning($"Exit step {name} took {watch.ElapsedMilliseconds - started} ms");
            }
        }

        ExaminationService.Cancel();
        Step("images", () => ImagingService.StopAll(TimeSpan.FromSeconds(8)));
        Step("files", () => RescueService.Close(TimeSpan.FromSeconds(8)));
        Step("health", SmartService.Stop);
        Step("disks", DiskService.Stop);
        Step("mounting", SafeAttachService.Stop);
        Step("reader", Core.Reading.DiskAccess.Close);
        Step("SMART reader", Core.Reading.SmartAccess.Close);
        Step("tray icon", () => _trayIcon?.Dispose());
        if (_mainWindow is not null)
        {
            _mainWindow.IsExiting = true;
            Step("main window", _mainWindow.Close);
        }

        Step("database", RescueStore.Close);
        _instance?.Dispose();
        Log.Info($"ThixRescue ended after {watch.ElapsedMilliseconds} ms");
    }

    /// <summary>
    /// The command line of SETUP-05 with the install options of SETUP-08 (InstallerOptions; a wrong value: exit code 2).
    /// Windows: the published ThixRescue.exe is its own setup (InstallService):
    ///  - "--uninstall" (from "Installierte Apps"): the uninstall assistant, or silently with "--quiet".
    ///  - "--quiet [options]" (MatLauncher, ThixInstall, an administrator): installs without a window; "--start" starts it in the tray.
    ///  - "--update [options]" (downloaded by the update check): installs itself silently and starts the installed ThixRescue in the tray.
    ///  - started anywhere else than the program folder (e.g. from Downloads): the setup assistant.
    /// Both systems: "--configure [options]" applies the options to the installed ThixRescue and ends (macOS: MatLauncher calls
    /// it after it copied the bundle). A development build (not single-file) runs as the application otherwise.
    /// </summary>
    private bool RunSetupIfRequested(string[] args)
    {
        SetupRequest request;
        try
        {
            request = InstallerOptions.Parse(args);
        }
        catch (BusinessException exception)
        {
            Log.Warning($"Setup arguments refused: {exception.Message}");
            Console.Error.WriteLine(exception.Message);
            EndProcess(2);
            return true;
        }

        if (request.Action == SetupAction.Configure)
        {
            var executable = OperatingSystem.IsWindows() && File.Exists(InstallService.InstalledExecutable) ? InstallService.InstalledExecutable : ExecutablePath;
            InstallerOptions.Apply(request.Choices, executable, Log.Info);
            EndProcess(0);
            return true;
        }

        return OperatingSystem.IsWindows() && RunWindowsSetup(request);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private bool RunWindowsSetup(SetupRequest request)
    {
        if (request.Action == SetupAction.Uninstall)
        {
            if (request.Quiet)
            {
                if (InstallService.Uninstall(deleteUserData: false, Log.Info))
                {
                    InstallService.ScheduleProgramFolderRemoval();
                }

                EndProcess(0);
                return true;
            }

            Setup.ThixRescueSetup.Run(isUninstall: true, removeProgramFolder =>
            {
                if (removeProgramFolder)
                {
                    InstallService.ScheduleProgramFolderRemoval();
                }

                EndProcess(0);
            });
            return true;
        }

        if (request.Action is SetupAction.Install or SetupAction.Update)
        {
            var exitCode = 0;
            try
            {
                InstallService.Install(ExecutablePath, request.Choices, Log.Info);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
                                                  or System.Runtime.InteropServices.COMException or System.Security.SecurityException)
            {
                Log.Error(request.Action == SetupAction.Update ? "Update failed" : "Quiet install failed", exception);
                Console.Error.WriteLine(exception.Message);
                exitCode = 1;
            }

            // an update starts ThixRescue again in the tray; a quiet install only with "--start"
            if ((request.Action == SetupAction.Update || request.Start) && File.Exists(InstallService.InstalledExecutable))
            {
                InstallService.StartInstalled(TrayArgument);
            }

            EndProcess(exitCode);
            return true;
        }

#if SINGLE_FILE
        const bool isPublishedBuild = true;
#else
        const bool isPublishedBuild = false;
#endif
        if (isPublishedBuild && !InstallService.IsInstalledExecutable(ExecutablePath))
        {
            Setup.ThixRescueSetup.Run(isUninstall: false, _ => EndProcess(0));
            return true;
        }

        return false;
    }

    /// <summary>
    /// One instance per user and data folder (MatSingleInstance, DESK-05: a named mutex and a pipe, on macOS a lock file
    /// and a socket): a second start hands its arguments to the first one, which shows its window, and ends. A development
    /// run with its own THIXRESCUE_DATA_DIR does not meet the installed one. On Windows the setup may also ask the running
    /// instance to end (ListenForExitSignal).
    /// </summary>
    private bool TakeSingleInstance()
    {
        _instance = new MatSingleInstance(AppInfo.ProductName, AppPaths.HasOverride ? AppPaths.DataDirectory : null);
        _instance.SecondStart += (_, _) => Ui.Post(() => ShowMainWindow());
        if (!_instance.TryClaim(_desktop?.Args ?? []))
        {
            Log.Info("ThixRescue runs already: its window was asked to show");
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            ListenForExitSignal();
        }

        return true;
    }

    /// <summary>
    /// The setup asks a running ThixRescue to end (install, update, uninstall); an update starts ThixRescue again afterwards.

    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void ListenForExitSignal()
    {
        if (AppPaths.HasOverride)
        {
            return; // a development run with its own data folder is none of the setup's business
        }

        var exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstallService.ExitSignalName);
        var listener = new Thread(() =>
        {
            exitSignal.WaitOne();
            Ui.Post(() =>
            {
                Log.Info("Setup asked ThixRescue to end");
                ExitApplication(forUpdate: true);
            });
        })
        {
            IsBackground = true,
            Name = "ThixRescue exit signal listener",
        };
        listener.Start();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unhandled error", e.Exception);
        e.Handled = true;
        if (e.Exception is BusinessException business)
        {
            _trayIcon?.ShowNotification("ThixRescue", business.Message, isWarning: true);
            return;
        }

        _trayIcon?.ShowNotification(T("Unerwarteter Fehler", "Unexpected error"), F("{0} – Details im Protokoll ({1}).", "{0} – details in the log ({1}).", e.Exception.Message, AppPaths.LogDirectory), isWarning: true);
    }
}
