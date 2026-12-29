<p align="center"><img src="branding/png/thixrescue-256.png" alt="ThixRescue" width="128"></p>

# ThixRescue

Herausfinden, welche Platte zu welchem RAID gehört, kranke Platten als Image sichern und die Dateien retten, für Windows, macOS und Linux (C#, Avalonia mit MatDesktop). Platten anstecken, auch nacheinander: ThixRescue
merkt sich jede und sortiert sie in ihre Verbünde.

- **Metadaten lesen:** Linux md (Synology, QNAP und viele andere NAS), LVM, DDF (LSI, Dell), Intel RST, ZFS, Btrfs, Windows-Speicherplätze und dynamische
  Datenträger, dazu ältere Controller (Adaptec, HighPoint, JMicron, NVIDIA, Promise, Silicon Image, VIA)
- **Ohne Metadaten:** RAID 1, 5 und 6 und Unraid erkennt ThixRescue daran, dass die Inhalte der Platten rechnerisch zusammenpassen
- **RAID 0:** über Spuren desselben Dateisystems oder derselben Partitionstabelle; passen nur die Größen, steht dort „Vermutung“
- **Veraltete, ausgefallene und fehlende Platten** zeigt ThixRescue am Verbund
- **Seriennummer und alle SMART-Werte** jeder Platte, mit einem Urteil, schon bevor sie untersucht wird
- **Plattenkarte:** Etiketten als PDF mit Verbund, Platz und Seriennummer
- **Sichern:** eine Platte als Image, erst die guten Bereiche, dann die defekten, mit Karte der Sektoren; jederzeit anhalten und fortsetzen
- **Verbund öffnen:** RAID 0, 1, 10, 5, 6, 50 und 60, auch mit fehlenden Platten, dazu LVM und Synology SHR; dabei wird nur gelesen
- **Aufbau suchen:** ohne Metadaten findet ThixRescue Reihenfolge, Stripe-Größe und Rotation selbst
- **Dateien retten:** Ordner ansehen, Bilder vorab prüfen und auf ein anderes Laufwerk speichern; NTFS, ext2–4, Btrfs, XFS, ZFS, APFS, FAT, exFAT, HFS+
- **Verlorene Partitionen:** finden, ansehen und auf Wunsch wieder in die Partitionstabelle eintragen, mit Rückweg
- **Gelöschte Dateien:** mit Namen und Ordner zurückholen, aus NTFS, FAT, exFAT, ext3, ext4 und APFS
- **Tiefensuche:** findet Dateien nach einer Formatierung oder ganz ohne Dateisystem, mit alten Namen und Ordnern, wo sie noch da sind, sonst am Inhalt (über 60 Arten von Dateien)
- **ZFS-Pools (TrueNAS):** Mirror und RAID-Z1 bis Z3, auch mit fehlenden Platten oder ohne Partitionstabelle, samt Schnappschüssen
- **Virtuelle Maschinen (Proxmox, TrueNAS):** die VM-Festplatten in einem Pool oder einer Volume-Gruppe öffnen, auch mit LVM, RAID oder ZFS darin, oder als Ganzes speichern
- **BitLocker und LUKS:** öffnen mit Passwort, Wiederherstellungsschlüssel oder Schlüsseldatei, auch auf Verbünden und in verlorenen Partitionen
- **Als Laufwerk einhängen:** ein geöffnetes Laufwerk erscheint im Explorer oder Finder, nur lesbar, für jedes Programm
- **Bericht:** Platten, Verbünde und alles Gerettete als PDF, mit eigenem Titel und Notizen
- **Mit Images arbeiten wie mit Platten:** rohe Images, auch von ddrescue, und virtuelle Platten (VHDX, VHD, VMDK)

![Verbünde mit ihren Plätzen, einer veralteten und einer fehlenden Platte](docs/images/main-arrays-light.png)

Der Plan mit allen Etappen steht in [docs/CONCEPT.md](docs/CONCEPT.md).

## Screenshots

| Platten | Ein Verbund |
|---|---|
| ![Alle Platten mit Zustand, Anschluss und Verbund](docs/images/main-disks-light.png) | ![Plätze, Platten und Belege](docs/images/main-array-dark.png) |

| Metadaten einer Platte | Plattenkarte |
|---|---|
| ![Partitionen und RAID-Metadaten](docs/images/main-disk-metadata-light.png) | ![Etiketten zum Aufkleben](docs/images/main-labels-light.png) |

| SMART-Werte | Zustand im Überblick |
|---|---|
| ![Alle SMART-Werte einer Platte, Auffälliges zuerst](docs/images/main-disk-smart-light.png) | ![Was die Platte ist, wohin sie gehört und wie es ihr geht](docs/images/main-disk-dark.png) |

| Sichern | Neues Image |
|---|---|
| ![Laufendes Image mit Karte der Sektoren](docs/images/main-images-dark.png) | ![Platte, Datei, defekte Stellen](docs/images/main-image-form-light.png) |

| Aufbau | Retten |
|---|---|
| ![Vorschläge, Werte und die Lage der Daten auf den Platten](docs/images/main-array-build-light.png) | ![Laufwerke, Ordner und Vorschau](docs/images/main-rescue-dark.png) |

| Gelöschte Dateien | Partitionen suchen |
|---|---|
| ![Wiedergefundene Partition mit gelöschten Dateien und ihrem Zustand](docs/images/main-rescue-deleted-light.png) | ![Die ganze Platte wird abgesucht](docs/images/main-rescue-search-dark.png) |

| Tiefensuche | Wo und wie lange |
|---|---|
| ![Fotos, die am Inhalt erkannt wurden, mit Jahr und Kamera](docs/images/main-rescue-deep-light.png) | ![Ort, freier Platz und das Fortsetzen einer früheren Suche](docs/images/deep-search-light.png) |

| Verschlüsseltes Laufwerk | Bericht |
|---|---|
| ![Feld für den Schlüssel, mit der Schlüssel-ID von BitLocker](docs/images/main-rescue-encrypted-light.png) | ![Titel, Notizen und die Seiten des Berichts](docs/images/main-report-light.png) |

## So geht's

1. **„Sicher anschließen“ einschalten**, bevor du die Platten ansteckst. Sonst kann Windows lesbare Partitionen einhängen und darauf schreiben. Fragt Windows
   „Datenträger initialisieren?“, immer ablehnen.
2. **Platten anstecken**, alle auf einmal oder eine nach der anderen.
3. **„Untersuchen“.** Ohne Auswahl nimmt ThixRescue alle neuen Platten. Windows fragt einmal nach Administratorrechten, macOS nach dem Passwort.
4. Unter **Verbünde** steht, was zusammengehört und warum. Stimmt etwas nicht, ordnest du eine Platte in ihren Details von Hand zu.
5. **Plattenkarte** drucken und die Platten beschriften.

Die Liste zeigt jede Platte mit ihrer Nummer (wie in der Datenträgerverwaltung) und ihrem **Steckplatz**, so wie der Controller zählt, dazu Größe, Art, Zustand und Temperatur, genau wie in
ThixShred. Platten, die gerade nicht angeschlossen sind, stehen blass in einer eigenen Gruppe darunter; ein Klick auf ihre Überschrift blendet sie aus.

**Schreibschutz:** Was mit „Sicher anschließen“ kam, hält Windows offline und schreibgeschützt (ein Schloss vor dem Namen). Bist du mit einer Platte fertig, hebt **„Schreibschutz aufheben …“**
das auf, nach einer Rückfrage; umgekehrt schützt **„Schreibschutz setzen“** eine Platte, die schon vorher dran war. Auf die Platte selbst wird dabei nichts geschrieben, Windows merkt es sich.

### Wie es einer Platte geht

Sobald eine Platte angeschlossen ist, fragt ThixRescue ihre SMART-Werte ab. In der Liste steht das Urteil: „Gut“, „Auffällig“ oder „Schlecht“. So siehst du vor dem Untersuchen, welche Platte du zuerst
sichern solltest. Unter **Details › SMART** stehen alle Werte, Auffälliges zuerst und mit einer Erklärung.

- **In der Liste** steht unter dem Zustand jeder Platte das Wichtigste: defekte Sektoren, die Abnutzung einer SSD und die Laufzeit. Mehrere Platten wählst du mit den Kästchen aus.
- **SMART neu lesen** fragt noch einmal nach. Von selbst fragt ThixRescue danach nicht mehr, um eine sterbende Platte zu schonen.
- Die Werte untersuchter Platten bleiben gemerkt, auch wenn die Platte nicht mehr angeschlossen ist. Darüber steht, von wann sie sind.
- **USB-Docks und SAS-Controller:** Windows verschweigt hier die Werte. Sobald das Fenster offen ist, fragt ThixRescue solche Platten von selbst direkt, einen Knopf gibt es dafür nicht. Windows will
  dafür einmal Administratorrechte. Danach antworten auch Platten, die du später ansteckst, und die Grenzwerte der Hersteller kommen dazu. Sagst du Nein, fragt erst **SMART neu lesen** wieder.
- Bleiben die Werte leer, steht dort der Grund.

### Eine kranke Platte sichern

Zeigt eine Platte Fehler, sichere sie zuerst: unter **Sichern › Neues Image**, auf ein anderes Laufwerk oder ein NAS.

- ThixRescue liest erst alles, was gut lesbar ist, und überspringt defekte Stellen. Danach tastet es sich von den Rändern hinein und versucht die defekten Sektoren
  auf Wunsch noch einmal.
- **Anhalten** geht jederzeit. Ist die Platte weg, hängt das Dock oder ist das Ziel voll, hält das Image von selbst an. **Fortsetzen** macht dort weiter und prüft
  vorher, ob es dieselbe Platte ist.
- Das Image wird so groß wie die Platte. Leere Bereiche brauchen auf NTFS und APFS keinen Platz.
- Was nicht lesbar war, steht als Nullen im Image und in der Karte daneben (`.img.map`). Die Karte hat das Format von ddrescue, du kannst also mit beiden Programmen
  am selben Image arbeiten.
- Solange ein Image läuft, geht der Computer nicht in den Ruhezustand.

Ist das Image fertig, liest ThixRescue aus dem Image und schont die Platte.

### Die Dateien eines Verbunds retten

Unter **Verbünde** den Verbund wählen und auf **Dateien ansehen** klicken.

1. **Platten anschließen:** Es müssen so viele da sein, wie der Verbund braucht: bei RAID 5 alle bis auf eine, bei RAID 6 alle bis auf zwei. Fertige Images zählen wie
   Platten. Was fehlt oder veraltet ist, rechnet ThixRescue aus den anderen.
2. **Aufbau:** Haben die Platten Metadaten, öffnet sich der Verbund sofort. Sonst auf **Aufbau suchen** klicken. Die Suche liest einige hundert MB von jeder Platte
   und schlägt den Aufbau vor. Du kannst jeden Wert auch von Hand setzen und prüfen.
3. **Ansehen:** **Retten** sieht aus wie ein Dateimanager: links alle Verbünde und Platten, unter dem geöffneten seine Laufwerke und Ordner, rechts die Dateien mit Pfad, Zurück, Vor und
   Suche, unten links die Vorschau. Öffne ein paar Bilder: Stimmen sie, stimmt der Aufbau.
4. **Speichern nach …:** Markierte Dateien oder alles auf ein anderes Laufwerk kopieren. Vorhandenes wird nie überschrieben. Nach einem Abbruch noch einmal in denselben
   Ordner speichern, dann geht es dort weiter.

Was sich nicht lesen lässt, füllt ThixRescue mit Nullen und schreibt die betroffenen Dateien in eine Liste neben die geretteten.

Statt einzelner Dateien geht auch das ganze Laufwerk: **Als Image speichern …** legt es als rohe Datei ab, fertig zusammengesetzt und, wenn es verschlüsselt war, entschlüsselt. Andere Programme
können sie öffnen, ThixRescue auch.

Liegen in einem Pool oder einer Volume-Gruppe Festplatten virtueller Maschinen, stehen deren Laufwerke mit in der Liste, dahinter der Name der VM-Festplatte. **VM-Festplatte speichern …** legt die
ganze Festplatte mit allen Partitionen als rohe Datei ab; damit lässt sich die Maschine woanders wieder starten. Ist der Pool selbst ausgewählt, speichert der Knopf alle VM-Festplatten darin. Jede Datei
wird so groß wie die VM-Festplatte, auch wenn darauf wenig liegt.

### Ein verschlüsseltes Laufwerk aufschließen

Laufwerke mit BitLocker oder LUKS stehen unter **Retten** wie alle anderen. Beim Auswählen erscheint ein Feld für den Schlüssel.

- **BitLocker:** der Wiederherstellungsschlüssel (48 Ziffern) oder das Passwort des Laufwerks, dazu eine Schlüsseldatei (`.BEK`), wenn es eine gibt. ThixRescue zeigt die Schlüssel-ID, zu der der
  Wiederherstellungsschlüssel gehören muss. Er steht oft im Microsoft-Konto unter „Geräte“ oder auf einem Ausdruck. Hatte Windows BitLocker angehalten, öffnet sich das Laufwerk ohne Schlüssel.
- **LUKS** (Linux und viele NAS): die Passphrase oder die Schlüsseldatei.
- Passt ein Schlüssel auch zu anderen Laufwerken derselben Platten, öffnen sie sich gleich mit.

Den Schlüssel benutzt ThixRescue nur zum Öffnen. Er wird nirgends gespeichert. Ohne Schlüssel kommt niemand an die Dateien, auch ThixRescue nicht.

### Ein Laufwerk im System zeigen

**Als Laufwerk einhängen** zeigt ein geöffnetes Laufwerk als Laufwerksbuchstaben im Explorer oder als Volume im Finder. So lassen sich Dateien mit jedem Programm ansehen, durchsuchen und kopieren, auch
von Dateisystemen, die Windows oder macOS nicht kennt.

- Es ist nur lesbar. Ändern und löschen geht nicht.
- ThixRescue spielt dafür Netzlaufwerk, aber nur für diesen Computer: erreichbar ist es nur von ihm selbst und nur mit einem Passwort, das jedes Mal neu entsteht. Ein Treiber ist nicht nötig.
- Es bleibt, bis du auf **… trennen** klickst oder ThixRescue beendest.
- Unter Windows braucht es Windows 11 ab Version 24H2.

### Einen Bericht schreiben

Unter **Bericht** steht, welche Platten es waren, wie sie zusammengehören, welche Images es gibt, was wohin gerettet wurde und ob an einer Platte etwas geändert wurde. Titel und Notizen schreibst du selbst
dazu. Das Ergebnis lässt sich drucken oder als PDF speichern. Namen einzelner Dateien stehen nicht darin.

### Eine verlorene Partition wiederfinden

Wurde eine Partition gelöscht oder die Platte „initialisiert“, ist meist nur der Eintrag in der Tabelle weg. Die Dateien sind noch da.

1. Platte untersuchen, dann in ihren Details auf **Öffnen** oder unter **Retten** auswählen.
2. **Partitionen suchen** sieht in wenigen Sekunden dort nach, wo Partitionen üblicherweise anfangen und aufhören. **Gründlich suchen** liest die ganze Platte, bei 4 TB
   also einige Stunden, und findet auch Partitionen, über die neu formatiert wurde.
3. Gefundene Partitionen stehen bei den Laufwerken. Sieh dir die Dateien an und speichere sie auf ein anderes Laufwerk.
4. Nur wenn die Platte weiter benutzt werden soll: **In Tabelle eintragen …** schreibt die Partition zurück. ThixRescue sichert vorher die alten Sektoren, **Rückgängig machen**
   setzt sie zurück (später auch in den Details der Platte).

Platten aus einem NAS erkennt ThixRescue auch nach dem Initialisieren: Liegen ihre Partitionen an den üblichen Stellen, stehen sie gleich nach dem Untersuchen im richtigen Verbund.

### Gelöschte Dateien zurückholen

Unter **Retten** das Laufwerk wählen und auf **Gelöschte suchen** klicken. Die Liste zeigt jede Datei mit ihrem alten Ordner und diesem Zustand:

| Zustand | Bedeutung |
|---|---|
| **Papierkorb** | liegt unversehrt im Papierkorb, unter ihrem alten Namen |
| **Gelöscht, vollständig** | der Platz ist noch frei, der Inhalt sollte ganz sein |
| **Gelöscht, Lage unsicher** | das Dateisystem weiß nicht mehr, wo alle Teile lagen: bitte prüfen |
| **Gelöscht, teils überschrieben** | andere Dateien benutzen einen Teil des Platzes |
| **Gelöscht, überschrieben** | der alte Inhalt ist sehr wahrscheinlich weg |

**Speichern nach …** legt die Dateien in ihre alten Ordner. „Alles speichern“ bei den übrigen Ansichten lässt gelöschte Dateien weg.

Je weniger seit dem Löschen geschrieben wurde, desto besser. Auf SSDs ist Gelöschtes oft nach Sekunden endgültig weg, weil das Laufwerk den Platz selbst leert (TRIM).

Auf APFS kennt das Dateisystem nur die letzten Minuten. Was früher gelöscht wurde, findet die Tiefensuche.

### Nach einer Formatierung: die Tiefensuche

Zeigt das Laufwerk nichts mehr, weil es formatiert wurde oder sein Dateisystem zerstört ist, hilft unter **Retten** die **Tiefensuche**. Sie liest jeden Sektor, bei 4 TB also einige Stunden,
und schreibt nichts auf die Platte.

1. **Wo suchen:** ein Laufwerk oder die ganze Platte. **Nur den freien Platz durchsuchen** geht schneller und lässt weg, was noch da ist.
2. Das Ergebnis steht als eigenes Laufwerk neben den anderen, in zwei Ordnern:
   - **Mit alten Namen:** Dateien, von denen noch Einträge des alten Dateisystems übrig sind (NTFS, FAT, exFAT und APFS). Fehlt der Name eines Ordners, steht dort „Ordner 45“.
   - **Am Inhalt erkannt:** alles andere, nach Art sortiert. Fotos stehen nach Jahr und heißen nach Aufnahmezeit und Kamera, Musik und Dokumente nach ihrem Titel, wenn sie einen haben.
3. **Anhalten** geht jederzeit. Die Funde bis dahin sind da, und die Suche lässt sich später fortsetzen, auch nach einem Neustart oder wenn die Platte zwischendurch weg war.

| Zustand | Bedeutung |
|---|---|
| **Am Inhalt erkannt, Aufbau vollständig** | vom Anfang bis zum Ende schlüssig; lag die Datei in mehreren Stücken, kann sie trotzdem beschädigt sein |
| **Am Inhalt erkannt, bricht ab** | der Rest lag woanders oder ist überschrieben |

### Wie sicher ist das Ergebnis?

| Angabe | Bedeutung |
|---|---|
| **Sicher** | Die Metadaten auf der Platte sagen es, oder du hast es selbst festgelegt |
| **Sehr wahrscheinlich** | Die Inhalte passen zusammen: Parität, gleicher Inhalt oder Spuren desselben Dateisystems |
| **Vermutung** | Nur die Größen passen |

## Sicher für deine Daten

- **Untersuchen, Sichern, Suchen und Retten lesen nur.** Der Teil mit Administratorrechten öffnet Platten dafür ohne Schreibrecht und kennt keinen Befehl zum Schreiben.
- **Das direkte Fragen nach SMART läuft in einem eigenen Prozess.** Windows gibt solche Fragen nur mit Schreibrecht an die Platte weiter. Der Prozess kennt deshalb nur fest eingebaute Lesebefehle und
  startet erst, wenn das Fenster offen ist und eine Platte über Windows etwas verschweigt.
- **Die einzige Ausnahme ist die Partitionstabelle**, und nur nach deinem Ja. Das macht ein eigenes Programm, das nur diese eine Änderung ausführt und nur den Anfang und das Ende
  der Platte beschreiben kann. Vorher liegen die alten Sektoren in einer Datei. Bei Platten aus einem Verbund, der Systemplatte und Images ist es gesperrt.
- Alles Auswerten läuft ohne Administratorrechte.
- Gemerkt werden Metadaten und Prüfwerte von einigen Tausend Stichproben (etwa 140 KB je Platte). Dateien lassen sich daraus nicht zurückgewinnen. Von einer
  Tiefensuche merkt sich ThixRescue, wo etwas liegt, dazu Titel und Aufnahmezeiten, aber keine Inhalte; vom Speichern nur Datum, Ziel und Zahl der Dateien. Mit „Platte vergessen“ ist alles weg. Alles bleibt auf deinem Computer.
- Schlüssel und Passwörter von verschlüsselten Laufwerken speichert ThixRescue nie.
- Die Plattenkarte und den Bericht speichert ThixRescue nicht auf eine Platte, die zu einem gefundenen Verbund gehört.

## Grenzen

- **Reihenfolge ohne Metadaten:** Ohne Metadaten erkennt ThixRescue, welche Platten zusammengehören, aber noch nicht den Platz im Verbund.
- **RAID 10 ohne Metadaten** erscheint als einzelne Spiegelpaare, wenn kein Dateisystem Spuren hinterlassen hat.
- **RAID 5 mit fehlender Platte** und ohne Metadaten ist nur erkennbar, wenn die fehlende Platte an vielen Stellen leer war.
- **HP Smart Array** hat kein offen dokumentiertes Format; solche Platten erkennt ThixRescue nur über ihre Inhalte.
- **USB-Docks** melden manchmal für jede Platte dieselbe oder gar keine Seriennummer. Dann unterscheidet ThixRescue sie am Inhalt. Zwei Spiegelplatten ohne
  Metadaten im selben Dock sind so nicht zu unterscheiden.
- **Images von Spiegelplatten ohne Metadaten**, die nicht von ThixRescue stammen, zählen als eigene Platte: Sie sind von der zweiten Platte nicht zu unterscheiden.
- **Das laufende System** sichert ThixRescue nicht.
- **Der Aufbau** lässt sich nur suchen, wenn ein Dateisystem seine Lage verrät: NTFS, ext4, Btrfs oder XFS. Bei exFAT, FAT und HFS+ klappt es mit höchstens fünf Platten,
  bei verschlüsselten Laufwerken gar nicht.
- **Gelöschte Dateien:** Auf ext3 und ext4 hilft nur das Journal, also nur für die letzten Löschungen; auf ext2, Btrfs, XFS, ZFS und HFS+ geht es noch nicht. FAT vergisst, wo die Teile einer
  zerstückelten Datei lagen, und den ersten Buchstaben kurzer Namen.
- **Partitionen eintragen** geht nach „Sicher anschließen“ erst, wenn der Schreibschutz der Platte aufgehoben ist. Es geht nicht bei logischen Laufwerken in einer erweiterten Partition und nicht, wenn der Anfang der Partition beschädigt ist. Die Dateien lassen sich trotzdem retten.
- **Tiefensuche:** Reine Textdateien haben keinen erkennbaren Anfang, sie kommen nur mit ihrem alten Namen zurück. Alte Namen gibt es nicht bei ext, Btrfs, XFS, ZFS und HFS+. Was ein Dateisystem
  gepackt ablegt (ZFS packt von Haus aus), erkennt die Suche nach Inhalt nicht.
- **Geklonte virtuelle Maschinen** haben dieselben Kennungen. ThixRescue trennt sie am Namen ihrer Festplatten, wie Proxmox sie vergibt (`vm-100-disk-0`). Heißen sie anders und liegt eine Volume-Gruppe
  über mehreren Festplatten, setzt es sie bei Klonen nicht zusammen, statt zu raten.
- **ZFS:** dRAID, verschlüsselte Datasets und Pools, aus denen eine Platte entfernt wurde, gehen noch nicht. Prüfsummen der Art Edon-R prüft ThixRescue nicht.
- **APFS:** Mit FileVault verschlüsselte Laufwerke und das versiegelte Systemlaufwerk von macOS gehen noch nicht. Die beiden Platten eines Fusion Drive ordnet ThixRescue einander zu, öffnen kann es sie
  nicht.
- **BitLocker:** Der Chip des alten Computers (TPM), seine PIN und Smartcards helfen nicht weiter, dann braucht es den Wiederherstellungsschlüssel. Laufwerke, bei denen
  Windows mitten im Verschlüsseln angehalten wurde, gehen; stürzte der Computer dabei ab, kann der gerade bearbeitete Abschnitt (4 MB) beschädigt sein.
- **LUKS:** Die Passphrase lässt sich nicht erraten. Ohne heile Kopfdaten hilft auch die richtige nicht; LUKS 2 hat eine zweite Kopie davon, LUKS 1 nicht. Verlorene Partitionen mit LUKS lassen sich
  öffnen, aber nicht in die Tabelle eintragen, weil ihre Länge nirgends steht.
- **Einhängen** geht unter Windows 10 und Windows 11 vor Version 24H2 nicht. Zugriffsrechte, Verweise und gelöschte Dateien zeigt das Laufwerk nicht; gelöschte speicherst du in ThixRescue.
- **Noch nicht lesbar:** Windows-Speicherplätze, dynamische Datenträger, Verbünde mitten im Umbau.
- **Verweise** (symbolische Links) und Zugriffsrechte werden nicht mit gespeichert.
- **SMART:** Nicht jedes Dock lässt die direkte Frage durch, und hinter einem RAID-Controller sind die einzelnen Platten meist nicht zu sehen. NVMe-SSDs in USB-Gehäusen antworten nicht. Während ThixRescue
  von Platten liest, fragt es nicht direkt: Hängt ein Dock bei der Frage, verliert es kurz alle seine Platten. macOS meldet nur „gut“ oder „schlecht“.
- **„Sicher anschließen“ unter Windows** gilt für den ganzen Computer, bis du es ausschaltest. Platten, die inzwischen dran waren, bleiben offline und schreibgeschützt, bis du unter
  **Platten** „Schreibschutz aufheben …“ wählst (oder sie in der Datenträgerverwaltung online schaltest). Auch ThixShred kann sie freigeben.
- **Steckplatz:** So zählt der Controller (der Anschluss am SATA-Controller, der Platz am SAS- oder RAID-Controller). Am Gehäuse kann eine andere Nummer stehen. USB-Docks und NVMe-SSDs haben keinen.

## Installation

Am einfachsten über den [MatLauncher](https://github.com/Real-TTX/MatLauncher/releases/latest), er hält ThixRescue auch aktuell. Einzeln liegen die Pakete unter
[Releases](https://github.com/Real-TTX/ThixRescue/releases/latest):

- **Windows:** `ThixRescueSetup.exe` installiert ThixRescue ohne Administratorrechte für dein Benutzerkonto nach `%LocalAppData%\Programs\ThixRescue`. Die Exe
  ist zugleich ihr eigenes Setup.
- **macOS:** `ThixRescue-macOS-arm64.dmg` (Apple Silicon) oder `ThixRescue-macOS-x64.dmg` (Intel) öffnen und ThixRescue in „Programme“ ziehen.
- **Linux** (x64): `ThixRescue-linux-x64.tar.gz` entpacken und `./install.sh` starten – ohne Root-Rechte; `./install.sh --remove` entfernt es wieder. Einbinden als Laufwerk gibt es hier nicht.

Ohne Fenster: `ThixRescueSetup.exe --quiet [--autostart=yes] [--minimize-to-tray=yes]`, `--update`, `ThixRescue.exe --uninstall [--quiet]`.

Administratoren können per Richtlinie eingreifen, unter Windows in `HKLM\SOFTWARE\Policies\ThixRescue` (DWORD 1), unter macOS im Konfigurationsprofil
`info.schmoldt.thixrescue`:

- `LockConfiguration` sperrt die Einstellungen und „Sicher anschließen“.
- `DisableUpdates` schaltet die Updates ab.
- `DisableReading` verbietet das Untersuchen und Sichern von Platten.

## Bauen

```bash
dotnet build ThixRescue.slnx
dotnet test tests/ThixRescue.Tests
dotnet run --project src/ThixRescue
```

- Eine eigene Instanz mit eigenen Daten: `THIXRESCUE_DATA_DIR=<ordner>`.
- Das veröffentlichte Programm prüft sich selbst: `ThixRescue.exe --self-test bericht.txt`.
- Bilder für README und Doku: `dotnet run --project src/ThixRescue -- --snapshot docs/images [--language en]`.

| Kanal | Branch | Version |
|---|---|---|
| Release | `main` | `0.1.<build>-<datum>` |
| Nightly | `dev` | `nightly-<build>-<datum>` |
| Local | alles andere | `local-<datum>` |

## Hinweise

- Windows: Setup und Exe sind nicht signiert, SmartScreen kann beim ersten Start nachfragen.
- macOS: Das DMG ist nur ad-hoc signiert. Beim ersten Start mit Rechtsklick auf die App „Öffnen“ wählen.
