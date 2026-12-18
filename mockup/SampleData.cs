namespace ThixRescue;

public enum Health { Good, Watch, Bad }

/// <summary>A disk as the pages show it. <see cref="Link"/>: where it hangs, or when it was last seen (a disk the app only remembers).</summary>
public sealed record Disk(string Model, string Type, string Serial, string Size, Health Health, string HealthText, bool IsConnected, string Link, string Content,
    string Array = "", int Slot = 0, string Certainty = "", bool IsStale = false);

/// <summary>A found array with its places; a place without a disk is missing.</summary>
public sealed record FoundArray(string Letter, string Name, string Level, int Places, string Usable, string Layout, string State, Health Health, string Certainty, string Evidence)
{
    public Disk? At(int place) => SampleData.Disks.FirstOrDefault(disk => disk.Array == Letter && disk.Slot == place);
}

public sealed record FoundFile(string Name, string Icon, string Size, string Changed, Health Health, string State);

public sealed record ImageFile(string Disk, string File, string Size, string State, Health Health, string Date);

public sealed record Case(string Name, string Note, int Disks, string State, Health Health, string Changed);

/// <summary>One invented box of disks, the same on every page: 14 disks, 4 arrays, one single disk.</summary>
public static class SampleData
{
    private const string Sure = "Sicher";
    private const string Likely = "Sehr wahrscheinlich";
    private const string Guess = "Vermutung";

    public static IReadOnlyList<Disk> Disks { get; } =
    [
        new("WD Red", "WD40EFRX", "WCC7K1AB23CD", "4 TB", Health.Good, "Gut", true, "SATA 1", "Linux md · Synology", "A", 1, Sure),
        new("WD Red", "WD40EFRX", "WCC7K1AB27FX", "4 TB", Health.Good, "Gut", true, "SATA 2", "Linux md · Synology", "A", 2, Sure),
        new("WD Red", "WD40EFRX", "WCC7K4TN90LA", "4 TB", Health.Watch, "Auffällig", true, "SATA 3", "Linux md · Synology", "A", 3, Sure, IsStale: true),
        new("WD Red", "WD40EFRX", "WCC7K1AB31HM", "4 TB", Health.Good, "Gut", true, "SATA 4", "Linux md · Synology", "A", 4, Sure),
        new("Seagate IronWolf", "ST8000VN004", "WKD1F7QZ", "8 TB", Health.Good, "Gut", false, "Gemerkt, 17.12.", "Keine Metadaten", "B", 1, Likely),
        new("Seagate IronWolf", "ST8000VN004", "WKD1F8M2", "8 TB", Health.Good, "Gut", false, "Gemerkt, 17.12.", "Keine Metadaten", "B", 2, Likely),
        new("Seagate IronWolf", "ST8000VN004", "WKD1G0XB", "8 TB", Health.Good, "Gut", false, "Gemerkt, 17.12.", "Keine Metadaten", "B", 3, Likely),
        new("Seagate IronWolf", "ST8000VN004", "WKD1F9TT", "8 TB", Health.Good, "Gut", false, "Gemerkt, 17.12.", "Keine Metadaten", "B", 5, Likely),
        new("Seagate IronWolf", "ST8000VN004", "WKD1F7RP", "8 TB", Health.Watch, "Auffällig", false, "Gemerkt, 17.12.", "Keine Metadaten", "B", 6, Likely),
        new("Samsung 870 EVO", "MZ-77E1T0", "S6PTNZ0R4150", "1 TB", Health.Good, "Gut", true, "SATA 5", "Intel RST", "C", 1, Sure),
        new("Samsung 870 EVO", "MZ-77E1T0", "S6PTNZ0R4163", "1 TB", Health.Good, "Gut", true, "SATA 6", "Intel RST", "C", 2, Sure),
        new("Toshiba P300", "HDWD120", "Z9K2H5PAS", "2 TB", Health.Good, "Gut", true, "USB-Dock", "Spuren von NTFS", "D", 1, Guess),
        new("Toshiba P300", "HDWD120", "Z9K2H61AS", "2 TB", Health.Good, "Gut", false, "Gemerkt, 18.12.", "Spuren von NTFS", "D", 2, Guess),
        new("WD Blue", "WD20EZRZ", "WCC4M6KD11PE", "2 TB", Health.Bad, "Schlecht", true, "USB-Dock", "1 verlorene Partition"),
    ];

    public static IReadOnlyList<FoundArray> Arrays { get; } =
    [
        new("A", "DiskStation", "RAID 5", 4, "12 TB", "64 KB, links-symmetrisch", "Eine Platte ist veraltet", Health.Watch, Sure, "Metadaten auf 4 von 4 Platten"),
        new("B", "ohne Namen", "RAID 6", 6, "32 TB", "128 KB, links-symmetrisch", "Eine Platte fehlt, Daten lesbar", Health.Watch, Likely, "Parität stimmt an 312 von 3.000 Stellen"),
        new("C", "Volume1", "RAID 1", 2, "1 TB", "gespiegelt", "Vollständig", Health.Good, Sure, "Metadaten auf 2 von 2 Platten"),
        new("D", "ohne Namen", "RAID 0", 2, "4 TB", "128 KB", "Vollständig", Health.Good, Guess, "NTFS-Einträge ergänzen sich, gleiche Größe"),
    ];

    public static IReadOnlyList<FoundFile> Files { get; } =
    [
        new("Auswahl Fotobuch", "folder", "", "12.08.2019", Health.Good, "Vollständig"),
        new("IMG_4471.jpg", "image", "6,2 MB", "03.07.2019, 21:14", Health.Good, "Vollständig"),
        new("IMG_4472.jpg", "image", "5,9 MB", "03.07.2019, 21:15", Health.Good, "Vollständig"),
        new("IMG_4475.jpg", "image", "6,4 MB", "03.07.2019, 21:22", Health.Good, "Gelöscht, vollständig"),
        new("IMG_4480.jpg", "image", "6,1 MB", "04.07.2019, 09:40", Health.Watch, "Teilweise überschrieben"),
        new("Fjord.mp4", "play", "412 MB", "04.07.2019, 10:02", Health.Good, "Gelöscht, vollständig"),
        new("Route.gpx", "file-text", "84 KB", "04.07.2019, 18:30", Health.Good, "Vollständig"),
        new("IMG_4493.jpg", "image", "5,8 MB", "05.07.2019, 08:11", Health.Bad, "Nicht mehr lesbar"),
    ];

    public static IReadOnlyList<ImageFile> Images { get; } =
    [
        new("WD Red, A · Platz 3", @"R:\Rettung\wd-red-90la.img", "4 TB", "Vollständig, geprüft", Health.Good, "17.12.2026"),
        new("Seagate IronWolf, B · Platz 6", @"R:\Rettung\ironwolf-f7rp.img", "8 TB", "Angehalten bei 34 %", Health.Watch, "17.12.2026"),
    ];

    public static IReadOnlyList<Case> Cases { get; } =
    [
        new("Kiste aus dem Keller", "Welche Platte gehört wohin?", 14, "4 Verbünde gefunden", Health.Watch, "Heute, 14:32"),
        new("NAS Büro", "Volume nach Stromausfall abgestürzt", 5, "Dateien gesichert", Health.Good, "02.12.2026"),
    ];
}
