using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Business;

/// <summary>
/// Windows only (macOS: the app bundle, <see cref="MacAppBundle"/>). ThixRescue installs itself - like ThixTunnel, the
/// Matgate agent and the MatMon setup - without a separate installer tool.
/// The published ThixRescue.exe is the setup: started from anywhere else it copies itself to
/// %LocalAppData%\Programs\ThixRescue (per user, no administrator rights), creates the Start menu entry, the entry in
/// "Installierte Apps" and – as the install options say (InstallerOptions, SETUP-08) – the autostart, a desktop shortcut
/// and automatic updates. "--uninstall" removes every one of them.
/// User data (%LocalAppData%\ThixRescue: history, settings) stays unless the user explicitly deletes it while uninstalling.
/// </summary>
[SupportedOSPlatform("windows")]
public static class InstallService
{
    public const string UpdateArgument = InstallerOptions.UpdateArgument;
    public const string UninstallArgument = InstallerOptions.UninstallArgument;
    public const string QuietArgument = InstallerOptions.QuietArgument;
    public const string ExecutableName = "ThixRescue.exe";

    /// <summary>A running ThixRescue listens for this signal and ends itself cleanly.</summary>
    public const string ExitSignalName = "ThixRescue.Exit";

    /// <summary>The comment of the Start menu entry and the desktop shortcut (their tooltip).</summary>
    internal static string ShortcutDescription => T("Herausfinden, welche Platte zu welchem RAID gehört", "Find out which disk belongs to which RAID");

    private const string DefaultUninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ThixRescue";

    private static TestLocations? _testLocations;

    public static string ProgramFolder => _testLocations?.ProgramFolder ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppInfo.ProductName);

    public static string InstalledExecutable => Path.Combine(ProgramFolder, ExecutableName);

    public static string StartMenuShortcut => Path.Combine(
        _testLocations?.ShortcutFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.Programs), $"{AppInfo.ProductName}.lnk");

    public static string DesktopShortcut => Path.Combine(
        _testLocations?.DesktopFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{AppInfo.ProductName}.lnk");

    private static string UninstallKeyPath => _testLocations?.UninstallKeyPath ?? DefaultUninstallKeyPath;

    /// <summary>Installed means: the entry in "Installierte Apps" and the program file exist.</summary>
    public static bool IsInstalled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath);
            return key is not null && File.Exists(InstalledExecutable);
        }
    }

    public static string? InstalledVersion
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath);
            return key?.GetValue("DisplayVersion") as string;
        }
    }

    public static bool HasDesktopShortcut => File.Exists(DesktopShortcut);

    public static bool IsInstalledExecutable(string path) =>
        string.Equals(Path.GetFullPath(path), Path.GetFullPath(InstalledExecutable), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Installs or updates with the install options (SETUP-08): what <paramref name="choices"/> leaves open (null, or a value of
    /// null) an installed ThixRescue keeps as it is and a first install takes from installer.json.
    /// </summary>
    public static void Install(string sourceExecutable, InstallChoices? choices, Action<string> log)
    {
        var isUpdate = IsInstalled;
        var wanted = (choices ?? new InstallChoices()).Over(isUpdate ? InstallerOptions.Current() : InstallerOptions.Defaults);
        log(isUpdate ? F("Aktualisiere ThixRescue in {0}", "Updating ThixRescue in {0}", ProgramFolder) : F("Installiere ThixRescue nach {0}", "Installing ThixRescue to {0}", ProgramFolder));
        StopRunningInstances(log);

        Directory.CreateDirectory(ProgramFolder);
        if (!IsInstalledExecutable(sourceExecutable))
        {
            CopyWithRetry(sourceExecutable, InstalledExecutable);
            log(T("Programmdatei kopiert", "Program file copied"));
        }

        CreateShortcut(StartMenuShortcut, ShortcutDescription);
        log(T("Startmenü-Eintrag angelegt", "Start menu entry created"));

        // also an update writes them again: the autostart points at the installed file
        InstallerOptions.Apply(wanted, InstalledExecutable, log);

        WriteUninstallEntry();
        log(T("Eintrag unter „Installierte Apps“ geschrieben", "Entry in “Installed apps” written"));
        log(isUpdate ? T("Update abgeschlossen", "Update complete") : T("Installation abgeschlossen", "Installation complete"));
    }

    /// <summary>
    /// Removes program, shortcuts, autostart and the entry in "Installierte Apps"; the user data only on request.
    /// Returns true when the program folder could not be deleted yet because this process runs from it -
    /// then call <see cref="ScheduleProgramFolderRemoval"/> right before the process ends.
    /// </summary>
    public static bool Uninstall(bool deleteUserData, Action<string> log)
    {
        log(T("Entferne ThixRescue", "Removing ThixRescue"));
        StopRunningInstances(log);

        AutostartService.RemoveEntry();
        log(T("Autostart entfernt", "Autostart removed"));

        DeleteFile(StartMenuShortcut);
        DeleteFile(DesktopShortcut);
        log(T("Verknüpfungen entfernt", "Shortcuts removed"));
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, throwOnMissingSubKey: false);
        log(T("Eintrag unter „Installierte Apps“ entfernt", "Entry in “Installed apps” removed"));

        if (deleteUserData)
        {
            DeleteUserData();
            log(T("Einstellungen, gemerkte Platten und Protokolle gelöscht", "Settings, remembered disks and logs deleted"));
        }

        var runsFromProgramFolder = (Environment.ProcessPath ?? "").StartsWith(ProgramFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (runsFromProgramFolder)
        {
            log(T("Programmordner wird nach dem Schließen gelöscht", "The program folder is deleted after closing"));
            return true;
        }

        DeleteFolder(ProgramFolder);
        log(T("Programmordner gelöscht", "Program folder deleted"));
        return false;
    }

    /// <summary>Deletes the user data (settings, remembered disks, logs).</summary>
    internal static void DeleteUserData() => DeleteFolder(AppPaths.DataDirectory);

    /// <summary>The program folder cannot go while this exe runs from it: a short-lived cmd removes it afterwards.</summary>
    public static void ScheduleProgramFolderRemoval() =>
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"{ProgramFolder}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        });

    /// <summary>Starts the installed ThixRescue (after setup or update).</summary>
    public static void StartInstalled(string arguments = "") =>
        Process.Start(new ProcessStartInfo(InstalledExecutable, arguments) { UseShellExecute = false, WorkingDirectory = ProgramFolder });

    /// <summary>Redirects program folder, shortcuts and the uninstall entry for tests; null = the real places.</summary>
    public static void UseLocationsForTests(string? programFolder, string? shortcutFolder = null, string? uninstallKeyPath = null) =>
        _testLocations = programFolder is null ? null : new TestLocations(programFolder, shortcutFolder ?? programFolder, Path.Combine(shortcutFolder ?? programFolder, "Desktop"), uninstallKeyPath ?? @"Software\ThixRescueTests\Uninstall");

    /// <summary>Asks a running ThixRescue from the program folder to end, and ends it when it does not react in time.</summary>
    private static void StopRunningInstances(Action<string> log)
    {
        var running = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExecutableName))
            .Where(process => process.Id != Environment.ProcessId && RunsFrom(process, InstalledExecutable))
            .ToList();
        if (running.Count == 0)
        {
            return;
        }

        log(T("Beende das laufende ThixRescue", "Ending the running ThixRescue"));
        if (_testLocations is null && EventWaitHandle.TryOpenExisting(ExitSignalName, out var exitSignal))
        {
            exitSignal.Set();
            exitSignal.Dispose();
        }

        foreach (var process in running)
        {
            try
            {
                if (!process.WaitForExit(TimeSpan.FromSeconds(15)))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(TimeSpan.FromSeconds(10));
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone.
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private static bool RunsFrom(Process process, string executable)
    {
        try
        {
            return string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>The old program may need a moment to release its file after it ended.</summary>
    private static void CopyWithRetry(string source, string target)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(source, target, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(500);
            }
        }
    }

    /// <summary>The desktop shortcut on or off (install options).</summary>
    internal static void SetDesktopShortcut(bool wanted)
    {
        if (wanted)
        {
            CreateShortcut(DesktopShortcut, ShortcutDescription);
        }
        else
        {
            DeleteFile(DesktopShortcut);
        }
    }

    private static void CreateShortcut(string path, string description)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Platform.Windows.ShellLink.Write(path, InstalledExecutable, ProgramFolder, description, InstalledExecutable);
    }

    private static void WriteUninstallEntry()
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKeyPath);
        key.SetValue("DisplayName", AppInfo.ProductName);
        key.SetValue("DisplayVersion", AppInfo.Version);
        key.SetValue("Publisher", "Matthias Schmoldt");
        key.SetValue("DisplayIcon", InstalledExecutable + ",0");
        key.SetValue("InstallLocation", ProgramFolder);
        key.SetValue("UninstallString", $"\"{InstalledExecutable}\" {UninstallArgument}");
        key.SetValue("QuietUninstallString", $"\"{InstalledExecutable}\" {UninstallArgument} {QuietArgument}");
        key.SetValue("URLInfoAbout", $"https://github.com/{AppInfo.Repository}");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)(new FileInfo(InstalledExecutable).Length / 1024), RegistryValueKind.DWord);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
    }

    private static void DeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not delete {path}: {exception.Message}");
        }
    }

    private static void DeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not delete {path}: {exception.Message}");
        }
    }

    private sealed record TestLocations(string ProgramFolder, string ShortcutFolder, string DesktopFolder, string UninstallKeyPath);
}
