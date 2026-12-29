using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MatDesktop;
using ThixRescue.Core.Business;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Platform;
using ThixRescue.Pages;

namespace ThixRescue;

/// <summary>
/// The main window: Platten (with the details of a disk), Verbünde (with the details of an array and the labels), Retten (the files), Sichern (the images), Bericht, the settings and About in one window
/// (DESK-03/04). The middle of the title bar shows the running examination, image or copy with its progress, or the disks connected. With "Anwendung ins Tray minimieren"
/// (TrayBehavior) closing the window only hides it; without it closing ends ThixRescue like "Beenden". Keys: Ctrl/Cmd+1 … 5 the sections, +, settings,
/// +B fold the menu, F5 refresh.
/// </summary>
public partial class MainWindow : MatWindow
{
    private readonly Lazy<DisksPage> _disks = new(() => new DisksPage());
    private readonly Lazy<ArraysPage> _arrays = new(() => new ArraysPage());
    private readonly Lazy<RescuePage> _rescue = new(() => new RescuePage());
    private readonly Lazy<ImagesPage> _images = new(() => new ImagesPage());
    private readonly Lazy<ReportPage> _report = new(() => new ReportPage());
    private readonly Lazy<SettingsPage> _settings = new(() => new SettingsPage());
    private readonly Lazy<AboutPage> _about = new(() => new AboutPage());
    private readonly MatNavItem _navDisks;
    private readonly MatNavItem _navArrays;
    private readonly MatNavItem _navRescue;
    private readonly MatNavItem _navImages;
    private readonly MatNavItem _navReport;
    private readonly MatNavItem _navSettings;

    public MainWindow()
    {
        InitializeComponent();
        UseOwnTitleBar();
        var settings = SettingsService.Get();
        var defaults = new AppSettings();
        RestorePlacement(
            new MatWindowPlacement(settings.WindowX, settings.WindowY, settings.WindowWidth, settings.WindowHeight, MatWindowPlacement.ParseMode(settings.WindowMode)),
            new Size(defaults.WindowWidth, defaults.WindowHeight));

        TitleBar.Logo = Ui.Logo;
        TitleBar.CloseRequested += (_, e) =>
        {
            e.Handled = true;
            CloseToTrayOrExit();
        };

        var command = Ui.CommandKey.Name;
        _navDisks = new MatNavItem("hard-drive", T("Platten", "Disks"), $"{command}+1");
        _navArrays = new MatNavItem("layers", T("Verbünde", "Arrays"), $"{command}+2");
        _navRescue = new MatNavItem("folder-open", T("Retten", "Rescue"), $"{command}+3");
        _navImages = new MatNavItem("archive", T("Sichern", "Back up"), $"{command}+4");
        _navReport = new MatNavItem("clipboard", T("Bericht", "Report"), $"{command}+5");
        _navSettings = new MatNavItem("settings", T("Einstellungen", "Settings"), $"{command}+,");
        Sidebar.Items.AddRange([_navDisks, _navArrays, _navRescue, _navImages, _navReport]);
        Sidebar.Settings = _navSettings;
        Sidebar.Version = AppInfo.Version;
        Sidebar.Channel = AppInfo.Channel;
        Sidebar.TitleBar = TitleBar;
        Sidebar.IsFolded = settings.IsSidebarCollapsed;
        Sidebar.FoldShortcut = $"{command}+B";
        Sidebar.ItemInvoked += (_, item) => OnNavInvoked(item);
        Sidebar.AboutRequested += (_, _) => ShowAbout();
        Sidebar.UpdateRequested += (_, _) => ShowAbout();
        Sidebar.FoldChanged += (_, folded) =>
        {
            SettingsService.Remember(current => current with { IsSidebarCollapsed = folded });
            ApplySidebar();
        };
        StatusButton.Click += (_, _) =>
        {
            if (!ExaminationService.IsBusy && (RescueService.IsBusy || SearchService.IsBusy))
            {
                ShowRescue();
            }
            else if (!ExaminationService.IsBusy && ImagingService.IsBusy)
            {
                ShowImages();
            }
            else
            {
                ShowDisks();
            }
        };
        PlacementChanged += (_, placement) => SettingsService.Remember(current => current with
        {
            WindowX = placement.X,
            WindowY = placement.Y,
            WindowWidth = placement.Width,
            WindowHeight = placement.Height,
            WindowMode = placement.Mode.ToString(),
        });

        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, _) => LastActivity = DateTime.UtcNow, RoutingStrategies.Tunnel, handledEventsToo: true);
        UpdateCoordinator.Checked += (_, _) => Ui.Post(ApplySidebar);
        DiskService.Changed += (_, _) => Ui.Post(RefreshStatus);
        ExaminationService.Started += (_, _) => Ui.Post(RefreshStatus);
        ExaminationService.ProgressChanged += (_, _) => Ui.Post(RefreshStatus);
        ExaminationService.Finished += (_, _) => Ui.Post(RefreshStatus);
        ImagingService.Changed += (_, _) => Ui.Post(RefreshStatus);
        ImagingService.ProgressChanged += (_, _) => Ui.Post(RefreshStatus);
        RescueService.Changed += (_, _) => Ui.Post(RefreshStatus);
        RescueService.ProgressChanged += (_, _) => Ui.Post(RefreshStatus);
        SearchService.Changed += (_, _) => Ui.Post(RefreshStatus);
        SearchService.ProgressChanged += (_, _) => Ui.Post(RefreshStatus);
        ApplySidebar();
        RefreshStatus();
        ShowDisks();

        // the person sees the window: from now on a disk that keeps something back is asked directly (never out of the tray at the start of Windows)
        Opened += (_, _) => SmartService.AskWithRights();
    }

    /// <summary>Set by App when the application ends: then the window really closes.</summary>
    public bool IsExiting { get; set; }

    /// <summary>When the window was last typed or clicked in (a full auto update waits while it is in use).</summary>
    public DateTime LastActivity { get; private set; } = DateTime.MinValue;

    public bool IsSidebarCollapsed => Sidebar.IsFolded;

    public Button SidebarToggle => Sidebar.FoldButton;

    /// <summary>The version at the foot of the menu (<c>Version 1.0.0 · release</c>, SETUP-07): it opens About.</summary>
    public Button VersionButton => Sidebar.VersionButton;

    /// <summary>The words in the middle of the title bar (tests).</summary>
    public string StatusLine => StatusText.Text ?? "";

    public DisksPage DisksPage => _disks.Value;

    public ArraysPage ArraysPage => _arrays.Value;

    public RescuePage RescuePage => _rescue.Value;

    public ImagesPage ImagesPage => _images.Value;

    public SettingsPage SettingsPage => _settings.Value;

    public object? CurrentPage => PageHost.Content;

    public void ToggleSidebar() => Sidebar.IsFolded = !Sidebar.IsFolded;

    /// <summary>Tray, second start, Dock: show the window in front.</summary>
    public void ShowFromTray()
    {
        var wasHidden = !IsVisible;
        TrayBehavior.ApplyDock(windowShown: true);
        Show();
        if (wasHidden && PageHost.Content is IRescuePage page)
        {
            page.Refresh();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        WindowActivation.BringToFront(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
    }

    public void ShowDisks() => Select(_navDisks, _disks.Value);

    public void ShowDisk(Guid id) => Select(_navDisks, new DiskPage(id));

    /// <summary>A disk that is connected; it need not be examined yet.</summary>
    public void ShowDisk(DiskDevice device) => Select(_navDisks, new DiskPage(device));

    public void ShowArrays() => Select(_navArrays, _arrays.Value);

    /// <summary>The details of an array, on the tab with its build when asked for.</summary>
    public void ShowArray(string letter, bool showBuild = false)
    {
        var page = new ArrayPage(letter);
        Select(_navArrays, page);
        if (showBuild)
        {
            page.ShowBuild();
        }
    }

    /// <summary>The files; of an array (its letter) or a disk (its key) when given.</summary>
    public void ShowRescue(string? key = null)
    {
        Select(_navRescue, _rescue.Value);
        if (key is not null)
        {
            _ = _rescue.Value.OpenAsync(key);
        }
    }

    /// <summary>The images; the form of a new one for a disk when given.</summary>
    public void ShowImages(string? deviceId = null)
    {
        Select(_navImages, _images.Value);
        if (deviceId is not null)
        {
            _images.Value.ShowNew(deviceId);
        }
    }

    public void ShowReport() => Select(_navReport, _report.Value);

    /// <summary>The labels of all disks, or of one array.</summary>
    public void ShowLabels(string? letter = null) => Select(_navArrays, new LabelsPage(letter));

    public void ShowSettings(string? tab = null)
    {
        Select(_navSettings, _settings.Value);
        if (tab is not null)
        {
            _settings.Value.SelectTab(tab);
        }
    }

    public void ShowAbout()
    {
        Sidebar.Select(null);
        PageHost.Content = _about.Value;
    }

    /// <summary>The person closes the window. Not so when ThixRescue ends, and when the system logs off or restarts: a window that stays open would refuse that for the whole computer.</summary>
    internal static bool HidesInsteadOfClosing(WindowCloseReason reason, bool isExiting) =>
        !isExiting && reason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown);

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // The X (and Alt+F4) only hides: ThixRescue keeps running in the tray / menu bar – unless "Anwendung ins Tray minimieren" is off: then
        // it ends.
        if (HidesInsteadOfClosing(e.CloseReason, IsExiting))
        {
            e.Cancel = true;
            CloseToTrayOrExit();
        }

        base.OnClosing(e);
    }

    /// <summary>
    /// Raised when closing the window should end ThixRescue ("Anwendung ins Tray minimieren" is off); App ends it like "Beenden" (asking while a
    /// job runs). Tests listen here instead of ending the test host.
    /// </summary>
    public event EventHandler? ExitRequested;

    /// <summary>The X, Alt+F4 and Cmd+W: into the tray when "Anwendung ins Tray minimieren" is on (macOS: out of the Dock as well), else ThixRescue ends.</summary>
    public void CloseToTrayOrExit()
    {
        if (!TrayBehavior.MinimizeToTray)
        {
            ExitRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        Hide();
        TrayBehavior.ApplyDock(windowShown: false);
    }

    private void Select(MatNavItem item, Control page)
    {
        Sidebar.Select(item);
        PageHost.Content = page;
        if (page is IRescuePage rescuePage)
        {
            rescuePage.Refresh();
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        LastActivity = DateTime.UtcNow;
        if (e.Key == Key.F5 && PageHost.Content is IRescuePage page)
        {
            e.Handled = true;
            page.Refresh();
            return;
        }

        if (!e.KeyModifiers.HasFlag(Ui.CommandKey.Modifier))
        {
            return;
        }

        Action? show = e.Key switch
        {
            Key.D1 => ShowDisks,
            Key.D2 => ShowArrays,
            Key.D3 => () => ShowRescue(),
            Key.D4 => () => ShowImages(),
            Key.D5 => ShowReport,
            Key.OemComma => () => ShowSettings(),
            Key.B when !e.KeyModifiers.HasFlag(KeyModifiers.Shift) => ToggleSidebar,
            _ => null,
        };
        if (show is not null)
        {
            e.Handled = true;
            show();
        }
    }

    private void OnNavInvoked(MatNavItem item)
    {
        if (item == _navSettings)
        {
            ShowSettings();
        }
        else if (item == _navArrays)
        {
            ShowArrays();
        }
        else if (item == _navRescue)
        {
            ShowRescue();
        }
        else if (item == _navImages)
        {
            ShowImages();
        }
        else if (item == _navReport)
        {
            ShowReport();
        }
        else
        {
            ShowDisks();
        }
    }

    // ---- The middle of the title bar ------------------------------------------------------------------------------------

    /// <summary>The running examination with its progress, else the disks connected.</summary>
    private void RefreshStatus()
    {
        if (ExaminationService.LastProgress is { } progress)
        {
            StatusIcon.Icon = "search";
            StatusText.Text = $"{Controls.ExaminationPanel.Describe(progress)} · {progress.Fraction.ToString("P0", Culture)}";
            StatusProgress.IsVisible = true;
            StatusProgress.Value = progress.Fraction;
            Title = $"{progress.Fraction.ToString("P0", Culture)} – ThixRescue";
        }
        else if (SearchService.Progress is { } search)
        {
            StatusIcon.Icon = "search";
            StatusText.Text = search.Kind == SearchKind.DeletedFiles ? F("Suche gelöschte Dateien · {0:P0}", "Searching for deleted files · {0:P0}", search.Fraction) : F("Suche Partitionen · {0:P0}", "Searching for partitions · {0:P0}", search.Fraction);
            StatusProgress.IsVisible = true;
            StatusProgress.Value = search.Fraction;
            Title = $"{search.Fraction.ToString("P0", Culture)} – ThixRescue";
        }
        else if (RescueService.Job is { } copy)
        {
            var fraction = copy.Progress?.Fraction ?? 0;
            StatusIcon.Icon = "save";
            StatusText.Text = copy.Progress is null or { IsCounting: true } ? T("Dateien werden gezählt", "Counting files") : F("Speichere {0} Dateien · {1:P0}", "Saving {0} files · {1:P0}", Ui.FormatCount(copy.Progress.TotalFiles), fraction);
            StatusProgress.IsVisible = true;
            StatusProgress.Value = fraction;
            Title = $"{fraction.ToString("P0", Culture)} – ThixRescue";
        }
        else if (ImagingService.Jobs is { Count: > 0 } jobs)
        {
            var fraction = jobs.Average(job => job.Progress?.Fraction ?? 0);
            StatusIcon.Icon = "archive";
            StatusText.Text = jobs.Count == 1
                ? F(jobs[0].IsComparison ? "Vergleiche {0} · {1:P0}" : "Image von {0} · {1:P0}", jobs[0].IsComparison ? "Comparing {0} · {1:P0}" : "Image of {0} · {1:P0}", jobs[0].Image.Model, fraction)
                : F("{0} Images · {1:P0}", "{0} images · {1:P0}", jobs.Count, fraction);
            StatusProgress.IsVisible = true;
            StatusProgress.Value = fraction;
            Title = $"{fraction.ToString("P0", Culture)} – ThixRescue";
        }
        else
        {
            var connected = DiskService.Connected.Count;
            var remembered = DiskService.Entries().Count(entry => !entry.IsConnected);
            StatusIcon.Icon = "hard-drive";
            StatusText.Text = connected == 0 && remembered == 0 ? T("Keine Platte angeschlossen", "No disk connected")
                : remembered == 0 ? F("{0} angeschlossen", "{0} connected", Texts.Disks(connected))
                : F("{0} angeschlossen, {1} gemerkt", "{0} connected, {1} remembered", Texts.Disks(connected), remembered);
            StatusProgress.IsVisible = false;
            Title = "ThixRescue";
        }

        AutomationProperties.SetName(StatusButton, StatusText.Text);
    }

    private void ApplySidebar() => Sidebar.UpdateVersion = UpdateService.LastResult is { IsUpdateAvailable: true, Manifest: { } manifest } ? manifest.Version : null;
}

/// <summary>A page of the window: shown again (switching to it, F5, back from the tray) it reads what it shows anew.</summary>
public interface IRescuePage
{
    void Refresh();
}
