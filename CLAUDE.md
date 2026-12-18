# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code: update it whenever architecture, interfaces or conventions change.

## What ThixRescue is

**Which disk belongs to which RAID** – and later a whole data recovery like ReclaiMe Pro – for Windows and macOS. The plan with its seven stages is
[docs/CONCEPT.md](docs/CONCEPT.md) (German); **built so far: stage 0 (scaffolding) and stage 1 (sorting disks into arrays)**. `mockup/` shows the pages of the later
stages with sample data (Retten, Sichern, Fälle, the parameter search); a page leaves the mockup when its stage is built.

Stack: **.NET 10**, C#, **Avalonia 11.3** with **MatDesktop** (toolkit of MatDesign, a copy), SQLite. The app follows MatDesign's rules DESK, TRAY and SETUP. The
scaffolding (setup, updates, autostart, tray, self test, snapshots, CI) comes from ThixFlash. UI in **German and English**, code and comments English. Not connected
to MatCloud yet (planned app id `rescue`).

## Safety – never break these

- **The elevated process can only read.** `ReaderHost` opens devices with `GENERIC_READ` / `FileAccess.Read`; `ReaderOperation` has no operation that writes. Never add
  one: writing a partition table (stage 4) gets a helper of its own. What the bytes mean is worked out in the app, without rights.
- **Nothing is ever saved onto a disk that is being rescued:** every file the app writes to a place the person chooses goes through `ArrayService.EnsureNoSource`.
- **Tests and agents never open a real disk, never run diskpart and never change the treatment of new disks:** `DiskService.ListForTests`, `DiskAccess.OpenForTests`,
  `SafeAttachService.ReadForTests` / `ApplyForTests`, `ProcessRunner.ForTests`.
- Input is damaged or hostile by nature: every length and offset is checked, a detector never throws for bad content, loops are bounded.
- mdadm, util-linux and ddrescue are GPL/LGPL: take knowledge of the formats, never code.

## Build / run / test

- `dotnet build ThixRescue.slnx` – expected: 0 warnings, 0 errors.
- `dotnet test tests/ThixRescue.Tests` (about a minute; groups may run side by side with `--no-build --filter`): `MetadataTests` (the detectors: made-up superblocks, mutated
  input, and the images of real arrays in `tests/fixtures/data`), `FixtureTests` (all real arrays in one pile), `RecoveryTests` (fingerprint, relations, levels, Unraid, partition tables, traces, defects), `ServiceTests`
  (examining one after the other, recognising disks, letters, assigning by hand, the pipe to the reader, SMART, labels), `UiTests`, `LanguageTests` (English without a German
  word), `PlatformTests`, `UpdateChannelTests`. `THIXRESCUE_SCREENSHOTS=<folder>` keeps the screenshots, `THIXRESCUE_TEST_SYSTEM_CULTURE=en-US` plays an English CI runner.
- **Fixtures:** `.github/workflows/fixtures.yml` (by hand) runs `tests/fixtures/build-fixtures.sh` on a Linux runner of GitHub (real mdadm, LVM, ZFS, Btrfs on loop devices) and
  uploads the images; `node tests/fixtures/pack.mjs <folder>` packs them into `tests/fixtures/data`. `FixtureTests` sorts all of them in one pile, with and without metadata. Never run that script on one of our servers: md devices are the host's kernel.
- Snapshots: `dotnet run --project src/ThixRescue -- --snapshot docs/images [--language en]` (SampleData, pinned clock). A new page: add it to `Snapshot.cs` and look at it.
- `ThixRescue.exe --self-test <report>` checks the published, trimmed program; CI runs it.
- `THIXRESCUE_DATA_DIR=<folder>` runs an instance of its own. Icons: `node tools/render-icon.mjs` (needs ../Matthix.Apps).
- MatDesktop (`src/ThixRescue/MatDesktop`) is a COPY from MatDesign: never edit it here (`UiTests.The_copy_of_MatDesktop_is_unchanged`).

## Map

```
src/ThixRescue.Core     (no UI)
  Models/               Disks (DiskDevice = connected now, DiskBus, HealthReport + Judge), KnownDisk (an examined disk; PartitionTable, ContentInfo, Trace, ArrayMember, FoundArray,
                        Certainty, EvidenceKind), Membership (what RAID metadata says: MetadataKind, RaidLevel, ParityLayout, MemberRole), AppSettings
  Recovery/             IBlockSource (BlockRange, MemorySource), DiskExaminer (one disk: about 60 MB read), PartitionReader (GPT + its copy, MBR + logical drives,
                        both sector sizes), ContentReader (file systems; TraceCollector = UUIDs in XFS/Btrfs metadata blocks), Fingerprint, RelationFinder, ArrayFinder
  Recovery/Metadata/    MetadataScanner and one detector per format
  Reading/              ReaderProtocol (frames), ReaderHost ("--disk-reader <pipe>", elevated, read-only), ReaderClient, DiskAccess (file, in process, or the elevated reader –
                        started once, one UAC question, until the app ends)
  Business/             static classes: DiskService (watcher, known disks, recognising, images, Assign), ExaminationService (16 disks at once), ArrayService (letters, manual
                        assignment, EnsureNoSource), SafeAttachService, SettingsService, AccessPolicy, SampleData, setup/update/autostart from the scaffolding
  Infrastructure/       Disks/ (WindowsDisks, WindowsHealth, MacDisks, DeviceSource, SystemDisks), RescueStore (SQLite rescue.db: Disk, ArrayLabel), …
  Platform/Mac/         MacMountGuard (refuses mounts through the disk arbitration)
src/ThixRescue          pages DisksPage, DiskPage, ArraysPage, ArrayPage, LabelsPage, SettingsPage, AboutPage; Labels/LabelSheet (PDF with Skia); Controls/Look, ExaminationPanel;
                        Texts = the words of every model value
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

Known gaps: the order of the disks without metadata (stage 3), a RAID 10 without metadata (it shows as its mirrored pairs unless a file system on it leaves traces), members whose data begins at different places and without metadata, two mirrored disks without metadata in a dock
that reports one serial number, a copy of a member as an image (it looks like one more disk), a stale signature of an old controller that hides a newer LVM, ZFS or Btrfs on the same
disk. Never checked against real data: real controllers (DDF and Intel RST only as mdadm writes them), dynamic disks, Storage Spaces, and the old controllers beyond one RAID 0 sample each.

## Conventions

- Microsoft C# conventions, file-scoped namespaces, `_camelCase` fields, readable names, early returns.
- **Business layer = static classes**; the UI never touches the store, a disk or a file. Errors are `BusinessException(message, field)`.
- **Texts:** every text a person reads is a pair, German first: `T("Speichern", "Save")`, `F("{0} Platten", "{0} disks", n)`, `{mat:T …}` in AXAML. The recovery layer has no texts.
- **UI rules:** toolbar above lists, actions below left-aligned from positive to negative, delete with a gap; colours only from MatDesktop (`Mat.*`) and the accent `#15803D`; the labels are
  paper (`Labels/Paper.cs`). A state is never shown by its colour alone. Certainty is always said.
- Relational rules (SQLite): PascalCase, key `Id`, CreateDate/CreateUserId/UpdateDate/UpdateUserId/UpdateState.

## Versioning, branches, CI

- `main` = release, `dev` = nightly; `Directory.Build.props` holds major/minor. **Commits are authored by Matthias Schmoldt only – no co-author trailers, no "generated with" lines.**
- `.github/workflows/desktop.yml`: Windows (test, publish, self test), macOS on the Mac mini (pull requests on GitHub's), publish (update manifest, rolling releases). The update check of an
  installed app reads the releases anonymously: it only works while the repository is public.

## Never verified here

Real disks behind a controller, a dock or under macOS; the UAC start of the reader; "Sicher anschließen" (the diskpart script) on a real Windows; the password dialog and the serial numbers
of ioreg on a real Mac.
