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
    private readonly ListToolbar _toolbar = new(T("Modell, Seriennummer, Platz", "Model, serial number, slot"),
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
    private readonly Button _guard = PageLayout.Button("lock", T("Schreibschutz aufheben …", "Remove write protection …"));
    private readonly Button _forget = PageLayout.Delete(T("Vergessen", "Forget"));
    private const string Here = "here";
    private const string Away = "away";
    private bool _isFilling;

    public DisksPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn(T("Platte", "Disk"), new GridLength(1, GridUnitType.Star), row => Dim(row, Look.DiskName(((DiskEntry)row).Model, Texts.SerialAndImage((DiskEntry)row), ((DiskEntry)row).IsConnected, ((DiskEntry)row).Device?.IsHeldBack == true))),
            new TableColumn(T("Steckplatz", "Slot"), new GridLength(88), row => Dim(row, Look.DiskNumber(Texts.Number((DiskEntry)row), Texts.Slot((DiskEntry)row), Texts.NumberHint((DiskEntry)row)))),
            new TableColumn(T("Größe", "Size"), new GridLength(74), row => Dim(row, Look.DiskNumber(Texts.DiskSize(((DiskEntry)row).Size), Texts.Kind((DiskEntry)row), Texts.Link((DiskEntry)row)))),
            new TableColumn(T("Zustand", "Health"), new GridLength(150), row => Dim(row, HealthOf((DiskEntry)row))),
            new TableColumn("°C", new GridLength(26), row => Dim(row, DataTable.Text(((DiskEntry)row) is { IsConnected: true, Smart.Health.Temperature: { } degrees } ? degrees.ToString(Culture) : "–", muted: true)), HorizontalAlignment.Right),
            new TableColumn(T("Darauf", "Contents"), new GridLength(100), row => Dim(row, DataTable.Text(Texts.OnDisk((DiskEntry)row), muted: true))),
            new TableColumn(T("Gehört zu", "Belongs to"), new GridLength(124), row => Dim(row, Belongs((DiskEntry)row))),
        ], T("Platten", "Disks"), pageSize: 100) { IsDense = true, HasCheckBoxes = true, KeyOf = row => row is TableGroup group ? group.Key : ((DiskEntry)row).Key, EmptyText = T("Keine Platte gefunden.", "No disk found.") };
        ToolTip.SetTip(_safe, OperatingSystem.IsMacOS()
            ? T("Solange ThixRescue läuft, hängt macOS neu angesteckte Platten nicht ein.", "While ThixRescue runs, macOS does not mount newly connected disks.")
            : T("Windows lässt neu angesteckte Platten offline und hängt sie nicht ein. Gilt für den ganzen Computer, bis du es ausschaltest.",
                "Windows keeps newly connected disks offline and does not mount them. Applies to the whole computer until you turn it off."));
        _safe.IsVisible = SafeAttachService.IsSupported;
        _safe.IsCheckedChanged += async (_, _) => await ChangeSafeAttachAsync();
        _toolbar.AddExtra(_safe);
        _toolbar.Changed += (_, _) => Show();
        _table.SelectionChanged += (_, _) => OnSelectionChanged();
        _table.RowActivated += (_, _) => OpenDetails();
        _examine.Click += async (_, _) => await ExamineAsync();
        _details.Click += (_, _) => OpenDetails();
        _save.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowImages(Selected() is [{ Device: { } device }] ? device.Id : null);
        _image.Click += async (_, _) => await ChooseImageAsync();
        _forget.Click += async (_, _) => await ForgetAsync();
        _guard.Click += async (_, _) => await ChangeGuardAsync();
        Content = PageLayout.List(T("Platten", "Disks"),
            T("Platten anstecken, auch nacheinander: ThixRescue merkt sich jede und sortiert sie nach ihren Verbünden. Dabei wird nur gelesen.",
                "Connect disks, also one after the other: ThixRescue remembers each one and sorts them into their arrays. This only reads."),
            _toolbar, _message, _table, new ActionBar { Children = { _examine, _details, _save, _image, _guard, _forget } }, _count, _running);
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

    public CheckBox SafeCheck => _safe;

    public Button GuardButton => _guard;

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
                    ? T("Windows hängt neue Platten wieder ein. Platten, die inzwischen dran waren, bleiben offline und schreibgeschützt, bis du den Schutz aufhebst.",
                        "Windows mounts new disks again. Disks connected meanwhile stay offline and read-only until you remove the protection.")
                    : T("macOS hängt neue Platten wieder ein.", "macOS mounts new disks again."), InfoSeverity.Success);
            var held = DiskService.Connected.Where(device => device is { IsHeldBack: true, IsSystem: false }).ToList();
            if (!isOn && held.Count > 0)
            {
                _message.ShowAction(T("Schreibschutz aufheben …", "Remove write protection …"), async () => await ReleaseAsync(held));
            }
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

    /// <summary>The chosen disks that are connected: all held back lose the protection (after a question), else they all get it.</summary>
    private async Task ChangeGuardAsync()
    {
        var chosen = Selected().Select(entry => entry.Device).OfType<DiskDevice>().Where(device => device is { IsFile: false, IsSystem: false }).ToList();
        if (chosen.Count > 0 && chosen.All(device => device.IsHeldBack))
        {
            await ReleaseAsync(chosen);
            return;
        }

        await SetGuardAsync(chosen, isHeldBack: true);
    }

    private async Task ReleaseAsync(IReadOnlyList<DiskDevice> held)
    {
        if (await ConfirmDialog.AskAsync(Ui.WindowOf(this), F("Schreibschutz von {0} aufheben?", "Remove the write protection of {0}?", Texts.Disks(held.Count)), Texts.ReleaseQuestion(held), T("Aufheben", "Remove"), icon: "lock"))
        {
            await SetGuardAsync(held, isHeldBack: false);
        }
    }

    /// <summary>The answer was yes (tests call this).</summary>
    public async Task SetGuardAsync(IReadOnlyList<DiskDevice> devices, bool isHeldBack)
    {
        _guard.IsEnabled = false;
        try
        {
            _message.Hide();
            await GuardService.SetAsync(devices, isHeldBack);
            _message.Show(isHeldBack
                ? F("{0} offline und schreibgeschützt: Windows schreibt nicht auf sie.", "{0} offline and read-only: Windows does not write to them.", Texts.Disks(devices.Count))
                : F("Schreibschutz von {0} aufgehoben. Windows bindet sie gleich ein.", "Write protection of {0} removed. Windows mounts them shortly.", Texts.Disks(devices.Count)), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            Show();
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

    /// <summary>A click on the heading of the disks that are away folds them, or shows them again.</summary>
    private void OnSelectionChanged()
    {
        if (_table.SelectedItems is [TableGroup { Key: Away }])
        {
            SettingsService.Update(settings => settings with { HidesRemembered = !settings.HidesRemembered });
            _table.Select([]);
            Show();
            return;
        }

        UpdateActions();
    }

    /// <summary>A disk that is away stands paler.</summary>
    private static Control Dim(object row, Control cell)
    {
        cell.Opacity = row is DiskEntry { IsConnected: false, Image: null } ? 0.6 : 1;
        return cell;
    }

    private void Show()
    {
        var arrays = ArrayService.List();
        (FoundArray Array, ArrayMember Member)? Of(DiskEntry entry) => entry.Known is { } known
            ? arrays.Select(array => (Array: array, Member: array.Members.FirstOrDefault(member => member.DiskId == known.Id))).Where(found => found.Member is not null)
                .Select(found => ((FoundArray, ArrayMember)?)(found.Array, found.Member!)).FirstOrDefault()
            : null;
        var all = DiskService.Entries();
        var shown = all.Where(entry => _toolbar.Matches(entry.Model, entry.Serial, Of(entry) is { } found ? Texts.ArrayName(found.Array) : "", Texts.Number(entry), Texts.Slot(entry))).Where(entry => _toolbar.FilterIndex switch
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
        var here = list.Where(entry => entry.IsConnected || entry.Image is not null).ToList();
        var away = list.Except(here).ToList();
        var isFolded = SettingsService.Get().HidesRemembered;
        _table.Items = here.Count == 0 || away.Count == 0 ? [.. list.Cast<object>()] :
        [
            new TableGroup(Here, T("Angeschlossen", "Connected"), Texts.Disks(here.Count), "hard-drive"), .. here,
            new TableGroup(Away, T("Nicht angeschlossen", "Not connected"), isFolded
                ? F("{0}, ausgeblendet – zum Zeigen klicken", "{0}, hidden – click to show", Texts.Disks(away.Count))
                : F("{0}, so wie sie zuletzt untersucht wurden – zum Ausblenden klicken", "{0}, as they were examined last – click to hide", Texts.Disks(away.Count)), isFolded ? "chevron-right" : "chevron-down"),
            .. isFolded ? [] : away,
        ];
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
        _image.IsEnabled = !ExaminationService.IsBusy && !AccessPolicy.IsReadingDisabled;
        _forget.IsEnabled = !ExaminationService.IsBusy && chosen.Any(entry => entry.Known is not null || entry.Device is { IsFile: true });
        var guarded = chosen.Select(entry => entry.Device).OfType<DiskDevice>().Where(device => device is { IsFile: false, IsSystem: false }).ToList();
        _guard.IsVisible = GuardService.IsSupported && DiskService.Connected.Any(device => device is { IsFile: false, IsSystem: false });
        _guard.IsEnabled = guarded.Count > 0 && !AccessPolicy.IsConfigurationLocked;
        ((IconLabel)_guard.Content!).Text = guarded.Count > 0 && guarded.All(device => device.IsHeldBack) ? T("Schreibschutz aufheben …", "Remove write protection …") : T("Schreibschutz setzen", "Set write protection");
    }

    /// <summary>The verdict, and under it what matters most (<see cref="SmartTexts.Brief"/>); the tooltip has all of it.</summary>
    private static Control HealthOf(DiskEntry entry)
    {
        var reading = entry.Smart;
        var brief = reading is null ? "" : SmartTexts.Brief(reading.Health);
        if (brief.Length == 0 && reading is { Health.IsSilent: true } && entry.Device is { IsFile: false } device)
        {
            // the same words as in ThixShred
            brief = !SmartService.CanAskDirectly(device) ? T("verrät nichts", "tells nothing")
                : SmartService.IsAskingWithRights ? T("fragt mit Rechten …", "asking with rights …")
                : T("nur mit Adminrechten", "only with admin rights");
        }

        Control top = entry.Known is not null || entry.Verdict != DiskHealth.Unknown ? Look.State(entry.Verdict, Texts.Health(entry.Verdict))
            : DataTable.Text(reading is null && entry.Device is { IsFile: false } ? "…" : "–", muted: true);
        if (brief.Length == 0)
        {
            return top;
        }

        var cell = new StackPanel { Spacing = 1, Children = { top, Look.Muted(brief, MatTokens.Type.FsXs, wrap: false) } };
        var details = reading is null ? "" : SmartTexts.Details(reading);
        ToolTip.SetTip(cell, details.Length > 0 ? details : null);
        return cell;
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
