using ThixRescue.Core.Business;
using ThixRescue.Core.Imaging;
using ThixRescue.Core.Models;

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
        _ => T("Unbekannt", "Unknown"),
    };
}
