using ThixRescue.Core.Business;
using ThixRescue.Core.Models;

namespace ThixRescue;

/// <summary>
/// The names of the SMART values, what they mean for a rescue and how their numbers read, German and English. A number nobody knows keeps its number: makers invent their own. The names are those of
/// ThixShred.
/// </summary>
internal static class SmartTexts
{
    private static readonly Dictionary<int, (string De, string En)> Names = new()
    {
        [1] = ("Lesefehler (roh)", "Raw read error rate"), [2] = ("Durchsatz", "Throughput performance"), [3] = ("Anlaufzeit", "Spin-up time"), [4] = ("Starts und Stopps", "Start/stop count"),
        [5] = ("Ersetzte Sektoren", "Reallocated sectors"), [7] = ("Suchfehler (roh)", "Seek error rate"), [8] = ("Suchzeit", "Seek time performance"), [9] = ("Betriebsstunden", "Power-on hours"),
        [10] = ("Wiederholte Anläufe", "Spin retry count"), [11] = ("Wiederholte Kalibrierungen", "Calibration retries"), [12] = ("Einschaltvorgänge", "Power cycles"),
        [170] = ("Reserveblöcke", "Reserved blocks"), [171] = ("Fehler beim Beschreiben", "Program failures"), [172] = ("Fehler beim Löschen von Blöcken", "Erase failures"), [173] = ("Löschzyklen im Schnitt", "Average erase cycles"),
        [174] = ("Stromausfälle im Betrieb", "Unexpected power losses"), [175] = ("Schutz bei Stromausfall", "Power loss protection"), [177] = ("Abnutzung der Zellen", "Wear leveling"),
        [179] = ("Benutzte Reserveblöcke", "Used reserved blocks"), [180] = ("Freie Reserveblöcke", "Unused reserved blocks"), [181] = ("Fehler beim Beschreiben (gesamt)", "Program failures (total)"),
        [182] = ("Fehler beim Löschen (gesamt)", "Erase failures (total)"), [183] = ("Defekte Blöcke im Betrieb", "Runtime bad blocks"), [184] = ("Fehler auf dem Weg durch die Platte", "End-to-end errors"),
        [187] = ("Gemeldete Lesefehler", "Reported uncorrectable errors"), [188] = ("Zeitüberschreitungen", "Command timeouts"), [189] = ("Zu hohe Kopfflughöhe", "High fly writes"), [190] = ("Temperatur der Luft", "Airflow temperature"),
        [191] = ("Erschütterungen", "Shock sensor"), [192] = ("Notparken der Köpfe", "Power-off retracts"), [193] = ("Parkvorgänge der Köpfe", "Load cycles"), [194] = ("Temperatur", "Temperature"),
        [195] = ("Korrigierte Fehler (roh)", "ECC recovered"), [196] = ("Ersetzungsvorgänge", "Reallocation events"), [197] = ("Unlesbare Sektoren, die warten", "Pending sectors"),
        [198] = ("Nicht korrigierbare Sektoren", "Offline uncorrectable sectors"), [199] = ("Übertragungsfehler am Kabel", "Interface CRC errors"), [200] = ("Schreibfehler", "Write errors"),
        [220] = ("Verschobene Scheiben", "Disk shift"), [222] = ("Stunden mit geladenen Köpfen", "Loaded hours"), [223] = ("Wiederholtes Laden der Köpfe", "Load retries"), [225] = ("Parkvorgänge der Köpfe", "Load cycles"),
        [226] = ("Ladezeit der Köpfe", "Load-in time"), [231] = ("Verbleibende Lebensdauer", "Life left"), [232] = ("Verfügbare Reserve", "Available reserve"), [233] = ("Abnutzung des Speichers", "Media wearout"),
        [235] = ("Wiederherstellungen nach Stromausfall", "Recoveries after power loss"), [240] = ("Flugstunden der Köpfe", "Head flying hours"), [241] = ("Geschriebene Daten (Einheiten)", "Data written (units)"),
        [242] = ("Gelesene Daten (Einheiten)", "Data read (units)"), [249] = ("Auf den Speicher geschrieben", "Written to the memory"), [250] = ("Wiederholte Leseversuche", "Read retries"), [254] = ("Stürze", "Free falls"),

        [SmartId.NvmeWarning] = ("Warnungen der SSD", "Critical warnings"), [SmartId.NvmeTemperature] = ("Temperatur", "Temperature"), [SmartId.NvmeSpare] = ("Verfügbare Reserve", "Available spare"),
        [SmartId.NvmeSpareLimit] = ("Grenze der Reserve", "Spare threshold"), [SmartId.NvmeUsed] = ("Verbrauchte Lebensdauer", "Life used"), [SmartId.NvmeRead] = ("Gelesene Daten", "Data read"),
        [SmartId.NvmeWritten] = ("Geschriebene Daten", "Data written"), [SmartId.NvmeReadCommands] = ("Lesebefehle", "Read commands"), [SmartId.NvmeWriteCommands] = ("Schreibbefehle", "Write commands"),
        [SmartId.NvmeBusyMinutes] = ("Zeit unter Last", "Busy time"), [SmartId.NvmePowerCycles] = ("Einschaltvorgänge", "Power cycles"), [SmartId.NvmePowerOnHours] = ("Betriebsstunden", "Power-on hours"),
        [SmartId.NvmeUnsafeShutdowns] = ("Stromausfälle im Betrieb", "Unsafe shutdowns"), [SmartId.NvmeMediaErrors] = ("Nicht korrigierbare Fehler", "Uncorrectable errors"),
        [SmartId.NvmeErrorEntries] = ("Einträge im Fehlerprotokoll", "Error log entries"),

        [SmartId.ScsiTemperature] = ("Temperatur", "Temperature"), [SmartId.ScsiTemperatureLimit] = ("Höchste erlaubte Temperatur", "Highest allowed temperature"), [SmartId.ScsiPowerOnHours] = ("Betriebsstunden", "Power-on hours"),
        [SmartId.ScsiGrownDefects] = ("Ersetzte Sektoren", "Grown defects"), [SmartId.ScsiReadCorrected] = ("Korrigierte Lesefehler", "Corrected read errors"),
        [SmartId.ScsiReadUncorrected] = ("Nicht korrigierte Lesefehler", "Uncorrected read errors"), [SmartId.ScsiWriteCorrected] = ("Korrigierte Schreibfehler", "Corrected write errors"),
        [SmartId.ScsiWriteUncorrected] = ("Nicht korrigierte Schreibfehler", "Uncorrected write errors"), [SmartId.ScsiVerifyUncorrected] = ("Nicht korrigierte Prüffehler", "Uncorrected verify errors"),
        [SmartId.ScsiStartStops] = ("Starts und Stopps", "Start/stop count"), [SmartId.ScsiRead] = ("Gelesene Daten", "Data read"), [SmartId.ScsiWritten] = ("Geschriebene Daten", "Data written"),
    };

    public static string Name(int id) => Names.TryGetValue(id, out var name) ? T(name.De, name.En) : F("Wert {0} des Herstellers", "Maker's value {0}", id);

    /// <summary>What a value says about a rescue; empty for those that say nothing about it.</summary>
    public static string Meaning(int id) => id switch
    {
        1 or 7 or 195 => T("Zählt je nach Hersteller etwas anderes. Bei Seagate ist eine riesige Zahl normal.", "Every maker counts something else here. A huge number is normal for Seagate."),
        SmartId.Reallocated or 196 or SmartId.ScsiGrownDefects => T("Defekte Stellen, die die Platte durch Reserve ersetzt hat. Steigt die Zahl, geht sie kaputt.", "Defects the disk replaced by spare sectors. When the number grows, the disk is dying."),
        10 => T("Der Motor kam nicht beim ersten Versuch in Gang.", "The motor did not start at the first try."),
        SmartId.ReportedErrors or SmartId.ScsiReadUncorrected => T("Lesefehler, die die Platte nicht mehr beheben konnte.", "Read errors the disk could not correct any more."),
        SmartId.Timeouts => T("Befehle, auf die die Platte nicht rechtzeitig geantwortet hat. Oft liegt es an Strom oder Kabel.", "Commands the disk did not answer in time. Often the power or the cable is to blame."),
        SmartId.Pending => T("Diese Sektoren ließen sich zuletzt nicht lesen. Sichere die Platte, bevor es mehr werden.", "These sectors could not be read last time. Back the disk up before there are more."),
        SmartId.Uncorrectable => T("Diese Sektoren konnte die Platte auch bei der eigenen Prüfung nicht lesen.", "The disk could not read these sectors in its own check either."),
        SmartId.CableErrors => T("Fehler zwischen Platte und Computer, meist das Kabel oder das Dock, nicht die Platte. Die Zahl geht nie zurück.", "Errors between the disk and the computer, mostly the cable or the dock, not the disk. The number never goes down."),
        SmartId.NvmeWarning => T("Die SSD warnt selbst.", "The SSD itself warns."),
        SmartId.NvmeSpare => T("Reserve für defekte Stellen. Ist sie aufgebraucht, fällt die SSD aus.", "Spare for defects. When it is used up, the SSD fails."),
        SmartId.NvmeUsed => T("Wie viel der geplanten Schreibmenge verbraucht ist. Lesen geht oft auch über 100 % noch.", "How much of the planned writing is used up. Reading often still works beyond 100%."),
        SmartId.NvmeMediaErrors => T("Daten, die die SSD nicht mehr richtig lesen konnte.", "Data the SSD could not read correctly any more."),
        _ => "",
    };

    /// <summary>The number as a person reads it: hours, degrees, bytes – or just the number. Some makers keep more than the counter in it: only the low part counts.</summary>
    public static string Raw(SmartValue value) => value.Id switch
    {
        SmartId.Temperature or SmartId.AirflowTemperature => $"{value.Raw & 0xFF} °C",
        SmartId.NvmeTemperature or SmartId.ScsiTemperature or SmartId.ScsiTemperatureLimit => $"{value.Raw} °C",
        SmartId.PowerOnHours => Hours(value.Raw & 0xFFFFFF),
        SmartId.LoadedHours or SmartId.FlyingHours => Hours(value.Raw & 0xFFFFFFFF),
        SmartId.NvmePowerOnHours or SmartId.ScsiPowerOnHours => Hours(value.Raw),
        SmartId.NvmeBusyMinutes => Hours(value.Raw / 60),
        SmartId.NvmeRead or SmartId.NvmeWritten or SmartId.ScsiRead or SmartId.ScsiWritten => Texts.DiskSize(value.Raw),
        SmartId.NvmeSpare or SmartId.NvmeSpareLimit or SmartId.NvmeUsed => $"{value.Raw} %",
        SmartId.NvmeWarning => value.Raw == 0 ? T("keine", "none") : Warnings(value.Raw),
        SmartId.Reallocated or SmartId.Pending or SmartId.Uncorrectable => Ui.FormatCount(value.Raw & 0xFFFFFFFF),
        SmartId.Timeouts when value.Raw > 0xFFFFFFFF => Ui.FormatCount(value.Raw & 0xFFFF), // Seagate: three counters in one
        _ => Ui.FormatCount(value.Raw),
    };

    /// <summary>"21.400 Std."</summary>
    public static string Hours(long hours) => F("{0} Std.", "{0} h", Ui.FormatCount(hours));

    /// <summary>"2,4 Jahre am Stück", for the line under the hours.</summary>
    public static string Years(long hours) => hours < 24 * 60 ? T("fast neu", "nearly new") : hours < 24 * 365 ? F("{0} Monate am Stück", "{0} months in a row", (hours / 730).ToString(Culture))
        : F("{0} Jahre am Stück", "{0} years in a row", (hours / 8766.0).ToString("0.#", Culture));

    /// <summary>
    /// The line under the verdict in the list of disks: what matters most, two things at most – defects first, then the wear of an SSD, the running time, and that there are no defects.
    /// Empty: the disk told none of it.
    /// </summary>
    public static string Brief(HealthReport health)
    {
        var defects = Defects(health);
        var parts = new List<string>();
        if (defects > 0)
        {
            parts.Add(F("{0} Defekte", "{0} defects", Ui.FormatCount(defects.Value)));
        }

        if (health.Values.FirstOrDefault(value => value.Id == SmartId.NvmeMediaErrors) is { Raw: > 0 } errors)
        {
            parts.Add(F("{0} Medienfehler", "{0} media errors", Ui.FormatCount(errors.Raw)));
        }

        if (health.WearPercent is { } wear)
        {
            parts.Add(F("{0} % abgenutzt", "{0} % worn", wear));
        }

        if (health.PowerOnHours is { } hours)
        {
            parts.Add(Hours(hours));
        }

        if (defects == 0)
        {
            parts.Add(T("keine Defekte", "no defects"));
        }

        return string.Join(" · ", parts.Take(2));
    }

    /// <summary>Everything of <see cref="Brief"/> and where it comes from, one line each (the tooltip in the list of disks).</summary>
    public static string Details(SmartReading reading)
    {
        var health = reading.Health;
        var lines = new List<string>();
        if (health.PowerOnHours is { } hours)
        {
            lines.Add($"{T("Laufzeit", "Running time")}: {Hours(hours)} ({Years(hours)})");
        }

        void Add(string name, long? count)
        {
            if (count is { } number)
            {
                lines.Add($"{name}: {Ui.FormatCount(number)}");
            }
        }

        Add(T("Ersetzte Sektoren", "Reallocated sectors"), health.ReallocatedSectors);
        Add(T("Wartende Sektoren", "Pending sectors"), health.PendingSectors);
        Add(T("Unkorrigierbare Sektoren", "Uncorrectable sectors"), health.UncorrectableSectors);
        Add(T("Medienfehler", "Media errors"), health.Values.FirstOrDefault(value => value.Id == SmartId.NvmeMediaErrors)?.Raw);
        if (health.WearPercent is { } wear)
        {
            lines.Add($"{T("Abnutzung", "Wear")}: {wear} %");
        }

        if (!health.IsSilent)
        {
            lines.Add(string.Join(" · ", new[] { Source(health.Source, reading.WasAskedDirectly), F("Stand: {0}", "As of: {0}", Ui.FormatDateTime(reading.Read)) }.Where(part => part.Length > 0)));
        }

        return string.Join("\n", lines);
    }

    /// <summary>The sectors the disk counts as bad: replaced, waiting and uncorrectable; null when it counts none of them.</summary>
    public static long? Defects(HealthReport health) => health is { ReallocatedSectors: null, PendingSectors: null, UncorrectableSectors: null } ? null
        : (health.ReallocatedSectors ?? 0) + (health.PendingSectors ?? 0) + (health.UncorrectableSectors ?? 0);

    /// <summary>Where the values come from; <paramref name="isDirect"/>: asked directly or the usual way, null: not said.</summary>
    public static string Source(SmartSource source, bool? isDirect = null) => source switch
    {
        SmartSource.Ata when isDirect == true => T("SMART-Tabelle der Platte, direkt gefragt", "SMART table of the disk, asked directly"),
        SmartSource.Ata when isDirect == false && OperatingSystem.IsWindows() => T("SMART-Tabelle der Platte, über Windows", "SMART table of the disk, through Windows"),
        SmartSource.Ata => T("SMART-Tabelle der Platte", "SMART table of the disk"),
        SmartSource.Nvme => T("Protokoll der NVMe-SSD", "Log of the NVMe SSD"),
        SmartSource.Scsi => T("Protokollseiten der SAS-Platte", "Log pages of the SAS disk"),
        SmartSource.System => T("Urteil von macOS", "Verdict of macOS"),
        _ => "",
    };

    /// <summary>A few words under the verdict of a disk.</summary>
    public static string Advice(DiskEntry entry)
    {
        var health = entry.Smart?.Health ?? new HealthReport();
        return entry.Known is { UnreadableSamples: > 0 } known && known.Verdict > health.Verdict ? F("{0} nicht lesbar", "{0} unreadable", Texts.Count(known.UnreadableSamples, T("Stelle", "place"), T("Stellen", "places")))
            : entry.Verdict switch
            {
                DiskHealth.Good => T("unauffällig", "nothing unusual"),
                DiskHealth.Watch => T("erste Anzeichen", "first signs"),
                DiskHealth.Bad => health.PredictsFailure ? T("erwartet ihren Ausfall", "expects to fail") : T("zuerst sichern", "back it up first"),
                _ => T("verrät nichts", "keeps silent"),
            };
    }

    /// <summary>Why there are no single values to see, and what helps.</summary>
    public static string WhyNone(DiskEntry entry)
    {
        if (entry.Smart is not { } reading)
        {
            return T("Wird gelesen …", "Reading …");
        }

        if (reading.Health.Source == SmartSource.System)
        {
            return T("macOS verrät nur, ob die Platte gesund ist, nicht ihre einzelnen Werte.", "macOS only tells whether the disk is healthy, not its single values.");
        }

        if (entry.Bus == DiskBus.File && reading.Health.IsSilent)
        {
            return T("Ein Image hat keine SMART-Werte.", "An image has no SMART values.");
        }

        if (entry.Device is not { IsFile: false } device)
        {
            return reading.Health.IsSilent
                ? T("Diese Platte hat keine SMART-Werte gemeldet.", "This disk did not report any SMART values.")
                : T("Die einzelnen Werte erscheinen, sobald die Platte wieder angeschlossen ist.", "The single values appear as soon as the disk is connected again.");
        }

        if (SmartService.CanAskDirectly(device))
        {
            var why = device.Bus switch
            {
                _ when OperatingSystem.IsLinux() => T("Ohne Administratorrechte verrät diese Platte keine SMART-Werte.", "Without administrator rights this disk tells no SMART values."),
                DiskBus.Usb => T("Über ein USB-Dock meldet Windows keine SMART-Werte.", "Windows reports no SMART values through a USB dock."),
                DiskBus.Sas => T("Über einen SAS-Controller meldet Windows keine SMART-Werte.", "Windows reports no SMART values through a SAS controller."),
                DiskBus.Raid => T("Über einen RAID-Controller meldet Windows keine SMART-Werte; direkt gefragt nur, wenn er die Platten einzeln durchreicht.",
                    "Windows reports no SMART values through a RAID controller; asked directly only when it passes the disks on one by one."),
                _ => T("Windows meldet für diese Platte keine SMART-Werte.", "Windows reports no SMART values for this disk."),
            };
            return why + " " + (SmartService.IsAskingWithRights ? (OperatingSystem.IsLinux()
                    ? T("ThixRescue fragt die Platte gleich selbst, mit Administratorrechten …", "ThixRescue is about to ask the disk itself, with administrator rights …")
                    : T("ThixRescue fragt die Platte gleich selbst, Windows will dafür Administratorrechte …", "ThixRescue is about to ask the disk itself; Windows wants administrator rights for it …"))
                : SmartService.IsDeclined ? T("„SMART neu lesen“ fragt die Platte selbst, mit Administratorrechten.", "“Read SMART again” asks the disk itself, with administrator rights.")
                : SmartService.IsBusyReading ? T("ThixRescue fragt die Platte selbst, sobald es nicht mehr von Platten liest.", "ThixRescue asks the disk itself as soon as it no longer reads from disks.")
                : T("„SMART neu lesen“ fragt die Platte selbst.", "“Read SMART again” asks the disk itself."));
        }

        return device.Bus switch
        {
            DiskBus.Usb => T("Dieses USB-Dock gibt keine SMART-Werte heraus. Direkt am Computer angeschlossen, zeigt die Platte sie.", "This USB dock does not give out any SMART values. Connected to the computer directly, the disk shows them."),
            DiskBus.Raid => T("Hinter einem RAID-Controller sieht ThixRescue nur dessen Laufwerk, nicht die einzelnen Platten. Am SATA-Anschluss des Mainboards zeigen sie ihre Werte.",
                "Behind a RAID controller ThixRescue only sees its drive, not the single disks. Connected to a SATA port of the mainboard, they show their values."),
            DiskBus.Sas => T("Dieser Controller gibt keine SMART-Werte heraus. Am SATA-Anschluss des Mainboards zeigt eine SATA-Platte sie.",
                "This controller does not give out any SMART values. Connected to a SATA port of the mainboard, a SATA disk shows them."),
            DiskBus.Virtual => T("Eine virtuelle Platte hat keine SMART-Werte.", "A virtual disk has no SMART values."),
            _ => T("Diese Platte gibt keine SMART-Werte heraus.", "This disk does not give out any SMART values."),
        };
    }

    private static string Warnings(long bits)
    {
        (int Bit, string Text)[] meanings =
        [
            (0, T("Reserve verbraucht", "spare used up")), (1, T("Temperatur", "temperature")), (2, T("unzuverlässig", "unreliable")), (3, T("nur noch lesbar", "read-only")), (4, T("Pufferschutz ausgefallen", "cache protection failed")),
        ];
        var named = meanings.Where(meaning => (bits & (1L << meaning.Bit)) != 0).Select(meaning => meaning.Text).ToList();
        return named.Count > 0 ? string.Join(", ", named) : $"0x{bits:X2}";
    }
}
