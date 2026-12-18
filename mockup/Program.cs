using Avalonia;

namespace ThixRescue;

internal static class Program
{
    /// <summary>The mockup as a window, or its pictures: <c>--snapshot &lt;folder&gt;</c>.</summary>
    [STAThread]
    public static int Main(string[] args)
    {
        // the mockup is German only; the app gets German and English like the others
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        return args is ["--snapshot", var folder] ? Snapshot.Run(folder) : BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().With(new Win32PlatformOptions { OverlayPopups = true }).LogToTrace();
}
