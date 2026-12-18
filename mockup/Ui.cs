using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

namespace ThixRescue;

/// <summary>Small helpers for code-built UI, the same names as in ThixFlash.</summary>
internal static class Ui
{
    private static WindowIcon? _appIcon;
    private static Bitmap? _logo;

    public static WindowIcon AppIcon => _appIcon ??= new WindowIcon(AssetLoader.Open(new Uri("avares://ThixRescue.Mockup/Assets/thixrescue.ico")));

    public static Bitmap Logo => _logo ??= new Bitmap(AssetLoader.Open(new Uri("avares://ThixRescue.Mockup/Assets/logo-64.png")));

    public static ControlTheme Theme(string key) =>
        Application.Current!.TryGetResource(key, null, out var value) && value is ControlTheme theme ? theme : throw new InvalidOperationException($"The control theme {key} is missing.");

    public static string FormatCount(long count) => count.ToString("N0", Culture);

    public static void Post(Action action) => Dispatcher.UIThread.Post(action);

    public static MainWindow? MainWindowOf(Control control) => TopLevel.GetTopLevel(control) as MainWindow;
}
