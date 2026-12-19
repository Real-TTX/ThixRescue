using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Core.Business;
using ThixRescue.Core.Models;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Controls;

/// <summary>
/// "Aufbau" of an array: the search with its suggestions, every value to change by hand, and a picture of how the data lies on the disks. What is chosen counts once it is
/// taken over (<see cref="TryTakeOver"/>); until then the array opens as before.
/// </summary>
internal sealed class BuildPanel : UserControl
{
    private readonly InfoBar _message = new() { Margin = new Thickness(0, 0, 0, 12) };
    private readonly ListBox _suggestions;
    private readonly TextBlock _hint = Look.Muted("");
    private readonly Button _search = PageLayout.Button("search", T("Aufbau suchen", "Search for the build"));
    private readonly Button _cancel = PageLayout.Button("x", T("Abbrechen", "Cancel"));
    private readonly ProgressBar _progress = new() { Maximum = 1, Height = 6, IsVisible = false };
    private readonly ComboBox _level = Choice(T("RAID-Level", "RAID level"));
    private readonly ComboBox _chunk = Choice(T("Stripe-Größe", "Chunk size"));
    private readonly ComboBox _layout = Choice(T("Rotation der Parität", "Parity rotation"));
    private readonly TextBox _start = new();
    private readonly StackPanel _order = new() { Spacing = 6 };
    private readonly MatFormField _chunkField;
    private readonly MatFormField _layoutField;
    private readonly Button _check = PageLayout.Button("check-circle", T("Prüfen", "Check"));
    private readonly Button _apply = PageLayout.Primary("save", T("Übernehmen", "Take over"));
    private readonly Button _reset = PageLayout.Button("undo", T("Zurück zu den Metadaten", "Back to the metadata"));
    private readonly TextBlock _result = Look.Muted("");
    private readonly StripeMap _map = new();

    private string _letter = "";
    private List<(Guid Id, string Name)> _disks = [];
    private List<int> _layouts = [];
    private ArrayBuild? _saved;
    private ArrayBuild? _original;
    private CancellationTokenSource? _stop;
    private bool _isFilling;

    public BuildPanel()
    {
        _suggestions = new ListBox { ItemContainerTheme = Ui.Theme("MatChoiceRow"), IsVisible = false }.Themed("MatList");
        AutomationProperties.SetName(_suggestions, T("Vorschläge", "Suggestions"));
        _suggestions.ItemTemplate = new FuncDataTemplate<LayoutCandidate>((candidate, _) => candidate is null ? null : Row(candidate));
        _suggestions.SelectionChanged += (_, _) =>
        {
            if (_suggestions.SelectedItem is LayoutCandidate candidate)
            {
                Fill(candidate.Build);
                ShowResult(candidate);
            }
        };
        _progress.Themed("MatProgress");
        AutomationProperties.SetName(_progress, T("Suche", "Search"));
        _cancel.IsVisible = false;
        _search.Click += async (_, _) => await SearchAsync();
        _cancel.Click += (_, _) => _stop?.Cancel();
        _level.ItemsSource = LayoutService.Levels.Select(level => Texts.Level(level)).ToList();
        _chunk.ItemsSource = LayoutService.ChunkSizes.Select(Texts.ChunkSize).ToList();
        _level.SelectionChanged += (_, _) => OnLevelChanged();
        _chunk.SelectionChanged += (_, _) => OnChanged();
        _layout.SelectionChanged += (_, _) => OnChanged();
        _start.TextChanged += (_, _) => OnChanged();
        AutomationProperties.SetName(_start, T("Datenbeginn", "Start of the data"));
        _check.Click += async (_, _) => await CheckAsync();
        _apply.Click += (_, _) => TryTakeOver();
        _reset.Click += (_, _) => Reset();

        var suggestions = Look.Card(new StackPanel { Spacing = 10, Children = { Look.Strong(T("Vorschläge", "Suggestions")), _hint, _suggestions, _progress, Look.Line(8, _search, _cancel) } });
        _chunkField = FormFields.Field(T("Stripe-Größe", "Chunk size"), _chunk, "Chunk");
        Grid.SetColumn(_chunkField, 1);
        _layoutField = FormFields.Field(T("Rotation der Parität", "Parity rotation"), _layout, "Layout");
        var first = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10, Children = { FormFields.Field(T("RAID-Level", "RAID level"), _level, "Level"), _chunkField } };
        var values = Look.Card(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Look.Strong(T("Von Hand ändern", "Change by hand")),
                new StackPanel
                {
                    Children =
                    {
                        first, _layoutField, FormFields.Field(T("Reihenfolge", "Order"), _order, "Disks"),
                        FormFields.Field(T("Datenbeginn (Sektor)", "Start of the data (sector)"), _start, "DataStart", T("Bei Controllern meist 0, bei Linux oft 2048 oder 262144.", "Mostly 0 for controllers, often 2048 or 262144 for Linux.")),
                    },
                },
                _result,
                new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { _apply, _check, _reset } },
            },
        });
        var picture = Look.Card(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Look.Strong(T("So liegen die Daten", "How the data lies")),
                Look.Muted(T("Jede Spalte ist eine Platte, jede Zeile ein Stripe. Die Zahlen sind die Reihenfolge der Daten.", "Every column is a disk, every row a stripe. The numbers are the order of the data.")), _map,
            },
        });
        picture.VerticalAlignment = VerticalAlignment.Top;
        var right = new StackPanel { Spacing = 14, Children = { picture, Extra } };
        Grid.SetColumn(right, 1);
        Content = new StackPanel
        {
            Margin = new Thickness(0, 12, 8, 0),
            Children = { _message, new Grid { ColumnDefinitions = new ColumnDefinitions("352,*"), ColumnSpacing = 14, Children = { new StackPanel { Spacing = 14, Children = { suggestions, values } }, right } } },
        };
        DetachedFromVisualTree += (_, _) => _stop?.Cancel();
    }

    /// <summary>The facts of the page, below the picture.</summary>
    public ContentControl Extra { get; } = new();

    public InfoBar Message => _message;

    public ListBox Suggestions => _suggestions;

    public Button SearchButton => _search;

    public Button ApplyButton => _apply;

    public Button ResetButton => _reset;

    public ComboBox LevelChoice => _level;

    public ComboBox ChunkChoice => _chunk;

    public ComboBox LayoutChoice => _layout;

    public IReadOnlyList<ComboBox> OrderChoices => [.. _order.Children.OfType<Grid>().Select(row => row.Children.OfType<ComboBox>().Single())];

    public string ResultText => _result.Text ?? "";

    public bool IsSearching => _stop is not null;

    /// <summary>Shows an array; what the person is changing stays while it is the same one.</summary>
    public void Show(FoundArray array, bool force = false)
    {
        var isNew = array.Letter != _letter;
        var current = LayoutService.BuildOf(array);
        if (!isNew && !force && (current?.IsSameAs(_original) ?? _original is null))
        {
            return;
        }

        _letter = array.Letter;
        _original = current;
        _saved = LayoutService.IsSaved(array) ? current : null;
        var entries = DiskService.Entries();
        _disks = [.. array.Members.Where(member => member.Role != MemberRole.Spare).Select(member => (member.DiskId, NameOf(entries.FirstOrDefault(entry => entry.Known?.Id == member.DiskId)))).OrderBy(disk => disk.Item2, StringComparer.CurrentCultureIgnoreCase)];
        if (isNew)
        {
            _message.Hide();
            _suggestions.IsVisible = false;
            _suggestions.ItemsSource = null;
        }

        _hint.Text = LayoutService.NeedsSearch(array)
            ? T("Reihenfolge und Stripe-Größe sind noch offen. Die Suche liest einige hundert MB von jeder Platte.", "The order and the chunk size are still open. The search reads some hundred MB of every disk.")
            : array.Key.Length > 0 && _saved is null ? T("Die Metadaten sagen alles. Eine Suche lohnt sich nur, wenn die Dateien nicht stimmen.", "The metadata says everything. A search is only worth it when the files are wrong.")
            : T("So gut passen Dateisystem und Ordner.", "This is how well the file system and the folders fit.");
        _reset.IsVisible = array.Key.Length > 0 && _saved is not null;
        Fill(current ?? LayoutService.Draft(array));
        _result.Text = "";
    }

    /// <summary>The build as the form has it now; null when the start of the data is no number.</summary>
    public ArrayBuild? Current
    {
        get
        {
            if (!long.TryParse(_start.Text?.Trim() ?? "", NumberStyles.None, CultureInfo.InvariantCulture, out var sector) || sector > long.MaxValue / 1024)
            {
                return null;
            }

            var level = LayoutService.Levels[Math.Max(0, _level.SelectedIndex)];
            return (_original ?? new ArrayBuild()) with
            {
                Level = level, MdLayout = _layouts.Count > 0 ? _layouts[Math.Max(0, _layout.SelectedIndex)] : -1, ChunkSize = LayoutService.HasChunks(level) ? LayoutService.ChunkSizes[Math.Max(0, _chunk.SelectedIndex)] : 0,
                Groups = level == _original?.Level ? _original.Groups : 1, DataStart = sector * 512, DataLength = sector * 512 == _original?.DataStart && level == _original.Level ? _original.DataLength : 0,
                Disks = [.. OrderChoices.Select(choice => choice.SelectedIndex >= 0 && choice.SelectedIndex < _disks.Count ? (Guid?)_disks[choice.SelectedIndex].Id : null)],
            };
        }
    }

    /// <summary>The form holds something that is not in use yet.</summary>
    public bool HasChanges => Current is { } current && (_original is null ? current.Disks.Any(disk => disk is not null) : !current.IsSameAs(_original));

    /// <summary>The array opens like this from now on.</summary>
    public bool TryTakeOver()
    {
        ClearErrors();
        try
        {
            LayoutService.Save(_letter, Current ?? throw StartError());
            _message.Show(T("Übernommen. Der Verbund wird ab jetzt so zusammengesetzt.", "Taken over. From now on the array is put together like this."), InfoSeverity.Success);
            return true;
        }
        catch (BusinessException exception)
        {
            PageLayout.ShowError(this, null, _message, exception);
            return false;
        }
    }

    public async Task SearchAsync()
    {
        if (_stop is not null)
        {
            return;
        }

        ClearErrors();
        var stop = _stop = new CancellationTokenSource();
        ShowSearching(true);
        try
        {
            var found = await LayoutService.SearchAsync(_letter, fraction => Ui.Post(() => _progress.Value = fraction), stop.Token);
            ShowSuggestions(found);
        }
        catch (OperationCanceledException)
        {
            _message.Show(T("Suche abgebrochen.", "Search canceled."), InfoSeverity.Info);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _stop = null;
            stop.Dispose();
            ShowSearching(false);
        }
    }

    /// <summary>The suggestions, the best one chosen (also for the snapshots).</summary>
    public void ShowSuggestions(IReadOnlyList<LayoutCandidate> found)
    {
        _suggestions.ItemsSource = found;
        _suggestions.IsVisible = found.Count > 0;
        if (found.Count == 0)
        {
            _message.Show(T("Kein Aufbau passt. Auf den Platten steht kein Dateisystem, das seine Lage verrät, oder es ist verschlüsselt. Du kannst die Werte von Hand eingeben und prüfen.",
                "No build fits. There is no file system on the disks that gives its position away, or it is encrypted. You can enter the values by hand and check them."), InfoSeverity.Warning);
            return;
        }

        _hint.Text = T("So gut passen Dateisystem und Ordner.", "This is how well the file system and the folders fit.");
        _suggestions.SelectedIndex = 0;
        var isClear = found[0].IsReadable && (found.Count == 1 || found[0].Score - found[1].Score > 0.02);
        _message.Show(isClear ? T("Aufbau gefunden. Sieh dir die Dateien an, um sicher zu sein.", "Build found. Look at the files to be sure.")
            : found[0].IsReadable ? T("Mehrere Möglichkeiten passen gleich gut. Sieh dir die Dateien der ersten an, stimmen sie nicht, nimm die nächste.", "Several possibilities fit equally well. Look at the files of the first one, and if they are wrong, take the next.")
            : T("Kein Aufbau passt richtig. Die Vorschläge sind nur ein Anfang.", "No build really fits. The suggestions are only a start."), isClear ? InfoSeverity.Success : InfoSeverity.Warning);
    }

    private async Task CheckAsync()
    {
        ClearErrors();
        _check.IsEnabled = false;
        _result.Text = T("Wird geprüft …", "Checking …");
        try
        {
            ShowResult(await LayoutService.CheckAsync(Current ?? throw StartError()));
        }
        catch (BusinessException exception)
        {
            _result.Text = "";
            PageLayout.ShowError(this, null, _message, exception);
        }
        finally
        {
            _check.IsEnabled = true;
        }
    }

    private void Reset()
    {
        try
        {
            LayoutService.Save(_letter, null);
            _message.Show(T("Der Verbund wird wieder so zusammengesetzt, wie es seine Metadaten sagen.", "The array is put together again as its metadata says."), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private void ShowSearching(bool isSearching)
    {
        _search.IsVisible = !isSearching;
        _cancel.IsVisible = _progress.IsVisible = isSearching;
        _progress.Value = 0;
        _apply.IsEnabled = _check.IsEnabled = !isSearching;
    }

    private void ShowResult(LayoutCandidate candidate) => _result.Text = Describe(candidate);

    private static BusinessException StartError() => new(T("Bitte eine Zahl angeben.", "Please enter a number."), "DataStart");

    private void ClearErrors()
    {
        _message.Hide();
        FormErrors.ShowError(this, null, "");
    }

    // ---- The values ------------------------------------------------------------------------------------------------------------------

    private void Fill(ArrayBuild build)
    {
        _isFilling = true;
        _level.SelectedIndex = Math.Max(0, LayoutService.Levels.ToList().IndexOf(build.Level));
        FillLayouts(build.Level, build.MdLayout);
        _chunk.SelectedIndex = Math.Max(0, LayoutService.ChunkSizes.ToList().IndexOf(build.ChunkSize));
        _start.Text = (build.DataStart / 512).ToString(CultureInfo.InvariantCulture);
        FillOrder(build.Disks);
        _isFilling = false;
        OnChanged();
    }

    private void FillLayouts(RaidLevel level, int chosen)
    {
        _layouts = [.. LayoutService.LayoutsOf(level)];
        if (_layouts.Count > 0 && chosen >= 0 && !_layouts.Contains(chosen))
        {
            _layouts.Add(chosen);
        }

        _layout.ItemsSource = _layouts.Select(layout => Texts.MdLayout(level, layout)).ToList();
        _layout.SelectedIndex = _layouts.Count == 0 ? -1 : Math.Max(0, _layouts.IndexOf(chosen));
        _layoutField.IsVisible = _layouts.Count > 0;
        _layoutField.Label = level == RaidLevel.Raid10 ? T("Lage der Kopien", "Position of the copies") : T("Rotation der Parität", "Parity rotation");
        _chunkField.IsVisible = LayoutService.HasChunks(level);
    }

    private void FillOrder(IReadOnlyList<Guid?> disks)
    {
        _order.Children.Clear();
        List<string> names = [.. _disks.Select(disk => disk.Name), T("Fehlt", "Missing")];
        for (var place = 0; place < disks.Count; place++)
        {
            var label = Look.Muted($"{place + 1}", wrap: false);
            label.VerticalAlignment = VerticalAlignment.Center;
            var choice = Choice(F("Platz {0}", "Slot {0}", place + 1));
            choice.ItemsSource = names;
            choice.SelectedIndex = disks[place] is { } id && _disks.FindIndex(disk => disk.Id == id) is >= 0 and var index ? index : names.Count - 1;
            choice.SelectionChanged += (_, _) => OnChanged();
            Grid.SetColumn(choice, 1);
            _order.Children.Add(new Grid { ColumnDefinitions = new ColumnDefinitions("22,*"), Children = { label, choice } });
        }

        var more = PageLayout.Button("plus", T("Platz", "Slot"));
        var fewer = PageLayout.Button("minus", T("Platz", "Slot"));
        AutomationProperties.SetName(more, T("Platz hinzufügen", "Add a slot"));
        AutomationProperties.SetName(fewer, T("Letzten Platz entfernen", "Remove the last slot"));
        more.Click += (_, _) => Resize(1);
        fewer.Click += (_, _) => Resize(-1);
        fewer.IsEnabled = disks.Count > 2;
        var buttons = Look.Line(8, more, fewer);
        buttons.Margin = new Thickness(22, 2, 0, 0);
        _order.Children.Add(buttons);
    }

    private void Resize(int by)
    {
        if (Current is { } current)
        {
            FillOrder(by > 0 ? [.. current.Disks, null] : [.. current.Disks.Take(current.Disks.Count - 1)]);
            OnChanged();
        }
    }

    private void OnLevelChanged()
    {
        if (!_isFilling)
        {
            _isFilling = true;
            FillLayouts(LayoutService.Levels[Math.Max(0, _level.SelectedIndex)], -1);
            _isFilling = false;
            OnChanged();
        }
    }

    private void OnChanged()
    {
        if (_isFilling)
        {
            return;
        }

        _map.Show(Current);
        _apply.IsEnabled = HasChanges && !IsSearching;
        if (_suggestions.SelectedItem is LayoutCandidate chosen && Current?.IsSameAs(chosen.Build) != true)
        {
            _suggestions.SelectedItem = null;
            _result.Text = "";
        }
    }

    private static ComboBox Choice(string name)
    {
        var choice = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(choice, name);
        return choice;
    }

    private static string NameOf(DiskEntry? entry) => entry is null ? "" : entry.Serial.Length > 0 ? $"{entry.Serial} · {entry.Model}" : $"{entry.Model} · {Texts.DiskSize(entry.Size)}";

    private static Grid Row(LayoutCandidate candidate)
    {
        var words = new StackPanel { Margin = new Thickness(0, 7), Children = { Look.Strong(Texts.Build(candidate.Build), MatTokens.Type.FsSm), Look.Muted(Describe(candidate), MatTokens.Type.FsXs) } };
        var score = Look.Strong(candidate.Score.ToString("P0", Culture));
        Grid.SetColumn(score, 1);
        return new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10, Children = { words, score } };
    }

    /// <summary>"ext „Daten“, Ordner lesbar, Platz 2 fehlt".</summary>
    private static string Describe(LayoutCandidate candidate)
    {
        var missing = candidate.Build.Disks.Select((disk, place) => (disk, place)).Where(item => item.disk is null).Select(item => item.place + 1).ToList();
        return string.Join(", ", new[]
        {
            candidate.Kind == ContentKind.Unknown ? T("Kein Dateisystem gefunden", "No file system found") : candidate.Label.Length > 0 ? F("{0} „{1}“", "{0} “{1}”", Texts.Content(candidate.Kind), candidate.Label) : Texts.Content(candidate.Kind),
            candidate.Kind == ContentKind.Unknown ? "" : candidate.IsReadable ? T("Ordner lesbar", "folders readable") : T("Ordner nicht lesbar", "folders unreadable"),
            missing.Count == 0 ? "" : F("Platz {0} fehlt", "slot {0} is missing", string.Join(T(" und ", " and "), missing)),
        }.Where(part => part.Length > 0));
    }
}
