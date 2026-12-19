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
/// everything – to another drive, or the whole volume as an image. An encrypted one is opened with its key; an opened one can be shown by the system as a drive of its own. Lost partitions and
/// deleted files are searched from here; a found partition can be entered into the table of its disk again.
/// </summary>
public sealed class RescuePage : UserControl, IRescuePage
{
    private const int MaximumPicture = 40 * 1024 * 1024;
    private const int OnlyDeleted = 3;
    private const double SearchSpeed = 150e6;

    private static readonly string[] Pictures = [".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".avif", ".tif", ".tiff", ".psd", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".raf", ".pef", ".mp4", ".mov", ".avi", ".mkv", ".webm", ".m4v", ".mts", ".m2ts", ".ts", ".mpg", ".wmv", ".flv", ".3gp"];
    private static readonly string[] Shown = [".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp"];
    private static readonly string[] Documents = [".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp", ".txt", ".rtf", ".csv", ".md", ".html", ".xml", ".epub", ".eml", ".msg", ".vcf", ".ics"];

    private readonly ComboBox _source = new() { MinWidth = 420, HorizontalAlignment = HorizontalAlignment.Left, PlaceholderText = T("Verbund oder Platte wählen", "Choose an array or disk") };
    private readonly Button _reopen = PageLayout.Button("refresh", T("Neu öffnen", "Open again"));
    private readonly Button _search = PageLayout.Button("search", T("Partitionen suchen", "Search partitions"));
    private readonly ListBox _volumes;
    private readonly WrapPanel _path = new() { Orientation = Orientation.Horizontal };
    private readonly ListToolbar _toolbar = new(T("In diesem Ordner suchen", "Search in this folder"),
        [T("Alle Dateien", "All files"), T("Bilder und Videos", "Pictures and videos"), T("Dokumente", "Documents"), T("Gelöschte und gefundene", "Deleted and found")],
        [T("Nach Name", "By name"), T("Nach Größe", "By size"), T("Nach Datum", "By date")]);
    private readonly InfoBar _message = new();
    private readonly InfoBar _notes = new();
    private readonly DataTable _table;
    private readonly TableColumn _state = new(T("Zustand", "State"), new GridLength(140), row => Texts.Condition(((FileEntry)row).Condition) is var (state, left) && state.Length > 0 ? DataTable.TwoLines(state, left) : new Panel());
    private readonly TextBlock _count = new();
    private readonly ContentControl _job = new() { IsVisible = false };
    private readonly ContentControl _unlock = new() { IsVisible = false };
    private readonly Border _preview;
    private readonly Image _picture = new() { MaxHeight = 220, Stretch = Stretch.Uniform };
    private readonly TextBlock _name = Look.Strong("");
    private readonly TextBlock _facts = Look.Muted("", MatTokens.Type.FsXs);
    private readonly Button _save = PageLayout.Primary("save", T("Alles speichern nach …", "Save everything to …"));
    private readonly Button _mount = PageLayout.Button("monitor", T("Als Laufwerk einhängen", "Mount as a drive"));
    private readonly Button _image = PageLayout.Button("archive", T("Als Image speichern …", "Save as an image …"));
    private readonly Button _disks = PageLayout.Button("server", T("VM-Festplatte speichern …", "Save the VM disk …"));
    private readonly Button _deleted = PageLayout.Button("trash", T("Gelöschte suchen", "Search deleted files"));
    private readonly Button _deep = PageLayout.Button("zoom-in", T("Tiefensuche …", "Deep search …"));
    private readonly Button _enter = PageLayout.Button("hard-drive", T("In Tabelle eintragen …", "Enter into the table …"));
    private readonly Button _build = PageLayout.Button("layers", T("Aufbau", "Build"));

    private IReadOnlyList<RescueSource> _sources = [];
    private RescueSource? _extra;
    private readonly List<FileEntry> _folders = [];
    private IReadOnlyList<FileEntry> _entries = [];
    private bool _isFilling;
    private bool _isMounting;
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
        _search.Click += async (_, _) => await SearchPartitionsAsync(isThorough: false);
        _deleted.Click += async (_, _) => await SearchDeletedAsync();
        _deep.Click += async (_, _) => await AskDeepAsync();
        _enter.Click += async (_, _) => await EnterIntoTableAsync();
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
            _state,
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
        _table.ShowColumn(_state, false);
        _toolbar.Changed += (_, _) => ShowEntries();
        _save.Click += async (_, _) => await SaveAsync(isImage: false);
        _image.Click += async (_, _) => await SaveAsync(isImage: true);
        _disks.Click += async (_, _) => await SaveAsync(isImage: true, isDisk: true);
        _mount.Click += async (_, _) => await (MountService.Of(CurrentVolume) is { } mounted ? UnmountAsync(mounted) : MountAsync());
        _build.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowArray(_sources[_source.SelectedIndex].Array!.Letter, showBuild: true);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble);

        _preview = Look.Card(new StackPanel { Spacing = 8, Children = { _picture, _name, _facts } }, 12);
        _preview.VerticalAlignment = VerticalAlignment.Top;
        _preview.Margin = new Thickness(14, 26, 0, 0);
        _preview.IsVisible = false;
        _name.TextWrapping = TextWrapping.Wrap;
        Grid.SetColumn(_preview, 1);
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { _table, _preview } };
        var top = new StackPanel { Spacing = 12, Children = { _job, Look.Line(8, _source, _reopen, _search), _notes, _volumes, _unlock, _path } };
        Content = PageLayout.List(T("Retten", "Rescue"), T("Dateien ansehen und auf ein anderes Laufwerk kopieren. Auf die Platte selbst kommt höchstens ihre Partitionstabelle, und nur, wenn du es sagst.",
                "Look at the files and copy them to another drive. Nothing goes to the disk itself but its partition table, and only when you say so."),
            _toolbar, _message, body, new ActionBar { Children = { _save, _enter, _deleted, _deep, _mount, _image, _disks, _build } }, _count, top);
        DiskService.Changed += (_, _) => Ui.Post(RefreshSources);
        RescueService.Changed += (_, _) => Ui.Post(ShowJob);
        RescueService.ProgressChanged += (_, _) => Ui.Post(() => (_job.Content as CopyCard)?.Refresh());
        RescueService.Finished += (_, outcome) => Ui.Post(() => ShowOutcome(outcome));
        SearchService.Changed += (_, _) => Ui.Post(ShowJob);
        SearchService.ProgressChanged += (_, _) => Ui.Post(() => (_job.Content as SearchCard)?.Refresh());
        MountService.Changed += (_, _) => Ui.Post(UpdateActions);
        Refresh();
    }

    public ComboBox SourceChoice => _source;

    public ListBox Volumes => _volumes;

    public DataTable Table => _table;

    public InfoBar Message => _message;

    public InfoBar Notes => _notes;

    public Button SaveButton => _save;

    public Button BuildButton => _build;

    public Button MountButton => _mount;

    public Button ImageButton => _image;

    public Button DisksButton => _disks;

    public Button SearchButton => _search;

    public Button DeletedButton => _deleted;

    public Button DeepButton => _deep;

    public Button EnterButton => _enter;

    public ListToolbar Toolbar => _toolbar;

    internal CopyCard? Card => _job.Content as CopyCard;

    internal SearchCard? Searching => _job.Content as SearchCard;

    /// <summary>The field for the key of an encrypted volume.</summary>
    internal UnlockCard? Unlocking => _unlock.IsVisible ? _unlock.Content as UnlockCard : null;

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
            Select(RescueService.Current?.Source.Key);
            _ = ShowVolumeAsync();
        }
    }

    /// <summary>Opens an array (by its letter) or a disk (by its key), also the one that is open already.</summary>
    public async Task OpenAsync(string key)
    {
        // a disk of an array is not in the list, but its own page opens it, too
        _extra = Guid.TryParse(key, out var id) && DiskService.Find(id) is { Source: not null } disk ? new RescueSource(null, disk) : _extra;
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
        if ((RescueService.IsBusy || SearchService.IsBusy) && _opened is { } busy)
        {
            Select(busy.Source.Key);
            _message.Show(T("Hier wird noch gelesen. Warte, bis das fertig ist, oder brich es ab.", "Something is still being read here. Wait until that is finished, or cancel it."), InfoSeverity.Info);
            return;
        }

        if (MountService.Mounted.Count > 0 && _opened is { } shown)
        {
            // it stays in sight, with the button that takes the drive away
            Select(shown.Source.Key);
            _message.Show(F("{0} ist noch im System eingehängt. Beim Öffnen einer anderen Quelle verschwindet das Laufwerk, auch für Programme, die gerade daraus lesen.", "{0} is still mounted in the system. Opening another source takes the drive away, also from programs that are reading from it.",
                string.Join(", ", MountService.Mounted.Select(Texts.MountPath))), InfoSeverity.Warning);
            _message.ShowAction(T("Trennen und öffnen", "Unmount and open"), async () =>
            {
                foreach (var mounted in MountService.Mounted)
                {
                    await MountService.UnmountAsync(mounted);
                }

                await OpenAsync(source);
            });
            return;
        }

        Select(source.Key);
        _message.Hide();
        _source.IsEnabled = _reopen.IsEnabled = _search.IsEnabled = false;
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
        ShowUnlock();
        if (_toolbar.FilterIndex == OnlyDeleted && CurrentVolume?.DeletedFiles is null)
        {
            _toolbar.FilterIndex = 0;
        }

        if (CurrentVolume is not { } volume)
        {
            if (_opened is not null && SearchService.CanSearchPartitions(_opened))
            {
                // the deep search stands in the bar below
                _message.Show(T("In der Partitionstabelle steht nichts, das sich öffnen lässt. Vielleicht ging nur der Eintrag verloren.", "The partition table names nothing that can be opened. Maybe only the entry was lost."), InfoSeverity.Info);
                _message.ShowAction(T("Partitionen suchen", "Search partitions"), async () => await SearchPartitionsAsync(isThorough: false));
            }

            return;
        }

        if (!volume.HasFiles)
        {
            _entries = [];
            ShowPath();
            ShowEntries();
            if (Unlocking is null)
            {
                _message.Show(Texts.Problem(volume), InfoSeverity.Warning);
            }

            if (volume.Problem is OpenProblem.NoFiles or OpenProblem.Damaged && volume.Kind is not (ContentKind.BitLocker or ContentKind.Luks or ContentKind.Zfs) && SearchService.DeepPlaces(_opened).Any(place => place.Volume == volume))
            {
                _message.ShowAction(T("Tiefensuche …", "Deep search …"), async () => await AskDeepAsync());
            }

            return;
        }

        await LoadAsync(volume);
    }

    // ---- Encrypted volumes -----------------------------------------------------------------------------------------------------------------

    private void ShowUnlock()
    {
        var volume = CurrentVolume is { Problem: OpenProblem.Encrypted, Keys.Count: > 0 } closed ? closed : null;
        if (volume is not null && (_unlock.Content as UnlockCard)?.Volume != volume)
        {
            var card = new UnlockCard(volume);
            card.Unlocked += async (_, inside) => await ShowUnlockedAsync(inside);
            _unlock.Content = card;
        }

        _unlock.IsVisible = volume is not null;
        _unlock.Content = volume is null ? null : _unlock.Content; // what was typed goes with it
        _table.IsVisible = volume is null;
    }

    /// <summary>The key was right: what was in the volume, its first one with files chosen.</summary>
    private async Task ShowUnlockedAsync(IReadOnlyList<Volume> inside)
    {
        if (_opened is not { } opened)
        {
            return;
        }

        _isFilling = true;
        _volumes.ItemsSource = opened.Volumes;
        _volumes.SelectedItem = inside.FirstOrDefault(volume => volume.HasFiles) ?? inside.FirstOrDefault() ?? opened.Volumes.FirstOrDefault();
        _isFilling = false;
        await ShowVolumeAsync();
        if (inside.Any(volume => volume.HasFiles))
        {
            _message.Show(Texts.Unlocked(inside), InfoSeverity.Success);
        }
        else if (inside.Count == 0)
        {
            _message.Show(T("Der Schlüssel passt. Es fehlen noch andere Teile, bevor sich etwas öffnet.", "The key fits. Other parts are still missing before something opens."), InfoSeverity.Info);
        }
    }

    // ---- A drive of the system -------------------------------------------------------------------------------------------------------------

    /// <summary>Shows the volume in the Explorer or Finder.</summary>
    public async Task MountAsync()
    {
        if (CurrentVolume is not { } volume)
        {
            return;
        }

        (_isMounting, _mount.IsEnabled) = (true, false);
        _message.Show(T("Wird eingehängt …", "Mounting …"), InfoSeverity.Info);
        try
        {
            var mounted = await MountService.MountAsync(volume);
            _message.Show(Texts.Mounted(mounted), InfoSeverity.Success);
            _message.ShowAction(T("Öffnen", "Open"), () => FileSystemActions.Open(mounted.Path));
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _isMounting = false;
            UpdateActions();
        }
    }

    private async Task UnmountAsync(MountedVolume mounted)
    {
        (_isMounting, _mount.IsEnabled) = (true, false);
        await MountService.UnmountAsync(mounted);
        _isMounting = false;
        _message.Show(T("Das Laufwerk ist getrennt.", "The drive was taken away."), InfoSeverity.Info);
        UpdateActions();
    }

    // ---- Folders ---------------------------------------------------------------------------------------------------------------------------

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
        var volume = CurrentVolume;
        var isDeleted = _toolbar.FilterIndex == OnlyDeleted;
        _table.ShowColumn(_state, volume?.DeletedFiles is not null);
        _path.IsVisible = volume is { HasFiles: true } && !isDeleted; // the deleted files come from the whole volume
        var entries = isDeleted ? volume?.DeletedFiles ?? [] : _entries;
        var shown = entries.Where(entry => _toolbar.Matches(entry.Name)).Where(entry => _toolbar.FilterIndex switch { 1 => entry.IsFolder || Pictures.Contains(ExtensionOf(entry)), 2 => entry.IsFolder || Documents.Contains(ExtensionOf(entry)), _ => true });
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderByDescending(entry => entry.IsFolder).ThenByDescending(entry => entry.Size),
            2 => shown.OrderByDescending(entry => entry.IsFolder).ThenByDescending(entry => entry.Modified),
            _ => isDeleted ? shown.OrderBy(entry => entry.Path, StringComparer.CurrentCultureIgnoreCase) : shown,
        };
        _table.Items = [.. shown.Cast<object>()];
        _table.EmptyText = volume is not { HasFiles: true } ? _opened is null ? T("Noch nichts geöffnet.", "Nothing open yet.") : ""
            : isDeleted && volume.DeletedFiles is null ? SearchService.CanSearchDeleted(volume) ? T("Noch nicht gesucht. „Gelöschte suchen“ findet sie.", "Not searched yet. “Search deleted files” finds them.")
                : F("Auf {0} kann ThixRescue noch keine gelöschten Dateien suchen.", "ThixRescue cannot search for deleted files on {0} yet.", Texts.Content(volume.Kind))
            : entries.Count == 0 && isDeleted ? T("Keine gelöschten Dateien gefunden.", "No deleted files were found.") : entries.Count == 0 ? T("Dieser Ordner ist leer.", "This folder is empty.") : T("Nichts passt zur Suche.", "Nothing fits the search.");
        _count.Text = Texts.Count(_table.Items.Count, T("Eintrag", "entry"), T("Einträge", "entries"));
        _count.IsVisible = _table.Items.Count > 0;
        _toolbar.IsVisible = volume is { HasFiles: true };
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
            Texts.ConditionHint(entry.Condition),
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

    private async Task SaveAsync(bool isImage, bool isDisk = false)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = isImage ? T("Wohin soll das Image?", "Where should the image go?") : T("Wohin sollen die Dateien?", "Where should the files go?"), SuggestedStartLocation = _lastTarget is null ? null : await storage.TryGetFolderFromPathAsync(_lastTarget),
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } target)
        {
            SaveTo(target, isImage, isDisk);
        }
    }

    /// <summary>Saves the chosen files, or everything when none is chosen; or the volume itself as an image.</summary>
    /// <param name="isDisk">Not the volume, but the whole disks of virtual machines it lies on.</param>
    public void SaveTo(string target, bool isImage = false, bool isDisk = false)
    {
        if (CurrentVolume is not { } volume)
        {
            return;
        }

        _message.Hide();
        try
        {
            _ = isDisk ? RescueService.SaveDisks(volume, target) : isImage ? RescueService.SaveImage(volume, target) : RescueService.Save(volume, [.. _table.SelectedItems.Cast<FileEntry>()], target, isDeleted: _toolbar.FilterIndex == OnlyDeleted);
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
        if (SearchService.IsBusy)
        {
            _job.Content = Searching ?? new SearchCard();
            Searching!.Refresh();
        }
        else if (job is null)
        {
            _job.Content = null;
        }
        else if (Card?.Job != job)
        {
            _job.Content = new CopyCard(job);
        }

        _job.IsVisible = _job.Content is not null;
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

    // ---- Searching ------------------------------------------------------------------------------------------------------------------------

    /// <summary>Looks for partitions that are in no table; without anything open the chosen source is opened first.</summary>
    public async Task SearchPartitionsAsync(bool isThorough)
    {
        _message.Hide();
        if (RescueService.Current is null && _source.SelectedIndex >= 0)
        {
            await OpenAsync(_sources[_source.SelectedIndex]);
        }

        try
        {
            var before = _opened?.Volumes.Count ?? 0;
            var outcome = await SearchService.SearchPartitionsAsync(isThorough);
            if (_opened is { } opened && opened.Volumes.Count > before)
            {
                await ShowFoundAsync(opened);
            }

            var (text, hasFound) = Texts.Found(outcome);
            _message.Show(text, hasFound ? InfoSeverity.Success : InfoSeverity.Info);
            if (outcome.Members > 0)
            {
                _message.ShowAction(_opened?.Source.Array is null ? T("Zu den Verbünden", "To the arrays") : T("Neu öffnen", "Open again"), async () =>
                {
                    if (_opened?.Source is { Array: not null } source)
                    {
                        await OpenAsync(source);
                    }
                    else
                    {
                        (Ui.WindowOf(this) as MainWindow)?.ShowArrays();
                    }
                });
            }
            else if (!isThorough && _opened is not null)
            {
                _message.ShowAction(F("Gründlich suchen (etwa {0})", "Search thoroughly (about {0})", Ui.FormatDuration(TimeSpan.FromSeconds(Math.Max(60, _opened.SearchSize / SearchSpeed)))), async () => await SearchPartitionsAsync(isThorough: true));
            }
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    /// <summary>The volumes with the new ones; the first of them is shown.</summary>
    private async Task ShowFoundAsync(OpenedSource opened)
    {
        var known = (_volumes.ItemsSource as IEnumerable<Volume> ?? []).ToHashSet();
        _isFilling = true;
        _volumes.ItemsSource = opened.Volumes;
        _volumes.IsVisible = true;
        _volumes.SelectedItem = opened.Volumes.First(volume => !known.Contains(volume));
        _isFilling = false;
        await ShowVolumeAsync();
    }

    /// <summary>Looks for deleted files in the volume that is shown, and lists them.</summary>
    public async Task SearchDeletedAsync()
    {
        if (CurrentVolume is not { } volume)
        {
            return;
        }

        _message.Hide();
        try
        {
            var outcome = await SearchService.SearchDeletedAsync(volume);
            if (CurrentVolume == volume)
            {
                _toolbar.FilterIndex = outcome.Found > 0 ? OnlyDeleted : _toolbar.FilterIndex;
                await LoadAsync(volume); // the folders show them, too
                _message.Show(Texts.Found(outcome, volume), outcome.Found > 0 ? InfoSeverity.Success : InfoSeverity.Info);
                _message.ShowAction(T("Tiefensuche …", "Deep search …"), async () => await AskDeepAsync());
            }
        }
        catch (OperationCanceledException)
        {
            _message.Show(T("Abgebrochen.", "Canceled."), InfoSeverity.Info);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    /// <summary>Asks where the deep search should look, then starts it.</summary>
    private async Task AskDeepAsync()
    {
        if (_opened is { } opened && SearchService.DeepPlaces(opened).Count > 0 && await Dialogs.DeepSearchDialog.AskAsync(Ui.WindowOf(this), opened, CurrentVolume) is { } choice)
        {
            await SearchDeepAsync(choice);
        }
    }

    /// <summary>Reads everything and shows what it has found as a volume of its own.</summary>
    public async Task SearchDeepAsync(Dialogs.DeepSearchChoice choice)
    {
        _message.Hide();
        try
        {
            var outcome = await SearchService.SearchDeepAsync(choice.Place, choice.IsOnlyFree, choice.IsGoingOn);
            if (_opened is { } opened && outcome.Volume is { } found && opened.Volumes.Contains(found))
            {
                _isFilling = true;
                _volumes.ItemsSource = opened.Volumes;
                _volumes.IsVisible = true;
                _volumes.SelectedItem = found;
                _toolbar.FilterIndex = 0;
                _isFilling = false;
                await ShowVolumeAsync();
            }

            _message.Show(Texts.Found(outcome), outcome.Found > 0 ? InfoSeverity.Success : InfoSeverity.Info);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    /// <summary>Writes the found partition into the table of its disk: after the checks, after the question, with a way back.</summary>
    private async Task EnterIntoTableAsync()
    {
        _message.Hide();
        try
        {
            var plan = TableService.Plan([CurrentVolume!]);
            if (await Dialogs.ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Partition in die Tabelle schreiben?", "Write the partition into the table?"), Texts.Question(plan), T("Tabelle schreiben", "Write the table"), isDestructive: true, icon: "hard-drive"))
            {
                await WriteAsync(plan);
            }
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    /// <summary>The answer was yes.</summary>
    public async Task WriteAsync(TablePlan plan)
    {
        _message.Hide();
        try
        {
            var backup = await TableService.WriteAsync(plan);
            await ReopenAsync();
            _message.Show(T("Die Partition steht wieder in der Tabelle. Das Laufwerk erscheint gleich im System.", "The partition is in the table again. The volume will show up in the system shortly."), InfoSeverity.Success);
            _message.ShowAction(T("Rückgängig machen", "Undo"), async () => await UndoAsync(backup));
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private async Task UndoAsync(TableBackup backup)
    {
        try
        {
            await TableService.UndoAsync(backup);
            await ReopenAsync();
            _message.Show(T("Die alte Tabelle steht wieder da.", "The old table is back."), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private async Task ReopenAsync()
    {
        if (_opened?.Source.Key is { } key)
        {
            await OpenAsync(key);
        }
    }

    // ---- The rest ------------------------------------------------------------------------------------------------------------------------

    private void RefreshSources()
    {
        var key = _source.SelectedIndex >= 0 && _source.SelectedIndex < _sources.Count ? _sources[_source.SelectedIndex].Key : RescueService.Current?.Source.Key;
        _sources = RescueService.Sources();
        _sources = _extra is null || _sources.Any(source => source.Key == _extra.Key) ? _sources : [.. _sources, _extra];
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
        var isFree = !RescueService.IsBusy && !SearchService.IsBusy && !AccessPolicy.IsReadingDisabled;
        var isDeleted = _toolbar.FilterIndex == OnlyDeleted;
        var canSave = CurrentVolume is { HasFiles: true } && (isDeleted ? _table.Items.Count : _entries.Count) > 0 && isFree;
        _save.IsEnabled = canSave;
        _save.Content = new IconLabel { Icon = "save", Text = _table.SelectedItems.Count == 0 ? isDeleted ? T("Alle gelöschten speichern nach …", "Save all deleted files to …") : T("Alles speichern nach …", "Save everything to …") : T("Auswahl speichern nach …", "Save selection to …") };
        _reopen.IsEnabled = _source.SelectedIndex >= 0 && isFree;
        _search.IsEnabled = _source.SelectedIndex >= 0 && isFree && (_opened is null || SearchService.CanSearchPartitions(_opened));
        var mounted = MountService.Of(CurrentVolume);
        _mount.IsVisible = mounted is not null || MountService.CanMount(CurrentVolume);
        _mount.IsEnabled = !_isMounting && !AccessPolicy.IsReadingDisabled;
        _mount.Content = mounted is null ? new IconLabel { Icon = "monitor", Text = T("Als Laufwerk einhängen", "Mount as a drive") } : new IconLabel { Icon = "x", Text = F("{0} trennen", "Unmount {0}", Texts.MountPath(mounted)) };
        _image.IsVisible = RescueService.CanSaveImage(CurrentVolume);
        _image.IsEnabled = isFree;
        _disks.IsVisible = RescueService.CanSaveDisks(CurrentVolume);
        _disks.IsEnabled = isFree;
        _disks.Content = new IconLabel { Icon = "server", Text = CurrentVolume?.Disks.Count > 1 ? F("{0} VM-Festplatten speichern …", "Save {0} VM disks …", CurrentVolume.Disks.Count) : T("VM-Festplatte speichern …", "Save the VM disk …") };
        _deleted.IsVisible = SearchService.CanSearchDeleted(CurrentVolume);
        _deleted.IsEnabled = isFree;
        _deep.IsVisible = SearchService.DeepPlaces(_opened).Count > 0;
        _deep.IsEnabled = isFree;
        _enter.IsVisible = CurrentVolume is { } volume && TableService.CanEnter(volume);
        _enter.IsEnabled = isFree;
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

    /// <summary>The kind of a file; for one from the list of the deleted ones the folder it was in.</summary>
    private string DetailOf(FileEntry entry) => _toolbar.FilterIndex == OnlyDeleted && entry.Path.LastIndexOf('/') is > 0 and var slash ? entry.Path[..slash] : KindOf(entry);

    private static string KindOf(FileEntry entry) => entry.Kind switch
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
