using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using Avalonia.Threading;
using ThixRescue.Core.Business;
using ThixRescue.Core.Imaging;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;

namespace ThixRescue;

/// <summary>
/// "ThixRescue.exe --self-test &lt;report file&gt;": the published program checks itself – everything trimming or single-file packaging could
/// break silently: JSON of settings and update manifest, SQLite and the known disks, the examination of image files that are the members of a RAID 5 and
/// finding the array from their contents, an image of a disk with a defect, a virtual disk (VHDX), an array with NTFS whose build is searched and whose files are saved without one of its disks, the labels as a PDF (Skia), Windows shortcuts (COM), the disks of this computer (only asking) and the windows of
/// the app. It runs in a fresh temporary data folder (Program sets it), never opens a real disk, writes a report and ends with exit code 0 (all passed)
/// or 1. CI runs it on every Windows build.
/// </summary>
internal static class SelfTest
{
    public const string Argument = "--self-test";

    public static async Task<int> RunAsync(string reportPath)
    {
        App.ApplyLanguage(MatDesktop.MatLanguage.German);
        var report = new StringBuilder($"ThixRescue {AppInfo.Version} self test, data folder {AppPaths.DataDirectory}{Environment.NewLine}");
        var failures = 0;
        ProcessRunner.ForTests = (_, _) => new ProcessResult(0, "", "");
        SafeAttachService.ReadForTests = () => new SafeAttachService.State(1, true);
        DiskService.ListForTests = () => [];

        async Task Check(string name, Func<Task<string>> check)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                var note = await check();
                report.AppendLine($"ok    {name} ({watch.ElapsedMilliseconds} ms){(note.Length > 0 ? " – " + note : "")}");
            }
            catch (Exception exception)
            {
                failures++;
                report.AppendLine($"FAIL  {name}: {exception}");
            }
        }

        await Check("settings (JSON)", () =>
        {
            SettingsService.Update(settings => settings with { NotifyWhenDone = false, Theme = ThemeChoice.Dark });
            SettingsStore.Reset();
            Ensure(SettingsService.Get() is { NotifyWhenDone: false, Theme: ThemeChoice.Dark }, "settings did not survive a save");
            return Task.FromResult("");
        });

        await Check("update manifest (JSON)", () =>
        {
            const string json = """{"version":"0.1.9-20261115","channel":"release","buildNumber":9,"setup":"ThixRescueSetup.exe","sha256":"AB","packages":{"win-x64":{"file":"ThixRescueSetup.exe","sha256":"AB"}}}""";
            var manifest = new HttpResponseMessage { Content = new StringContent(json, Encoding.UTF8, "application/json") }.Content
                .ReadFromJsonAsync<UpdateManifest>().GetAwaiter().GetResult();
            Ensure(manifest is { BuildNumber: 9 } && UpdateService.PackageFor(manifest, "win-x64")?.File == "ThixRescueSetup.exe", "manifest not read");
            return Task.FromResult("");
        });

        await Check("examination: three image files are a RAID 5", async () =>
        {
            var members = WriteRaid5(Path.Combine(AppPaths.DataDirectory, "self-test-disks"), null);
            foreach (var member in members)
            {
                DiskService.AddImage(member);
            }

            var result = await ExaminationService.RunAsync(DiskService.Connected);
            Ensure(result is { Examined.Count: 3, Failed.Count: 0 }, "not every image was examined");
            RescueStore.Close();
            DiskService.Reset();
            DiskService.Refresh();
            var array = ArrayService.List().Single();
            Ensure(array is { Level: RaidLevel.Raid5, Members.Count: 3, Letter: "A", Evidence: EvidenceKind.Parity }, $"found {array.Level} with {array.Members.Count} disks");
            var note = Texts.Evidence(array);
            foreach (var entry in DiskService.Entries())
            {
                DiskService.Forget(entry);
            }

            return note;
        });

        await Check("image: a disk with a defect, and a virtual disk", () =>
        {
            var folder = Path.Combine(AppPaths.DataDirectory, "self-test-image");
            Directory.CreateDirectory(folder);
            var disk = new DefectiveDisk();
            var path = Path.Combine(folder, "disk.img");
            var map = new RescueMap(disk.Length);
            using (var writer = new ImageWriter(path, map))
            {
                new ImagingEngine(disk, writer, map, () => false, _ => { }).Run(1, CancellationToken.None);
            }

            Ensure(map.Count(AreaState.Bad) == 512 && RescueMap.Load(RescueMap.PathFor(path), disk.Length) is { IsComplete: true }, $"{map.Count(AreaState.Bad)} bytes unreadable");
            var virtualPath = Path.Combine(folder, "machine.vhdx");
            using (var created = DiscUtils.Vhdx.Disk.InitializeDynamic(File.Create(virtualPath), DiscUtils.Streams.Ownership.Dispose, 64 * 1024 * 1024))
            {
                created.Content.Position = 1_000_000;
                created.Content.Write("ThixRescue"u8);
            }

            using var source = (IDisposable)ImageSources.Open(virtualPath);
            Ensure(Encoding.ASCII.GetString(((Core.Recovery.IBlockSource)source).Read(1_000_000, 10)) == "ThixRescue", "VHDX not read");
            return Task.FromResult("1 bad sector");
        });

        await Check("array: the build is searched, opened without a disk, the files are saved", async () =>
        {
            foreach (var member in WriteRaid5(Path.Combine(AppPaths.DataDirectory, "self-test-array"), WriteNtfs()))
            {
                DiskService.AddImage(member);
            }

            await ExaminationService.RunAsync(DiskService.Connected);
            foreach (var disk in DiskService.Known)
            {
                DiskService.Assign(disk.Id, "X", null);
            }

            var found = await LayoutService.SearchAsync("X", null, CancellationToken.None);
            Ensure(found.Count > 0 && found[0] is { IsReadable: true, Build: { Level: RaidLevel.Raid5, MdLayout: 2, ChunkSize: 65536 } }, found.Count == 0 ? "no build found" : $"found {Texts.Build(found[0].Build)}");
            LayoutService.Save("X", found[0].Build with { Disks = [null, .. found[0].Build.Disks.Skip(1)] });
            var opened = await RescueService.OpenAsync(RescueService.Sources().Single(source => source.Key == "X"));
            var target = Path.Combine(AppPaths.DataDirectory, "self-test-saved");
            Directory.CreateDirectory(target);
            var finished = new TaskCompletionSource<CopyOutcome>();
            RescueService.Finished += (_, outcome) => finished.TrySetResult(outcome);
            RescueService.Save(opened.Volumes.Single(volume => volume.HasFiles), [], target);
            var outcome = await finished.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Ensure(outcome is { Saved: 3, Damaged: 0, Failed: 0, Problem: null } && File.ReadAllText(Path.Combine(target, "Test", "Größe.txt")).StartsWith("Zeile 0\n", StringComparison.Ordinal), $"{outcome.Saved} saved, {outcome.Problem}");
            var packed = new ZstdSharp.Compressor().Wrap(Encoding.ASCII.GetBytes(new string('x', 5000))).ToArray();
            Ensure(Core.FileSystems.Compression.Zstd(packed, 5000).All(value => value == 'x'), "zstd not unpacked");
            RescueService.Close(TimeSpan.Zero);
            foreach (var entry in DiskService.Entries())
            {
                DiskService.Forget(entry);
            }

            return Texts.Build(found[0].Build);
        });

        await Check("a lost partition is found and entered, a deleted file comes back", async () =>
        {
            // 66 MB without a table; the file system begins at 1 MiB, one of its files is deleted
            var disk = new byte[66 * 1024 * 1024];
            var files = WriteNtfs();
            FreeRecord(files, "archiv.zip");
            files.CopyTo(disk, 1 << 20);
            var path = Path.Combine(AppPaths.DataDirectory, "self-test-lost.img");
            await File.WriteAllBytesAsync(path, disk);
            DiskService.AddImage(path);
            await ExaminationService.RunAsync(DiskService.Connected);
            var opened = await RescueService.OpenAsync(RescueService.Sources().Single());
            var found = await SearchService.SearchPartitionsAsync(isThorough: false);
            Ensure(found.Found == 1 && opened.Volumes.Single() is { IsLost: true, Label: "Test", Start: 1 << 20 }, $"{found.Found} partitions found");
            var deleted = await SearchService.SearchDeletedAsync(opened.Volumes[0]);
            Ensure(deleted.Found == 1 && opened.Volumes[0].DeletedFiles![0] is { Name: "archiv.zip", Size: > 3_000_000 }, $"{deleted.Found} deleted files found");
            var entries = opened.Volumes.Select(volume => new Core.Recovery.TableEntry(volume.Start, volume.Size, volume.Kind, volume.Label)).ToList();
            RescueService.Close(TimeSpan.Zero);

            // the writer with its pipe, on the disk in memory
            var device = new DiskDevice { Id = "memory", Size = disk.Length };
            var name = OperatingSystem.IsWindows() ? $"thixrescue-{Guid.NewGuid():N}" : Path.Combine("/tmp", $"thixrescue-{Guid.NewGuid():N}");
            await using var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.InOut, 1, System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
            var host = Task.Run(() =>
            {
                using var client = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
                client.Connect(5000);
                Core.Reading.TableWriterHost.Serve(client, () => [device], _ => new TableInMemory(disk));
            });
            await server.WaitForConnectionAsync();
            var saved = 0;
            var answer = Core.Reading.TableWriterHost.Ask(server, new Core.Reading.TableRequest(device.Id, device.Size, "", entries, []), areas => saved = areas.Count);
            await host;
            var table = Core.Recovery.PartitionReader.Read(new Core.Recovery.MemorySource(disk));
            Ensure(answer.IsDone && saved > 0 && table.Partitions.Single().Start == 1 << 20, $"not written: {answer.Problem} {answer.Error}");
            foreach (var entry in DiskService.Entries())
            {
                DiskService.Forget(entry);
            }

            return $"{table.Style}, {saved} areas";
        });

        await Check("a deep search gives names and contents back, and is kept", async () =>
        {
            // nothing opens this file system any more: its beginning and the copy of it are gone
            var files = WriteNtfs();
            files.AsSpan(0, 8192).Clear();
            files.AsSpan(files.Length - 8192).Clear();
            var path = Path.Combine(AppPaths.DataDirectory, "self-test-formatted.img");
            await File.WriteAllBytesAsync(path, files);
            DiskService.AddImage(path);
            await ExaminationService.RunAsync(DiskService.Connected);
            var opened = await RescueService.OpenAsync(RescueService.Sources().Single());
            var place = SearchService.DeepPlaces(opened)[^1];
            var outcome = await SearchService.SearchDeepAsync(place, isOnlyFree: false, isGoingOn: false);
            var found = outcome.Volume?.DeletedFiles ?? [];
            var archive = found.SingleOrDefault(file => file.Name == "archiv.zip");
            Ensure(archive is { Size: > 3_000_000, Condition: Core.FileSystems.FileCondition.Deleted } && found.Any(file => file.Name == "Größe.txt"), $"{outcome.Found} files found, {outcome.Named} with names");
            await using (var content = outcome.Volume!.Files.Open(archive!))
            {
                using var zip = new System.IO.Compression.ZipArchive(content);
                Ensure(zip.Entries.Single().Length == 3_000_000, "the archive is not whole");
            }

            Ensure(SearchService.Earlier(opened, place, isOnlyFree: false) is { Fraction: 1 }, "the search was not kept");
            RescueService.Close(TimeSpan.Zero);
            foreach (var entry in DiskService.Entries())
            {
                DiskService.Forget(entry);
            }

            return $"{outcome.Found} files, {outcome.Named} with names";
        });

        await Check("keys of encrypted volumes, and a volume as a network drive", async () =>
        {
            // the example of RFC 9106, 5.3
            var key = Core.Encryption.Argon2.Derive(Filled(1, 32), Filled(2, 16), 2, 3, 32, 4, 32, Filled(3, 8), Filled(4, 12));
            Ensure(Convert.ToHexStringLower(key) == "0d640df58d78766c08c037a34a8b53c9d01ef0452d75b65eb52520e96b01e659", "Argon2 gives another key");

            // "SMB 2.1?" – "yes"
            using var server = new Core.Sharing.SmbServer(System.Net.IPAddress.Loopback, "thixrescue", "test");
            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(System.Net.IPAddress.Loopback, server.Port);
            byte[] head = [0xFE, (byte)'S', (byte)'M', (byte)'B', 64, .. new byte[59]], body = [36, 0, 1, 0, .. new byte[32], 0x10, 0x02];
            await client.GetStream().WriteAsync((byte[])[0, 0, 0, (byte)(head.Length + body.Length), .. head, .. body]);
            var answer = new byte[4 + 64 + 6];
            await client.GetStream().ReadExactlyAsync(answer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Ensure(answer[4] == 0xFE && answer[72] == 0x10 && answer[73] == 0x02, "the server does not answer");
            return "";

            static byte[] Filled(byte value, int count) => [.. Enumerable.Repeat(value, count)];
        });

        await Check("known disks (SQLite), arrays and labels (PDF)", () =>
        {
            SampleData.Create();
            DiskService.ListForTests = () => SampleData.Connected;
            DiskService.Refresh();
            var arrays = ArrayService.List();
            Ensure(DiskService.Known.Count == 14 && arrays.Count == 4, $"{DiskService.Known.Count} disks, {arrays.Count} arrays");
            using var pdf = new MemoryStream();
            Labels.LabelSheet.Write(Labels.LabelSheet.For(), pdf);
            Ensure(pdf.Length > 1000 && Encoding.ASCII.GetString(pdf.ToArray(), 0, 5) == "%PDF-", "no PDF written");
            using var report = new MemoryStream();
            using var pages = Reports.ReportSheet.Create(ReportService.Create());
            pages.Write(report, Reports.ReportSheet.Title);
            Ensure(pages.Count > 1 && ReportService.Create().Runs.Count == 2 && Encoding.ASCII.GetString(report.ToArray(), 0, 5) == "%PDF-", "no report written");
            return Task.FromResult(string.Join(", ", arrays.Select(array => $"{array.Letter} {Texts.Level(array)}")));
        });

        await Check("install options (installer.json, arguments)", () =>
        {
            Ensure(InstallerOptions.Config is { Autostart: not null, DesktopShortcut: not null, AutomaticUpdates: not null, MinimizeToTray: not null }, "installer.json not read");
            var request = InstallerOptions.Parse([InstallerOptions.QuietArgument, "--autostart=no", "--desktop-shortcut=yes"]);
            Ensure(request is { Action: SetupAction.Install, Choices: { Autostart: false, DesktopShortcut: true } }, "arguments not read");
            return Task.FromResult("");
        });

        if (OperatingSystem.IsWindows())
        {
            await Check("shortcut (COM)", () =>
            {
                var link = Path.Combine(AppPaths.DataDirectory, "ThixRescue.lnk");
                Core.Platform.Windows.ShellLink.Write(link, App.ExecutablePath, AppPaths.DataDirectory, "Selbsttest", App.ExecutablePath);
                Ensure(File.Exists(link) && new FileInfo(link).Length > 0, "no .lnk written");
                return Task.FromResult("");
            });

            await Check("disks of this computer (only asking)", () =>
            {
                var disks = SystemDisks.List();
                Ensure(disks.Count > 0 && disks.Any(disk => disk.IsSystem), "no system disk found");
                var told = disks.Select(disk => SystemDisks.ReadHealth(disk.Id)).Where(health => !health.IsSilent).ToList();
                return Task.FromResult($"{disks.Count} disks, {disks.Count(disk => disk.Serial.Length > 0)} with a serial number, {told.Count} with SMART ({string.Join(", ", told.Select(health => $"{health.Values.Count} values"))})");
            });
        }

        await Check("windows and bindings", async () =>
        {
            Core.Reading.SmartAccess.DeclineForTests = () => true; // the window never starts the real process that asks the disks in the self test
            var window = new MainWindow();
            window.ShowFromTray();
            await Settle();
            Ensure(window.DisksPage.Table.Items.OfType<DiskEntry>().Count() == 14, "disks not listed");
            window.ShowArrays();
            await Settle();
            Ensure(window.ArraysPage.List.ItemCount == 4, "arrays not listed");
            window.ShowArray("A");
            await Settle();
            window.ShowLabels();
            await Settle();
            window.ShowArray(SampleFiles.OpenArray, showBuild: true);
            ((Pages.ArrayPage)window.CurrentPage!).Build.ShowSuggestions(SampleFiles.Suggestions());
            await Settle();
            RescueService.ShowSample(SampleFiles.Opened());
            window.ShowRescue();
            await Settle();
            Ensure(window.RescuePage.Table.Items.Count == 6, "files not listed");
            RescueService.ShowSample(null);
            window.ShowImages();
            await Settle();
            Ensure(window.ImagesPage.Table.Items.Count == 2, "images not listed");
            window.ShowReport();
            await Settle();
            Ensure(window.CurrentPage is Pages.ReportPage { PageCount: > 1 }, "report not drawn");
            window.ShowImages(SampleData.Connected[0].Id);
            await Settle();
            window.ShowDisk(DiskService.Known[0].Id);
            ((Pages.DiskPage)window.CurrentPage!).ShowSmart();
            await Settle();
            Ensure(((Pages.DiskPage)window.CurrentPage!).Smart.Table.Items.Count > 10, "SMART values not listed");
            window.ShowSettings();
            await Settle();
            window.ShowAbout();
            await Settle();
            if (OperatingSystem.IsWindows())
            {
                var setup = Setup.ThixRescueSetup.Create(isUninstall: false, InstallService.IsInstalled, InstallService.InstalledVersion, InstallService.ProgramFolder, _ => Task.CompletedTask);
                setup.Show();
                await Settle();
                setup.Close();
            }

            ProblemReports.WriteHang(TimeSpan.FromSeconds(9), withDump: false);
            Dialogs.ProblemReportDialog.ShowUnseen()?.Close();
            window.IsExiting = true;
            window.Close();
            return "";
        });

        report.AppendLine(failures == 0 ? "PASSED" : $"FAILED ({failures})");
        await File.WriteAllTextAsync(reportPath, report.ToString(), Encoding.UTF8);

        // The temporary data folder goes again (unless the report was written into it).
        DiskService.ListForTests = null;
        DiskImage.ExistsForTests = null;
        RescueStore.Close();
        if (!Path.GetFullPath(reportPath).StartsWith(Path.GetFullPath(AppPaths.DataDirectory), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Directory.Delete(AppPaths.DataDirectory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return failures == 0 ? 0 : 1;
    }

    /// <summary>8 MB of which one sector cannot be read.</summary>
    private sealed class DefectiveDisk : Core.Recovery.IBlockSource
    {
        public long Length => 8 * 1024 * 1024;

        public int SectorSize => 512;

        public byte[] Read(long offset, int count)
        {
            const long bad = 3 * 1024 * 1024 + 512;
            if (offset < bad + 512 && offset + count > bad)
            {
                throw new IOException("CRC error");
            }

            var data = new byte[count];
            data.AsSpan().Fill(7);
            return data;
        }
    }

    /// <summary>A disk in memory whose table is written.</summary>
    private sealed class TableInMemory(byte[] data) : Core.Reading.ITableDisk
    {
        public long Length => data.Length;

        public int SectorSize => 512;

        public byte[] Read(long offset, int count) => data.AsSpan((int)offset, (int)Math.Min(count, data.Length - offset)).ToArray();

        public void Write(long offset, byte[] content) => content.CopyTo(data, offset);

        public void Finish()
        {
        }

        public void Dispose()
        {
        }
    }

    /// <summary>64 MB with an NTFS that holds a text, an archive and the empty system file every NTFS gets.</summary>
    private static byte[] WriteNtfs()
    {
        var content = new byte[64 * 1024 * 1024];
        using var stream = new MemoryStream(content);
        using var files = DiscUtils.Ntfs.NtfsFileSystem.Format(stream, "Test", DiscUtils.Geometry.FromCapacity(content.Length), 0, content.Length / 512);
        using (var text = files.OpenFile("Größe.txt", FileMode.Create, FileAccess.Write))
        {
            text.Write(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 60_000).Select(line => $"Zeile {line}\n"))));
        }

        using (var packed = files.OpenFile("archiv.zip", FileMode.Create, FileAccess.Write))
        {
            using var buffer = new MemoryStream();
            using (var archive = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                using var entry = archive.CreateEntry("inhalt.bin", System.IO.Compression.CompressionLevel.NoCompression).Open();
                var data = new byte[3_000_000];
                new Random(6).NextBytes(data);
                entry.Write(data);
            }

            packed.Write(buffer.ToArray());
        }

        return content;
    }

    /// <summary>Deletes a file as NTFS does: its record is marked as free, everything in it stays.</summary>
    private static void FreeRecord(byte[] files, string name)
    {
        for (var at = 0; at < files.Length; at += 1024)
        {
            var record = files.AsSpan(at, 1024);
            if (record.StartsWith("FILE"u8) && record.IndexOf(Encoding.Unicode.GetBytes(name)) > 0)
            {
                record[22] &= 0xFE;
            }
        }
    }

    /// <summary>Three files of 32 MB: two disks of data (given, or at random) and their parity, which wanders every 64 KB.</summary>
    private static List<string> WriteRaid5(string folder, byte[]? content)
    {
        const int chunk = 65536;
        const int chunks = 512;
        Directory.CreateDirectory(folder);
        var random = new Random(5);
        var disks = Enumerable.Range(0, 3).Select(_ => new byte[chunk * chunks]).ToArray();
        for (var stripe = 0; stripe < chunks; stripe++)
        {
            var parity = 2 - stripe % 3;
            for (var disk = 0; disk < 3; disk++)
            {
                var target = disks[disk].AsSpan(stripe * chunk, chunk);
                if (disk == parity)
                {
                    continue;
                }

                if (content is null)
                {
                    random.NextBytes(target);
                }
                else
                {
                    content.AsSpan((stripe * 2 + (disk - parity + 2) % 3) * chunk, chunk).CopyTo(target);
                }
            }

            for (var index = stripe * chunk; index < (stripe + 1) * chunk; index++)
            {
                disks[parity][index] = (byte)(disks[(parity + 1) % 3][index] ^ disks[(parity + 2) % 3][index]);
            }
        }

        return [.. disks.Select((disk, index) =>
        {
            var path = Path.Combine(folder, $"member{index + 1}.img");
            File.WriteAllBytes(path, disk);
            return path;
        })];
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static async Task Settle()
    {
        for (var round = 0; round < 10; round++)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await Task.Delay(30);
        }
    }
}
