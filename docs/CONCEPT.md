# ThixRescue – Konzept

Stand 18.12.2026, vom Owner freigegeben („Ja, anfangen“). **Gebaut: Etappe 0 bis 6.** Auftrag des Owners: „Neues Projekt wie ThixFlash, nur eine Anwendung wie ReclaiMe Pro: RAID-Finder,
Rekonstruktion und Datenrettung, gelöschte Partitionen wiederherstellen, komplette Recovery-Struktur. Ich will damit rausfinden, welche Platte zu
welchem RAID gehört.“

Wie die App heute aussieht und arbeitet, steht im [README](../README.md) und in [CLAUDE.md](../CLAUDE.md). Dieses Dokument ist der Plan.

## 1. Was ThixRescue ist

Eine Desktop-App für Windows und macOS, die vier Fragen der Reihe nach beantwortet:

1. **Was ist das für eine Platte?** Modell, Seriennummer, Zustand (SMART), was darauf liegt.
2. **Wozu gehört sie?** Platten werden zu Verbünden sortiert, mit Platz im Verbund, fehlenden und veralteten Mitgliedern.
3. **Wie war es aufgebaut?** RAID-Level, Reihenfolge, Stripe-Größe, Parität; daraus entsteht ein virtuelles Laufwerk.
4. **Was ist noch zu holen?** Partitionen, Dateisysteme, gelöschte Dateien, auf ein anderes Laufwerk gesichert.

**Was es von ReclaiMe Pro unterscheidet:**

- Die Zuordnung ist die Startseite, nicht ein Nebenprodukt der RAID-Suche.
- **Platten dürfen nacheinander drankommen.** ThixRescue merkt sich von jeder Platte einen Fingerabdruck. Wer nur ein Dock hat, steckt 20 Platten
  einzeln an und bekommt trotzdem die Verbünde.
- Unraid gehört dazu. ReclaiMe nennt es in seiner eigenen Übersicht als nicht unterstützt.

## 2. Sicherheit: Quellplatten werden nie beschrieben

ThixFlash schützt interne Platten, indem es sie nicht anbietet. ThixRescue braucht genau diese Platten, deshalb gilt eine andere Regel:

- **Der Prozess mit Administratorrechten kann nur lesen.** Er öffnet Platten ohne Schreibrecht und kennt nur „auflisten“, „lesen“ und „SMART“. Es gibt
  in ihm keinen Code, der Sektoren schreibt. Alle Auswertung läuft in der App ohne Rechte. Ein Fehler beim Lesen kaputter Strukturen trifft also nie
  einen Prozess mit Rechten.
- **Ziel ist nie Quelle.** Images und gerettete Dateien landen nie auf einer Platte, die gerade untersucht wird oder zu einem gefundenen Verbund gehört.
- **Windows selbst ist die größte Gefahr.** Es hängt lesbare NTFS-Partitionen beim Anstecken automatisch ein und kann dabei darauf schreiben, auch auf
  ein einzelnes RAID-1-Mitglied. ThixRescue bietet deshalb vor dem Anstecken „Platten sicher anschließen“ an (automatisches Einhängen aus, neue Platten
  offline) und stellt es danach zurück. Auf dem Mac verhindert die App das Einhängen, solange sie läuft.
- **Hinweis „Datenträger initialisieren?“**: Das fragt Windows bei RAID-Mitgliedern. Die App warnt davor, Ja zu sagen.
- **Erst sichern, dann retten.** Bei einer Platte mit schlechten SMART-Werten schlägt die App zuerst ein Image vor. Alles Weitere geht genauso mit dem
  Image.

Die eine Ausnahme ist „Partitionstabelle zurückschreiben“ (Etappe 4). Sie läuft in einem eigenen Hilfsprozess, der nur die Tabelle schreiben kann, sichert
die alten Sektoren vorher in eine Datei, lässt sich rückgängig machen und ist bei Mitgliedern eines Verbunds gesperrt.

## 3. Der Kern: Welche Platte gehört wohin?

Drei Verfahren nacheinander. Jedes Ergebnis nennt seinen Grund, damit man es nachprüfen kann.

### 3.1 Metadaten lesen (Sekunden, sicher)

Die meisten Verbünde hinterlassen auf jeder Platte eine Kennung des Verbunds und den eigenen Platz.

| Herkunft | Was auf der Platte steht |
| --- | --- |
| Linux md: Synology (auch SHR), QNAP, Asustor und viele andere NAS | UUID und Name des Verbunds, Level, Layout, Chunk-Größe, Anzahl, Platz, Datenversatz, Ereigniszähler |
| LVM | Volume-Gruppe und alle ihre Platten |
| DDF (SNIA-Standard, u. a. LSI/Dell PERC) | Anker im letzten Sektor, GUIDs, Level, Reihenfolge |
| Intel RST, dazu Adaptec, Promise, Highpoint, JMicron, Nvidia, Silicon Image, VIA | eigene Blöcke nahe dem Ende der Platte |
| ZFS (TrueNAS) | Pool-GUID und der ganze Aufbau des Pools in vier Labels |
| Btrfs über mehrere Platten | Kennung des Dateisystems und Gerätenummer |
| Windows-Speicherplätze, dynamische Datenträger | Pool bzw. Datenträgergruppe und Mitglieder |

Der **Ereigniszähler** zeigt auch, welche Platte zuerst ausgefallen ist. Sie ist veraltet und darf bei der Rekonstruktion nicht gleichberechtigt mitreden.

HP Smart Array hat kein offen dokumentiertes Format. Solche Platten laufen über 3.2 und 3.3.

### 3.2 Inhalte vergleichen (ohne Metadaten, rund eine Minute pro Platte)

Bei gelöschten Metadaten oder unbekannten Controllern hilft die Redundanz selbst: Bei RAID 5 ergeben alle Platten an derselben Stelle per XOR null, bei
RAID 1 sind zwei gleich. Statt alle Kombinationen zu probieren, löst ThixRescue ein lineares Gleichungssystem (Nullraum über GF(2)) an vielen Stichproben.
Das liefert die Gruppen direkt, egal wie viele Platten gemischt sind:

- **RAID 1**: Paare.
- **RAID 5 und Unraid mit einer Parität**: alle Mitglieder.
- **RAID 6**: alle Mitglieder bis auf die Platte, die an dieser Stelle die zweite Parität (Q) trägt. Diese wandert, und daraus ergeben sich auch die
  Rotation und die Chunk-Größe.

**Experiment vom 18.12.2026** (simulierte Daten, ohne jede Metadaten): 26 Platten aus 7 Verbünden und eine Einzelplatte, gemischt. 12 MB Stichproben je
Platte, 0,13 s Rechenzeit.

| Verbund | Ergebnis |
| --- | --- |
| RAID 5 mit 4 Platten, 3 % der Stripes veraltet | richtig |
| RAID 5 mit 3 Platten, RAID 6 mit 5 Platten, RAID 1 | richtig |
| RAID 6 mit 6 Platten, eine fehlt | richtig |
| RAID 5 mit 5 Platten, eine fehlt | richtig, aber mit schwachem Beleg (nur dort, wo die fehlende Platte leer war) |
| RAID 0 | nicht erkennbar, weil ohne Redundanz |
| Falsche Zuordnungen | keine |

**Grenzen:** Es sind künstliche Daten. Echte Platten haben ähnliche Systempartitionen und teils verschobene Datenbereiche. Dafür zählt die App Stimmen über
viele Stellen, überspringt leere und gleichförmige Bereiche und vergleicht ab Partitionsbeginn. Wie gut das trägt, zeigen erst echte Platten.

**Nacheinander anstecken:** Die Stichproben liegen bei jeder Platte an denselben Stellen. Gespeichert werden nicht die Daten, sondern ein Prüfwert je Stelle, der
sich mit der Parität genauso verrechnen lässt (zusammen etwa 140 KB je Platte). Deshalb rechnet die App auch mit Platten, die gerade nicht angeschlossen sind,
und aus dem Gemerkten lassen sich keine Dateien zurückgewinnen.

**Was beim Bauen dazukam:**

- Die Art des RAIDs liest die App nur an Stellen ab, an denen jede Platte Daten hat. Sonst sieht ein halb leeres RAID 5 wie ein Spiegel aus.
- Gleiche Anfänge (zwei PCs aus demselben Image) gelten nicht als Spiegel.
- Bei Unraid mit ungerader Zahl gleich großer Datenplatten ist die Paritätsplatte nicht erkennbar: Ihr Anfang sieht aus wie ein weiteres Dateisystem. Die App
  sagt dann nur „Unraid“.
- Geklonte Verbünde mit denselben Dateien an denselben Stellen werden nicht vermischt: Stellen, an denen eine Platte einer fremden gleicht, zählen nicht mit.
- Den Platz im Verbund kennt die App ohne Metadaten erst nach der Suche (Etappe 3). Danach steht er auch auf der Plattenkarte.

**Geprüft an echten Verbünden (18.12.2026):** Auf einem Linux-Rechner von GitHub mit mdadm, LVM, ZFS und Btrfs gebaut, alle Platten auf einem Haufen. Mit
Metadaten sitzt jede Platte im richtigen Verbund, auch die veraltete und die eines nachgebauten NAS. Ohne Metadaten findet die App RAID 1, 5 und 6 richtig und
vermischt nie zwei Verbünde.

### 3.3 Spuren der Dateisysteme (für RAID 0 und lückenhafte Verbünde)

- XFS (neuere Versionen) und Btrfs schreiben die Kennung des Dateisystems in jeden Metadatenblock. Damit verrät jede einzelne Platte, wozu sie gehört.
- Bei NTFS und ext zeigen fortlaufende Nummern in den Verwaltungsstrukturen, welche Platten sich ergänzen.
- Gleiche Größe, gleiches Modell und ähnliche Betriebsstunden sind nur ein Hinweis, nie ein Beleg.

### 3.4 Was man sieht

Jeder Verbund ist eine Karte mit Plätzen: belegt, fehlt, veraltet. Jede Platte trägt ihre **Sicherheit** („sicher: Metadaten“, „sehr wahrscheinlich: 2.267 von
3.000 Stellen“, „Vermutung: gleiche Größe“) und lässt sich von Hand verschieben. Dazu gibt es eine **Plattenkarte zum Drucken** mit Verbund, Platz und
Seriennummer, damit man die echten Platten beschriften kann.

## 4. Rekonstruktion und Rettung

- **Virtueller Verbund:** RAID 0, 1, 1E, 10, 4, 5, 6, 50, 60 und JBOD als ein lesbares Laufwerk, auch mit fehlenden Platten (bei RAID 5 eine, bei RAID 6 zwei).
  Darüber LVM und damit auch SHR von Synology.
- **Parameter finden:** Ohne Metadaten probiert die App Reihenfolge, Stripe-Größe, Rotation und Versatz und bewertet jede Möglichkeit daran, ob Dateisystem
  und Dateien über Stripe-Grenzen hinweg stimmen. Die besten stehen mit Vorschau zur Wahl. Alles lässt sich von Hand ändern.
- **Partitionen:** Verlorene Partitionen findet ein Suchlauf über Backup-GPT, Bootsektoren und Superblöcke samt ihren Kopien.
- **Dateisysteme (Plan):** NTFS, FAT, exFAT, ext2–4, XFS, Btrfs, HFS+ und ReFS liest DiscUtils (MIT-Lizenz, die Bibliothek aus ThixFlash, aktiv gepflegt). Auch
  Windows-Speicherplätze kann es lesen. ReFS und Speicherplätze nennt das Projekt selbst experimentell.
- **Eigenbau nötig:** md-RAID über RAID 1 hinaus (DiscUtils kann nur RAID 1), LVM mit Thin-Volumes, gelöschte Dateien, beschädigte Dateisysteme, ZFS und APFS.
- **Dateien ohne Dateisystem:** Suche nach bekannten Dateianfängen (Fotos, Videos, Office, PDF, Archive, Datenbanken).
- **Images:** mehrere Durchgänge wie bei ddrescue (erst die guten Bereiche, dann die schlechten), mit Karte der defekten Sektoren, Pause und Fortsetzen. Ein
  Image verhält sich überall wie eine Platte; VHDX und VMDK lassen sich ebenfalls öffnen.

**Was beim Bauen von Etappe 2 dazukam:**

- Die Karte der Sektoren ist eine Mapfile von ddrescue. Ein dort begonnenes Image lässt sich in ThixRescue fortsetzen und umgekehrt.
- Antwortet die Platte nicht mehr (Kabel, hängendes Dock), hält das Image an. Vermeintliche Defekte seit dem letzten guten Lesen nimmt die App zurück.
- Vor dem Fortsetzen vergleicht die App Stichproben, damit nie zwei Platten in einem Image landen.
- Lücken in einem unfertigen Image gelten als unbekannt, nicht als leer. Deshalb stört ein halbes Image die Zuordnung nicht.
- Ist ein Image fertig, liest die App nur noch daraus und schont die Platte.

**Was beim Bauen von Etappe 3 dazukam:**

- Die Suche probiert nicht alle Reihenfolgen. Sie sammelt Strukturen, die ihre eigene Lage kennen (Einträge der MFT, Inodes von XFS, Knoten von Btrfs, Gruppen von ext4). Für jede
  Stripe-Größe und Rotation sagen sie, auf welchem Platz ihre Platte steckt. Das klappt auch mit einer fehlenden Platte, weil sich deren Inhalt berechnen lässt.
- Auf Platten mit 500 GB bis 4 TB dauert das Rechnen rund eine Sekunde, dazu kommt das Lesen von einigen hundert MB je Platte.
- ext, Btrfs und XFS liest eigener Code. DiscUtils brach schon bei falschen Zählern ab, kannte das Journal und die zweite Kopie von Btrfs nicht und scheiterte bei XFS an Umlauten.
  NTFS, FAT, exFAT, HFS+ und ReFS las zunächst weiter DiscUtils (siehe Etappe 4).
- Bei Btrfs prüft die App jede Prüfsumme. Eine Platte mit falschem Inhalt fällt also auf, statt stillschweigend kaputte Dateien zu liefern.
- Der Knopf „Als Image speichern“ aus dem Mockup fehlt noch.

**Geprüft (19.12.2026):** alle 28 Anordnungen von Linux md mit jeder erlaubten Kombination fehlender Platten; die Dateien aus 25 echten Verbünden und Laufwerken per Prüfsumme, darunter
SHR, LVM mit Thin-Pool und ein ext4 nach einem Stromausfall.

**Was beim Bauen von Etappe 4 dazukam:**

- NTFS, FAT und exFAT liest jetzt eigener Code. DiscUtils blieb bei beschädigten Einträgen der MFT endlos hängen, ohne noch zu lesen, also auch ohne dass man es abbrechen konnte. Nur HFS+ und
  ReFS laufen noch darüber.
- Platten aus einem NAS, die Windows „initialisiert“ hat, findet schon das Untersuchen: Es sieht an den Stellen nach, an denen Synology, QNAP und andere ihre Partitionen beginnen lassen.
- Die gründliche Suche liest auch in den vorhandenen Partitionen und findet dort ein Dateisystem, über das neu formatiert wurde, solange eine Kopie seines Anfangs übrig ist.
- Windows löscht auf einem großen FAT32 die halbe Nummer des ersten Clusters. ThixRescue prüft alle möglichen Stellen am Inhalt; passt keine sicher, steht dort „Lage unsicher“.
- Linux leert bei ext die Liste der Blöcke einer gelöschten Datei. Das Journal enthält ältere Fassungen der Inodes und Ordner, daraus kommen Namen, Ordner und Inhalte zurück.
- Der Papierkorb von Windows zeigt seine Dateien unter dem alten Namen.
- Von Windows selbst gepackte Dateien („compact /exe“, LZX und XPRESS) werden entpackt, auch gelöschte.
- Eine leere Platte bekommt eine GPT. Nur Sticks, Speicherkarten und Platten mit altem Startcode bekommen die einfache Tabelle (MBR).

**Geprüft (19.12.2026):** zehn Laufwerke mit gelöschten Dateien, geschrieben von Linux und von Windows, jede Datei per Prüfsumme; rund 67.000 zufällige Beschädigungen ohne Absturz oder
Hänger. Das Schreiben der Tabelle lief auf virtuellen Platten unter Windows und macOS: Beide Systeme zeigten die Partition danach selbst an, die Dateien stimmten, und der Rückweg stellte
den alten Zustand her. Mit einer echten Platte wurde noch nichts davon probiert.

**Was beim Bauen von Etappe 5 dazukam:**

- Die Tiefensuche sucht in einem Durchgang zwei Dinge: Dateien an ihrem Inhalt und Reste alter Dateisysteme. Beides hilft sich gegenseitig. Dateien mit bekannter Länge verraten, wo das alte
  Dateisystem begann und wie groß seine Cluster waren; die alten Einträge liefern Namen, Ordner und die Lage zerstückelter Dateien.
- Schnelles Formatieren lässt fast alles liegen: bei NTFS alle Einträge der MFT bis auf die ersten, bei FAT und exFAT alle Ordner bis auf den obersten. Deshalb fehlen danach oft nur die Namen der obersten Ordner.
- Durchsucht wird auf Wunsch nur der freie Platz, und zwar so, als läge er am Stück. Eine Datei, die um andere herum geschrieben wurde, ist dort wieder ganz.
- Jede Art von Datei wird durch ihren eigenen Aufbau bis zum Ende verfolgt. Ein passender Anfang allein zählt nicht.
- Der Stand einer Suche wird alle fünf Minuten gesichert, denn eine Platte mit 12 TB braucht knapp 17 Stunden.
- APFS ändert nie etwas an Ort und Stelle. Alte Fassungen seiner Verwaltungsblöcke liegen noch lange auf der Platte und nennen gelöschte Dateien mit Namen, Ordner und Lage.
- Ein ZFS-Pool besteht aus mehreren Verbünden, wenn er über mehrere Gruppen von Platten geht. Er öffnet sich als Ganzes, gleich welchen davon man wählt.
- ZFS hat zu jedem Block eine Prüfsumme. Damit fällt auch eine Platte auf, die falsche Daten ohne Fehlermeldung liefert. SHA-512/256, BLAKE3 und Skein bringt .NET nicht mit, sie sind selbst geschrieben.
- Ein RAID-Z, das nachträglich eine Platte dazubekam, legt alte und neue Blöcke verschieden breit ab. Auch das wird gelesen.
- macOS kann keine Fusion Drives mehr anlegen. Dass die App ihre zwei Platten einander zuordnet, beruht nur auf Apples Beschreibung.

**Geprüft (19.12.2026):** ZFS-Pools von Linux mit jeder Art zu packen und jeder erlaubten Zahl fehlender Platten, APFS von macOS mit allen gepackten Dateien, 61 Arten von Dateien aus den Programmen, die sie
gewöhnlich schreiben, und sieben formatierte oder geleerte Laufwerke von Linux, Windows und macOS, jede Datei per Prüfsumme; dazu zufällige Beschädigungen ohne Absturz oder Hänger. Mit einer echten Platte wurde
noch nichts davon probiert.

**Nachtrag, alle SMART-Werte (19.12.2026):** Jede Platte wird beim Anschließen einmal gefragt, ohne Rechte und bevor irgendetwas sie liest. Das Urteil steht schon vor dem Untersuchen in der Liste, alle
Werte stehen in den Details. Danach fragt die App nur noch auf Wunsch. Gelesen wird über zwei Abfragen, die kein Schreibrecht brauchen. Platten hinter USB-Docks und SAS-Controllern antworten darauf meist
nicht.

**Nachtrag, direkt fragen (20.12.2026):** Für Platten hinter Docks und SAS-Controllern gibt es den direkten Weg (ATA- und SCSI-Pass-through), auf Knopfdruck. Windows verlangt dafür einen Zugriff mit
Schreibrecht. Damit der Grundsatz aus Abschnitt 2 hält, übernimmt das ein eigener Prozess: Er kennt nur fest eingebaute Lesebefehle (die beiden SMART-Tabellen, Protokollseiten, die Zahl der ersetzten
Sektoren, die Art des Geräts), und die App nennt ihm nur die Platte, nie einen Befehl. Der Leseprozess bleibt, wie er war. Seit dem Abend desselben Tages ohne Knopf: Der Prozess startet von selbst,
sobald das Fenster offen ist und eine Platte über Windows etwas verschweigt (der Wunsch war, alle Werte zu sehen, egal woher).

**Was beim Bauen von Etappe 6 dazukam:**

- BitLocker und LUKS sind selbst geschrieben. .NET bringt AES, SHA und PBKDF2 mit; AES-XTS, Argon2, BLAKE2b, der Diffusor von Windows 7 und das Auspacken der Schlüssel fehlen dort.
- Ein verschlüsseltes Laufwerk ist danach eine Quelle wie jede andere. Darin liegende Dateisysteme, LVM, Partitionen, gelöschte Dateien und die Tiefensuche gehen also ohne eigenen Code. Liegt ein Btrfs über
  zwei verschlüsselten Platten, setzt ThixRescue es zusammen, sobald beide offen sind.
- Hält Windows mitten im Verschlüsseln an, ist das Laufwerk gemischt: Eine Karte sagt für je 4 MB, ob sie schon verschlüsselt sind. Wie sie aufgebaut ist, steht nirgends; es wurde an angehaltenen
  Laufwerken von Windows 11 herausgefunden. Fehlt die Karte, öffnet ThixRescue das Laufwerk nicht, statt falsche Dateien zu zeigen.
- BitLocker legt seine Beschreibung dreimal ab, LUKS 2 zweimal. Deshalb findet sich eine verlorene Partition auch dann, wenn ihr Anfang überschrieben ist.
- Eingehängt wird ohne Treiber: ThixRescue spielt Netzlaufwerk (SMB 2.1, nur lesend, nur auf der Loopback-Adresse), und Windows oder macOS verbinden sich damit. Ein Treiber wie Dokan oder macFUSE müsste
  installiert und auf dem Mac freigegeben werden. Windows kann das erst ab 11 24H2, vorher spricht es nur den Port 445 an, und der gehört Windows selbst.
- „Als Image speichern“ stand im Mockup und kam dazu: ein Laufwerk, zusammengesetzt und entschlüsselt, als eine Datei.
- Die Festplatten virtueller Maschinen in einem Pool sind Platten wie alle anderen, mit eigenen Volume-Gruppen und Pools. Nur sind Maschinen oft Klone mit denselben Kennungen. Zusammengesetzt wird deshalb
  je Maschine und nie über zwei hinweg.
- Fehlt einem Pool nur das Schreib-Log, fehlt keine Datei. Welche Teile er hat, steht im Pool selbst; das Label einer Platte kennt nur den eigenen Teil.
- Der Bericht wird auf Seiten gezeichnet, die in der App genauso aussehen wie im PDF. Er nennt Platten, Verbünde, Images, Gerettetes und Änderungen an Platten, aber keine Dateinamen.
- **Nicht gebaut:** die Seite „Fälle“ aus dem Mockup. Der Bericht deckt Titel und Notizen ab; mehrere Vorgänge nebeneinander gibt es nicht.

**Geprüft (19.12.2026):** LUKS 1 und 2 von Linux in sieben Aufbauten, BitLocker von Windows mit allen vier Verfahren, dazu ganz verschlüsselt und mittendrin angehalten; 19 Images, mit denen cryptsetup seinen
eigenen Leser prüft, darunter die von Windows 7, stimmen bis aufs letzte Byte. Eingehängte Laufwerke haben Windows 11, Windows Server 2025 und macOS selbst gelesen, jede Datei per Prüfsumme. Mit einer echten
Platte wurde noch nichts davon probiert.

## 5. Oberfläche

| Seite | Inhalt |
| --- | --- |
| **Platten** (Start) | alle angeschlossenen und gemerkten Platten und Images, Zustand, erkannter Inhalt, „Untersuchen“ |
| **Verbünde** | die Karten aus 3.4, „Öffnen“, „Parameter suchen“, Plattenkarte drucken |
| **Retten** | Partitionen, auch verlorene und verschlüsselte, Ordner, Vorschau, gelöschte Dateien, „Speichern nach …“, „Als Laufwerk einhängen“, „Als Image speichern …“, „In Tabelle eintragen …“ |
| **Sichern** | Images anlegen, fortsetzen, Karte der defekten Sektoren |
| **Bericht** | Platten, Verbünde, Images und Gerettetes als PDF, mit Titel und Notizen |
| **Fälle** (nicht gebaut) | ein Vorgang mit Platten, Ergebnissen und Notizen; lässt sich schließen und später fortsetzen |
| **Einstellungen**, **Über** | wie in ThixFlash |

### Mockup

Das Mockup in [`mockup/`](../mockup) ist kein gezeichnetes Bild, sondern der Stack der anderen Desktop-Apps: .NET 10, Avalonia 11.3 und MatDesktop 0.6.1
(unveränderte Kopie aus ThixFlash) samt Tabellen, Werkzeugleiste, Formularen und Aktionsleiste von dort. Nur die Akzentfarbe ist eigen. Platten,
Verbünde, Aufbau, Plattenkarte, Retten und Sichern sind inzwischen in der App; die übrigen Seiten ziehen mit ihrer Etappe um.

Es zeigt erfundene Platten, öffnet keine echten und hat nur deutsche Texte (die App wird zweisprachig). Klickbar sind die Seiten, Suche und Filter bei Platten,
Verbünden und Dateien, die Vorschläge im Aufbau und der Weg von der Platte über den Verbund zu den Dateien. Alles andere ist nur Ansicht: Drucken, Speichern,
Images, die Quelle unter „Retten“ und die Werte „Von Hand ändern“. Einstellungen und Über fehlen, weil sie aus ThixFlash kommen.

| Platten | Verbünde |
|---|---|
| ![Alle Platten mit Zustand, Anschluss und Platz im Verbund](images/mockup/platten-light.png) | ![Karten mit Plätzen, einer veralteten und einer fehlenden Platte](images/mockup/verbuende-light.png) |

| Aufbau | Plattenkarte |
|---|---|
| ![Vorschläge, Werte und die Lage der Daten auf den Platten](images/mockup/aufbau-light.png) | ![Etiketten zum Aufkleben](images/mockup/plattenkarte-light.png) |

| Retten | Sichern |
|---|---|
| ![Wiedergefundene Partition, Dateien und Vorschau](images/mockup/retten-light.png) | ![Laufendes Image mit Karte der Sektoren](images/mockup/sichern-dark.png) |

- Starten: `dotnet run --project mockup`
- Bilder neu zeichnen: `dotnet run --project mockup -- --snapshot docs/images/mockup`
- Logo: `node tools/render-icon.mjs` (Farben aus dem Icon-System von Matthix.Apps)

## 6. Kennungen und Gerüst

Thix, weil desktop-first und ohne Server (NAMING.md). „ThixRescue“ ist ein Vorschlag.

| Was | Wert |
| --- | --- |
| Repo | `Real-TTX/ThixRescue`, Ordner `Development/ThixRescue` (noch nicht angelegt auf GitHub) |
| Projekte | `src/ThixRescue.Core`, `src/ThixRescue`, `tests/ThixRescue.Tests` |
| macOS-Bundle | `info.schmoldt.thixrescue` |
| MatCloud | App-ID `rescue`, nächste freie Vertragsversion. Abgeglichen werden nur Einstellungen und Plattenkarten, **nie Stichproben oder Dateinamen** von Platten |
| Farbe | Vorschlag `#15803D`, Grün wie die Rettungszeichen; in der Thix-Reihe noch frei. Motiv: Platte mit Rettungsring |

**Aus ThixFlash übernommen:** Setup, Updates, Tray, MatDesktop, zwei Sprachen, Selbsttest, Snapshots, CI (macOS auf dem Mac mini), Laufwerksliste und
blockgenaues Lesen. **Neu gebaut:** der Hilfsprozess. Der von ThixFlash erledigt einen Auftrag und endet, dieser bleibt während der Untersuchung offen und
liefert Daten von vielen Platten gleichzeitig.

## 7. Etappen

Jede Etappe ist für sich benutzbar. Etappe 0 und 1 sind seit 18.12.2026 gebaut, Etappe 2 bis 6 seit 19.12.2026; an echten Platten müssen sie sich noch bewähren.

| | Etappe | Fertig, wenn |
| --- | --- | --- |
| 0 | **Gerüst** aus ThixFlash, Name, Icon, CI | leere App installiert und aktualisiert sich auf Windows und macOS |
| 1 | **Platten zuordnen** (Abschnitt 3), Plattenkarte, „sicher anschließen“ | ein Stapel gemischter Platten steht nach Verbünden sortiert da, auch nacheinander angesteckt |
| 2 | **Sichern**: Images mit defekten Sektoren, Images als Platten | ein abgebrochenes Image läuft weiter, und Etappe 1 geht mit Images genauso |
| 3 | **Verbund öffnen**: Rekonstruktion mit und ohne Metadaten, SHR/LVM, Dateien herauskopieren | Dateien aus einem RAID 5 mit fehlender Platte stimmen per Prüfsumme |
| 4 | **Partitionen und gelöschte Dateien**, Tabelle zurückschreiben | eine gelöschte Partition und gelöschte NTFS-, FAT- und ext-Dateien sind wieder da |
| 5 | **Tiefensuche**: Dateien ohne Dateisystem, beschädigte Dateisysteme, ZFS, APFS | ein formatiertes Laufwerk liefert noch Dateien |
| 6 | **Extras**: BitLocker und LUKS mit Schlüssel, Verbund als Laufwerk einhängen, Bericht | nach Bedarf |

Sichern steht vor dem Öffnen, weil sterbende Platten nicht warten.

## 8. Tests

- **Nie eine echte Platte:** Platten sind in allen Tests Image-Dateien, wie bei ThixFlash.
- **Echte Formate:** Ein eigener Workflow auf einem Linux-Runner von GitHub baut kleine Verbünde mit den echten Werkzeugen (mdadm auch für DDF und Intel, LVM,
  Btrfs, ZFS) und legt sie als Testdaten ab. Das läuft bewusst nicht auf den eigenen Servern, weil md-Geräte dort den Kernel des Hosts betreffen.
- **Echte Systeme:** Ein zweiter Workflow lässt den Schreibteil auf virtuellen Platten unter Windows und macOS laufen; das System muss die Partitionen danach selbst erkennen. Ein dritter hängt Laufwerke
  unter Windows und macOS ein und liest jede Datei; ein vierter verschlüsselt Platten mit BitLocker und prüft die Images von cryptsetup.
- **Härtefälle:** Platten mischen, weglassen, altern lassen, Metadaten löschen, Sektoren unlesbar machen.
- **Nur am echten Gerät prüfbar:** Controller-Platten, USB-Docks (manche verändern Sektorgröße oder Plattenende), SMART über USB, alles auf dem Mac.

## 9. Grenzen und Risiken

- **Kein Programm rettet Überschriebenes.** Gelöschte Dateien auf SSDs sind nach TRIM meist endgültig weg.
- **Mechanische Schäden** (Klackern, läuft nicht an) gehören ins Labor. Jeder Leseversuch kann es verschlimmern; die App sagt das.
- **Zeit:** Die Zuordnung braucht nur Stichproben. Ein ganzer Durchgang über 12 TB dauert bei 200 MB/s knapp 17 Stunden, egal mit welchem Programm.
- **Größtes technisches Risiko** ist die Parametersuche ohne Metadaten bei fehlender Platte, danach ZFS und APFS. Deshalb kommen sie spät.
- **Lizenz:** mdadm und ddrescue stehen unter der GPL. Wir nutzen nur das Wissen über die Formate, keinen Code.

## 10. Quellen

- [md-Superblock im Linux-Kernel](https://github.com/torvalds/linux/blob/master/include/uapi/linux/raid/md_p.h) und
  [RAID-5/6-Layouts](https://github.com/torvalds/linux/blob/master/drivers/md/raid5.h)
- mdadm: [DDF](https://github.com/md-raid-utilities/mdadm/blob/main/super-ddf.c), [Intel](https://github.com/md-raid-utilities/mdadm/blob/main/super-intel.c)
- [util-linux, erkannte RAID-Formate](https://github.com/util-linux/util-linux/tree/master/libblkid/src/superblocks)
- [LTRData.DiscUtils](https://github.com/LTRData/DiscUtils), Fähigkeiten je Paket
- [ReclaiMe: unterstützte und nicht unterstützte Fälle](https://www.reclaime.com/library/supported-and-unsupported-cases.aspx)
- [Synology: Platten am PC auslesen](https://www.synology.com/knowledgebase/DSM/tutorial/Storage/How_can_I_recover_data_from_my_DiskStation_using_a_PC)
