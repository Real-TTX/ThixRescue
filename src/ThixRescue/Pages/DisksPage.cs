using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using MatDesktop;
using ThixRescue.Controls;
using ThixRescue.Core.Business;
using ThixRescue.Core.Models;
using ThixRescue.Dialogs;

namespace ThixRescue.Pages;

/// <summary>
/// "Platten" (the start): every disk at the computer or examined before, what lies on it and where it belongs. "Untersuchen" reads the chosen disks – without a
/// choice all connected ones that are not known yet –, "Image öffnen" adds an image file like a disk.
/// </summary>
public sealed class DisksPage : UserControl, IRescuePage
{
    private readonly ListToolbar _toolbar = new(T("Modell oder Seriennummer", "Model or serial number"),
        [T("Alle", "All"), T("Angeschlossen", "Connected"), T("Gemerkt", "Remembered"), T("Ohne Verbund", "Without array")],
        [T("Nach Verbund", "By array"), T("Nach Zustand", "By health"), T("Nach Größe", "By size"), T("Nach Modell", "By model")]);

    private readonly CheckBox _safe = new() { Content = T("Sicher anschließen", "Connect safely") };
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly ExaminationPanel _running = new();
    private readonly TextBlock _count = new();
    private readonly Button _examine = PageLayout.Primary("search", T("Untersuchen", "Examine"));
    private readonly Button _details = PageLayout.Button("info", "Details");
    private readonly Button _save = PageLayout.Button("archive", T("Sichern", "Back up"));
    private readonly Button _image = PageLayout.Button("folder-open", T("Image öffnen …", "Open image …"));
    private readonly Button _direct = PageLayout.Button("activity", T("SMART abfragen", "Ask for SMART"));
    private readonly Button _forget = PageLayout.Delete(T("Vergessen", "Forget"));
    private bool _isFilling;
    private bool _isAsking;

    public DisksPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn(T("Platte", "Disk"), new GridLength(1, GridUnitType.Star), row => Look.DiskName(((DiskEntry)row).Model, ((DiskEntry)row).Serial, ((DiskEntry)row).IsConnected)),
            new TableColumn(T("Zustand", "Health"), new GridLength(108), row => (DiskEntry)row is var entry && (entry.Known is not null || entry.Verdict != DiskHealth.Unknown) ? Look.State(entry.Verdict, Texts.Health(entry.Verdict)) : DataTable.Text("–", muted: true)),
            new TableColumn(T("Größe", "Size"), new GridLength(64), row => DataTable.Text(Texts.DiskSize(((DiskEntry)row).Size)), HorizontalAlignment.Right),
            new TableColumn(T("Anschluss", "Connection"), new GridLength(118), row => DataTable.Text(Texts.Link((DiskEntry)row), muted: true)),
            new TableColumn(T("Darauf", "Contents"), new GridLength(132), row => DataTable.Text(Texts.OnDisk((DiskEntry)row), muted: true)),
            new TableColumn(T("Gehört zu", "Belongs to"), new GridLength(140), row => Belongs((DiskEntry)row)),
        ], T("Platten", "Disks")) { KeyOf = row => ((DiskEntry)row).Key, EmptyText = T("Keine Platte gefunden.", "No disk found.") };
        ToolTip.SetTip(_safe, OperatingSystem.IsMacOS()
            ? T("Solange ThixRescue läuft, hängt macOS neu angesteckte Platten nicht ein.", "While ThixRescue runs, macOS does not mount newly connected disks.")
            : T("Windows lässt neu angesteckte Platten offline und hängt sie nicht ein. Gilt für den ganzen Computer, bis du es ausschaltest.",
                "Windows keeps newly connected disks offline and does not mount them. Applies to the whole computer until you turn it off."));
        _safe.IsVisible = SafeAttachService.IsSupported;
        _safe.IsCheckedChanged += async (_, _) => await ChangeSafeAttachAsync();
        _toolbar.AddExtra(_safe);
        _toolbar.Changed += (_, _) => Show();
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, _) => OpenDetails();
        _examine.Click += async (_, _) => await ExamineAsync();
        _details.Click += (_, _) => OpenDetails();
        _save.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowImages(Selected() is [{ Device: { } device }] ? device.Id : null);
        _image.Click += async (_, _) => await ChooseImageAsync();
        ToolTip.SetTip(_direct, SmartTexts.DirectHint);
        _direct.Click += async (_, _) => await AskDirectlyAsync();
        _forget.Click += async (_, _) => await ForgetAsync();
        Content = PageLayout.List(T("Platten", "Disks"),
            T("Platten anstecken, auch nacheinander: ThixRescue merkt sich jede und sortiert sie nach ihren Verbünden. Dabei wird nur gelesen.",
                "Connect disks, also one after the other: ThixRescue remembers each one and sorts them into their arrays. This only reads."),
            _toolbar, _message, _table, new ActionBar { Children = { _examine, _details, _save, _direct, _image, _forget } }, _count, _running);
        DiskService.Changed += (_, _) => Ui.Post(Show);
        SmartService.Changed += (_, _) => Ui.Post(Show);
        SettingsService.Changed += (_, _) => Ui.Post(ShowSafeAttach);
        ExaminationService.Started += (_, _) => Ui.Post(UpdateActions);
        ExaminationService.ProgressChanged += (_, _) => Ui.Post(_running.Refresh);
        ExaminationService.Finished += (_, _) => Ui.Post(UpdateActions);
        ShowSafeAttach();
        Show();
    }

    public DataTable Table => _table;

    public ListToolbar Toolbar => _toolbar;

    public InfoBar Message => _message;

    public Button ExamineButton => _examine;

    public Button DetailsButton => _details;

    public Button DirectButton => _direct;

    public CheckBox SafeCheck => _safe;

    public void Refresh()
    {
        Show();
        _ = Task.Run(DiskService.Refresh);
    }

    /// <summary>
    /// Reads the chosen disks – from their finished image when there is one –; without a choice those at hand that are not known yet, else all at hand (never the
    /// system's by itself).
    /// </summary>
    public async Task ExamineAsync()
    {
        var chosen = Selected().Where(entry => entry.Source is not null).Select(entry => entry.Source!).ToList();
        if (chosen.Count == 0)
        {
            var connected = DiskService.Entries().Where(entry => entry.Device is { IsSystem: false } || entry.Image is not null).ToList();
            var unknown = connected.Where(entry => entry.Known is null).ToList();
            chosen = [.. (unknown.Count > 0 ? unknown : connected).Select(entry => entry.Source!)];
        }

        _message.Hide();
        try
        {
            var arrays = ArrayService.List().Count;
            var result = await ExaminationService.RunAsync(chosen);
            ShowResult(result, ArrayService.List().Count - arrays);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    /// <summary>Opens an image file like a disk and examines it.</summary>
    public async Task OpenImageAsync(string path)
    {
        try
        {
            DiskService.AddImage(path);
            if (DiskService.Connected.FirstOrDefault(device => string.Equals(device.Id, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) is { } image)
            {
                ShowResult(await ExaminationService.RunAsync([image]), 0);
            }
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private void ShowResult(ExaminationResult result, int newArrays)
    {
        if (result.Failed.Count > 0)
        {
            var reasons = string.Join("\n", result.Failed.Select(failed => $"{failed.Disk.Model}: {failed.Reason}"));
            _message.Show(F("{0} nicht untersucht:\n{1}", "{0} not examined:\n{1}", Texts.Disks(result.Failed.Count), reasons), InfoSeverity.Warning);
        }
        else if (result.IsCancelled)
        {
            _message.Show(F("Abgebrochen. {0} fertig untersucht.", "Canceled. {0} examined.", Texts.Disks(result.Examined.Count)), InfoSeverity.Info);
        }
        else
        {
            // a disk in a bad state: the image comes before everything else
            var failing = result.Examined.Where(disk => disk.Verdict == DiskHealth.Bad && DiskService.Find(disk.Id) is { Device.IsFile: false, Image: null }).ToList();
            if (failing.Count > 0)
            {
                _message.Show(failing.Count == 1
                    ? F("„{0}“ ist in schlechtem Zustand. Sichere sie als Image, bevor du sie weiter benutzt.", "“{0}” is in a bad state. Save it as an image before you use it any further.", failing[0].Model)
                    : F("{0} sind in schlechtem Zustand. Sichere sie als Image, bevor du sie weiter benutzt.", "{0} are in a bad state. Save them as images before you use them any further.", Texts.Disks(failing.Count)), InfoSeverity.Warning);
                return;
            }

            _message.Show(newArrays > 0
                ? F("{0} untersucht, {1} neu gefunden.", "{0} examined, {1} newly found.", Texts.Disks(result.Examined.Count), Texts.Arrays(newArrays))
                : F("{0} untersucht.", "{0} examined.", Texts.Disks(result.Examined.Count)), InfoSeverity.Success);
        }
    }

    private async Task ChooseImageAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = T("Image einer Platte öffnen", "Open the image of a disk"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(T("Images und virtuelle Platten", "Images and virtual disks")) { Patterns = Core.Imaging.ImageSources.Patterns }, FilePickerFileTypes.All],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
        {
            await OpenImageAsync(path);
        }
    }

    private async Task ForgetAsync()
    {
        var chosen = Selected().Where(entry => entry.Known is not null || entry.Device is { IsFile: true }).ToList();
        if (chosen.Count == 0 || !await ConfirmDialog.AskAsync(Ui.WindowOf(this), F("{0} vergessen?", "Forget {0}?", Texts.Disks(chosen.Count)),
                T("ThixRescue löscht, was es sich gemerkt hat. Auf der Platte selbst ändert sich nichts; du kannst sie jederzeit neu untersuchen.",
                    "ThixRescue deletes what it has remembered. Nothing changes on the disk itself; you can examine it again at any time."),
                T("Vergessen", "Forget"), isDestructive: true))
        {
            return;
        }

        foreach (var entry in chosen)
        {
            DiskService.Forget(entry);
        }
    }

    /// <summary>Disks behind docks and controllers tell their SMART values only when they are asked directly.</summary>
    private async Task AskDirectlyAsync()
    {
        _isAsking = true;
        _message.Hide();
        UpdateActions();
        try
        {
            var outcome = await SmartService.AskDirectlyAsync();
            _message.Show(SmartTexts.Asked(outcome), outcome.Told > 0 ? InfoSeverity.Success : InfoSeverity.Info);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _isAsking = false;
            UpdateActions();
        }
    }

    private async Task ChangeSafeAttachAsync()
    {
        if (_isFilling)
        {
            return;
        }

        var isOn = _safe.IsChecked == true;
        _safe.IsEnabled = false;
        try
        {
            await SafeAttachService.SetAsync(isOn);
            _message.Show(isOn
                ? T("Neue Platten werden jetzt nicht eingehängt. Du kannst sie anstecken.", "New disks are not mounted now. You can connect them.")
                : OperatingSystem.IsWindows()
                    ? T("Windows hängt neue Platten wieder ein. Platten, die inzwischen dran waren, bleiben offline, bis du sie in der Datenträgerverwaltung online schaltest.",
                        "Windows mounts new disks again. Disks connected meanwhile stay offline until you bring them online in Disk Management.")
                    : T("macOS hängt neue Platten wieder ein.", "macOS mounts new disks again."), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            ShowSafeAttach();
        }
    }

    private void ShowSafeAttach()
    {
        _isFilling = true;
        _safe.IsChecked = SafeAttachService.IsOn;
        _safe.IsEnabled = !AccessPolicy.IsConfigurationLocked;
        _isFilling = false;
    }

    private void OpenDetails()
    {
        switch (Selected())
        {
            case [{ Known: { } known }]:
                (Ui.WindowOf(this) as MainWindow)?.ShowDisk(known.Id);
                break;
            case [{ Device: { IsFile: false } device }]:
                (Ui.WindowOf(this) as MainWindow)?.ShowDisk(device);
                break;
        }
    }

    private List<DiskEntry> Selected() => [.. _table.SelectedItems.OfType<DiskEntry>()];

    private void Show()
    {
        var arrays = ArrayService.List();
        (FoundArray Array, ArrayMember Member)? Of(DiskEntry entry) => entry.Known is { } known
            ? arrays.Select(array => (Array: array, Member: array.Members.FirstOrDefault(member => member.DiskId == known.Id))).Where(found => found.Member is not null)
                .Select(found => ((FoundArray, ArrayMember)?)(found.Array, found.Member!)).FirstOrDefault()
            : null;
        var all = DiskService.Entries();
        var shown = all.Where(entry => _toolbar.Matches(entry.Model, entry.Serial, Of(entry) is { } found ? Texts.ArrayName(found.Array) : "")).Where(entry => _toolbar.FilterIndex switch
        {
            1 => entry.IsConnected,
            2 => !entry.IsConnected,
            3 => Of(entry) is null,
            _ => true,
        });
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderByDescending(entry => entry.Verdict),
            2 => shown.OrderByDescending(entry => entry.Size),
            3 => shown.OrderBy(entry => entry.Model, StringComparer.CurrentCultureIgnoreCase).ThenBy(entry => entry.Serial, StringComparer.Ordinal),
            _ => shown.OrderBy(entry => Of(entry) is null).ThenBy(entry => Of(entry)?.Array.Letter.Length).ThenBy(entry => Of(entry)?.Array.Letter, StringComparer.Ordinal)
                .ThenBy(entry => Of(entry)?.Member.Place is { } place and >= 0 ? place : int.MaxValue),
        };
        var list = shown.ToList();
        _table.Items = [.. list.Cast<object>()];
        _count.Text = Texts.Disks(list.Count);
        UpdateActions();
    }

    private void UpdateActions()
    {
        _running.Refresh();
        var chosen = Selected();
        var connected = DiskService.Entries().Any(entry => entry.Device is { IsSystem: false } || entry.Image is not null);
        _examine.IsEnabled = !ExaminationService.IsBusy && !AccessPolicy.IsReadingDisabled && (chosen.Count == 0 ? connected : chosen.Any(entry => entry.Source is not null));
        _save.IsEnabled = !AccessPolicy.IsReadingDisabled && (chosen.Count == 0 || chosen is [{ Device: { IsFile: false, IsSystem: false } }]);
        _details.IsEnabled = chosen is [{ Known: not null }] or [{ Device.IsFile: false }];
        _direct.IsVisible = _isAsking || DiskService.Entries().Any(entry => entry.Device is { } device && entry.Smart is { Health.IsSilent: true } && SmartService.CanAskDirectly(device));
        _direct.IsEnabled = !_isAsking;
        _image.IsEnabled = !ExaminationService.IsBusy && !AccessPolicy.IsReadingDisabled;
        _forget.IsEnabled = !ExaminationService.IsBusy && chosen.Any(entry => entry.Known is not null || entry.Device is { IsFile: true });
    }

    private static Control Belongs(DiskEntry entry)
    {
        if (entry.Known is not { } known)
        {
            return DataTable.Text("–", muted: true);
        }

        if (ArrayService.Of(known.Id) is not { } found)
        {
            return DataTable.Text(T("Kein Verbund", "No array"), muted: true);
        }

        var badge = DataTable.Badge(Texts.Place(found.Array, found.Member));
        AutomationProperties.SetName(badge, Texts.Place(found.Array, found.Member));
        var role = Texts.Role(found.Member);
        return new StackPanel { Spacing = 2, Children = { badge, Look.Muted(role.Length > 0 ? role : Texts.Certainty(found.Member.Certainty), MatTokens.Type.FsXs, wrap: false) } };
    }
}
