using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Win32;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Platform.Mac;
using ThixRescue.Core.Reading;

namespace ThixRescue.Core.Business;

/// <summary>
/// "Sicher anschließen": the system leaves newly connected disks alone, so it cannot write to a member of an array.
///   Windows: new disks come offline (the SAN policy OfflineAll) and no volume gets a drive letter by itself (automount off). Both are settings of the whole
///            computer, changed through diskpart with administrator rights; what was set before is kept and put back.
///   macOS:   ThixRescue refuses every new volume at the disk arbitration while it runs; nothing of the system is changed.
/// Disks that are connected already are not touched.
/// </summary>
public static class SafeAttachService
{
    /// <summary>The elevated part on Windows: "ThixRescue --safe-attach &lt;san policy&gt; &lt;automount 0|1&gt;".</summary>
    internal const string Argument = "--safe-attach";

    private const string PartitionManagerKey = @"SYSTEM\CurrentControlSet\Services\partmgr\Parameters";
    private const string MountManagerKey = @"SYSTEM\CurrentControlSet\Services\mountmgr";
    private const int OfflineAll = 3;

    private static MacMountGuard? _macGuard;

    /// <summary>How the system treats new disks: the SAN policy (1 online … 3 all offline, 4 internal offline) and whether volumes mount by themselves.</summary>
    internal sealed record State(int SanPolicy, bool Automount)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{SanPolicy};{(Automount ? 1 : 0)}");

        public static State Parse(string text) => text.Split(';') is [var policy, var automount] && int.TryParse(policy, CultureInfo.InvariantCulture, out var value) && value is >= 1 and <= 4
            ? new State(value, automount == "1") : new State(1, true);
    }

    /// <summary>Tests: the state of the system and the change instead of the real ones.</summary>
    internal static Func<State>? ReadForTests { get; set; }

    internal static Func<State, bool>? ApplyForTests { get; set; }

    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public static bool IsOn
    {
        get
        {
            if (ReadForTests is null && OperatingSystem.IsMacOS())
            {
                return _macGuard is not null;
            }

            return Read() is { SanPolicy: OfflineAll, Automount: false };
        }
    }

    /// <summary>Turns it on or off (Windows asks for administrator rights). Off puts back what was set before ThixRescue changed it.</summary>
    public static async Task SetAsync(bool isOn)
    {
        AccessPolicy.EnsureConfigurationEditable();
        if (ReadForTests is null && OperatingSystem.IsMacOS())
        {
            _macGuard?.Dispose();
            _macGuard = isOn ? MacMountGuard.Start() : null;
            return;
        }

        var before = Read();
        var target = isOn ? new State(OfflineAll, false) : State.Parse(SettingsService.Get().SafeAttachBefore ?? "");
        if (!await ApplyAsync(target))
        {
            throw new BusinessException(T("Ohne Administratorrechte lässt sich das nicht ändern.", "This cannot be changed without administrator rights."));
        }

        if (Read() != target)
        {
            throw new BusinessException(T("Windows hat die Einstellung nicht übernommen. Bitte keine Platten anstecken, die zu einem RAID gehören.",
                "Windows did not accept the setting. Please do not connect disks that belong to a RAID."));
        }

        SettingsService.RememberSafeAttach(isOn ? before.ToString() : null);
    }

    /// <summary>ThixRescue ends: macOS mounts new disks again (Windows keeps the setting until it is turned off).</summary>
    public static void Stop()
    {
        _macGuard?.Dispose();
        _macGuard = null;
    }

    /// <summary>The elevated part: changes the two settings with diskpart. Exit code 0: done.</summary>
    internal static int RunElevated(string policy, string automount)
    {
        var name = policy switch { "1" => "OnlineAll", "2" => "OfflineShared", "3" => "OfflineAll", "4" => "OfflineInternal", _ => null };
        if (name is null || automount is not ("0" or "1"))
        {
            return 2;
        }

        var script = Path.Combine(Path.GetTempPath(), $"thixrescue-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(script, $"san policy={name}\r\nautomount {(automount == "1" ? "enable" : "disable")}\r\nexit\r\n");
            return ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "diskpart.exe"), ["/s", script], TimeSpan.FromMinutes(1)).ExitCode == 0 ? 0 : 1;
        }
        finally
        {
            File.Delete(script);
        }
    }

    private static State Read()
    {
        if (ReadForTests is { } read)
        {
            return read();
        }

        return OperatingSystem.IsWindows() ? ReadWindows() : new State(1, true);
    }

    [SupportedOSPlatform("windows")]
    private static State ReadWindows()
    {
        using var partitionManager = Registry.LocalMachine.OpenSubKey(PartitionManagerKey);
        using var mountManager = Registry.LocalMachine.OpenSubKey(MountManagerKey);
        return new State(partitionManager?.GetValue("SanPolicy") is int policy ? policy : 1, mountManager?.GetValue("NoAutoMount") is not int automount || automount == 0);
    }

    private static async Task<bool> ApplyAsync(State target)
    {
        if (ApplyForTests is { } apply)
        {
            return apply(target);
        }

        var automount = target.Automount ? "1" : "0";
        var policy = target.SanPolicy.ToString(CultureInfo.InvariantCulture);
        if (DiskAccess.IsElevated)
        {
            return await Task.Run(() => RunElevated(policy, automount)) == 0;
        }

        try
        {
            using var process = DiskAccess.StartElevated("", Argument, policy, automount);
            if (process is null)
            {
                return false;
            }

            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            return false;
        }
    }
}
