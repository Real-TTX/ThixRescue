using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using MatDesktop;
using ThixRescue.Controls;
using ThixRescue.Core.Business;
using ThixRescue.Core.Models;
using ThixRescue.Core.Platform;
using ThixRescue.Dialogs;

namespace ThixRescue.Pages;

/// <summary>
/// "Sichern": a card for every image that is being made, the images made so far, and the form of a new one. An image may be paused at any time and goes on where
/// it was; a finished one with unreadable sectors can try them once more.
/// </summary>
public sealed class ImagesPage : UserControl, IRescuePage
{
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly StackPanel _cards = new() { Spacing = 12 };
    private readonly ScrollViewer _cardArea = new() { MaxHeight = 440, IsVisible = false };
    private readonly TextBlock _count = new();
    private readonly Button _new = PageLayout.Primary("plus", T("Neues Image", "New image"));
    private readonly Button _resume = PageLayout.Button("play", T("Fortsetzen", "Continue"));
    private readonly Button _compare = PageLayout.Button("check-circle", T("Mit Platte vergleichen", "Compare with disk"));
    private readonly Button _folder = PageLayout.Button("folder-open", T("Im Ordner zeigen", "Show in folder"));
    private readonly Button _delete = PageLayout.Delete();
    private readonly Control _listView;
    private readonly ImageForm _form = new();

    public ImagesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn(T("Platte", "Disk"), new GridLength(1, GridUnitType.Star), row => DataTable.TwoLines($"{((DiskImage)row).Model} {((DiskImage)row).Serial}".Trim(), ((DiskImage)row).Path, "archive")),
            new TableColumn(T("Größe", "Size"), new GridLength(64), row => DataTable.Text(Texts.DiskSize(((DiskImage)row).Size)), HorizontalAlignment.Right),
            new TableColumn(T("Stand", "State"), new GridLength(250), row => Look.State(Texts.ImageState((DiskImage)row).Severity, Texts.ImageState((DiskImage)row).Text)),
            new TableColumn(T("Angelegt", "Created"), new GridLength(124), row => DataTable.Text(Ui.FormatTime(((DiskImage)row).Created), muted: true)),
        ], "Images") { KeyOf = row => ((DiskImage)row).Id, EmptyText = T("Noch kein Image. Sichere zuerst die Platten, die Fehler zeigen.", "No image yet. First save the disks that show errors.") };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _new.Click += (_, _) => ShowNew();
        _resume.Click += async (_, _) => await RunAsync(id => ImagingService.ResumeAsync(id));
        _compare.Click += async (_, _) => await RunAsync(id => ImagingService.CompareAsync(id));
        _folder.Click += (_, _) => FileSystemActions.Reveal(Selected()!.Path);
        _delete.Click += async (_, _) => await DeleteAsync();
        _form.Closed += (_, started) =>
        {
            Content = _listView;
            if (started)
            {
                _message.Hide();
            }

            Refresh();
        };
        _cardArea.Content = _cards;
        _listView = PageLayout.List(T("Sichern", "Back up"),
            T("Eine Platte, die Fehler zeigt, zuerst als Image sichern. Mit dem Image geht danach alles genauso wie mit der Platte.",
                "Save a disk that shows errors as an image first. Afterwards everything works with the image just as with the disk."),
            null, _message, _table, new ActionBar { Children = { _new, _resume, _compare, _folder, _delete } }, _count, _cardArea);
        Content = _listView;
        ImagingService.Changed += (_, _) => Ui.Post(Refresh);
        ImagingService.ProgressChanged += (_, job) => Ui.Post(() => _cards.Children.OfType<ImagingCard>().FirstOrDefault(card => card.Job == job)?.Refresh());
        ImagingService.Finished += (_, outcome) => Ui.Post(() => ShowOutcome(outcome));
        DiskService.Changed += (_, _) => Ui.Post(UpdateActions);
        Refresh();
    }

    public DataTable Table => _table;

    public InfoBar Message => _message;

    public ImageForm Form => _form;

    public StackPanel Cards => _cards;

    public Button ResumeButton => _resume;

    public Button CompareButton => _compare;

    /// <summary>The form of a new image, with a disk chosen when given.</summary>
    public void ShowNew(string? deviceId = null)
    {
        _form.Load(deviceId);
        Content = _form;
    }

    public void ShowList() => Content = _listView;

    public void Refresh()
    {
        var jobs = ImagingService.Jobs;
        foreach (var gone in _cards.Children.OfType<ImagingCard>().Where(card => !jobs.Contains(card.Job)).ToList())
        {
            _cards.Children.Remove(gone);
        }

        _cards.Children.AddRange(jobs.Where(job => _cards.Children.OfType<ImagingCard>().All(card => card.Job != job)).Select(job => new ImagingCard(job)));
        _cardArea.IsVisible = jobs.Count > 0; // the area, not only the cards: it would leave a gap
        // an image that is being made stands in its card, not in the list
        var images = ImagingService.List().Where(image => jobs.All(job => job.IsComparison || job.Image.Id != image.Id)).ToList();
        _table.Items = [.. images.Cast<object>()];
        _count.Text = Texts.Count(images.Count, "Image", T("Images", "images"));
        _count.IsVisible = images.Count > 0;
        UpdateActions();
    }

    private void ShowOutcome(ImagingOutcome outcome)
    {
        Refresh();
        if (outcome.Problem is { } problem)
        {
            _message.Show($"{outcome.Image.Model}: {problem}", InfoSeverity.Warning);
        }
        else if (outcome.IsStopped)
        {
            _message.Show(outcome.IsComparison ? T("Vergleich abgebrochen.", "Comparison canceled.") : F("{0}: angehalten. Du kannst es jederzeit fortsetzen.", "{0}: paused. You can continue it at any time.", outcome.Image.Model), InfoSeverity.Info);
        }
        else if (outcome.IsComparison)
        {
            _message.Show(F("{0}: Image und Platte stimmen überein.", "{0}: image and disk are the same.", outcome.Image.Model), InfoSeverity.Success);
        }
        else
        {
            _message.Show(outcome.Image.BadBytes == 0 ? F("{0}: Image fertig, alles gelesen.", "{0}: image finished, everything was read.", outcome.Image.Model)
                : F("{0}: Image fertig. {1} nicht lesbar, dort stehen Nullen.", "{0}: image finished. {1} unreadable, zeros stand there.", outcome.Image.Model, Ui.FormatSize(outcome.Image.BadBytes)), InfoSeverity.Success);
        }
    }

    private async Task RunAsync(Func<Guid, Task> start)
    {
        if (Selected() is not { } image)
        {
            return;
        }

        _message.Hide();
        _resume.IsEnabled = _compare.IsEnabled = false;
        try
        {
            await start(image.Id);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        Refresh();
    }

    private async Task DeleteAsync()
    {
        if (Selected() is not { } image)
        {
            return;
        }

        var isThere = image.IsThere;
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Image löschen?", "Delete the image?"),
                isThere ? F("Die Datei {0} wird endgültig gelöscht. Auf der Platte selbst ändert sich nichts.", "The file {0} is deleted for good. Nothing changes on the disk itself.", image.Path)
                    : F("Die Datei {0} ist nicht erreichbar. Das Image verschwindet nur aus der Liste.", "The file {0} cannot be reached. The image only leaves the list.", image.Path),
                T("Löschen", "Delete"), isDestructive: true))
        {
            return;
        }

        try
        {
            ImagingService.Delete(image.Id, isThere);
            _message.Hide();
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private DiskImage? Selected() => _table.SelectedItems.Count == 1 ? _table.SelectedItem as DiskImage : null;

    private void UpdateActions()
    {
        var image = Selected();
        var isFree = image is not null && ImagingService.Jobs.All(job => job.Image.Id != image.Id) && !AccessPolicy.IsReadingDisabled;
        _new.IsEnabled = !AccessPolicy.IsReadingDisabled;
        _resume.IsEnabled = isFree && (image!.State == ImageState.Paused || image.BadBytes > 0);
        _compare.IsEnabled = isFree && image!.DoneBytes > 0;
        _folder.IsEnabled = image is not null;
        _delete.IsEnabled = isFree;
    }
}

/// <summary>"Neues Image": which disk, where to, how often the unreadable sectors are tried again.</summary>
public sealed class ImageForm : UserControl
{
    private readonly InfoBar _message = new();
    private readonly InfoBar _warning = new() { Margin = new Thickness(0, 0, 0, 12) };
    private readonly ComboBox _disk = new() { MinWidth = 460 };
    private readonly TextBox _path = new() { MinWidth = 460 };
    private readonly ComboBox _retries = new() { MinWidth = 220 };
    private readonly Button _start = PageLayout.Primary("archive", T("Image anlegen", "Create image"));
    private readonly Button _choose = PageLayout.Button("folder-open", T("Wählen …", "Choose …"));
    private List<DiskDevice> _devices = [];
    private bool _isOwnPath;
    private bool _isFilling;

    public ImageForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_disk, T("Platte", "Disk"));
        AutomationProperties.SetName(_path, T("Datei", "File"));
        AutomationProperties.SetName(_retries, T("Defekte Stellen", "Defective spots"));
        _retries.ItemsSource = new[] { T("Nicht wiederholen", "Do not try again"), T("Einmal wiederholen", "Try once more"), T("Dreimal wiederholen", "Try three times more"), T("Zehnmal wiederholen", "Try ten times more") };
        _disk.SelectionChanged += (_, _) => SuggestPath();
        _path.TextChanged += (_, _) =>
        {
            _isOwnPath |= !_isFilling;
            ShowWarning();
        };
        _choose.Click += async (_, _) => await ChooseAsync();
        _start.Click += async (_, _) => await StartAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) => Closed?.Invoke(this, false);
        Grid.SetColumn(_choose, 1);
        var target = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { _path, _choose } };
        Content = PageLayout.Form(
            PageLayout.Header(new TextBlock { Text = T("Neues Image", "New image") }, new TextBlock
            {
                Text = T("ThixRescue liest zuerst alles, was gut lesbar ist, und kümmert sich danach um die defekten Stellen. Du kannst jederzeit anhalten.",
                    "ThixRescue first reads everything that reads well and then takes care of the defective spots. You can pause at any time."),
            }),
            _message,
            new ScrollViewer
            {
                Content = FormFields.Column(
                    FormFields.Field(T("Platte", "Disk"), _disk, "Disk"),
                    FormFields.Field(T("Datei", "File"), target, "Path", T("Auf ein anderes Laufwerk oder ein NAS. Das Image wird so groß wie die Platte; leere Bereiche brauchen auf NTFS und APFS keinen Platz.",
                        "On another drive or a NAS. The image is as large as the disk; empty parts take no space on NTFS and APFS.")),
                    _warning,
                    FormFields.Field(T("Defekte Stellen", "Defective spots"), _retries, "Retries", T("Jeder Versuch belastet eine sterbende Platte. Du kannst sie auch später noch einmal versuchen.",
                        "Every try wears a dying disk. You can also try again later."))),
            },
            new ActionBar { Children = { _start, back } });
    }

    /// <summary>The form is done: true when an image was begun.</summary>
    public event EventHandler<bool>? Closed;

    public ComboBox DiskChoice => _disk;

    public TextBox PathBox => _path;

    public ComboBox RetriesChoice => _retries;

    public InfoBar Message => _message;

    public InfoBar Warning => _warning;

    public Button StartButton => _start;

    private DiskDevice? Device => _disk.SelectedIndex >= 0 && _disk.SelectedIndex < _devices.Count ? _devices[_disk.SelectedIndex] : null;

    public void Load(string? deviceId)
    {
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        // the disks in a bad state first; the running system is not for this
        _devices = [.. DiskService.Entries().Where(entry => entry.Device is { IsFile: false, IsSystem: false }).OrderByDescending(entry => entry.Known?.Verdict ?? DiskHealth.Unknown).Select(entry => entry.Device!)];
        _disk.ItemsSource = _devices.Select(device => string.Join(" · ", new[] { device.Model, device.Serial, Texts.DiskSize(device.Size), Texts.Bus(device.Bus), device.MountPoints }.Where(part => part.Length > 0))).ToList();
        _isOwnPath = false;
        _disk.SelectedIndex = _devices.Count == 0 ? -1 : Math.Max(0, _devices.FindIndex(device => device.Id == deviceId));
        _retries.SelectedIndex = 1;
        _start.IsEnabled = _devices.Count > 0;
        if (_devices.Count == 0)
        {
            _message.Show(T("Keine Platte angeschlossen, die sich sichern lässt.", "No disk connected that can be saved."), InfoSeverity.Info);
        }

        SuggestPath();
    }

    public async Task StartAsync()
    {
        if (Device is not { } device)
        {
            return;
        }

        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _start.IsEnabled = false;
        try
        {
            await ImagingService.StartAsync(new ImageRequest(device, _path.Text ?? "", _retries.SelectedIndex switch { 0 => 0, 2 => 3, 3 => 10, _ => 1 }));
            Closed?.Invoke(this, true);
        }
        catch (BusinessException exception)
        {
            PageLayout.ShowError(this, null, _message, exception);
        }
        finally
        {
            _start.IsEnabled = true;
        }
    }

    /// <summary>A name that fits to the disk, in the folder used last; a path the person typed or chose stays.</summary>
    private void SuggestPath()
    {
        if (Device is { } device && !_isOwnPath)
        {
            var folder = ImagingService.List().Select(image => Path.GetDirectoryName(image.Path)).FirstOrDefault(Directory.Exists) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            _isFilling = true;
            _path.Text = Path.Combine(folder, ImagingService.SuggestName(device));
            _isFilling = false;
        }

        ShowWarning();
    }

    private void ShowWarning()
    {
        if (Device is { } device && ImagingService.WarningFor(new ImageRequest(device, _path.Text ?? "")) is { } warning)
        {
            _warning.Show(warning, InfoSeverity.Warning);
        }
        else
        {
            _warning.Hide();
        }
    }

    private async Task ChooseAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage || Device is not { } device)
        {
            return;
        }

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = T("Wohin soll das Image?", "Where should the image go?"),
            SuggestedFileName = ImagingService.SuggestName(device),
            DefaultExtension = "img",
            FileTypeChoices = [new FilePickerFileType(T("Rohes Image", "Raw image")) { Patterns = ["*.img"] }],
        });
        if (file?.TryGetLocalPath() is { } path)
        {
            _isOwnPath = true;
            _path.Text = path;
        }
    }
}
