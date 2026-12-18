using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Pages;

namespace ThixRescue;

/// <summary>The one window in MatDesktop's chrome, built like ThixFlash: Platten, Verbünde, Retten, Sichern, Fälle, the settings below a line.</summary>
public partial class MainWindow : MatWindow
{
    private readonly MatNavItem _disks = new("hard-drive", "Platten", "Strg+1");
    private readonly MatNavItem _arrays = new("layers", "Verbünde", "Strg+2");
    private readonly MatNavItem _rescue = new("folder-open", "Retten", "Strg+3");
    private readonly MatNavItem _images = new("archive", "Sichern", "Strg+4");
    private readonly MatNavItem _cases = new("briefcase", "Fälle", "Strg+5");
    private readonly MatNavItem _settings = new("settings", "Einstellungen", "Strg+,");

    public MainWindow()
    {
        InitializeComponent();
        UseOwnTitleBar();
        TitleBar.Logo = Ui.Logo;
        Sidebar.Items.AddRange([_disks, _arrays, _rescue, _images, _cases]);
        Sidebar.Settings = _settings;
        Sidebar.Version = "0.1.0";
        Sidebar.Channel = "mockup";
        Sidebar.TitleBar = TitleBar;
        var cloud = new TextBlock { Text = "Mit MatCloud verbinden", FontSize = MatTokens.Type.FsSm, VerticalAlignment = VerticalAlignment.Center };
        Sidebar.Foot = new StackPanel
        {
            Margin = new Thickness(0, 12, 0, 10),
            Children =
            {
                new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 0),
                    Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, Children = { new MatIcon { Icon = "cloud", Size = 18 }, cloud } },
                }.Themed("MatButton.Ghost"),
            },
        };
        Sidebar.FoldChanged += (_, folded) => cloud.IsVisible = !folded;
        Sidebar.ItemInvoked += (_, item) =>
        {
            if (item == _arrays) ShowArrays();
            else if (item == _rescue) ShowRescue();
            else if (item == _images) ShowImages();
            else if (item == _cases) Show(_cases, new CasesPage());
            else if (item == _settings) Show(_settings, new NotBuiltPage("Einstellungen"));
            else ShowDisks();
        };
        Sidebar.AboutRequested += (_, _) => Show(null, new NotBuiltPage("Über ThixRescue"));
        StatusButton.Click += (_, _) => ShowImages();
        ShowDisks();
    }

    public void ShowDisks() => Show(_disks, new DisksPage());

    public void ShowArrays() => Show(_arrays, new ArraysPage());

    public void ShowArray(string letter) => Show(_arrays, new ArrayPage(letter));

    public void ShowLabels() => Show(_arrays, new LabelsPage());

    public void ShowRescue() => Show(_rescue, new RescuePage());

    public void ShowImages() => Show(_images, new ImagesPage());

    private void Show(MatNavItem? item, Control page)
    {
        Sidebar.Select(item);
        PageHost.Content = page;
    }
}
