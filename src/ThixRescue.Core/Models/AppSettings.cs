namespace ThixRescue.Core.Models;

public enum ThemeChoice
{
    System = 0,
    Light = 1,
    Dark = 2,
}

/// <summary>The settings of this computer (settings.json). Only <see cref="Business.SettingsService"/> writes them.</summary>
public sealed record AppSettings
{
    public ThemeChoice Theme { get; init; } = ThemeChoice.System;

    /// <summary>The setting "Sprache": null = like the system, "de" or "en" (MatDesktop's MatLanguage; takes effect at the next start).</summary>
    public string? Language { get; init; }

    // ---- Examining ----

    /// <summary>A notification when the examination is done (also when the window is closed, TRAY-04).</summary>
    public bool NotifyWhenDone { get; init; } = true;

    // ---- Updates --------------------------------------------------------------------------------------------------

    public bool CheckForUpdates { get; init; } = true;

    /// <summary>Full auto update: install new versions without asking (on by default, the setup offers it). Never while a job runs.</summary>
    public bool InstallUpdatesAutomatically { get; init; } = true;

    /// <summary>
    /// "Anwendung ins Tray minimieren" (installer.json, Einstellungen › Allgemein): on, the icon in the tray (macOS: the menu bar, in the Dock
    /// only while the window is open) and closing the window only hides it; off, no tray icon, closing the window ends ThixRescue and a start
    /// in the background shows the window. Off by default: ThixRescue is an ordinary program, opened for a rescue and closed again.
    /// </summary>
    public bool MinimizeToTray { get; init; }

    // ---- Remembered -----------------------------------------------------------------------------------------------

    /// <summary>The normal size of the main window (device-independent pixels; also while it is maximised: the size it goes back to).</summary>
    public double WindowWidth { get; init; } = 1180;

    public double WindowHeight { get; init; } = 820;

    /// <summary>
    /// Where the main window was: its top left corner in the units of the desktop (MatDesktop's MatWindowPlacement), null when it was never
    /// placed (it starts centred). At the start MatDesktop checks it against the screens connected now.
    /// </summary>
    public int? WindowX { get; init; }

    public int? WindowY { get; init; }

    /// <summary>How the main window was shown: Normal, Maximized or FullScreen (MatWindowMode; it starts so again).</summary>
    public string WindowMode { get; init; } = "Normal";

    /// <summary>The menu at the left of the main window is folded to its icons.</summary>
    public bool IsSidebarCollapsed { get; init; }

    /// <summary>What stands at the top of the report (whose disks they are, a number).</summary>
    public string ReportTitle { get; init; } = "";

    /// <summary>The notes at the end of the report.</summary>
    public string ReportNotes { get; init; } = "";

    /// <summary>Image files that are shown and read like disks.</summary>
    public IReadOnlyList<string> Images { get; init; } = [];

    /// <summary>How the system treated new disks before "Sicher anschließen" was turned on (null: it is off); turning it off puts this back.</summary>
    public string? SafeAttachBefore { get; init; }

    /// <summary>The list of disks folds those that are not connected.</summary>
    public bool HidesRemembered { get; init; }
}
