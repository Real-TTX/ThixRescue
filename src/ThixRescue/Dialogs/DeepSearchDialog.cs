using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using ThixRescue.Controls;
using ThixRescue.Core.Business;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Dialogs;

/// <summary>What a person wants of a deep search.</summary>
public sealed record DeepSearchChoice(DeepSearchPlace Place, bool IsOnlyFree, bool IsGoingOn);

/// <summary>Where the deep search looks, how long that takes, and whether it goes on from an earlier one. Esc cancels.</summary>
public sealed class DeepSearchDialog : MatWindow
{
    /// <summary>What a hard disk gives in a second.</summary>
    private const double Speed = 150e6;

    private readonly OpenedSource _opened;
    private readonly IReadOnlyList<DeepSearchPlace> _places;
    private readonly ComboBox _place = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _free = FormFields.Check(T("Nur den freien Platz durchsuchen", "Only search the free space"));
    private readonly CheckBox _goOn = FormFields.Check("");
    private readonly TextBlock _time = Look.Muted("", MatTokens.Type.FsSm);
    private readonly Button _start = PageLayout.Primary("search", T("Suchen", "Search"));
    private int _asked;
    private bool _isConfirmed;

    private DeepSearchDialog(OpenedSource opened, Volume? chosen)
    {
        _opened = opened;
        _places = SearchService.DeepPlaces(opened);
        Title = T("Tiefensuche", "Deep search");
        Width = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this.Use(BackgroundProperty, "Mat.Surface");

        AutomationProperties.SetName(_place, T("Wo suchen", "Where to search"));
        _place.ItemsSource = _places.Select(place => Texts.DeepPlace(place, opened.Source.Array is not null)).ToList();
        _place.SelectedIndex = Math.Max(0, _places.ToList().FindIndex(place => place.Volume is not null && place.Volume == (chosen?.IsFound == true ? chosen.FoundIn : chosen)));
        _free.IsChecked = true;
        _place.SelectionChanged += async (_, _) => await ShowAsync();
        _free.IsCheckedChanged += async (_, _) => await ShowAsync();
        _goOn.IsVisible = false;
        _start.IsDefault = true;
        _start.Click += (_, _) =>
        {
            _isConfirmed = true;
            Close();
        };
        var cancel = new Button { Content = new IconLabel { Icon = "x", Text = T("Abbrechen", "Cancel") }, IsCancel = true };
        cancel.Click += (_, _) => Close();

        var heading = new TextBlock { Text = Title, FontSize = MatTokens.Type.FsLg, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        var text = Look.Muted(T("Liest jeden Sektor und erkennt Dateien an ihrem Inhalt. Nach einer Formatierung findet sie auch alte Ordner und Namen. Auf die Platte wird nichts geschrieben.",
            "Reads every sector and recognises files by their content. After a format it also finds old folders and names. Nothing is written to the disk."), MatTokens.Type.FsSm);
        text.Margin = new Thickness(0, 0, 0, 14);
        _time.Margin = new Thickness(0, 4, 0, 20);
        Content = new StackPanel { Margin = new Thickness(24, 22), Children = { heading, text, FormFields.Field(T("Wo suchen", "Where to search"), _place, "Place"), _free, _goOn, _time, new ActionBar { Children = { _start, cancel } } } };
        Opened += (_, _) => _start.Focus();
        _ = ShowAsync();
    }

    public ComboBox PlaceChoice => _place;

    public CheckBox FreeChoice => _free;

    public CheckBox GoOnChoice => _goOn;

    public string TimeText => _time.Text ?? "";

    /// <summary>What is chosen now.</summary>
    public DeepSearchChoice Choice => new(_places[_place.SelectedIndex], _free is { IsVisible: true, IsChecked: true }, _goOn is { IsVisible: true, IsChecked: true });

    /// <summary>For the tests and snapshots.</summary>
    internal static DeepSearchDialog Create(OpenedSource opened, Volume? chosen) => new(opened, chosen);

    /// <summary>Asks; null when the person canceled.</summary>
    /// <param name="chosen">The volume that is shown: it is the first choice.</param>
    public static async Task<DeepSearchChoice?> AskAsync(Window? owner, OpenedSource opened, Volume? chosen)
    {
        var dialog = new DeepSearchDialog(opened, chosen);
        if (owner is not { IsVisible: true })
        {
            return null;
        }

        await dialog.ShowDialog(owner);
        return dialog._isConfirmed ? dialog.Choice : null;
    }

    /// <summary>The time it takes, and an earlier search of the same place.</summary>
    private async Task ShowAsync()
    {
        var number = ++_asked;
        var place = _places[_place.SelectedIndex];
        _free.IsVisible = place.KnowsFreeSpace;
        var isOnlyFree = _free is { IsVisible: true, IsChecked: true };
        var seconds = place.Size / Speed;
        var duration = seconds < 90 ? T("eine Minute", "a minute") : Ui.FormatDuration(TimeSpan.FromSeconds(seconds));
        _time.Text = isOnlyFree ? F("Dauert je nach freiem Platz bis zu {0}. Gefunden werden gelöschte Dateien und was vor einer Formatierung da war.", "Takes up to {0}, depending on the free space. It finds deleted files and what was there before a format.", duration)
            : F("Dauert etwa {0}. Gefunden werden auch Dateien, die noch da sind.", "Takes about {0}. It also finds files that are still there.", duration);
        var earlier = await Task.Run(() => SearchService.Earlier(_opened, place, isOnlyFree));
        if (number == _asked) // nothing else was chosen meanwhile
        {
            ShowEarlier(earlier);
        }
    }

    internal void ShowEarlier(EarlierSearch? earlier)
    {
        _goOn.IsVisible = earlier is not null;
        _goOn.IsChecked = earlier is not null;
        _goOn.Content = earlier is null ? "" : earlier.Fraction >= 1 ? F("Ergebnis der früheren Suche zeigen ({0})", "Show the result of the earlier search ({0})", Ui.FormatDateTime(earlier.Time))
            : F("Frühere Suche fortsetzen ({0} · {1:P0} fertig)", "Go on with the earlier search ({0} · {1:P0} done)", Ui.FormatDateTime(earlier.Time), earlier.Fraction);
    }
}
