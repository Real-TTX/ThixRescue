using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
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
/// "Retten", as a file manager: at the left every array and disk that can be opened, below the opened one its volumes and their folders, below the tree the preview of the chosen file; at the right
/// the way to the folder, its files in close rows and a line that says how many. "Speichern nach …" saves the chosen files – or everything – to another drive, or the whole volume as an image. An
/// encrypted one is opened with its key; an opened one can be shown by the system as a drive of its own. Lost partitions and deleted files are searched from here; a found partition can be entered into
/// the table of its disk again.
/// </summary>
public sealed class RescuePage : UserControl, IRescuePage
{
    private const int MaximumPicture = 40 * 1024 * 1024;
    private const int OnlyDeleted = 3;
    private const double SearchSpeed = 150e6;
    private const double TreeWidth = 236;

    private static readonly string[] Pictures = [".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".avif", ".tif", ".tiff", ".psd", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".raf", ".pef", ".mp4", ".mov", ".avi", ".mkv", ".webm", ".m4v", ".mts", ".m2ts", ".ts", ".mpg", ".wmv", ".flv", ".3gp"];
    private static readonly string[] Shown = [".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp"];
    private static readonly string[] Documents = [".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp", ".txt", ".rtf", ".csv", ".md", ".html", ".xml", ".epub", ".eml", ".msg", ".vcf", ".ics"];

    private readonly FolderTree _tree = new();
    private readonly Button _back = Bar("back", T("Zurück (Alt+Links)", "Back (Alt+Left)"));
    private readonly Button _forward = Bar("arrow-right", T("Vor (Alt+Rechts)", "Forward (Alt+Right)"));
    private readonly Button _up = Bar("arrow-up", T("Eine Ebene höher (Rücktaste)", "Up one level (Backspace)"));
    private readonly Button _reopen = Bar("refresh", T("Neu öffnen (F5)", "Open again (F5)"));
    private readonly StackPanel _path = new() { Orientation = Orientation.Horizontal, Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly ScrollViewer _pathScroll = new() { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    private readonly Border _pathBox;
    private readonly ListToolbar _toolbar = new(T("In diesem Ordner suchen", "Search in this folder"),
        [T("Alle Dateien", "All files"), T("Bilder und Videos", "Pictures and videos"), T("Dokumente", "Documents"), T("Gelöschte und gefundene", "Deleted and found")]);
    private readonly InfoBar _message = new();
    private readonly InfoBar _notes = new();
    private readonly DataTable _table;
    private readonly TableColumn _name;
    private readonly TableColumn _kind;
    private readonly TableColumn _folder;
    private readonly TableColumn _size;
    private readonly TableColumn _modified;
    private readonly TableColumn _state = new(T("Zustand", "State"), new GridLength(92), row => Texts.Condition(((FileEntry)row).Condition) is var (state, _) && state.Length > 0 ? OneLine(state) : new Panel());
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _where = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ContentControl _job = new() { IsVisible = false };
    private readonly ContentControl _unlock = new() { IsVisible = false, Margin = new Thickness(12) };
    private readonly Border _preview;
    private readonly Image _picture = new() { MaxHeight = 150, Stretch = Stretch.Uniform };
    private readonly TextBlock _name2 = Look.Strong("", MatTokens.Type.FsSm);
    private readonly TextBlock _facts = Look.Muted("", MatTokens.Type.FsXs);
    private readonly Button _save = PageLayout.Primary("save", T("Alles speichern nach …", "Save everything to …"));
    private readonly Button _search = PageLayout.Button("search", T("Partitionen suchen", "Search partitions"));
    private readonly Button _mount = PageLayout.Button("monitor", T("Als Laufwerk einhängen", "Mount as a drive"));
    private readonly Button _image = PageLayout.Button("archive", T("Als Image speichern …", "Save as an image …"));
    private readonly Button _disks = PageLayout.Button("server", T("VM-Festplatte speichern …", "Save the VM disk …"));
    private readonly Button _deleted = PageLayout.Button("trash", T("Gelöschte suchen", "Search deleted files"));
    private readonly Button _deep = PageLayout.Button("zoom-in", T("Tiefensuche …", "Deep search …"));
    private readonly Button _enter = PageLayout.Button("hard-drive", T("In Tabelle eintragen …", "Enter into the table …"));
    private readonly Button _build = PageLayout.Button("layers", T("Aufbau", "Build"));

    private readonly Stack<Place> _backward = new();
    private readonly Stack<Place> _onward = new();
    private readonly Dictionary<(Volume Volume, string Path), IReadOnlyList<FileEntry>> _read = [];
    private IReadOnlyList<RescueSource> _sources = [];
    private RescueSource? _extra;
    private Volume? _volume;
    private List<FileEntry> _folders = [];
    private IReadOnlyList<FileEntry> _entries = [];
    private TableColumn? _sortColumn;
    private bool _isDescending;
    private bool _isMounting;
    private bool _isOpening;
    private int _previewNumber;
    private string? _lastTarget;
    private OpenedSource? _opened;

    public RescuePage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _name = new TableColumn(T("Name", "Name"), new GridLength(1, GridUnitType.Star), row => NameCell((FileEntry)row), CanSort: true);
        _kind = new TableColumn(T("Typ", "Type"), new GridLength(104), row => OneLine(KindOf((FileEntry)row)), CanSort: true);
        _folder = new TableColumn(T("Ordner", "Folder"), new GridLength(150), row => OneLine(FolderOf((FileEntry)row)));
        _size = new TableColumn(T("Größe", "Size"), new GridLength(70), row => OneLine(((FileEntry)row).Kind == FileKind.File ? Ui.FormatSize(((FileEntry)row).Size) : ""), HorizontalAlignment.Right, CanSort: true);
        _modified = new TableColumn(T("Geändert", "Modified"), new GridLength(116), row => OneLine(((FileEntry)row).Modified is { } time ? Ui.FormatDateTime(time) : ""), CanSort: true);
        _table = new DataTable([_name, _state, _folder, _kind, _size, _modified], T("Dateien", "Files"), pageSize: 100_000) { IsPlain = true, KeyOf = row => ((FileEntry)row).Path };
        _table.ShowColumn(_state, false);
        _table.ShowColumn(_folder, false);
        _table.HeaderClicked += (_, column) =>
        {
            (_sortColumn, _isDescending) = (column, column == _sortColumn && !_isDescending);
            _table.ShowSort(_sortColumn, _isDescending);
            ShowEntries();
        };
        _table.SelectionChanged += async (_, _) =>
        {
            UpdateActions();
            await ShowPreviewAsync();
        };
        _table.RowActivated += async (_, row) =>
        {
            if (row is FileEntry { IsFolder: true } folder && _volume is { } volume)
            {
                await GoAsync(volume, [.. _folders, folder]);
            }
        };

        _tree.LoadFolders = ListAsync;
        _tree.Activated += async (_, node) => await OnTreeAsync(node);
        _back.Click += async (_, _) => await StepAsync(_backward, _onward);
        _forward.Click += async (_, _) => await StepAsync(_onward, _backward);
        _up.Click += async (_, _) => await UpAsync();
        _reopen.Click += async (_, _) => await ReopenAsync();
        _search.Click += async (_, _) => await SearchPartitionsAsync(isThorough: false);
        _deleted.Click += async (_, _) => await SearchDeletedAsync();
        _deep.Click += async (_, _) => await AskDeepAsync();
        _enter.Click += async (_, _) => await EnterIntoTableAsync();
        _toolbar.Changed += (_, _) => ShowEntries();
        _save.Click += async (_, _) => await SaveAsync(isImage: false);
        _image.Click += async (_, _) => await SaveAsync(isImage: true);
        _disks.Click += async (_, _) => await SaveAsync(isImage: true, isDisk: true);
        _mount.Click += async (_, _) => await (MountService.Of(CurrentVolume) is { } mounted ? UnmountAsync(mounted) : MountAsync());
        _build.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowArray(_opened!.Source.Array!.Letter, showBuild: true);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble);

        // the toolbar of the lists, made small for the bar of the explorer
        _toolbar.Margin = new Thickness(0);
        foreach (var child in _toolbar.Children)
        {
            child.Margin = new Thickness(6, 0, 0, 0);
        }

        _toolbar.Search.Width = 160;
        _toolbar.Filter!.MinWidth = 0;
        _toolbar.Filter.Width = 142;
        _toolbar.VerticalAlignment = VerticalAlignment.Center;

        _pathScroll.Content = _path;
        _pathBox = new Border { Child = _pathScroll, Padding = new Thickness(6, 0), Height = 32, ClipToBounds = true, BorderThickness = new Thickness(1) };
        _pathBox.Use(Border.BackgroundProperty, "Mat.Surface");
        _pathBox.Use(Border.BorderBrushProperty, "Mat.Border");
        _pathBox.Use(Border.CornerRadiusProperty, "Mat.Radius");
        AutomationProperties.SetName(_pathBox, T("Pfad", "Path"));

        _preview = new Border { Child = new StackPanel { Spacing = 6, Children = { _picture, _name2, _facts } }, Padding = new Thickness(12), Margin = new Thickness(8, 0, 8, 8), BorderThickness = new Thickness(1), IsVisible = false };
        _preview.Use(Border.BackgroundProperty, "Mat.Surface2");
        _preview.Use(Border.BorderBrushProperty, "Mat.Border");
        _preview.Use(Border.CornerRadiusProperty, "Mat.Radius");
        _name2.TextWrapping = TextWrapping.Wrap;

        Content = Layout();
        DiskService.Changed += (_, _) => Ui.Post(RefreshSources);
        RescueService.Changed += (_, _) => Ui.Post(ShowJob);
        RescueService.ProgressChanged += (_, _) => Ui.Post(() => (_job.Content as CopyCard)?.Refresh());
        RescueService.Finished += (_, outcome) => Ui.Post(() => ShowOutcome(outcome));
        SearchService.Changed += (_, _) => Ui.Post(ShowJob);
        SearchService.ProgressChanged += (_, _) => Ui.Post(() => (_job.Content as SearchCard)?.Refresh());
        MountService.Changed += (_, _) => Ui.Post(UpdateActions);
        Refresh();
    }

    /// <summary>A place to go back to: a volume and the folders down to where the person was.</summary>
    private sealed record Place(Volume Volume, IReadOnlyList<FileEntry> Folders);

    public FolderTree Tree => _tree;

    /// <summary>The name of what is open ("Verbund A · RAID 5 · …"); empty for nothing.</summary>
    public string SourceName => _opened is null ? "" : Texts.Source(_opened.Source);

    /// <summary>The volumes of what is open.</summary>
    public IReadOnlyList<Volume> VolumeList => _opened?.Volumes ?? [];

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

    public Button UpButton => _up;

    public Button BackButton => _back;

    public ListToolbar Toolbar => _toolbar;

    internal CopyCard? Card => _job.Content as CopyCard;

    internal SearchCard? Searching => _job.Content as SearchCard;

    /// <summary>The field for the key of an encrypted volume.</summary>
    internal UnlockCard? Unlocking => _unlock.IsVisible ? _unlock.Content as UnlockCard : null;

    /// <summary>The names in the path line ("volume_1", "Fotos").</summary>
    public IReadOnlyList<string> PathNames => [.. _path.Children.OfType<Button>().Select(button => button.Content as string ?? "")];

    /// <summary>The volume whose files are shown.</summary>
    public Volume? CurrentVolume => _volume;

    /// <summary>What the line below the files says (tests).</summary>
    public string CountText => _count.Text ?? "";

    private Grid Layout()
    {
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto,*,Auto"), ColumnSpacing = 2, Margin = new Thickness(8, 8, 8, 6) };
        Place(bar, _back, 0);
        Place(bar, _forward, 1);
        Place(bar, _up, 2);
        Place(bar, _reopen, 3);
        _pathBox.Margin = new Thickness(6, 0, 0, 0);
        Place(bar, _pathBox, 4);
        Place(bar, _toolbar, 5);

        var status = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 16, Margin = new Thickness(14, 5, 14, 7) };
        _count.Themed("MatText.Muted");
        _count.FontSize = MatTokens.Type.FsXs;
        _where.Themed("MatText.Muted");
        _where.FontSize = MatTokens.Type.FsXs;
        _where.HorizontalAlignment = HorizontalAlignment.Right;
        Place(status, _count, 0);
        Place(status, _where, 1);

        _table.Margin = new Thickness(6, 4, 6, 0);
        var files = new Grid { Children = { _table, _unlock } };
        var right = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto") };
        right.Children.Add(bar);
        var under = Line(horizontal: true);
        Grid.SetRow(under, 1);
        right.Children.Add(under);
        Grid.SetRow(files, 2);
        right.Children.Add(files);
        var above = Line(horizontal: true);
        above.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetRow(above, 3);
        right.Children.Add(above);
        Grid.SetRow(status, 3);
        right.Children.Add(status);

        _tree.Margin = new Thickness(6, 8, 6, 8);
        var left = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Width = TreeWidth, Children = { _tree } };
        Grid.SetRow(_preview, 1);
        left.Children.Add(_preview);
        left.Use(Panel.BackgroundProperty, "Mat.Surface2");

        var divider = Line(horizontal: false);
        Grid.SetColumn(divider, 1);
        Grid.SetColumn(right, 2);
        var explorer = new Border
        {
            BorderThickness = new Thickness(1), ClipToBounds = true,
            Child = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"), Children = { left, divider, right } },
        };
        explorer.Use(Border.BorderBrushProperty, "Mat.Border");
        explorer.Use(Border.CornerRadiusProperty, "Mat.RadiusLg");
        explorer.Use(Border.BackgroundProperty, "Mat.Surface");

        var page = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"), Margin = PageLayout.PageMargin };
        page.Children.Add(new TextBlock { Text = T("Retten", "Rescue"), Margin = new Thickness(0, 0, 0, 4) }.Themed("MatText.PageTitle"));
        var intro = new TextBlock
        {
            Text = T("Dateien ansehen und auf ein anderes Laufwerk kopieren. Auf die Platte selbst kommt höchstens ihre Partitionstabelle, und nur, wenn du es sagst.",
                "Look at the files and copy them to another drive. Nothing goes to the disk itself but its partition table, and only when you say so."),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
        }.Themed("MatText.Muted");
        Grid.SetRow(intro, 1);
        page.Children.Add(intro);
        var top = new StackPanel { Spacing = 10, Children = { _job, _notes, _message } };
        _notes.Margin = _message.Margin = new Thickness(0);
        top.Margin = new Thickness(0, 0, 0, 10);
        Grid.SetRow(top, 2);
        page.Children.Add(top);
        Grid.SetRow(explorer, 3);
        page.Children.Add(explorer);
        var actions = new ActionBar { Children = { _save, _search, _enter, _deleted, _deep, _mount, _image, _disks, _build }, Margin = new Thickness(0, 12, 0, 0) };
        Grid.SetRow(actions, 4);
        page.Children.Add(actions);
        return page;

        static void Place(Grid grid, Control control, int column)
        {
            Grid.SetColumn(control, column);
            grid.Children.Add(control);
        }
    }

    private static Rectangle Line(bool horizontal)
    {
        var line = new Rectangle { Height = horizontal ? 1 : double.NaN, Width = horizontal ? double.NaN : 1 };
        line.Use(Shape.FillProperty, "Mat.Border");
        return line;
    }

    private static Button Bar(string icon, string tip)
    {
        var button = new Button { Content = new MatIcon { Icon = icon, Size = 16 }, Width = 32, Height = 32, Padding = new Thickness(0), MinHeight = 0 }.Themed("MatButton.Ghost");
        ToolTip.SetTip(button, tip);
        AutomationProperties.SetName(button, tip);
        return button;
    }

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

    private async Task OnTreeAsync(FolderNode node)
    {
        if (node.Source is { } source)
        {
            if (_opened?.Source.Key != source.Key && !_isOpening)
            {
                await OpenAsync(source);
            }

            return;
        }

        if (node.Volume is { } volume)
        {
            await GoAsync(volume, node.Path);
        }
    }

    private async Task OpenAsync(RescueSource source)
    {
        if ((RescueService.IsBusy || SearchService.IsBusy) && _opened is not null)
        {
            ShowTree();
            _message.Show(T("Hier wird noch gelesen. Warte, bis das fertig ist, oder brich es ab.", "Something is still being read here. Wait until that is finished, or cancel it."), InfoSeverity.Info);
            return;
        }

        if (MountService.Mounted.Count > 0 && _opened is not null)
        {
            // it stays in sight, with the button that takes the drive away
            ShowTree();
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

        _message.Hide();
        _isOpening = true;
        ShowOpened(null);
        _notes.Show(F("{0} wird geöffnet …", "Opening {0} …", Texts.SourceName(source)), InfoSeverity.Info);
        try
        {
            ShowOpened(await RescueService.OpenAsync(source));
            await ShowVolumeAsync();
        }
        catch (BusinessException exception)
        {
            _notes.Hide();
            _message.Show(exception.Message, exception.Field == "Build" ? InfoSeverity.Info : InfoSeverity.Error);
            if (exception.Field == "Build" && source.Array is { } array)
            {
                _message.ShowAction(T("Zum Aufbau", "To the build"), () => (Ui.WindowOf(this) as MainWindow)?.ShowArray(array.Letter, showBuild: true));
            }
        }
        finally
        {
            _isOpening = false;
            ShowTree();
            UpdateActions();
        }
    }

    /// <summary>The opened source with its volumes; null for none.</summary>
    private void ShowOpened(OpenedSource? opened)
    {
        _opened = opened;
        _volume = opened?.Volumes.FirstOrDefault();
        _folders = [];
        _entries = [];
        _read.Clear();
        _backward.Clear();
        _onward.Clear();
        ShowPath();
        ShowEntries();
        var notes = opened is null ? null : Texts.Notes(opened);
        if (notes is { } note)
        {
            _notes.Show(note.Text, note.IsWarning ? InfoSeverity.Warning : InfoSeverity.Info);
        }
        else if (opened is not null || !_isOpening)
        {
            _notes.Hide();
        }

        ShowTree();
        UpdateActions();
    }

    /// <summary>Shows another volume (tests and the snapshots; the person clicks it in the tree).</summary>
    public Task ChooseVolumeAsync(Volume volume) => GoAsync(volume, []);

    /// <summary>The root of the chosen volume, or why it has none.</summary>
    public async Task ShowVolumeAsync()
    {
        _folders = [];
        _message.Hide();
        ShowUnlock();
        if (_toolbar.FilterIndex == OnlyDeleted && CurrentVolume?.DeletedFiles is null)
        {
            _toolbar.FilterIndex = 0;
        }

        if (CurrentVolume is not { } volume)
        {
            ShowPath();
            ShowEntries();
            if (_opened is not null && SearchService.CanSearchPartitions(_opened))
            {
                // the deep search stands in the bar below
                _message.Show(T("In der Partitionstabelle steht nichts, das sich öffnen lässt. Vielleicht ging nur der Eintrag verloren.", "The partition table names nothing that can be opened. Maybe only the entry was lost."), InfoSeverity.Info);
                _message.ShowAction(T("Partitionen suchen", "Search partitions"), async () => await SearchPartitionsAsync(isThorough: false));
            }

            ShowTree();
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

            ShowTree();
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

        _volume = inside.FirstOrDefault(volume => volume.HasFiles) ?? inside.FirstOrDefault() ?? opened.Volumes.FirstOrDefault();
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

    /// <summary>Goes down through these folders from where the page is.</summary>
    public async Task EnterAsync(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            if (_volume is { } volume && _entries.FirstOrDefault(entry => entry.IsFolder && entry.Name == name) is { } folder)
            {
                await GoAsync(volume, [.. _folders, folder]);
            }
        }
    }

    /// <summary>Shows a folder (or the root) of a volume; where the person was can be gone back to.</summary>
    private async Task GoAsync(Volume volume, IReadOnlyList<FileEntry> folders, bool isRemembered = true)
    {
        if (volume == _volume && folders.Select(folder => folder.Path).SequenceEqual(_folders.Select(folder => folder.Path)) && _toolbar.FilterIndex != OnlyDeleted)
        {
            return;
        }

        if (isRemembered && _volume is { } before)
        {
            _backward.Push(new Place(before, [.. _folders]));
            _onward.Clear();
        }

        _toolbar.Search.Text = "";
        if (volume != _volume)
        {
            _volume = volume;
            await ShowVolumeAsync();
            if (folders.Count == 0 || !volume.HasFiles)
            {
                return;
            }
        }

        if (_toolbar.FilterIndex == OnlyDeleted)
        {
            _toolbar.FilterIndex = 0; // a folder shows its files, the deleted ones among them
        }

        _folders = [.. folders];
        await LoadAsync(volume);
    }

    private async Task StepAsync(Stack<Place> from, Stack<Place> to)
    {
        if (from.Count == 0 || _volume is not { } volume)
        {
            return;
        }

        to.Push(new Place(volume, [.. _folders]));
        var place = from.Pop();
        await GoAsync(place.Volume, place.Folders, isRemembered: false);
    }

    private async Task UpAsync()
    {
        if (_volume is { } volume && _folders.Count > 0)
        {
            await GoAsync(volume, _folders[..^1]);
        }
    }

    private async Task<IReadOnlyList<FileEntry>> ListAsync(Volume volume, FileEntry? folder)
    {
        var key = (volume, folder?.Path ?? "");
        if (!_read.TryGetValue(key, out var entries))
        {
            entries = await RescueService.ListAsync(volume, folder);
            _read[key] = entries;
        }

        return entries;
    }

    private async Task LoadAsync(Volume volume)
    {
        var folder = _folders.LastOrDefault();
        _message.Hide();
        ShowPath();
        try
        {
            var entries = await ListAsync(volume, folder);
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
        ShowTree();
    }

    private void ShowEntries()
    {
        var volume = CurrentVolume;
        var isDeleted = _toolbar.FilterIndex == OnlyDeleted;
        _table.ShowColumn(_state, volume?.DeletedFiles is not null);
        _table.ShowColumn(_folder, isDeleted);
        _table.ShowColumn(_kind, !isDeleted);
        _pathBox.IsVisible = volume is { HasFiles: true } && !isDeleted; // the deleted files come from the whole volume
        var entries = isDeleted ? volume?.DeletedFiles ?? [] : _entries;
        var shown = entries.Where(entry => _toolbar.Matches(entry.Name)).Where(entry => _toolbar.FilterIndex switch { 1 => entry.IsFolder || Pictures.Contains(ExtensionOf(entry)), 2 => entry.IsFolder || Documents.Contains(ExtensionOf(entry)), _ => true });
        shown = _sortColumn is null ? isDeleted ? shown.OrderBy(entry => entry.Path, StringComparer.CurrentCultureIgnoreCase) : shown : Sorted(shown);
        _table.Items = [.. shown.Cast<object>()];
        _table.EmptyText = volume is not { HasFiles: true } ? _opened is null ? T("Links einen Verbund oder eine Platte anklicken, dann erscheinen hier die Dateien.", "Click an array or disk at the left, and its files appear here.") : ""
            : isDeleted && volume.DeletedFiles is null ? SearchService.CanSearchDeleted(volume) ? T("Noch nicht gesucht. „Gelöschte suchen“ findet sie.", "Not searched yet. “Search deleted files” finds them.")
                : F("Auf {0} kann ThixRescue noch keine gelöschten Dateien suchen.", "ThixRescue cannot search for deleted files on {0} yet.", Texts.Content(volume.Kind))
            : entries.Count == 0 && isDeleted ? T("Keine gelöschten Dateien gefunden.", "No deleted files were found.") : entries.Count == 0 ? T("Dieser Ordner ist leer.", "This folder is empty.") : T("Nichts passt zur Suche.", "Nothing fits the search.");
        _toolbar.IsVisible = volume is { HasFiles: true };
        ShowCount();
        UpdateActions();
    }

    /// <summary>Folders first, then by the column that was clicked.</summary>
    private IEnumerable<FileEntry> Sorted(IEnumerable<FileEntry> entries)
    {
        var folders = entries.OrderByDescending(entry => entry.IsFolder);
        return (_sortColumn, _isDescending) switch
        {
            var (column, down) when column == _size => down ? folders.ThenByDescending(entry => entry.Size) : folders.ThenBy(entry => entry.Size),
            var (column, down) when column == _modified => down ? folders.ThenByDescending(entry => entry.Modified) : folders.ThenBy(entry => entry.Modified),
            var (column, down) when column == _kind => down ? folders.ThenByDescending(KindOf, StringComparer.CurrentCultureIgnoreCase) : folders.ThenBy(KindOf, StringComparer.CurrentCultureIgnoreCase),
            (_, true) => folders.ThenByDescending(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => folders.ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase),
        };
    }

    /// <summary>"7 Einträge", or what is chosen of them; at the right where they lie.</summary>
    private void ShowCount()
    {
        var chosen = _table.SelectedItems.OfType<FileEntry>().ToList();
        var count = Texts.Count(_table.Items.Count, T("Eintrag", "entry"), T("Einträge", "entries"));
        var bytes = chosen.Where(entry => entry.Kind == FileKind.File).Sum(entry => entry.Size);
        _count.Text = chosen.Count == 0 ? count : F("{0} von {1} ausgewählt", "{0} of {1} selected", chosen.Count, count) + (bytes > 0 ? $", {Ui.FormatSize(bytes)}" : "");
        _count.IsVisible = _table.Items.Count > 0;
        _where.Text = CurrentVolume is { } volume ? $"{Texts.VolumeName(volume)} · {Texts.VolumeLine(volume)}" : _opened is null ? "" : Texts.Source(_opened.Source);
    }

    // ---- The path ----------------------------------------------------------------------------------------------------------------------

    private void ShowPath()
    {
        _path.Children.Clear();
        _pathBox.IsVisible = CurrentVolume is { HasFiles: true };
        if (CurrentVolume is not { } volume)
        {
            return;
        }

        _path.Children.Add(new MatIcon { Icon = "hard-drive", Size = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0) }.Use(MatIcon.ForegroundProperty, "Mat.TextMuted"));
        Add(Texts.VolumeName(volume), 0);
        for (var index = 0; index < _folders.Count; index++)
        {
            _path.Children.Add(new MatIcon { Icon = "chevron-right", Size = 12, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.TextMuted"));
            Add(_folders[index].Name, index + 1);
        }

        // a long way shows its end, where the person is
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _pathScroll.ScrollToEnd(), Avalonia.Threading.DispatcherPriority.Loaded);

        void Add(string name, int depth)
        {
            var part = new Button { Content = name, Padding = new Thickness(6, 2), MinHeight = 0, VerticalAlignment = VerticalAlignment.Center }.Themed("MatButton.Ghost");
            part.Click += async (_, _) => await GoAsync(volume, _folders[..depth]);
            _path.Children.Add(part);
        }
    }

    private void ShowTree() => _ = _tree.Show(_sources, _opened, _volume, _folders);

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox)
        {
            return;
        }

        if (e.Key == Key.F5 && _opened is not null)
        {
            e.Handled = true;
            await ReopenAsync();
        }
        else if (e.Key == Key.Back && _folders.Count > 0 || e.Key == Key.Up && e.KeyModifiers == KeyModifiers.Alt)
        {
            e.Handled = true;
            await UpAsync();
        }
        else if (e.Key == Key.Left && e.KeyModifiers == KeyModifiers.Alt)
        {
            e.Handled = true;
            await StepAsync(_backward, _onward);
        }
        else if (e.Key == Key.Right && e.KeyModifiers == KeyModifiers.Alt)
        {
            e.Handled = true;
            await StepAsync(_onward, _backward);
        }
    }

    // ---- Preview -----------------------------------------------------------------------------------------------------------------------

    private async Task ShowPreviewAsync()
    {
        ShowCount();
        var number = ++_previewNumber;
        var entry = _table.SelectedItems.Count == 1 ? _table.SelectedItem as FileEntry : null;
        _preview.IsVisible = entry is not null;
        _picture.Source = null;
        _picture.IsVisible = false;
        if (entry is null || CurrentVolume is not { } volume)
        {
            return;
        }

        _name2.Text = entry.Name;
        _facts.Text = string.Join("\n", new[]
        {
            KindOf(entry), entry.Kind == FileKind.File ? Ui.FormatSize(entry.Size) : "", entry.Modified is { } time ? Ui.FormatDateTime(time) : "", entry.Kind == FileKind.Link ? F("Verweis auf {0}", "Link to {0}", entry.Target) : "",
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

    /// <summary>Looks for partitions that are in no table in what is open.</summary>
    public async Task SearchPartitionsAsync(bool isThorough)
    {
        _message.Hide();
        try
        {
            var before = _opened?.Volumes.Count ?? 0;
            var outcome = await SearchService.SearchPartitionsAsync(isThorough);
            if (_opened is { } opened && opened.Volumes.Count > before)
            {
                await ShowFoundAsync(opened, before);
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
    private async Task ShowFoundAsync(OpenedSource opened, int before)
    {
        _volume = opened.Volumes[before];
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
                _read.Clear(); // the folders show them, too
                _toolbar.FilterIndex = outcome.Found > 0 ? OnlyDeleted : _toolbar.FilterIndex;
                await LoadAsync(volume);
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
                _toolbar.FilterIndex = 0;
                _volume = found;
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
        _sources = RescueService.Sources();
        _sources = _extra is null || _sources.Any(source => source.Key == _extra.Key) ? _sources : [.. _sources, _extra];
        ShowTree();
        UpdateActions();
    }

    private void UpdateActions()
    {
        var isFree = !RescueService.IsBusy && !SearchService.IsBusy && !AccessPolicy.IsReadingDisabled;
        var isDeleted = _toolbar.FilterIndex == OnlyDeleted;
        var canSave = CurrentVolume is { HasFiles: true } && (isDeleted ? _table.Items.Count : _entries.Count) > 0 && isFree;
        _save.IsEnabled = canSave;
        _save.Content = new IconLabel { Icon = "save", Text = _table.SelectedItems.Count == 0 ? isDeleted ? T("Alle gelöschten speichern nach …", "Save all deleted files to …") : T("Alles speichern nach …", "Save everything to …") : T("Auswahl speichern nach …", "Save selection to …") };
        _reopen.IsEnabled = _opened is not null && isFree;
        _back.IsEnabled = _backward.Count > 0;
        _forward.IsEnabled = _onward.Count > 0;
        _up.IsEnabled = _folders.Count > 0 && !isDeleted;
        _search.IsVisible = _opened is not null;
        _search.IsEnabled = isFree && _opened is not null && SearchService.CanSearchPartitions(_opened);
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
        _build.IsVisible = _opened?.Source.Array is not null;
    }

    /// <summary>One line: the icon of its kind, the name.</summary>
    private static Grid NameCell(FileEntry entry)
    {
        var (icon, colour) = IconOf(entry);
        var mark = new MatIcon { Icon = icon, Size = 15, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, colour);
        var name = new TextBlock { Text = entry.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        if (entry.Condition is not FileCondition.Present)
        {
            name.FontStyle = FontStyle.Italic;
        }

        ToolTip.SetTip(name, entry.Name.Length > 40 ? entry.Name : null);
        Grid.SetColumn(name, 1);
        return new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8, Children = { mark, name } };
    }

    /// <summary>The folder a file of the list of the deleted ones was in.</summary>
    private static string FolderOf(FileEntry entry) => entry.Path.LastIndexOf('/') is > 0 and var slash ? entry.Path[..slash] : "";

    /// <summary>A muted text that never wraps: a row stays one line high.</summary>
    private static TextBlock OneLine(string text)
    {
        var block = DataTable.Text(text, muted: true);
        block.TextWrapping = TextWrapping.NoWrap;
        return block;
    }

    private static string KindOf(FileEntry entry) => entry.Kind switch
    {
        FileKind.Link => entry.Target.Length > 0 ? F("Verweis auf {0}", "Link to {0}", entry.Target) : T("Verweis", "Link"),
        FileKind.Special => T("Gerätedatei, wird nicht gespeichert", "Device file, is not saved"),
        FileKind.Folder => T("Ordner", "Folder"),
        _ => ExtensionOf(entry) is { Length: > 1 } extension ? F("{0}-Datei", "{0} file", extension[1..].ToUpperInvariant()) : T("Datei", "File"),
    };

    private static (string Icon, string Colour) IconOf(FileEntry entry) => entry.Kind switch
    {
        FileKind.Folder => ("folder", "Mat.AccentText"),
        FileKind.Link => ("link", "Mat.TextMuted"),
        _ => Shown.Contains(ExtensionOf(entry)) ? ("image", "Mat.TextMuted") : Pictures.Contains(ExtensionOf(entry)) ? ("play", "Mat.TextMuted") : Documents.Contains(ExtensionOf(entry)) ? ("file-text", "Mat.TextMuted") : ("file", "Mat.TextMuted"),
    };

    private static string ExtensionOf(FileEntry entry) => System.IO.Path.GetExtension(entry.Name).ToLowerInvariant();
}
