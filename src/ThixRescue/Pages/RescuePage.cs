using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using MatDesktop;
using ThixRescue.Controls;
using ThixRescue.Core.Business;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Platform;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Pages;

/// <summary>
/// "Retten": an array or disk is opened, its volumes stand side by side, the files of the chosen one below, with a preview. "Speichern nach …" saves the chosen files – or
/// everything – to another drive.
/// </summary>
public sealed class RescuePage : UserControl, IRescuePage
{
    private const int MaximumPicture = 40 * 1024 * 1024;

    private static readonly string[] Pictures = [".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".tif", ".tiff", ".mp4", ".mov", ".avi", ".mkv", ".m4v", ".mts"];
    private static readonly string[] Shown = [".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp"];
    private static readonly string[] Documents = [".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".txt", ".rtf", ".csv", ".md"];

    private readonly ComboBox _source = new() { MinWidth = 420, HorizontalAlignment = HorizontalAlignment.Left, PlaceholderText = T("Verbund oder Platte wählen", "Choose an array or disk") };
    private readonly Button _reopen = PageLayout.Button("refresh", T("Neu öffnen", "Open again"));
    private readonly ListBox _volumes;
    private readonly WrapPanel _path = new() { Orientation = Orientation.Horizontal };
    private readonly ListToolbar _toolbar = new(T("In diesem Ordner suchen", "Search in this folder"),
        [T("Alle Dateien", "All files"), T("Bilder und Videos", "Pictures and videos"), T("Dokumente", "Documents")],
        [T("Nach Name", "By name"), T("Nach Größe", "By size"), T("Nach Datum", "By date")]);
    private readonly InfoBar _message = new();
    private readonly InfoBar _notes = new();
    private readonly DataTable _table;
    private readonly TextBlock _count = new();
    private readonly ContentControl _job = new() { IsVisible = false };
    private readonly Border _preview;
    private readonly Image _picture = new() { MaxHeight = 220, Stretch = Stretch.Uniform };
    private readonly TextBlock _name = Look.Strong("");
    private readonly TextBlock _facts = Look.Muted("", MatTokens.Type.FsXs);
    private readonly Button _save = PageLayout.Primary("save", T("Alles speichern nach …", "Save everything to …"));
    private readonly Button _build = PageLayout.Button("layers", T("Aufbau", "Build"));

    private IReadOnlyList<RescueSource> _sources = [];
    private readonly List<FileEntry> _folders = [];
    private IReadOnlyList<FileEntry> _entries = [];
    private bool _isFilling;
    private int _previewNumber;
    private string? _lastTarget;
    private OpenedSource? _opened;

    public RescuePage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_source, T("Quelle", "Source"));
        _source.SelectionChanged += async (_, _) =>
        {
            if (!_isFilling && _source.SelectedIndex >= 0)
            {
                await OpenAsync(_sources[_source.SelectedIndex]);
            }
        };
        _reopen.Click += async (_, _) =>
        {
            if (_source.SelectedIndex >= 0)
            {
                await OpenAsync(_sources[_source.SelectedIndex]);
            }
        };
        _volumes = new ListBox { ItemContainerTheme = Ui.Theme("MatChoiceRow"), IsVisible = false, ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 }) }.Themed("MatList");
        AutomationProperties.SetName(_volumes, T("Laufwerke", "Volumes"));
        _volumes.ItemTemplate = new FuncDataTemplate<Volume>((volume, _) => volume is null ? null : Tile(volume));
        _volumes.SelectionChanged += async (_, _) =>
        {
            if (!_isFilling)
            {
                await ShowVolumeAsync();
            }
        };

        _table = new DataTable(
        [
            new TableColumn(T("Name", "Name"), new GridLength(1, GridUnitType.Star), row => DataTable.TwoLines(((FileEntry)row).Name, DetailOf((FileEntry)row), IconOf((FileEntry)row))),
            new TableColumn(T("Größe", "Size"), new GridLength(80), row => DataTable.Text(((FileEntry)row).Kind == FileKind.File ? Ui.FormatSize(((FileEntry)row).Size) : ""), HorizontalAlignment.Right),
            new TableColumn(T("Geändert", "Modified"), new GridLength(136), row => DataTable.Text(((FileEntry)row).Modified is { } time ? Ui.FormatDateTime(time) : "", muted: true)),
        ], T("Dateien", "Files")) { KeyOf = row => ((FileEntry)row).Path };
        _table.SelectionChanged += async (_, _) =>
        {
            UpdateActions();
            await ShowPreviewAsync();
        };
        _table.RowActivated += async (_, row) =>
        {
            if (row is FileEntry { IsFolder: true } folder)
            {
                await EnterAsync(folder);
            }
        };
        _toolbar.Changed += (_, _) => ShowEntries();
        _save.Click += async (_, _) => await SaveAsync();
        _build.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowArray(_sources[_source.SelectedIndex].Array!.Letter, showBuild: true);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble);

        _preview = Look.Card(new StackPanel { Spacing = 8, Children = { _picture, _name, _facts } }, 12);
        _preview.VerticalAlignment = VerticalAlignment.Top;
        _preview.Margin = new Thickness(14, 26, 0, 0);
        _preview.IsVisible = false;
        _name.TextWrapping = TextWrapping.Wrap;
        Grid.SetColumn(_preview, 1);
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { _table, _preview } };
        var top = new StackPanel { Spacing = 12, Children = { _job, Look.Line(8, _source, _reopen), _notes, _volumes, _path } };
        Content = PageLayout.List(T("Retten", "Rescue"), T("Dateien ansehen und auf ein anderes Laufwerk kopieren. Auf die untersuchten Platten schreibt ThixRescue nie.",
                "Look at the files and copy them to another drive. ThixRescue never writes to the examined disks."),
            _toolbar, _message, body, new ActionBar { Children = { _save, _build } }, _count, top);
        DiskService.Changed += (_, _) => Ui.Post(RefreshSources);
        RescueService.Changed += (_, _) => Ui.Post(ShowJob);
        RescueService.ProgressChanged += (_, _) => Ui.Post(() => (_job.Content as CopyCard)?.Refresh());
        RescueService.Finished += (_, outcome) => Ui.Post(() => ShowOutcome(outcome));
        Refresh();
    }

    public ComboBox SourceChoice => _source;

    public ListBox Volumes => _volumes;

    public DataTable Table => _table;

    public InfoBar Message => _message;

    public InfoBar Notes => _notes;

    public Button SaveButton => _save;

    public Button BuildButton => _build;

    public ListToolbar Toolbar => _toolbar;

    internal CopyCard? Card => _job.Content as CopyCard;

    /// <summary>The names in the path line ("Daten", "Fotos").</summary>
    public IReadOnlyList<string> PathNames => [.. _path.Children.OfType<Button>().Select(button => button.Content as string ?? "")];

    /// <summary>The volume whose files are shown.</summary>
    public Volume? CurrentVolume => _volumes.SelectedItem as Volume;

    public void Refresh()
    {
        RefreshSources();
        ShowJob();
        if (RescueService.Current != _opened)
        {
            ShowOpened(RescueService.Current);
            _ = ShowVolumeAsync();
        }
    }

    /// <summary>Opens an array (by its letter) or a disk (by its key), also the one that is open already.</summary>
    public async Task OpenAsync(string key)
    {
        RefreshSources();
        if (_sources.FirstOrDefault(source => source.Key == key) is { } source)
        {
            await OpenAsync(source);
        }
        else
        {
            _message.Show(T("Dort ist nichts, was sich öffnen lässt.", "There is nothing there that can be opened."), InfoSeverity.Warning);
        }
    }

    private async Task OpenAsync(RescueSource source)
    {
        Select(source.Key);
        _message.Hide();
        _source.IsEnabled = _reopen.IsEnabled = false;
        ShowOpened(null);
        _notes.Show(T("Wird geöffnet …", "Opening …"), InfoSeverity.Info);
        try
        {
            ShowOpened(await RescueService.OpenAsync(source));
            await ShowVolumeAsync();
        }
        catch (BusinessException exception)
        {
            _notes.Hide();
            _message.Show(exception.Message, exception.Field == "Build" ? InfoSeverity.Info : InfoSeverity.Error);
            Select(source.Key);
        }
        finally
        {
            _source.IsEnabled = true;
            UpdateActions();
        }
    }

    /// <summary>The opened source with its volumes; null for none.</summary>
    private void ShowOpened(OpenedSource? opened)
    {
        _opened = opened;
        _isFilling = true;
        _volumes.ItemsSource = opened?.Volumes;
        _volumes.IsVisible = opened?.Volumes.Count > 0;
        _volumes.SelectedIndex = opened?.Volumes.Count > 0 ? 0 : -1;
        _isFilling = false;
        _folders.Clear();
        _entries = [];
        ShowPath();
        ShowEntries();
        var notes = opened is null ? null : Texts.Notes(opened);
        if (notes is { } note)
        {
            _notes.Show(note.Text, note.IsWarning ? InfoSeverity.Warning : InfoSeverity.Info);
        }
        else
        {
            _notes.Hide();
        }

        UpdateActions();
    }

    /// <summary>The root of the chosen volume, or why it has none.</summary>
    public async Task ShowVolumeAsync()
    {
        _folders.Clear();
        _message.Hide();
        if (CurrentVolume is not { } volume)
        {
            return;
        }

        if (!volume.HasFiles)
        {
            _entries = [];
            ShowPath();
            ShowEntries();
            _message.Show(Texts.Problem(volume), InfoSeverity.Warning);
            return;
        }

        await LoadAsync(volume);
    }

    private async Task EnterAsync(FileEntry folder)
    {
        _folders.Add(folder);
        _toolbar.Search.Text = "";
        await LoadAsync(CurrentVolume!);
    }

    /// <summary>Goes down through these folders from where the page is.</summary>
    public async Task EnterAsync(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            if (_entries.FirstOrDefault(entry => entry.IsFolder && entry.Name == name) is { } folder)
            {
                await EnterAsync(folder);
            }
        }
    }

    private async Task GoToAsync(int depth)
    {
        _folders.RemoveRange(depth, _folders.Count - depth);
        await LoadAsync(CurrentVolume!);
    }

    private async Task LoadAsync(Volume volume)
    {
        var folder = _folders.LastOrDefault();
        _message.Hide();
        ShowPath();
        try
        {
            var entries = await RescueService.ListAsync(volume, folder);
            if (CurrentVolume != volume || _folders.LastOrDefault() != folder)
            {
                return; // the person went on meanwhile
            }

            _entries = entries;
        }
        catch (BusinessException exception)
        {
            _entries = [];
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        ShowEntries();
    }

    private void ShowEntries()
    {
        var shown = _entries.Where(entry => _toolbar.Matches(entry.Name)).Where(entry => _toolbar.FilterIndex switch { 1 => entry.IsFolder || Pictures.Contains(ExtensionOf(entry)), 2 => entry.IsFolder || Documents.Contains(ExtensionOf(entry)), _ => true });
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderByDescending(entry => entry.IsFolder).ThenByDescending(entry => entry.Size),
            2 => shown.OrderByDescending(entry => entry.IsFolder).ThenByDescending(entry => entry.Modified),
            _ => shown,
        };
        _table.Items = [.. shown.Cast<object>()];
        _table.EmptyText = CurrentVolume is not { HasFiles: true } ? T("Noch nichts geöffnet.", "Nothing open yet.") : _entries.Count == 0 ? T("Dieser Ordner ist leer.", "This folder is empty.") : T("Nichts passt zur Suche.", "Nothing fits the search.");
        _count.Text = Texts.Count(_table.Items.Count, T("Eintrag", "entry"), T("Einträge", "entries"));
        _count.IsVisible = _table.Items.Count > 0;
        _toolbar.IsVisible = CurrentVolume is { HasFiles: true };
        UpdateActions();
    }

    // ---- The path ----------------------------------------------------------------------------------------------------------------------

    private void ShowPath()
    {
        _path.Children.Clear();
        _path.IsVisible = CurrentVolume is { HasFiles: true };
        if (CurrentVolume is not { } volume)
        {
            return;
        }

        _path.Children.Add(new MatIcon { Icon = "folder-open", Size = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) }.Use(MatIcon.ForegroundProperty, "Mat.AccentText"));
        Add(Texts.VolumeName(volume), 0);
        for (var index = 0; index < _folders.Count; index++)
        {
            _path.Children.Add(new MatIcon { Icon = "chevron-right", Size = 14, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.TextMuted"));
            Add(_folders[index].Name, index + 1);
        }

        void Add(string name, int depth)
        {
            var part = new Button { Content = name, Padding = new Thickness(8, 4) }.Themed("MatButton.Ghost");
            part.Click += async (_, _) => await GoToAsync(depth);
            _path.Children.Add(part);
        }
    }

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox || CurrentVolume is not { HasFiles: true })
        {
            return;
        }

        if (e.Key == Key.Back && _folders.Count > 0)
        {
            e.Handled = true;
            await GoToAsync(_folders.Count - 1);
        }
    }

    // ---- Preview -----------------------------------------------------------------------------------------------------------------------

    private async Task ShowPreviewAsync()
    {
        var number = ++_previewNumber;
        var entry = _table.SelectedItems.Count == 1 ? _table.SelectedItem as FileEntry : null;
        _preview.IsVisible = entry is not null;
        _picture.Source = null;
        _picture.IsVisible = false;
        if (entry is null || CurrentVolume is not { } volume)
        {
            return;
        }

        _preview.Width = 244;
        _name.Text = entry.Name;
        _facts.Text = string.Join("\n", new[]
        {
            entry.Kind == FileKind.File ? Ui.FormatSize(entry.Size) : "", entry.Modified is { } time ? Ui.FormatDateTime(time) : "", entry.Kind == FileKind.Link ? F("Verweis auf {0}", "Link to {0}", entry.Target) : "",
        }.Where(line => line.Length > 0));
        if (entry.Kind != FileKind.File || !Shown.Contains(ExtensionOf(entry)))
        {
            return;
        }

        var data = await RescueService.ReadAsync(volume, entry, MaximumPicture);
        var picture = data.Length == 0 ? null : await Task.Run(() => Decode(data));
        if (number == _previewNumber && picture is not null)
        {
            _picture.Source = picture;
            _picture.IsVisible = true;
        }
    }

    private static Bitmap? Decode(byte[] data)
    {
        try
        {
            return Bitmap.DecodeToWidth(new MemoryStream(data), 440);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null; // damaged, or a kind Skia does not know
        }
    }

    // ---- Saving ------------------------------------------------------------------------------------------------------------------------

    private async Task SaveAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = T("Wohin sollen die Dateien?", "Where should the files go?"), SuggestedStartLocation = _lastTarget is null ? null : await storage.TryGetFolderFromPathAsync(_lastTarget),
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } target)
        {
            SaveTo(target);
        }
    }

    /// <summary>Saves the chosen files, or everything when none is chosen.</summary>
    public void SaveTo(string target)
    {
        if (CurrentVolume is not { } volume)
        {
            return;
        }

        _message.Hide();
        try
        {
            RescueService.Save(volume, [.. _table.SelectedItems.Cast<FileEntry>()], target);
            _lastTarget = target;
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private void ShowJob()
    {
        var job = RescueService.Job;
        if (job is null)
        {
            _job.Content = null;
        }
        else if (Card?.Job != job)
        {
            _job.Content = new CopyCard(job);
        }

        _job.IsVisible = job is not null;
        UpdateActions();
    }

    private void ShowOutcome(CopyOutcome outcome)
    {
        ShowJob();
        var (text, isGood) = Texts.Outcome(outcome);
        _message.Show(text, isGood ? InfoSeverity.Success : InfoSeverity.Warning);
        if (outcome is { IsStopped: false, Problem: null })
        {
            _message.ShowAction(T("Im Ordner zeigen", "Show in folder"), () => FileSystemActions.Open(outcome.Job.Target));
        }
    }

    // ---- The rest ------------------------------------------------------------------------------------------------------------------------

    private void RefreshSources()
    {
        var key = _source.SelectedIndex >= 0 && _source.SelectedIndex < _sources.Count ? _sources[_source.SelectedIndex].Key : RescueService.Current?.Source.Key;
        _sources = RescueService.Sources();
        _isFilling = true;
        _source.ItemsSource = _sources.Select(Texts.Source).ToList();
        _isFilling = false;
        Select(key);
        UpdateActions();
    }

    private void Select(string? key)
    {
        _isFilling = true;
        _source.SelectedIndex = _sources.ToList().FindIndex(source => source.Key == key);
        _isFilling = false;
    }

    private void UpdateActions()
    {
        var canSave = CurrentVolume is { HasFiles: true } && _entries.Count > 0 && !RescueService.IsBusy && !AccessPolicy.IsReadingDisabled;
        _save.IsEnabled = canSave;
        _save.Content = new IconLabel { Icon = "save", Text = _table.SelectedItems.Count == 0 ? T("Alles speichern nach …", "Save everything to …") : T("Auswahl speichern nach …", "Save selection to …") };
        _reopen.IsEnabled = _source.SelectedIndex >= 0 && !RescueService.IsBusy;
        _build.IsVisible = _source.SelectedIndex >= 0 && _source.SelectedIndex < _sources.Count && _sources[_source.SelectedIndex].Array is not null;
    }

    private static StackPanel Tile(Volume volume) => new()
    {
        Spacing = 1,
        Margin = new Thickness(0, 6),
        MinWidth = 150,
        MaxWidth = 320,
        Children = { Look.Strong(Texts.VolumeName(volume), MatTokens.Type.FsSm), Look.Muted(Texts.VolumeLine(volume), MatTokens.Type.FsXs, wrap: false) },
    };

    private static string DetailOf(FileEntry entry) => entry.Kind switch
    {
        FileKind.Link => entry.Target.Length > 0 ? F("Verweis auf {0}", "Link to {0}", entry.Target) : T("Verweis", "Link"),
        FileKind.Special => T("Gerätedatei, wird nicht gespeichert", "Device file, is not saved"),
        FileKind.Folder => T("Ordner", "Folder"),
        _ => ExtensionOf(entry) is { Length: > 1 } extension ? F("{0}-Datei", "{0} file", extension[1..].ToUpperInvariant()) : T("Datei", "File"),
    };

    private static string IconOf(FileEntry entry) => entry.Kind switch
    {
        FileKind.Folder => "folder",
        FileKind.Link => "link",
        _ => Shown.Contains(ExtensionOf(entry)) ? "image" : Pictures.Contains(ExtensionOf(entry)) ? "play" : Documents.Contains(ExtensionOf(entry)) ? "file-text" : "file",
    };

    private static string ExtensionOf(FileEntry entry) => Path.GetExtension(entry.Name).ToLowerInvariant();
}
