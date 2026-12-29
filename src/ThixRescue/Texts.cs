using ThixRescue.Core.Business;
using ThixRescue.Core.Encryption;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Imaging;
using ThixRescue.Core.Models;
using ThixRescue.Core.Volumes;

namespace ThixRescue;

/// <summary>The words of the model values, German and English (one place, so every page says the same).</summary>
internal static class Texts
{
    public static string Count(int count, string one, string many) => $"{Ui.FormatCount(count)} {(count == 1 ? one : many)}";

    public static string Disks(int count) => Count(count, T("Platte", "disk"), T("Platten", "disks"));

    public static string Arrays(int count) => Count(count, T("Verbund", "array"), T("Verbünde", "arrays"));

    /// <summary>The size as it is printed on the disk: decimal units, without a useless ",0" ("4 TB", "1,5 TB", "500 GB").</summary>
    public static string DiskSize(long bytes)
    {
        (double Factor, string Unit)[] units = [(1e15, "PB"), (1e12, "TB"), (1e9, "GB"), (1e6, "MB"), (1e3, "KB")];
        foreach (var (factor, unit) in units)
        {
            if (bytes >= factor * 0.95)
            {
                var value = bytes / factor;
                return $"{value.ToString(value >= 100 ? "0" : "0.#", Culture)} {unit}";
            }
        }

        return $"{bytes} B";
    }

    public static string ChunkSize(int bytes) => bytes >= 1024 * 1024 && bytes % (1024 * 1024) == 0 ? $"{bytes / 1024 / 1024} MB" : $"{bytes / 1024} KB";

    public static string Bus(DiskBus bus) => bus switch
    {
        DiskBus.Usb => "USB",
        DiskBus.SdCard => T("SD-Karte", "SD card"),
        DiskBus.Sata => "SATA",
        DiskBus.Nvme => "NVMe",
        DiskBus.Thunderbolt => "Thunderbolt",
        DiskBus.FireWire => "FireWire",
        DiskBus.Virtual => T("Virtuell", "Virtual"),
        DiskBus.Sas => "SAS",
        DiskBus.Raid => T("RAID-Controller", "RAID controller"),
        DiskBus.File => "Image",
        _ => T("Intern", "Internal"),
    };

    /// <summary>"Platte 3": the number the system gives the disk today (Disk Management shows the same).</summary>
    public static string Number(DiskDevice device) => OperatingSystem.IsLinux() && device.Id.StartsWith("/dev/", StringComparison.Ordinal) ? device.Id[5..] : F("Platte {0}", "Disk {0}", device.Number);

    /// <summary>"Platte 3" for a disk at hand, the image, or since when it is away.</summary>
    public static string Number(DiskEntry entry) => entry.Device is { IsFile: false } device ? Number(device) : entry.Device is not null || entry.Image is not null ? "Image" : T("Nicht da", "Not here");

    /// <summary>The slot of a disk at hand; of one that is away when it was examined last.</summary>
    public static string Slot(DiskEntry entry) => entry.Device is { IsFile: false } device ? Slot(device) : entry.Device is not null || entry.Known is null ? ""
        : entry.Image is not null ? T("Platte nicht da", "disk not here") : F("zuletzt {0}", "last {0}", entry.Known.Examined.ToLocalTime().ToString(IsGerman ? "dd.MM." : "MMM d", Culture));

    public static string NumberHint(DiskEntry entry) => entry.Device is { IsFile: false } device ? NumberHint(device) : entry.Device is not null ? entry.Device.Id : T("Die Platte ist gerade nicht angeschlossen. ThixRescue hat sich gemerkt, was sie bei der letzten Untersuchung gezeigt hat.", "The disk is not connected right now. ThixRescue remembers what it showed when it was examined last.");

    /// <summary>"Steckplatz 5", with the controller before it when there are several ("Steckplatz 1:5"); empty where no controller counts.</summary>
    public static string Slot(DiskDevice device) => device.Slot is not { } slot ? ""
        : F("Steckplatz {0}", "Slot {0}", DiskService.Connected.Where(other => other.Slot is not null).Select(other => other.Port!.Controller).Distinct().Count() > 1 ? $"{device.Port!.Controller}:{slot}" : slot);

    /// <summary>What the two numbers mean.</summary>
    public static string NumberHint(DiskDevice device) => OperatingSystem.IsLinux() ? F("Im Terminal heißt sie {0}. Der Name kann sich beim nächsten Anstecken ändern.", "In the terminal it is {0}. The name may change the next time it is plugged in.", device.Id) : OperatingSystem.IsMacOS() ? F("Im Terminal heißt sie /dev/disk{0}. Die Nummer kann sich beim nächsten Anstecken ändern.", "In the Terminal it is /dev/disk{0}. The number may change the next time it is plugged in.", device.Number) : F("Platte {0} heißt sie auch in der Datenträgerverwaltung. Die Nummer kann sich beim nächsten Anstecken ändern.", "It is called disk {0} in Disk Management, too. The number may change the next time it is plugged in.", device.Number)
        + (device is { Slot: { } slot, Port: { } port } ? "\n" + F("Steckplatz {0} am Controller {1}, so wie der Controller zählt. Am Gehäuse kann eine andere Nummer stehen.", "Slot {0} at controller {1}, as the controller counts. The case may show another number.", slot, port.Controller) : "");

    /// <summary>"HDD, SATA", "SSD, NVMe", "Image".</summary>
    public static string Kind(DiskEntry entry) => entry.Bus == DiskBus.File ? "Image" : entry.IsSolidState switch { true => "SSD, ", false => "HDD, ", _ => "" } + Bus(entry.Bus);

    /// <summary>Which disks lose the protection of Windows, where it came from, and what that means.</summary>
    public static string ReleaseQuestion(IReadOnlyList<DiskDevice> held) =>
        string.Join("\n", held.Take(8).Select(device => string.Join(" · ", new[] { Number(device), Slot(device), device.Model, device.Serial, DiskSize(device.Size) }.Where(part => part.Length > 0))))
        + (held.Count > 8 ? "\n" + F("und {0} weitere", "and {0} more", held.Count - 8) : "") + "\n\n"
        + T("Windows hält diese Platten offline und schreibgeschützt, weil „Sicher anschließen“ an war, als sie kamen. Danach bindet Windows sie ein und darf auf sie schreiben, auch in ihre Verbünde. Heb den Schutz erst auf, wenn du von ihnen nichts mehr retten willst.",
            "Windows keeps these disks offline and read-only because “Connect safely” was on when they came. Afterwards Windows mounts them and may write to them, also into their arrays. Only remove the protection when you do not want to rescue anything from them any more.");

    /// <summary>"WD-WCC7K4TN90LA · Image": the serial number, and whether the disk is read from its image.</summary>
    public static string SerialAndImage(DiskEntry entry) => string.Join(" · ", new[]
    {
        entry.Serial, entry.Image is null || entry.Device is { IsFile: true } ? "" : entry.Image.State == Core.Models.ImageState.Complete ? "Image" : T("Teil-Image", "Partial image"),
    }.Where(part => part.Length > 0));

    /// <summary>Where the disk hangs, or when it was last examined.</summary>
    public static string Link(DiskEntry entry)
    {
        var image = entry.Image is null ? "" : entry.Image.State == Core.Models.ImageState.Complete ? "Image" : T("Teil-Image", "Partial image");
        if (entry.Device is { } device)
        {
            return string.Join(", ", new[] { Bus(device.Bus), device.IsSystem ? T("System", "system") : "", image }.Where(part => part.Length > 0));
        }

        return image.Length > 0 ? image : F("Gemerkt, {0}", "Remembered, {0}", entry.Known!.Examined.ToLocalTime().ToString(IsGerman ? "dd.MM." : "MMM d", Culture));
    }

    public static string Health(DiskHealth health) => health switch
    {
        DiskHealth.Good => T("Gut", "Good"),
        DiskHealth.Watch => T("Auffällig", "Watch"),
        DiskHealth.Bad => T("Schlecht", "Bad"),
        _ => T("Unbekannt", "Unknown"),
    };

    public static string Kind(MetadataKind kind) => kind switch
    {
        MetadataKind.LinuxRaid => "Linux md",
        MetadataKind.Lvm => "LVM",
        MetadataKind.Ddf => "DDF (LSI, Dell)",
        MetadataKind.IntelRst => "Intel RST",
        MetadataKind.Zfs => "ZFS",
        MetadataKind.Btrfs => "Btrfs",
        MetadataKind.StorageSpaces => T("Speicherplätze", "Storage Spaces"),
        MetadataKind.DynamicDisk => T("Dynamischer Datenträger", "Dynamic disk"),
        MetadataKind.AppleFusion => "Fusion Drive",
        MetadataKind.Adaptec => "Adaptec",
        MetadataKind.Highpoint => "HighPoint",
        MetadataKind.JMicron => "JMicron",
        MetadataKind.LsiMegaRaid => "LSI MegaRAID",
        MetadataKind.Nvidia => "NVIDIA",
        MetadataKind.Promise => "Promise",
        MetadataKind.SiliconImage => "Silicon Image",
        MetadataKind.Via => "VIA",
        _ => T("Keine Metadaten", "No metadata"),
    };

    public static string Level(RaidLevel level) => level switch
    {
        RaidLevel.Linear => "JBOD",
        RaidLevel.Raid0 => "RAID 0",
        RaidLevel.Raid1 => "RAID 1",
        RaidLevel.Raid1E => "RAID 1E",
        RaidLevel.Raid4 => "RAID 4",
        RaidLevel.Raid5 => "RAID 5",
        RaidLevel.Raid6 => "RAID 6",
        RaidLevel.Raid10 => "RAID 10",
        RaidLevel.Raid50 => "RAID 50",
        RaidLevel.Raid60 => "RAID 60",
        RaidLevel.RaidZ1 => "RAID-Z1",
        RaidLevel.RaidZ2 => "RAID-Z2",
        RaidLevel.RaidZ3 => "RAID-Z3",
        RaidLevel.Pool => "Pool",
        RaidLevel.Unraid => "Unraid",
        _ => T("Unbekannt", "Unknown"),
    };

    public static string Level(FoundArray array) => array.Level != RaidLevel.Unknown ? Level(array.Level)
        : array.Evidence == EvidenceKind.Parity ? T("RAID 5 oder 6", "RAID 5 or 6") : T("Art unbekannt", "Level unknown");

    public static string Layout(ParityLayout layout) => layout switch
    {
        ParityLayout.LeftAsymmetric => T("links-asymmetrisch", "left asymmetric"),
        ParityLayout.RightAsymmetric => T("rechts-asymmetrisch", "right asymmetric"),
        ParityLayout.LeftSymmetric => T("links-symmetrisch", "left symmetric"),
        ParityLayout.RightSymmetric => T("rechts-symmetrisch", "right symmetric"),
        ParityLayout.ParityFirst => T("Parität vorn", "parity first"),
        ParityLayout.ParityLast => T("Parität hinten", "parity last"),
        _ => "",
    };

    /// <summary>An arrangement by its number of Linux md.</summary>
    public static string MdLayout(RaidLevel level, int layout) => (level, layout) switch
    {
        (RaidLevel.Raid10, 0x102) => T("nebeneinander", "side by side"),
        (RaidLevel.Raid10, 0x10201) => T("um einen Stripe versetzt", "one stripe further"),
        (RaidLevel.Raid10, 0x201) => T("in der zweiten Hälfte", "in the second half"),
        (RaidLevel.Raid10, _) => F("{0} nebeneinander, {1} entfernt", "{0} side by side, {1} far", layout & 0xFF, (layout >> 8) & 0xFF),
        (_, 0) => Layout(ParityLayout.LeftAsymmetric),
        (_, 1) => Layout(ParityLayout.RightAsymmetric),
        (_, 2) => Layout(ParityLayout.LeftSymmetric),
        (_, 3) => Layout(ParityLayout.RightSymmetric),
        (_, 4) => Layout(ParityLayout.ParityFirst),
        (_, 5) => Layout(ParityLayout.ParityLast),
        (_, 8) => T("DDF, rechts-asymmetrisch", "DDF, right asymmetric"),
        (_, 9) => T("DDF, links-asymmetrisch", "DDF, left asymmetric"),
        (_, 10) => T("DDF, links-symmetrisch", "DDF, left symmetric"),
        (_, >= 16 and <= 20) => F("{0}, Q auf eigener Platte", "{0}, Q on a disk of its own", MdLayout(RaidLevel.Raid5, layout - 16)),
        _ => "",
    };

    /// <summary>"64 KB, links-symmetrisch" – the level where the rest says nothing.</summary>
    public static string Build(ArrayBuild build) => string.Join(", ", new[]
    {
        Level(build.Level), LayoutService.HasChunks(build.Level) ? ChunkSize(build.ChunkSize) : "", build.MdLayout >= 0 && LayoutService.LayoutsOf(build.Level).Count > 0 ? MdLayout(build.Level, build.MdLayout) : "",
    }.Where(part => part.Length > 0));

    // ---- Retten ----------------------------------------------------------------------------------------------------------------------

    /// <summary>"Verbund A · RAID 5 · DiskStation:2" or "WDC WD20EZRZ · WD-WCC4… · 2 TB".</summary>
    public static string Source(RescueSource source) => source.Array is { } array
        ? string.Join(" · ", new[] { ArrayName(array), Level(array), array.Name, array.Size > 0 ? DiskSize(array.Size) : "" }.Where(part => part.Length > 0))
        : string.Join(" · ", new[] { source.Disk!.Model, source.Disk.Serial, DiskSize(source.Disk.Size) }.Where(part => part.Length > 0));

    /// <summary>"Verbund A · RAID 5" or the model of a disk: the name in the tree.</summary>
    public static string SourceName(RescueSource source) => source.Array is { } array ? string.Join(" · ", new[] { ArrayName(array), Level(array) }.Where(part => part.Length > 0)) : source.Disk!.Model;

    /// <summary>What else the tree tells of a source in its tooltip.</summary>
    public static string SourceLine(RescueSource source) => source.Array is { } array ? string.Join(" · ", new[] { array.Name, array.Size > 0 ? DiskSize(array.Size) : "" }.Where(part => part.Length > 0))
        : string.Join(" · ", new[] { source.Disk!.Serial, DiskSize(source.Disk.Size) }.Where(part => part.Length > 0));

    public static long SizeOf(RescueSource source) => source.Array?.Size ?? source.Disk!.Size;

    public static string VolumeName(Volume volume) => volume.IsFound ? volume.Label.Length > 0 ? F("Tiefensuche „{0}“", "Deep search “{0}”", volume.Label) : T("Tiefensuche", "Deep search") : new[]
    {
        volume.Name, volume.Label, volume.Partition > 0 ? F("Partition {0}", "Partition {0}", volume.Partition) : "", volume.IsComputed ? T("Fehlende Platte", "Missing disk") : "", volume.Location, T("Laufwerk", "Volume"),
    }.First(name => name.Length > 0);

    /// <summary>"ext · 12 TB · vg1".</summary>
    public static string VolumeLine(Volume volume) => volume.IsFound ? string.Join(" · ", Count(volume.DeletedFiles?.Count ?? 0, T("Datei", "file"), T("Dateien", "files")), DiskSize(volume.Size)) : string.Join(" · ", new[]
    {
        volume.IsLost ? T("Gefunden", "Found") : "", volume.IsDecrypted ? T("Entschlüsselt", "Decrypted") : "", volume.Detail.Length > 0 ? volume.Detail : Content(volume.Kind), volume.Size > 0 ? DiskSize(volume.Size) : "", volume.IsComputed ? T("berechnet", "computed") : volume.Location == VolumeName(volume) ? "" : volume.Location,
    }.Where(part => part.Length > 0));

    /// <summary>Why a volume has no files to show.</summary>
    public static string Problem(Volume volume) => volume.Problem switch
    {
        OpenProblem.TooManyMissing => T("Dieses Laufwerk liegt auf Platten, die fehlen.", "This volume lies on disks that are missing."),
        OpenProblem.Unsupported => F("{0} kann ThixRescue noch nicht lesen.", "ThixRescue cannot read {0} yet.", volume.Detail),
        OpenProblem.Damaged when volume.Kind == ContentKind.Zfs => F("Der Pool lässt sich nicht lesen: {0}", "The pool cannot be read: {0}", volume.Detail),
        OpenProblem.Damaged when volume.Kind is not (ContentKind.BitLocker or ContentKind.Luks) => F("Das Dateisystem ({0}) ist zu stark beschädigt. Die Tiefensuche findet Dateien auch ohne es.", "The file system ({0}) is too damaged. The deep search finds files without it, too.", Content(volume.Kind)),
        OpenProblem.Encrypted when volume.Detail.Length > 0 => F("Dieses Laufwerk ist mit {0} verschlüsselt. Das kann ThixRescue nicht öffnen.", "This volume is encrypted with {0}. ThixRescue cannot open that.", volume.Detail),
        OpenProblem.Encrypted => F("Dieses Laufwerk ist mit {0} verschlüsselt.", "This volume is encrypted with {0}.", Content(volume.Kind)),
        _ when volume.Kind is ContentKind.BitLocker or ContentKind.Luks => F("Dieses Laufwerk ist mit {0} verschlüsselt, und die Beschreibung der Verschlüsselung ist beschädigt. Ohne sie hilft auch der richtige Schlüssel nicht.",
            "This volume is encrypted with {0}, and the description of the encryption is damaged. Without it even the right key does not help.", Content(volume.Kind)),
        _ => T("Hier ist kein Dateisystem, das ThixRescue kennt. Die Tiefensuche findet Dateien auch ohne eines. Ist der Verbund falsch zusammengesetzt, hilft die Suche unter „Aufbau“.", "There is no file system here that ThixRescue knows. The deep search finds files without one, too. If the array is put together wrongly, the search under “Build” helps."),
    };

    /// <summary>Which keys an encrypted volume takes.</summary>
    public static string KeyHint(Volume volume)
    {
        if (volume.Kind != ContentKind.BitLocker)
        {
            return T("Es öffnet sich mit der Passphrase oder mit einer Schlüsseldatei.", "It opens with the passphrase or with a key file.");
        }

        var ids = volume.Keys.Where(key => key is { Kind: LockKeyKind.RecoveryKey, Id.Length: > 0 }).Select(key => key.Id).ToList();
        var parts = new List<string>();
        if (ids.Count > 0)
        {
            parts.Add(F("Der Wiederherstellungsschlüssel hat 48 Ziffern und gehört zur Schlüssel-ID {0}. Er steht oft im Microsoft-Konto unter „Geräte“ oder auf einem Ausdruck.",
                "The recovery key has 48 digits and belongs to the key ID {0}. It is often in the Microsoft account under “Devices” or on a printout.", string.Join(T(" oder ", " or "), ids)));
        }
        else if (volume.Keys.Any(key => key.Kind == LockKeyKind.RecoveryKey))
        {
            parts.Add(T("Es öffnet sich mit dem Wiederherstellungsschlüssel: 48 Ziffern in acht Gruppen.", "It opens with the recovery key: 48 digits in eight groups."));
        }

        if (volume.Keys.Any(key => key.Kind == LockKeyKind.Password))
        {
            parts.Add(T("Das Passwort des Laufwerks geht auch.", "The password of the drive works, too."));
        }

        if (volume.Keys.Any(key => key.Kind == LockKeyKind.KeyFile))
        {
            parts.Add(T("Eine Schlüsseldatei (.BEK) geht auch.", "A key file (.BEK) works, too."));
        }

        if (volume.Keys.Any(key => key.Kind == LockKeyKind.Computer))
        {
            parts.Add(T("Der Chip des alten Computers (TPM) und seine PIN helfen hier nicht.", "The chip of the old computer (TPM) and its PIN do not help here."));
        }

        return string.Join(" ", parts);
    }

    /// <summary>What was in an encrypted volume.</summary>
    public static string Unlocked(IReadOnlyList<Volume> inside) => inside.Count == 1 ? T("Der Schlüssel passt. ThixRescue merkt ihn sich nicht.", "The key fits. ThixRescue does not keep it.")
        : F("Der Schlüssel passt. Darin liegen {0}. ThixRescue merkt ihn sich nicht.", "The key fits. There are {0} inside. ThixRescue does not keep it.", Count(inside.Count, T("Laufwerk", "volume"), T("Laufwerke", "volumes")));

    /// <summary>"R:" or the name of the folder.</summary>
    public static string MountPath(MountedVolume mounted) => OperatingSystem.IsWindows() ? mounted.Path.TrimEnd('\\') : Path.GetFileName(mounted.Path);

    public static string Mounted(MountedVolume mounted) => OperatingSystem.IsWindows()
        ? F("Eingehängt als {0}, nur lesbar. Jedes Programm kann die Dateien jetzt öffnen und kopieren. Es bleibt, solange ThixRescue läuft.", "Mounted as {0}, read-only. Every program can open and copy the files now. It stays as long as ThixRescue runs.", MountPath(mounted))
        : F("Eingehängt als „{0}“, nur lesbar. Jedes Programm kann die Dateien jetzt öffnen und kopieren. Es bleibt, solange ThixRescue läuft.", "Mounted as “{0}”, read-only. Every program can open and copy the files now. It stays as long as ThixRescue runs.", MountPath(mounted));

    /// <summary>What became of a file, and what is left of it; empty for an ordinary one.</summary>
    public static (string State, string Left) Condition(FileCondition condition) => condition switch
    {
        FileCondition.InBin => (T("Papierkorb", "Recycle bin"), T("vollständig", "complete")),
        FileCondition.Deleted => (T("Gelöscht", "Deleted"), T("vollständig", "complete")),
        FileCondition.Uncertain => (T("Gelöscht", "Deleted"), T("Lage unsicher", "place uncertain")),
        FileCondition.PartlyOverwritten => (T("Gelöscht", "Deleted"), T("teils überschrieben", "partly overwritten")),
        FileCondition.Overwritten => (T("Gelöscht", "Deleted"), T("überschrieben", "overwritten")),
        FileCondition.NameOnly => (T("Gelöscht", "Deleted"), T("nur der Name", "only the name")),
        FileCondition.ByContent => (T("Am Inhalt erkannt", "By its content"), T("Aufbau vollständig", "structure complete")),
        FileCondition.Cut => (T("Am Inhalt erkannt", "By its content"), T("bricht ab", "breaks off")),
        _ => ("", ""),
    };

    /// <summary>What that means for the person.</summary>
    public static string ConditionHint(FileCondition condition) => condition switch
    {
        FileCondition.InBin => T("Liegt unversehrt im Papierkorb dieses Laufwerks.", "Lies unharmed in the recycle bin of this volume."),
        FileCondition.Deleted => T("Der Platz ist noch frei, der Inhalt sollte ganz sein.", "Its place is still free, the content should be whole."),
        FileCondition.Uncertain => T("Das Dateisystem weiß nicht mehr, wo alle Teile lagen. ThixRescue nimmt die wahrscheinlichste Stelle: bitte prüfen.", "The file system no longer knows where all parts were. ThixRescue takes the most likely place: please check."),
        FileCondition.PartlyOverwritten => T("Andere Dateien benutzen einen Teil des Platzes. Der Rest lässt sich speichern.", "Other files use a part of its place. The rest can be saved."),
        FileCondition.Overwritten => T("Andere Dateien benutzen den ganzen Platz. Der Inhalt ist sehr wahrscheinlich nicht mehr der alte.", "Other files use the whole place. The content is most likely no longer the old one."),
        FileCondition.NameOnly => T("Das Dateisystem hat vergessen, wo der Inhalt lag.", "The file system has forgotten where the content was."),
        FileCondition.ByContent => T("An ihrem Inhalt erkannt: Name und Ordner sind verloren. Lag sie in mehreren Stücken, kann sie trotzdem beschädigt sein.", "Recognised by its content: name and folder are lost. If it lay in several pieces, it may be damaged all the same."),
        FileCondition.Cut => T("An ihrem Inhalt erkannt, aber sie bricht ab. Der Rest lag woanders oder ist überschrieben.", "Recognised by its content, but it breaks off. The rest lay elsewhere or is overwritten."),
        _ => "",
    };

    /// <summary>The end of a search for partitions, and whether it found something.</summary>
    public static (string Text, bool HasFound) Found(PartitionSearchOutcome outcome)
    {
        var parts = new List<string>();
        if (outcome.IsStopped)
        {
            parts.Add(T("Abgebrochen.", "Canceled."));
        }

        if (outcome.Found > 0)
        {
            parts.Add(outcome.Found == 1 ? T("1 verlorene Partition gefunden. Sie steht jetzt bei den Laufwerken.", "Found 1 lost partition. It is now among the volumes.")
                : F("{0} verlorene Partitionen gefunden. Sie stehen jetzt bei den Laufwerken.", "Found {0} lost partitions. They are now among the volumes.", outcome.Found));
        }

        if (outcome.Members > 0)
        {
            parts.Add(T("Auf der Platte liegen Teile von Verbünden. Sie ist ihnen jetzt zugeordnet.", "Parts of arrays lie on the disk. It is assigned to them now."));
        }

        if (outcome is { Found: 0, Members: 0, IsStopped: false })
        {
            parts.Add(outcome.IsThorough ? T("Keine verlorene Partition gefunden.", "No lost partition was found.") : T("An den üblichen Stellen liegt keine verlorene Partition.", "There is no lost partition at the usual places."));
        }

        if (outcome.Unreadable > 0)
        {
            parts.Add(F("{0} waren nicht lesbar.", "{0} could not be read.", DiskSize(outcome.Unreadable)));
        }

        return (string.Join(" ", parts), outcome.Found > 0 || outcome.Members > 0);
    }

    /// <summary>The end of a search for deleted files.</summary>
    public static string Found(DeletedSearchOutcome outcome, Volume volume) => outcome.Found == 0
        ? volume.Kind == ContentKind.Ext ? T("Keine gelöschten Dateien gefunden. ext merkt sich nur die letzten Löschungen, und nur mit einem Journal.", "No deleted files were found. ext only remembers the last deletions, and only with a journal.")
            : T("Keine gelöschten Dateien gefunden.", "No deleted files were found.")
        : outcome.Usable == outcome.Found ? F("{0} gefunden.", "Found {0}.", DeletedFiles(outcome.Found))
        : F("{0} gefunden, von {1} ist der Inhalt noch ganz oder teilweise da.", "Found {0}; the content of {1} is still there, whole or in part.", DeletedFiles(outcome.Found), Ui.FormatCount(outcome.Usable));

    /// <summary>What a deep search has found, in one or two sentences.</summary>
    public static string Found(DeepSearchOutcome outcome)
    {
        var parts = new List<string>();
        if (outcome.IsStopped)
        {
            parts.Add(T("Angehalten. Die Suche lässt sich später an dieser Stelle fortsetzen.", "Stopped. The search can go on from this point later."));
        }

        var files = Count(outcome.Found, T("Datei", "file"), T("Dateien", "files"));
        parts.Add(outcome.Found == 0 ? outcome.IsStopped ? T("Bis hierher wurde nichts gefunden.", "Nothing was found so far.") : T("Keine Dateien gefunden.", "No files were found.")
            : outcome.Named == outcome.Found ? F("{0} mit altem Namen gefunden.", "Found {0} with the old name.", files)
            : outcome.Named == 0 ? F("{0} am Inhalt erkannt, die Namen sind verloren.", "Recognised {0} by their content; the names are lost.", files)
            : F("{0} gefunden, davon {1} mit altem Namen.", "Found {0}, {1} of them with the old name.", files, Ui.FormatCount(outcome.Named)));
        if (outcome.Lost > 0)
        {
            parts.Add(F("Bei {0} ist der Inhalt schon überschrieben.", "The content of {0} is overwritten already.", Ui.FormatCount(outcome.Lost)));
        }

        if (outcome.Cut > 0)
        {
            parts.Add(F("{0} brechen ab.", "{0} break off.", Ui.FormatCount(outcome.Cut)));
        }

        if (outcome.Unreadable > 0)
        {
            parts.Add(F("{0} waren nicht lesbar.", "{0} could not be read.", DiskSize(outcome.Unreadable)));
        }

        return string.Join(" ", parts);
    }

    /// <summary>Where a deep search can look: "Daten (NTFS · 2 TB)", "Ganze Platte (4 TB)".</summary>
    public static string DeepPlace(DeepSearchPlace place, bool isArray) => place.Volume is { } volume
        ? F("{0} ({1})", "{0} ({1})", VolumeName(volume), string.Join(" · ", new[] { volume.Kind == ContentKind.Unknown ? "" : Content(volume.Kind), DiskSize(place.Size) }.Where(part => part.Length > 0)))
        : F("{0} ({1})", "{0} ({1})", isArray ? T("Ganzer Verbund", "Whole array") : T("Ganze Platte", "Whole disk"), DiskSize(place.Size));

    private static string DeletedFiles(int count) => Count(count, T("gelöschte Datei", "deleted file"), T("gelöschte Dateien", "deleted files"));

    public static string TableStyle(PartitionStyle style) => style switch { PartitionStyle.Gpt => "GPT", PartitionStyle.Mbr => "MBR", _ => T("neu", "new") };

    /// <summary>The question before a partition table is written.</summary>
    public static string Question(TablePlan plan)
    {
        var lines = new List<string>
        {
            F("ThixRescue schreibt auf die Platte „{0}“ ({1}).", "ThixRescue writes to the disk “{0}” ({1}).", $"{plan.Disk.Model} {plan.Disk.Serial}".Trim(), DiskSize(plan.Disk.Size)),
            plan.Style == PartitionStyle.None ? F("Sie bekommt eine neue Partitionstabelle mit {0}.", "It gets a new partition table with {0}.", Names()) : F("In ihre Partitionstabelle ({0}) kommt {1} dazu.", "{1} is added to its partition table ({0}).", TableStyle(plan.Style), Names()),
            T("Nur die Tabelle am Anfang und am Ende wird geändert, die Dateien bleiben unberührt. Die alten Sektoren werden vorher gesichert und lassen sich zurücksetzen.",
                "Only the table at the beginning and the end is changed, the files stay untouched. The old sectors are saved before and can be put back."),
        };
        if (!plan.HasImage)
        {
            lines.Add(T("Von dieser Platte gibt es noch kein Image. Am sichersten ist es, sie vorher zu sichern.", "There is no image of this disk yet. It is safest to back it up first."));
        }

        if (plan.Disk.Verdict is DiskHealth.Bad or DiskHealth.Watch)
        {
            lines.Add(T("Die Platte hat Fehler. Speichere lieber zuerst die Dateien.", "The disk has errors. Better save the files first."));
        }

        return string.Join("\n\n", lines);

        string Names() => string.Join(", ", plan.Partitions.Select(partition => F("„{0}“ ({1}, {2})", "“{0}” ({1}, {2})", VolumeName(partition), Content(partition.Kind), DiskSize(partition.Size))));
    }

    /// <summary>What to know about an opened source: computed or outdated disks, parts that could not be put together; null: nothing.</summary>
    public static (string Text, bool IsWarning)? Notes(OpenedSource opened)
    {
        var notes = new List<string>();
        var isWarning = false;
        foreach (var array in opened.Arrays)
        {
            var name = array.Name.Length > 0 ? array.Name : array.Kind == MetadataKind.Unknown ? T("Der Verbund", "The array") : Kind(array.Kind);
            string Places(IReadOnlyList<int> places) => string.Join(T(" und ", " and "), places.Select(place => place + 1));
            var problem = array.Problem switch
            {
                OpenProblem.TooManyMissing => F("{0}: Es fehlen zu viele Platten (Platz {1}).", "{0}: too many disks are missing (slot {1}).", name, Places(array.Missing)),
                OpenProblem.UnknownBuild => F("{0}: Stripe-Größe oder Rotation stehen nicht in den Metadaten. Die Suche unter „Aufbau“ findet sie.", "{0}: the metadata does not tell the chunk size or rotation. The search under “Build” finds them.", name),
                OpenProblem.Reshaping => F("{0}: Der Verbund wurde gerade umgebaut. Das kann ThixRescue noch nicht lesen.", "{0}: the array was just being converted. ThixRescue cannot read that yet.", name),
                OpenProblem.Unsupported => F("{0}: Diese Art kann ThixRescue noch nicht zusammensetzen.", "{0}: ThixRescue cannot put this kind together yet.", name),
                _ => "",
            };
            if (problem.Length > 0)
            {
                notes.Add(problem);
                isWarning = true;
                continue;
            }

            if (array.IsLog)
            {
                notes.Add(F("{0}: Es fehlen nur die Platten mit dem Schreib-Log. Die Dateien sind lesbar; höchstens die letzten Sekunden vor einem Absturz fehlen.",
                    "{0}: only the disks with the write log are missing. The files can be read; at most the last seconds before a crash are missing.", name));
                continue;
            }

            if (array.Outdated.Count > 0)
            {
                notes.Add(F("{0}: Platz {1} ist veraltet, ohne diese Platte geht es aber nicht. Was sich nach ihrem Ausfall geändert hat, kann beschädigt sein.", "{0}: slot {1} is outdated, but it does not work without that disk. What changed after its failure may be damaged.", name, Places(array.Outdated)));
                isWarning = true;
            }

            if (array.Missing.Count > 0)
            {
                notes.Add(array.Level == RaidLevel.Pool ? F("{0}: {1} fehlen. Dateien darauf sind nicht lesbar.", "{0}: {1} missing. Files on them cannot be read.", name, Disks(array.Missing.Count))
                    : array.Level is RaidLevel.Raid1 or RaidLevel.Raid10 or RaidLevel.Raid1E ? F("{0}: Platz {1} fehlt, gelesen wird von den Kopien.", "{0}: slot {1} is missing, the copies are read.", name, Places(array.Missing))
                    : F("{0}: Platz {1} fehlt oder ist veraltet und wird aus den anderen Platten berechnet.", "{0}: slot {1} is missing or outdated and is computed from the other disks.", name, Places(array.Missing)));
                isWarning |= array.Level == RaidLevel.Pool;
            }
        }

        return notes.Count == 0 ? null : (string.Join("\n", notes), isWarning);
    }

    /// <summary>How saving ended, and whether everything is whole.</summary>
    public static (string Text, bool IsGood) Outcome(CopyOutcome outcome)
    {
        if (outcome.Job.IsImage && outcome is { IsStopped: false, Problem: null, Failed: 0 })
        {
            return outcome is { Damaged: 0, Saved: > 1 } ? (F("{0} Images sind gespeichert. „Image öffnen“ unter „Platten“ zeigt sie wieder.", "{0} images are saved. “Open image” under “Disks” shows them again.", outcome.Saved), true)
                : outcome.Damaged == 0 ? (T("Das Image ist gespeichert. „Image öffnen“ unter „Platten“ zeigt es wieder.", "The image is saved. “Open image” under “Disks” shows it again."), true)
                : (outcome.Saved + outcome.Damaged > 1 ? F("Die Images sind gespeichert. Was nicht lesbar war, ist darin leer: siehe „{0}“.", "The images are saved. What could not be read is empty in them: see “{0}”.", Path.GetFileName(outcome.Report))
                    : F("Das Image ist gespeichert. Was nicht lesbar war, ist darin leer: siehe „{0}“.", "The image is saved. What could not be read is empty in it: see “{0}”.", Path.GetFileName(outcome.Report)), false);
        }

        if (outcome.Job.IsImage)
        {
            var reason = outcome.Problem ?? (outcome.IsStopped ? T("Abgebrochen.", "Canceled.") : T("Das Laufwerk lässt sich nicht lesen.", "The volume cannot be read."));
            var finished = outcome.Saved + outcome.Damaged;
            return ($"{reason} {(finished == 0 ? T("Es wurde kein Image gespeichert.", "No image was saved.") : F("Fertig gespeichert: {0}.", "Saved completely: {0}.", Count((int)finished, T("Image", "image"), T("Images", "images"))))}", false);
        }

        var parts = new List<string> { F("{0} gespeichert", "{0} saved", Count((int)Math.Min(int.MaxValue, outcome.Saved), T("Datei", "file"), T("Dateien", "files"))) };
        if (outcome.AlreadyThere > 0)
        {
            parts.Add(F("{0} waren schon da", "{0} were there already", Ui.FormatCount(outcome.AlreadyThere)));
        }

        if (outcome.Damaged > 0)
        {
            parts.Add(F("{0} nur teilweise lesbar", "{0} only partly readable", Ui.FormatCount(outcome.Damaged)));
        }

        if (outcome.Doubtful > 0)
        {
            parts.Add(F("{0} gelöschte bitte prüfen", "{0} deleted ones to be checked", Ui.FormatCount(outcome.Doubtful)));
        }

        if (outcome.Failed > 0)
        {
            parts.Add(F("{0} nicht lesbar", "{0} unreadable", Ui.FormatCount(outcome.Failed)));
        }

        var text = string.Join(", ", parts) + ".";
        if (outcome.Report is { } report)
        {
            text += " " + F("Welche das sind, steht in „{0}“.", "Which ones these are is written in “{0}”.", Path.GetFileName(report));
        }

        text = outcome.Problem is { } problem ? $"{problem} {text}" : outcome.IsStopped ? $"{T("Abgebrochen. Noch einmal in denselben Ordner gespeichert, geht es dort weiter.", "Canceled. Saved to the same folder again, it goes on there.")} {text}" : text;
        return (text, outcome is { Problem: null, IsStopped: false, Damaged: 0, Failed: 0, Doubtful: 0 });
    }

    public static string Certainty(Certainty certainty) => certainty switch
    {
        Core.Models.Certainty.Sure => T("Sicher", "Certain"),
        Core.Models.Certainty.Likely => T("Sehr wahrscheinlich", "Very likely"),
        _ => T("Vermutung", "A guess"),
    };

    public static string ArrayName(FoundArray array) => F("Verbund {0}", "Array {0}", array.Letter);

    /// <summary>"DiskStation:2 · 12 TB nutzbar".</summary>
    public static string ArrayLine(FoundArray array) => string.Join(" · ", new[]
    {
        array.Name, array.Size > 0 ? F("{0} nutzbar", "{0} usable", DiskSize(array.Size)) : "",
    }.Where(part => part.Length > 0));

    /// <summary>Why the disks belong together: "Sicher: Metadaten auf 4 von 4 Platten".</summary>
    public static string Evidence(FoundArray array) => $"{Certainty(array.Certainty)}: {Reason(array)}";

    private static string Reason(FoundArray array) => array.Evidence switch
    {
        EvidenceKind.Metadata => array.Places > 0
            ? F("{0} von {1} Platten, laut Metadaten ({2})", "{0} of {1} disks, according to the metadata ({2})", array.Active, array.Places, Kind(array.Kind))
            : F("laut Metadaten ({0})", "according to the metadata ({0})", Kind(array.Kind)),
        EvidenceKind.Parity => F("Parität stimmt an {0} von {1} Stellen", "the parity fits at {0} of {1} places", Ui.FormatCount(array.Hits), Ui.FormatCount(array.Windows)),
        EvidenceKind.Mirror => F("gleicher Inhalt an {0} von {1} Stellen", "the same content at {0} of {1} places", Ui.FormatCount(array.Hits), Ui.FormatCount(array.Windows)),
        EvidenceKind.Traces => T("Spuren desselben Dateisystems", "traces of the same file system"),
        EvidenceKind.Size => array.Members.Count > 1 ? T("nur die Größen passen zusammen", "only the sizes fit together")
            : T("Die Platte ist der Anfang von etwas Größerem", "the disk is the beginning of something larger"),
        _ => T("von Hand zugeordnet", "assigned by hand"),
    };

    /// <summary>What the place of one disk rests on.</summary>
    public static string Evidence(ArrayMember member) => member.Evidence switch
    {
        EvidenceKind.Metadata => T("Metadaten auf der Platte", "Metadata on the disk"),
        EvidenceKind.Parity => T("Parität mit den anderen Platten", "Parity with the other disks"),
        EvidenceKind.Mirror => T("Gleicher Inhalt wie eine andere Platte", "The same content as another disk"),
        EvidenceKind.Traces => T("Spuren desselben Dateisystems", "Traces of the same file system"),
        EvidenceKind.Size => T("Passende Größe", "A size that fits"),
        _ => T("Von Hand zugeordnet", "Assigned by hand"),
    };

    /// <summary>The state of an array in a few words, with how bad it is.</summary>
    public static (DiskHealth Severity, string Text) State(FoundArray array)
    {
        if (array.Places == 0)
        {
            return array.IsIncomplete ? (DiskHealth.Watch, T("Mindestens eine Platte fehlt", "At least one disk is missing")) : (DiskHealth.Unknown, T("Zahl der Platten unbekannt", "Number of disks unknown"));
        }

        var (missing, outdated) = (array.Missing, array.Outdated);
        if (missing + outdated == 0)
        {
            return (DiskHealth.Good, T("Vollständig", "Complete"));
        }

        var text = missing switch
        {
            0 => outdated == 1 ? T("Eine Platte ist veraltet", "One disk is outdated") : F("{0} Platten sind veraltet", "{0} disks are outdated", outdated),
            1 => outdated == 0 ? T("Eine Platte fehlt", "One disk is missing") : T("Eine Platte fehlt, eine ist veraltet", "One disk is missing, one is outdated"),
            _ => F("{0} Platten fehlen", "{0} disks are missing", missing),
        };
        var isReadable = missing + outdated <= array.Tolerance;
        return (isReadable ? DiskHealth.Watch : DiskHealth.Bad, isReadable && outdated == 0 ? F("{0}, Daten lesbar", "{0}, data readable", text) : text);
    }

    public static string Role(ArrayMember member) => member switch
    {
        { Role: MemberRole.Spare } => T("Reserve", "Spare"),
        { Role: MemberRole.Failed } => T("Ausgefallen", "Failed"),
        { Role: MemberRole.Journal } => "Journal",
        { Role: MemberRole.Unknown } => T("Weiterer Teil", "Other part"),
        { IsOutdated: true } => T("Veraltet", "Outdated"),
        _ => "",
    };

    /// <summary>"B · Platz 3" – or only the letter while the place is not known.</summary>
    public static string Place(FoundArray array, ArrayMember member) => member.Place >= 0 ? F("{0} · Platz {1}", "{0} · slot {1}", array.Letter, member.Place + 1) : array.Letter;

    /// <summary>What lies on a disk, in a few words.</summary>
    public static string OnDisk(DiskEntry entry)
    {
        if (entry.Known is not { } disk)
        {
            return T("Noch nicht untersucht", "Not examined yet");
        }

        if (disk.Memberships.Count > 0)
        {
            return string.Join(", ", disk.Memberships.Select(membership => Kind(membership.Kind)).Distinct().Take(2));
        }

        var content = disk.Contents.Where(found => found.Kind != ContentKind.Swap).MaxBy(found => found.Size);
        if (content is not null)
        {
            return content.Label.Length > 0 ? $"{Content(content.Kind)} „{content.Label}“" : Content(content.Kind);
        }

        return disk.Traces.Count > 0 ? T("Spuren eines Verbunds", "Traces of an array")
            : disk.Table.Partitions.Count > 0 ? Count(disk.Table.Partitions.Count, T("Partition", "partition"), T("Partitionen", "partitions"))
            : Enumerable.Range(0, disk.Fingerprint.Count).All(disk.Fingerprint.IsBlank) ? T("Leer", "Empty") : T("Keine Metadaten", "No metadata");
    }

    /// <summary>How far an image is, with how bad it is.</summary>
    public static (DiskHealth Severity, string Text) ImageState(DiskImage image)
    {
        if (image.State == Core.Models.ImageState.Complete)
        {
            return image.BadBytes == 0 ? (DiskHealth.Good, T("Vollständig", "Complete")) : (DiskHealth.Watch, F("Fertig, {0} nicht lesbar", "Finished, {0} unreadable", Ui.FormatSize(image.BadBytes)));
        }

        var percent = image.Fraction.ToString("P0", Culture);
        return image.Obstacle switch
        {
            ImageObstacle.DiskGone => (DiskHealth.Bad, F("Platte weg bei {0}", "Disk gone at {0}", percent)),
            ImageObstacle.TargetFull => (DiskHealth.Bad, F("Ziel voll bei {0}", "Target full at {0}", percent)),
            ImageObstacle.TargetFailed => (DiskHealth.Bad, F("Schreibfehler bei {0}", "Write error at {0}", percent)),
            _ => (DiskHealth.Watch, F("Angehalten bei {0}", "Paused at {0}", percent)),
        };
    }

    /// <summary>What the image is doing right now: "nach R:\x.img · Durchgang 1: alles, was gut lesbar ist".</summary>
    public static string ImagingPass(ImagingJob job)
    {
        if (job.IsComparison)
        {
            return F("Vergleiche mit {0}", "Comparing with {0}", job.Image.Path);
        }

        var pass = job.Progress?.Phase switch
        {
            ImagingPhase.Trimming => T("die Ränder der defekten Stellen", "the edges of the defective spots"),
            ImagingPhase.Scraping => T("das Innere der defekten Stellen", "the inside of the defective spots"),
            ImagingPhase.Retrying => F("defekte Sektoren, Versuch {0}", "defective sectors, try {0}", job.Progress.Round),
            _ => T("alles, was gut lesbar ist", "everything that reads well"),
        };
        return F("nach {0} · jetzt: {1}", "to {0} · now: {1}", job.Image.Path, pass);
    }

    public static string Content(ContentKind kind) => kind switch
    {
        ContentKind.Ntfs => "NTFS",
        ContentKind.Fat => "FAT",
        ContentKind.ExFat => "exFAT",
        ContentKind.Ext => "ext",
        ContentKind.Xfs => "XFS",
        ContentKind.Btrfs => "Btrfs",
        ContentKind.HfsPlus => "HFS+",
        ContentKind.Apfs => "APFS",
        ContentKind.ReFs => "ReFS",
        ContentKind.BitLocker => "BitLocker",
        ContentKind.Luks => "LUKS",
        ContentKind.Swap => "Swap",
        ContentKind.Zfs => "ZFS",
        _ => T("Unbekannt", "Unknown"),
    };
}
