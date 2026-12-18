using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using MatDesktop;

namespace ThixRescue;

public partial class App : Application
{
    /// <summary>The one colour of the app: the green of rescue signs. Everything else comes from MatDesktop's theme.</summary>
    public const string Accent = "#15803D";

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        MatTheme.Install(this, new MatThemeOptions(Accent) { Icon = Ui.AppIcon });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
