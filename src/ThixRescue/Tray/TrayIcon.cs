using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MatDesktop;
using ThixRescue.Core.Business;
using ThixRescue.Core.Infrastructure;

namespace ThixRescue.Tray;

/// <summary>
/// The icon in the notification area (Windows) or the menu bar (macOS), with MatDesktop's tray (TRAY-01 … TRAY-04): the menu in the order of
/// every Mat tray – "ThixRescue 1.0.0", the state in words, "ThixRescue öffnen", ThixRescue's own items (a running examination with "Abbrechen", Platten,
/// Verbünde), "Einstellungen …", "Log-Ordner öffnen", "Update installieren …" while one waits, "Beenden". The state is the dot of the icon: ready green, an
/// examination running amber.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly App _app;
    private readonly MatTrayMenu _menu;
    private readonly MatTray _tray;
    private bool _updateAvailable;
    private int _refreshPosted;
    private int _lastPercent = -1;

    public TrayIcon(App app)
    {
        _app = app;
        _menu = new MatTrayMenu(AppInfo.ProductName, AppInfo.Version, () => _ = _app.RequestExitAsync())
        {
            Open = () => _app.ShowMainWindow(),
            Settings = () => _app.ShowMainWindow(window => window.ShowSettings()),
            LogFolder = () => Ui.OpenExternal(AppPaths.LogDirectory),
        };
        Update();
        _tray = new MatTray(app, _menu, Mark());
        _tray.MenuOpening += (_, _) => Update();
        DiskService.Changed += OnChanged;
        ExaminationService.Started += OnChanged;
        ExaminationService.Finished += OnFinished;
        ExaminationService.ProgressChanged += OnProgress;
        ImagingService.Changed += OnChanged;
        ImagingService.ProgressChanged += OnImaging;
        RescueService.Changed += OnChanged;
        RescueService.ProgressChanged += OnSaving;
        SearchService.Changed += OnChanged;
    }

    /// <summary>The model of the menu (MatTray builds the menu from it).</summary>
    public MatTrayMenu Menu => _menu;

    /// <summary>The state of the tray: a running examination waits (amber), else ready.</summary>
    public static MatState State => ExaminationService.IsBusy || ImagingService.IsBusy || RescueService.IsBusy || SearchService.IsBusy ? MatState.Waiting : MatState.Running;

    /// <summary>The mark the tray icons are drawn from: the logo on Windows, the template image (black on transparent) on macOS.</summary>
    public static Bitmap Mark(bool? template = null) =>
        new(AssetLoader.Open(new Uri((template ?? OperatingSystem.IsMacOS()) ? "avares://ThixRescue/Assets/tray-macos.png" : "avares://ThixRescue/Assets/logo-64.png")));

    public void SetUpdateAvailable(bool available)
    {
        _updateAvailable = available;
        Refresh();
    }

    /// <summary>A notification of ThixRescue's own (TRAY-04: the examination ended, also with the window closed); a click opens the window.</summary>
    public void ShowNotification(string title, string text, bool isWarning = false, Action<MainWindow>? navigate = null) =>
        MatNotification.Show(title, text, isWarning, () => _app.ShowMainWindow(navigate));

    public void Dispose()
    {
        DiskService.Changed -= OnChanged;
        ExaminationService.Started -= OnChanged;
        ExaminationService.Finished -= OnFinished;
        ExaminationService.ProgressChanged -= OnProgress;
        ImagingService.Changed -= OnChanged;
        ImagingService.ProgressChanged -= OnImaging;
        RescueService.Changed -= OnChanged;
        RescueService.ProgressChanged -= OnSaving;
        SearchService.Changed -= OnChanged;
        _tray.Dispose();
    }

    private void OnChanged(object? sender, EventArgs e) => PostRefresh();

    private void OnFinished(object? sender, ExaminationResult result)
    {
        _lastPercent = -1;
        PostRefresh();
    }

    private void OnProgress(object? sender, ExaminationProgress progress) => ShowPercent((int)(progress.Fraction * 100));

    private void OnImaging(object? sender, ImagingJob job) => ShowPercent((int)((job.Progress?.Fraction ?? 0) * 100));

    private void OnSaving(object? sender, CopyJob job) => ShowPercent((int)((job.Progress?.Fraction ?? 0) * 100));

    /// <summary>The progress changes the tooltip only every whole percent.</summary>
    private void ShowPercent(int percent)
    {
        if (percent != _lastPercent)
        {
            _lastPercent = percent;
            PostRefresh();
        }
    }

    /// <summary>Something changed (any thread): the menu and the icon follow, once for many changes in a row.</summary>
    private void PostRefresh()
    {
        if (Interlocked.Exchange(ref _refreshPosted, 1) == 1)
        {
            return;
        }

        Ui.Post(() =>
        {
            Interlocked.Exchange(ref _refreshPosted, 0);
            Refresh();
        });
    }

    private void Refresh()
    {
        Update();
        _tray.Refresh();
    }

    /// <summary>The model: the state, ThixRescue's own items and whether an update waits.</summary>
    private void Update()
    {
        _menu.State = State;
        var progress = ExaminationService.LastProgress;
        var connected = DiskService.Connected.Count;
        _menu.TooltipText = progress is not null ? $"{Controls.ExaminationPanel.Describe(progress)}: {progress.Fraction:P0}"
            : RescueService.Job is { } copy ? F("Dateien speichern: {0:P0}", "Saving files: {0:P0}", copy.Progress?.Fraction ?? 0)
            : ImagingService.Jobs is { Count: > 0 } jobs ? F("{0} Images: {1:P0}", "{0} images: {1:P0}", jobs.Count, jobs.Average(job => job.Progress?.Fraction ?? 0))
            : connected == 0 ? T("Bereit, keine Platte angeschlossen", "Ready, no disk connected") : F("Bereit, {0} angeschlossen", "Ready, {0} connected", Texts.Disks(connected));
        _menu.InstallUpdate = _updateAvailable ? () => _app.ShowMainWindow(window => window.ShowSettings(Pages.SettingsPage.UpdatesTab)) : null;
        _menu.ClearOwn();
        if (progress is not null)
        {
            _menu.AddOwn(T("Untersuchen abbrechen", "Cancel the examination"), ExaminationService.Cancel);
            _menu.AddOwnSeparator();
        }

        _menu.AddOwn(T("Platten", "Disks"), () => _app.ShowMainWindow(window => window.ShowDisks()));
        _menu.AddOwn(T("Verbünde", "Arrays"), () => _app.ShowMainWindow(window => window.ShowArrays()));
        _menu.AddOwn(T("Retten", "Rescue"), () => _app.ShowMainWindow(window => window.ShowRescue()));
        _menu.AddOwn(T("Sichern", "Back up"), () => _app.ShowMainWindow(window => window.ShowImages()));
    }
}
