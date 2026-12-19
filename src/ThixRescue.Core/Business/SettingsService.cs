using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Business;

/// <summary>
/// Reading and changing the settings of this computer. Every change is checked here (values, policy) before it is
/// saved; the UI only offers. <see cref="Changed"/> tells the app (theme, drives, tray) what is new.
/// </summary>
public static class SettingsService
{
    /// <summary>Raised after every saved change (any thread).</summary>
    public static event EventHandler<AppSettings>? Changed;

    public static AppSettings Get() => SettingsStore.Read();

    /// <summary>Changes the settings.</summary>
    public static AppSettings Update(Func<AppSettings, AppSettings> change)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var current = SettingsStore.Read();
        var next = change(current);
        Validate(next);
        return Save(_ => next);
    }

    private static readonly HashSet<string> WindowModes = new(StringComparer.Ordinal) { "Normal", "Maximized", "FullScreen" };

    /// <summary>Things the app remembers by itself (window place, size and mode, menu): no configuration lock.</summary>
    public static AppSettings Remember(Func<AppSettings, AppSettings> change)
    {
        var current = SettingsStore.Read();
        var next = change(current);
        return Save(_ => current with
        {
            WindowWidth = Math.Clamp(next.WindowWidth, 720, 4000),
            WindowHeight = Math.Clamp(next.WindowHeight, 480, 3000),
            WindowX = next.WindowX,
            WindowY = next.WindowY,
            WindowMode = WindowModes.Contains(next.WindowMode) ? next.WindowMode : "Normal",
            IsSidebarCollapsed = next.IsSidebarCollapsed,
        });
    }

    /// <summary>The image files opened like disks (Platten › Image öffnen): no configuration lock.</summary>
    internal static AppSettings RememberImages(IReadOnlyList<string> images) => Save(settings => settings with { Images = images });

    /// <summary>The title and notes of the report (<see cref="ReportService"/>): no configuration lock.</summary>
    internal static AppSettings RememberReport(string title, string notes) => Save(settings => settings with { ReportTitle = title, ReportNotes = notes });

    /// <summary>What "Sicher anschließen" found before it changed the system (only <see cref="SafeAttachService"/>).</summary>
    internal static AppSettings RememberSafeAttach(string? before) => Save(settings => settings with { SafeAttachBefore = before });

    private static AppSettings Save(Func<AppSettings, AppSettings> change)
    {
        var saved = SettingsStore.Update(change);
        Changed?.Invoke(null, saved);
        return saved;
    }

    private static void Validate(AppSettings settings)
    {
        if (!Enum.IsDefined(settings.Theme))
        {
            throw new BusinessException(T("Diese Auswahl gibt es nicht.", "This choice does not exist."));
        }
    }
}
