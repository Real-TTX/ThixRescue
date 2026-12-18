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
/// finding the array from their contents, an image of a disk with a defect, a virtual disk (VHDX), the labels as a PDF (Skia), Windows shortcuts (COM), the disks of this computer (only asking) and the windows of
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
            var members = WriteRaid5(Path.Combine(AppPaths.DataDirectory, "self-test-disks"));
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
                var told = disks.Count(disk => SystemDisks.ReadHealth(disk.Id).Verdict != DiskHealth.Unknown);
                return Task.FromResult($"{disks.Count} disks, {disks.Count(disk => disk.Serial.Length > 0)} with a serial number, {told} with SMART values");
            });
        }

        await Check("windows and bindings", async () =>
        {
            var window = new MainWindow();
            window.ShowFromTray();
            await Settle();
            Ensure(window.DisksPage.Table.Items.Count == 14, "disks not listed");
            window.ShowArrays();
            await Settle();
            Ensure(window.ArraysPage.List.ItemCount == 4, "arrays not listed");
            window.ShowArray("A");
            await Settle();
            window.ShowLabels();
            await Settle();
            window.ShowImages();
            await Settle();
            Ensure(window.ImagesPage.Table.Items.Count == 2, "images not listed");
            window.ShowImages(SampleData.Connected[0].Id);
            await Settle();
            window.ShowDisk(DiskService.Known[0].Id);
            await Settle();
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

    /// <summary>Three files of 32 MB: two disks of data and their parity, which wanders every 64 KB.</summary>
    private static List<string> WriteRaid5(string folder)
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
                if (disk != parity)
                {
                    random.NextBytes(disks[disk].AsSpan(stripe * chunk, chunk));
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
