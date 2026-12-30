# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code: update it whenever architecture, interfaces or conventions change.

## What ThixRescue is

**Which disk belongs to which RAID** – and later a whole data recovery like ReclaiMe Pro – for Windows, macOS and Linux. The plan with its seven stages is
[docs/CONCEPT.md](docs/CONCEPT.md) (German); **built so far: stage 0 (scaffolding), stage 1 (sorting disks into arrays), stage 2 (images), stage 3 (opening arrays, saving
files), stage 4 (lost partitions, deleted files, writing the partition table), stage 5 (the deep search, ZFS, APFS) and stage 6 (BitLocker and LUKS, a volume as a drive of the system, the report)**. `mockup/` is the plan
as it was approved, the built pages have gone past it; its page "Fälle" was never built.

Stack: **.NET 10**, C#, **Avalonia 11.3** with **MatDesktop** (toolkit of MatDesign, a copy), SQLite. The app follows MatDesign's rules DESK, TRAY and SETUP. The
scaffolding (setup, updates, autostart, tray, self test, snapshots, CI) comes from ThixFlash. UI in **German and English**, code and comments English. Not connected
to MatCloud yet (planned app id `rescue`).

## Safety – never break these

- **The elevated reader can only read.** `ReaderHost` opens devices with `GENERIC_READ` / `FileAccess.Read`; `ReaderOperation` has no operation that writes. Never add
  one. What the bytes mean is worked out in the app, without rights.
- **`SmartHost` can only ask for SMART values.** It is a process of its own ("--smart-reader <pipe>"), because Windows passes such questions on only through a handle that may write. It sends nothing but
  `SmartTable` and `SmartCommand` (private constructor: reading commands only, listed by `DirectSmartTests.Only_reading_commands_exist`), and the pipe carries a disk, never a command. Never add a command that
  changes anything, never move this into the reader, never let the app send bytes.
- **Only `TableWriterHost` writes to a disk, and only partition tables.** It is a process of its own ("--table-writer <pipe>") for one single change: it checks the disk (id, size, serial number, not the
  system), works out the sectors itself (`TableBuilder`) or puts back what it wrote before, hands the old sectors over, waits until the app has saved them (`tables/` in the data folder),
  writes, reads again, and takes everything back when that differs. `TableBuilder.IsTableArea` (the first and last 64 KiB) is checked in the writer and once more in `TableDisk`. Never widen it, never give
  the writer another job. `TableService.Plan` refuses members of arrays, the system disk, images and partitions whose beginning is damaged; the person is always asked.
- **An image is never overwritten, and never mixed from two disks:** `ImagingService.Validate` refuses an existing file, `EnsureSameDisk` compares the disk with what is in the image before it goes on.
- **`GuardService` only sets or takes away the write protection of Windows** ("offline" and "read-only", kept in the registry, not on the disk): a process of its own ("--disk-guard"), one UAC question, after it
  checked every disk by its size and serial number and refused the system; never while anything reads from disks. Taking it away asks the person first. Never let it do anything else.
- **Nothing is ever saved onto a disk that is being rescued:** every file the app writes to a place the person chooses goes through `ArrayService.EnsureNoSource`.
- **Saving files never overwrites:** `CopyJob` writes to a `.part` file, gives a new name when something else is there, and names every file that is not whole.
- **A key of the person is used once and kept nowhere:** not in the store, not in a log, not in a message. A key is tried, never guessed: no loop over passwords, ever.
- **A mounted volume is read-only and for this computer alone:** `SmbServer` refuses every address but the loopback, has one user with a password made anew every time, signs every answer, and has no code that
  writes (`SmbConnection` answers "write protected"). The elevated reader stays where it is: the server reads through it like everything else.
- **Tests and agents never open a real disk, never run diskpart and never change the treatment of new disks:** `DiskService.ListForTests`, `DiskAccess.OpenForTests`, `GuardService.SetForTests`,
  `SmartService.ReadForTests`, `SmartAccess.ConnectForTests`, `SafeAttachService.ReadForTests` / `ApplyForTests`, `ProcessRunner.ForTests`, `TableService.ConnectForTests`. The one exception, `VirtualDiskTests`, only does something on a runner of GitHub with the virtual disk of
  `table-check.yml`. No test connects a drive letter or mounts anything on a computer of ours either: `MountTests.The_system_itself_reads_the_files` only does something in `mount-check.yml`.
- Input is damaged or hostile by nature: every length and offset is checked, a detector never throws for bad content, loops are bounded.
- mdadm, util-linux, ddrescue, cryptsetup and dislocker are GPL/LGPL: take knowledge of the formats, never code.

## Build / run / test

- `dotnet build ThixRescue.slnx` – expected: 0 warnings, 0 errors.
- `dotnet test tests/ThixRescue.Tests` (about a minute; groups may run side by side with `--no-build --filter`): `MetadataTests` (the detectors: made-up superblocks, mutated
  input, and the images of real arrays in `tests/fixtures/data`), `FixtureTests` (all real arrays in one pile), `RecoveryTests` (fingerprint, relations, levels, Unraid, partition tables, traces, defects), `ImagingTests` (the map, the passes over damaged disks, pausing, a lost disk, a hung dock, another disk, a full drive, images in place of disks,
  virtual disks), `VolumeTests` (every arrangement of Linux md with every combination of missing disks; the files of all real arrays by their checksums), `LayoutTests` (finding the
  build without metadata), `RescueTests` (opening and saving as a person does it), `PartitionTests` (lost partitions), `DeletedTests` (deleted files, as Linux and as Windows leave them), `TableTests` (the sectors of a partition table, the writer with
  everything that can go wrong, the way of a person), `PoolTests` (ZFS and APFS as Linux and macOS write them), `MachineTests` (disks of virtual machines with LVM, md and ZFS of their own, copies of machines, pools without partition tables or log), `SearchTests` (the deep search: every kind of file, formatted disks, going on), `CryptTests` (LUKS and BitLocker as Linux and Windows
  write them, lost and damaged ones, the diffuser of Windows 7), `MountTests` (the server with a small client of its own, scrambled messages, the way of a person), `DamageTests` (file systems with random damage, the same in every run), `ServiceTests`
  (examining one after the other, recognising disks, letters, assigning by hand, the pipe to the reader, labels), `SmartTests` (what the answers of a disk mean, when a disk is asked, what stays of it), `DirectSmartTests` (asking past docks and controllers: that only reading commands exist, the process, the service), `UiTests`, `LanguageTests` (English without a German
  word), `PlatformTests`, `UpdateChannelTests`. `THIXRESCUE_SCREENSHOTS=<folder>` keeps the screenshots, `THIXRESCUE_TEST_SYSTEM_CULTURE=en-US` plays an English CI runner.
- **UI tests** (`[AvaloniaFact]`) run on the UI thread, so the app goes on only when the test lets it: through `Settle`, `WaitUntil` and `RunFor` of `UiLoop`
  (`using static ThixRescue.Tests.UiLoop;`), never through a pump of their own. `Dispatcher.RunJobs` looks at the timers only after a job it ran: in a window
  at rest no `DispatcherTimer` fired. `TestData` begins and ends every test: it waits until the app of the UI test before is gone, and closes the windows a
  test left (`UiTestApp`; `UiTestAppTests` holds both). Every step that runs tests has `timeout-minutes` and `--blame-hang-timeout` (`WorkflowTests`): a test
  that hangs is named and ends the job.
- **Fixtures:** `.github/workflows/fixtures.yml` (by hand, one set at a time: data, volumes, large, layouts, deleted, zfs, search, windows, formatted, apfs, crypt, bitlocker) runs `tests/fixtures/build-fixtures.sh` on a Linux runner of GitHub (real mdadm, LVM,
  ZFS, file systems on loop devices) – `build-windows.ps1` on a Windows runner for the sets windows, formatted and bitlocker (the last one on
  `windows-11-arm`: a server has no BitLocker without a restart), `build-mac.sh` on a Mac of GitHub for apfs; `build-types.sh` writes one file of every kind – and uploads the images; `node tests/fixtures/pack.mjs <folder> <set>` packs them into `tests/fixtures/<set>`. `large` has disks of terabytes of which
  only the written blocks are kept (`SparseImage`); a search can only be judged on those. `FixtureTests` sorts all of them in one pile, with and without metadata. Never run that script on one of our servers: md devices are the host's kernel.
- **After a change of `TableBuilder`, `TableWriter` or `TableDisk`: run `.github/workflows/table-check.yml`** (by hand, or push to the branch `table-check`). The real writer works on virtual disks of throw-away computers;
  Windows and macOS themselves must show the partitions and read their files.
- Encrypted content cannot be packed: `CryptTests.Fixtures_are_made_small` (`THIXRESCUE_TRIM_FIXTURES=<folder>`) empties the free space of downloaded disks before `pack.mjs`.
- **After a change of `SmartCommand`, `WindowsSmartPort` or `SmartHost`: run `smart-check.yml`** (or push to the branch `smart-check`): `RealSmartTests` asks the disks of throw-away computers of GitHub and a virtual
  one, whose contents must be the same afterwards. None of them is a SATA disk: only INQUIRY and one log page ever got a real answer there.
- **After a change in `Sharing/` or `MountService`: run `mount-check.yml`** (or push to the branch `mount-check`): Windows 11, Windows Server 2025 and macOS connect themselves and read every file. Reading is slow on the Mac of GitHub
  only (40 ms per file): the system throttles its processes (`throttle_lowpri_io`), it is not the server.
- **After a change in `Encryption/`: run `crypt-check.yml`** (or push to the branch `crypt-check`): disks too large to keep, and the images cryptsetup tests its own reader with, by their checksums.
- Snapshots: `dotnet run --project src/ThixRescue -- --snapshot docs/images [--language en]` (SampleData, pinned clock). A new page: add it to `Snapshot.cs` and look at it.
- `ThixRescue.exe --self-test <report>` checks the published, trimmed program; CI runs it.
- **Linux** (x86-64): `scripts/package-linux.sh` builds `ThixRescue-linux-x64.tar.gz` with its `install.sh` (no root,
  `~/.local/opt/ThixRescue`; the app's own values in `scripts/linux-app.conf`), `scripts/smoke-linux.sh` installs and starts it on
  an empty desktop in the CI job `linux`. `LinuxReading` reads disks with the rights of `pkexec`. Mounting a result is not there.
  The three scripts and `LinuxApp.cs`, `LinuxDisks.cs`, `LinuxFiles.cs` (temporary files belong to one user; files and mails handed to other programs: one from the Snap Store sees neither /tmp nor a hidden folder) are COPIES from MatLauncher (`tools/linux`; package, places and limits: its
  docs/LINUX.md): never edit them here, change them there and run `node tools/linux/copy.mjs ../ThixRescue`.
- `THIXRESCUE_DATA_DIR=<folder>` runs an instance of its own. Icons: `node tools/render-icon.mjs` (needs ../Matthix.Apps).
- MatDesktop (`src/ThixRescue/MatDesktop`) is a COPY from MatDesign: never edit it here (`UiTests.The_copy_of_MatDesktop_is_unchanged`).

## Map

```
src/ThixRescue.Core     (no UI)
  Models/               Disks (DiskDevice = connected now, DiskBus, HealthReport + Judge), Smart (SmartId = stored numbers, the same as in ThixShred; SmartValue, SmartReading), KnownDisk (an examined disk; PartitionTable, ContentInfo, Trace, ArrayMember, FoundArray,
                        Certainty, EvidenceKind), Membership (what RAID metadata says: MetadataKind, RaidLevel, ParityLayout, MemberRole), AppSettings
  Recovery/             IBlockSource (BlockRange, MemorySource), DiskExaminer (one disk: about 60 MB read), PartitionReader (GPT + its copy, MBR + logical drives,
                        both sector sizes), TableBuilder (the sectors of a table with further partitions), ContentReader (file systems; TraceCollector = UUIDs in XFS/Btrfs metadata blocks), Fingerprint, RelationFinder, ArrayFinder
  Recovery/Metadata/    MetadataScanner and one detector per format
  Imaging/              RescueMap (what is in the image; saved as a ddrescue mapfile with who the disk is), ImagingEngine (the passes: Copying, Trimming, Scraping, Retrying), ImageWriter (a thread
                        of its own, sparse, a block is done when it is written, the map is saved after a flush), ImageSources (raw + map, VHDX, VHD, VMDK)
  Volumes/              ArrayGeometry (which byte lies where, all arrangements of md and Btrfs), ParityMath, VirtualArray (an array as a source: copies and parity for what is missing; a cache per
                        disk), LogicalVolumes + ThinPool (LVM), VolumeBuilder (metadata → arrays → volume groups → partitions → Volume), LayoutFinder (the build without metadata) with
                        LandmarkScanner, LandmarkMap, ParityCheck, FileTest; StripePicture; PartitionFinder (partitions that are in no table), Volume, MachineDisks (which disks of virtual machines belong together)
  FileSystems/          IFileTree: ExtTree + ExtJournal, BtrfsTree + BtrfsSpace, XfsTree, NtfsTree (NtfsVolume, NtfsPacking), FatTree, ExFatTree, ZfsTree (ZfsPool = vdevs and blocks, RaidZBlock, ZfsObjects, ZfsPacking, ZfsHashes),
                        ApfsTree (ApfsContainer, ApfsNodes = B-trees, ApfsRecords, AppleCompression) (own code), LibraryTree (DiscUtils: HFS+, ReFS); deleted files:
                        NtfsDeleted, FatDeleted, ExFatDeleted, ExtDeleted + ExtHistory, ApfsDeleted, RecycleBin → DeletedFile → CombinedTree (they stand among the others, with a FileCondition); FileSignature
  Search/               DeepSearch (one pass over everything), SearchSpace (the free space as if it were one piece), SearchContent (reading ahead), FreeSpace; FileKinds → Pictures, Films, Sounds, Documents, Archives (files by their
                        content); NtfsRemains, FatRemains, ExFatRemains, ApfsRemains + GeometryFinder (old names and folders); FoundTree
  Encryption/           VolumeLock (what an encrypted volume tells, Open with a key → a source like any other), LuksVolume, BitLockerVolume, SectorCipher (XTS, CBC, DecryptedSource), DiffusedCipher, Argon2 + Blake2b (own code)
  Sharing/              SmbServer + SmbConnection (SMB 2.1, read-only), Ntlm (NTLMv2 with Md4 and Rc4), SharedFolder (a file tree with names every system takes)
  Reading/              ReaderProtocol (frames), ReaderHost ("--disk-reader <pipe>", elevated, read-only), ReaderClient, DiskAccess (file, in process, or the elevated reader –
                        started once, one UAC question, until the app ends); TableWriterHost ("--table-writer <pipe>", elevated, one change, then gone); SmartHost + SmartAccess ("--smart-reader <pipe>", elevated,
                        only when the person asks for it, then until the app ends)
  Business/             static classes: DiskService (watcher, known disks, recognising, images, Assign), GuardService (the write protection of Windows for single disks), SmartService (asks every disk once when it is connected), ExaminationService (16 disks at once), ImagingService (jobs, the checks of the form, going on,
                        comparing), ArrayService (letters, manual assignment, EnsureNoSource), LayoutService (the build of an array: metadata, search, by hand, saved),
                        RescueService (the one opened source) + CopyJob (saving files), SearchService (lost partitions, deleted files, the deep search; one search at a time), TableService (plan, write, undo), MountService (a volume as a drive: net use /
                        mount_smbfs; CleanUp after a crash), ReportService, SafeAttachService, SettingsService, AccessPolicy, SampleData, setup/update/autostart from the scaffolding
  Infrastructure/       Disks/ (WindowsDisks, WindowsGuard = offline, read-only and the address of a disk, WindowsHealth = how to ask for SMART, SmartReader + SasReader = what the answers mean, SmartCommand + WindowsSmartPort = asking a disk directly, MacDisks, DeviceSource, TableDisk, SystemDisks), RescueStore (SQLite rescue.db: Disk, DiskImage, ArrayLabel, ArrayBuild, RescueRun = what was saved, without names of files), DeepSearchStore (searches/: how far a deep search came), …
  Platform/             KeepAwake (while an image is made), Mac/MacMountGuard (refuses mounts through the disk arbitration)
src/ThixRescue          pages DisksPage, DiskPage, ArraysPage, ArrayPage, LabelsPage, RescuePage, ImagesPage (+ ImageForm), ReportPage, SettingsPage, AboutPage; Labels/LabelSheet (PDF with Skia);
                        Reports/PaperPages (A4 pages for PDF and preview alike) + ReportSheet (the words of the report); Controls/Look,
                        FolderTree (the left side of "Retten"), SmartPanel, ExaminationPanel, BuildPanel, StripeMap, CopyCard, SearchCard, ImagingCard, SectorMap, UnlockCard;
                        Texts = the words of every model value, SmartTexts = those of the SMART values (names as in ThixShred)
```

## How the arrays are found (`ArrayFinder`, in this order)

1. **Metadata:** memberships with the same `ArrayId` are one array. Containers inside an array (LVM, ZFS … on md) are hidden. Parts that make up less than a tenth of a disk's
   largest part (the system partitions of a NAS, mirrored over all disks) join nothing; they show as `Parts`. A member whose `Events` are more than 1 behind is outdated.
2. **Contents (`RelationFinder`):** the hash of a 4 KiB sample is linear over XOR (four CRC-64 without start value and final XOR), so the XOR relations of the disks are the null space of
   their hashes over GF(2) – one elimination per place, every place votes. Only sets of three and more count there (they never cancel out by chance); a place at which a disk
   equals one that is not its mirror has no vote on the two (cloned arrays). Mirrors are compared pair by pair, where only one of two disks is empty they differ: 90 % equal is
   a mirror, half is a guess. The level is judged only where every member says something. Large disks are compared without their first 16 GB first. A disk without metadata
   takes a free place of the array its contents fit to.
3. **Traces:** the same file system UUID in metadata blocks, or the GPT copy of a larger disk at the end.
4. **Sizes:** a partition table larger than its disk. Only a guess.

**The places of the samples (`Fingerprint.OffsetsFor`) must never change:** stored fingerprints would be worthless. `RecoveryTests` pins them.

Known gaps: a RAID 10 without metadata (it shows as its mirrored pairs unless a file system on it leaves traces), members whose data begins at different places and without metadata, two mirrored disks without metadata in a dock
that reports one serial number, a foreign image of a mirrored disk without metadata (it looks like one more disk), a stale signature of an old controller that hides a newer LVM, ZFS or Btrfs on the same
disk. Never checked against real data: real controllers (DDF and Intel RST only as mdadm writes them), dynamic disks, Storage Spaces, and the old controllers beyond one RAID 0 sample each.

## The list of disks and the page "Retten"

- **The list of disks looks like the one of ThixShred** (the person asked for it): the number of the system and the slot as the controller counts it (`DiskDevice.Port`, `Slot`), size and kind in one cell, the
  same verdicts and words. A change of one of them: change the other, too. Disks that are away stand in a group of their own below, paler; a click on its heading folds it (`AppSettings.HidesRemembered`).
- **"Retten" is a file manager** (the person asked for it): `FolderTree` at the left with every source, the volumes of the opened one and their folders (read when they open, `RescuePage.ListAsync` keeps them),
  the preview below it; at the right the path with back, forward and up, the files in plain rows (`DataTable.IsPlain`, sorted by a click on a header), and a line with the count. Only one source is open.

## SMART

- **Every disk is asked once, when it is connected** (`SmartService`), without rights and before anything reads it, each on a thread of its own: a dying one may not answer for minutes. Nothing asks again by itself, only the
  person (and an examination), except once directly when it kept something back (below). `DiskEntry.Smart` and `DiskEntry.Verdict` are what the pages show, also for a disk that is not examined yet.
- **The list of disks** shows the verdict and under it what matters most (`SmartTexts.Brief`: defects, the wear of an SSD, the running time); the tooltip has all of it and where it comes from. Disks are ticked
  (`DataTable.HasCheckBoxes`: the box of a row is the selection of its row; Ctrl and Shift go on working).
- The record of an examined disk keeps its last values and when they were read (`KnownDisk.HealthRead`). **Silence never replaces values:** the same disk in a dock tells nothing.
- **The usual way needs no rights:** `IOCTL_STORAGE_PREDICT_FAILURE` (its answer carries the attribute table of a SATA disk) and the health log of NVMe. Disks behind USB docks and SAS controllers mostly stay silent,
  and the limits of the maker are not told.
- **The direct way** (`SmartService.AskDirectlyAsync`, `SmartReader.ReadDirectly`) is ATA and SCSI pass-through in `SmartHost`: the ATA command as it is, then SAT in its long and short form, for SAS disks the log pages. There is no
  button for it: **once the window is on the screen** (`SmartService.AskWithRights`, never from a start into the tray) a disk that keeps something back starts `SmartHost` by itself, one UAC question, and from
  then on every disk is asked that way, also after an examination. Said no: nothing asks by itself again, "SMART neu lesen" (`ReadAgainAsync`) does, and reads the usual way when the answer is no again. The
  snapshots and the self test refuse the process (`SmartAccess.DeclineForTests`): they never start the real one. INQUIRY comes first: A1h, the short form, means "erase" to a drive for discs. A question without an answer in all its time
  (`IsStuck`) is the last one. **Never while anything reads from disks** (`IsReadingDisks`): Windows resets a dock that hangs, with every disk in it.
- At its limit only a value with the pre-failure flag makes a disk bad; the others say that it is old or warm (190 of a Seagate at 55 °C).
- `SmartTexts.WhyNone` tells the person why there are no values, and what helps.

## Images

- The order of the passes spares a dying disk: 1 MiB blocks forward, after a defect more and more is skipped; backward over the gaps; what is left; then the edges of the defects in 4 KiB, the
  inside, and the last tries sector by sector.
- **A failed read is only a defect when the disk is still there.** The list of disks is asked, and after 8 defects in a row a place that was good before is read again; if that fails, too, the
  defects since the last good read are taken back and the image pauses (`DiskGoneException`).
- **What is missing in an image is not empty:** `MissingAreaException` (not read yet) and `IOException` (a defect) become *unknown* samples in the fingerprint, which neither match nor
  differ. A new fingerprint keeps what an earlier one of the same disk knew.
- An image is not a disk of its own: `DiskEntry.Source` is the finished image, else the disk, else the unfinished image. `DiskService.Recognize` links an opened image to its disk by the
  stored record, the map's facts, or the same member id in the same array.

## Opening arrays

- **`VolumeBuilder`** works from the memberships of the examination: every array is put together, looked at for what lies on it, and so on (arrays on arrays, then volume groups over all of them).
  Outdated members are left out; when it does not work without, the one the array lost last is used and the person is told (`OpenedArray.Outdated`).
- **Disks of virtual machines** (zvols, logical volumes): `VolumeBuilder.AddDisks` looks at each like at a real disk (`MetadataScanner.ScanVirtual`: no controllers). Those that carry a volume group, an array or a pool
  are put together by a builder of their own per group of `MachineDisks.Group`. **Copies of a machine have the same ids: never put inner disks of two machines into one builder.** Where a file system begins, it wins
  over the leftover of an older pool. `Volume.Disks` are the whole disks a volume lies on (`RescueService.SaveDisks`). Their containers are not searched for lost partitions.
- **`VirtualArray`** reads blocks of 256 KiB per disk and all disks at once. A defect costs 4 KiB, not a chunk, because the rest is computed. `SourceLostException` (a disk was pulled out) is
  never a defect: it ends what is running.
- **The numbers of the layouts are those of Linux md.** P and Q of every one are checked against the kernel (`tests/fixtures/layouts`): change `ArrayGeometry` only with those tests green.
- **`LayoutFinder`** does not try all orders. Structures that know their own place (MFT records, XFS inodes, nodes of Btrfs, group descriptors of ext4) are *anchors*: for a level, rotation and
  chunk size each says which slot its disk has. The XOR of all disks stands for a missing one. With few anchors the orders that satisfy them are told apart by the files (`FileTest`).
- Pitfalls found on the way: a chunk with empty neighbours looks the same on the parity disk; the checksums of ext descriptors are linear, so parity contains valid-looking ones
  (`WithNeutral`); several builds show the same files (`Meaning`).
- **File systems never trust a number from the disk.** Everything ends in an `IOException`, a damaged part never hides the rest of a folder. ext replays its journal in memory, Btrfs checks
  every checksum and takes the other copy; the log of XFS and of NTFS is not replayed.

## Lost partitions, deleted files

- **`PartitionFinder`:** a signature is only a hint, a find only counts when its file system opens (`FileCheck.Score`). The quick search reads the usual places and goes on from every find; the thorough one reads everything, first
  the gaps, then the partitions that are there (a file system that was formatted over). A copy of a beginning (last sector of NTFS, sector 6 of FAT32, the superblocks of ext and XFS) leads back to it: `PatchedSource`
  lays it over the damaged one. Which of two boot sectors is the copy says the place of the table (`HasTable`).
- **Members of arrays** in partitions without a table join the memberships of their disk (`Membership.IsLost`) and survive a new examination. `UsualMembers` looks for them in every examination without metadata (md, LVM, and ZFS by
  its first two labels: `ZfsDetector.FindMember` knows by the checksum which of the two it is, and from `asize` where the member ends).
- **Deleted files never claim more than is known.** `FileCondition` comes from the bitmap of the file system as it is now; what was guessed is `Uncertain`. "Alles speichern" means `Volume.Present`, without deleted files.
- NTFS: deleting only clears a flag of the record, the folder is checked by its sequence number (+1 when it was deleted, too). The driver ntfs3 of Linux also takes the name out. FAT: the rest of a file are the next free
  clusters; Windows clears the upper half of the first cluster number on FAT32. ext: only older versions of inodes and folders in the journal help, and they are read as the file system of that time (`ExtTree.At`).
- **DiscUtils can run in circles on damaged records without reading anything,** so nobody can stop it. That is why NTFS, FAT and exFAT have their own readers. HFS+ and ReFS still go through it (and files that macOS packed with LZVN on HFS+ cannot be read).

## The deep search

- **One pass, two things:** files by their content (`FileKinds`) and records of old file systems (`…Remains`). Nothing is read again for the result: what lies at a place is known from the pass (`RemainsContext.FitsAt`), because
  a million single reads take hours on a hard disk.
- **A beginning is never enough.** Every reader follows the structure to the end and returns the exact length, checked against files of real programs to the last byte. `IsProven` false: only the head tells the length, so the inside is
  searched, too. `IsCut`: the structure breaks off.
- **How an old file system counted** (`GeometryFinder`): files with the same ending and length on both sides tell where it began and the size of its clusters; else folders that know their own number (FAT), else the file system that is
  there now. Without that, places are only `Uncertain`.
- `SearchSpace` counts differently from the source: `FoundContent.Start` is a place in the space, `DeletedFile.Start` and `Landmark.Place` are places on the source.
- A search is saved every five minutes, when it is stopped and when the disk goes (`DeepSearchStore`); `DeepSearchState` holds places only. The places of the space must stay what they were: another length, and the search begins anew.
- What it finds is a `Volume` with `IsFound` (`OpenedSource.ShowFound`).

## ZFS and APFS

- **ZFS:** every top-level vdev is an array of its own (that is how the disks are sorted); `RescueService.DisksOf` and `VolumeBuilder.AddPool` take all of a pool together. Every block is checked by its checksum, and only then
  believed; a label only knows its own vdev, the whole pool stands in its object "config" (`ZfsPool.Description`): a missing log is no missing data (`OpenedArray.IsLog`); outdated members (an older label) are computed like missing ones and tried last. Skein and BLAKE3 need the salt of the pool. Not known: dRAID, removed devices ("indirect"), encrypted datasets, Edon-R (read, not checked).
- **APFS:** a container has several volumes, each a `Volume` with an `Opener`. Not known: FileVault, the sealed system volume, reading a Fusion Drive. A lost container goes back into the table as one partition.
- **Snapshots** are folders with `FileEntry.IsAside`: left out when everything is saved.

## Encrypted volumes

- **`VolumeBuilder`** gives an encrypted volume `Problem = Encrypted` and its `Lock` (`Damaged` when the description is gone). `RescueService.UnlockAsync` → `OpenedSource.AddUnlocked`: everything opened with a key so far is put together
  anew (`VolumeBuilder.BuildInside`), because a Btrfs or a volume group may lie on several encrypted disks; volumes that stay the same keep their objects. The same key is tried on up to eight others.
- **BitLocker:** password, recovery key (`WrongGroup` finds a typing error: every group is a multiple of 11), .BEK file; a suspended one has its key open on the disk (`OpenWithoutKey`). The first sectors lie elsewhere and the three
  descriptions read as zeros (`Parts`). Windows 7 encrypts from the front (`_encryptedSize`); since Windows 8 a volume
  that is not finished is encrypted in chunks of 4 MiB, and its map (`ReadMap`, "FVE-EOW", worked out on paused volumes of Windows 11) tells which. Without the map it is refused. Not known: TPM, smart cards, the log of a chunk
  that was being encrypted when the computer crashed.
- **LUKS:** every slot is tried; Argon2 takes as long and as much memory as its header says (bounded). Version 2 is read from its second description when the first one is gone.
- **Lost ones** (`PartitionFinder.TryLocked`): LUKS does not say how long it is (`Volume.IsSizeGuessed`), so it cannot be entered into the table. A BitLocker whose beginning is overwritten is found by one of its
  descriptions (`BitLockerVolume.Beginning`), which takes the thorough search.

## A volume as a drive of the system

- Windows connects to another port than 445 only since 11 24H2 (build 26100), and only to `127.0.0.1` and `localhost`, not to other addresses of the loopback. It allows one user for each name of a computer: that is why both are tried.
- The password stands in the arguments of `net use` and `mount_smbfs` for a moment. It belongs to this one server, which only reads, and is worthless when it ends.
- Nothing changes on a volume that is open, so leases are given and never taken back; a client keeps files open for long, `CloseOldest` closes their contents meanwhile.
- The drive shows `Volume.Present`: deleted files would stand among the others without saying so. While one is mounted no other source opens (`RescueService.OpenAsync`).
- macOS answers with attributes of its own ("AAPL", streams "AFP_AfpInfo"): the server does not know them, and says so.

## Conventions

- Microsoft C# conventions, file-scoped namespaces, `_camelCase` fields, readable names, early returns.
- **Business layer = static classes**; the UI never touches the store, a disk or a file. Errors are `BusinessException(message, field)`.
- **Texts:** every text a person reads is a pair, German first: `T("Speichern", "Save")`, `F("{0} Platten", "{0} disks", n)`, `{mat:T …}` in AXAML. The recovery layer has no texts.
- **UI rules:** toolbar above lists, actions below left-aligned from positive to negative, delete with a gap; colours only from MatDesktop (`Mat.*`) and the accent `#15803D`; the labels are
  paper (`Labels/Paper.cs`). A state is never shown by its colour alone. Certainty is always said.
- Relational rules (SQLite): PascalCase, key `Id`, CreateDate/CreateUserId/UpdateDate/UpdateUserId/UpdateState.

## Versioning, branches, CI

- `main` = release, `dev` = nightly; `Directory.Build.props` holds major/minor. **Commits are authored by Matthias Schmoldt only – no co-author trailers, no "generated with" lines.**
- `.github/workflows/desktop.yml`: Windows (test, publish, self test), macOS on the Mac mini (pull requests on GitHub's), Linux (test, publish linux-x64, `package-linux.sh` → tar.gz, `smoke-linux.sh`), publish (update manifest, rolling releases). The update check of an
  installed app reads the releases anonymously: it only works while the repository is public.

## Never verified here

BitLocker of a real computer with its TPM (only volumes with passwords, recovery keys and key files on virtual disks), a mounted volume on a computer in daily use. A Fusion Drive (macOS makes none any more: the detector follows Apple's description), raw pictures and RAR, PST, MIDI and AAC files of real programs (the tests build them by hand). Real disks behind a controller or a dock (the raw device of macOS is checked with an attached image file on the Mac mini, 19.12.2026); the UAC start of the reader; "Sicher anschließen" (the diskpart script) on a real Windows; SMART of a real SATA disk, and any dock or SAS controller that is asked directly (read for real: the log of one NVMe SSD without rights, and the temperature page of one through SCSI pass-through, 20.12.2026); the password dialog and the serial numbers
of ioreg on a real Mac; writing a partition table to a real disk (virtual ones on Windows and macOS: 19.12.2026), and the UAC start of the writer.
