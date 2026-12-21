using System.Globalization;
using System.Text;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;
using ThixRescue.Core.Reading;

namespace ThixRescue.Core.Business;

/// <summary>
/// The write protection of Windows for single disks: "offline" and "read-only" of its Disk Management. "Sicher anschließen" gives it every disk that comes; here the person takes it away from a disk
/// that is rescued (to use it again, or to erase it with ThixShred) or gives it to one that came before. Windows keeps it in its registry: not a byte is written to the disk. Needs administrator rights:
/// "ThixRescue --disk-guard &lt;0|1&gt; &lt;id&gt; &lt;size&gt; &lt;serial in hex&gt; …" makes the change and ends.
/// </summary>
public static class GuardService
{
    internal const string Argument = "--disk-guard";

    /// <summary>Tests and the snapshots: the change instead of the real one (the disk, held back or not → done).</summary>
    internal static Func<DiskDevice, bool, bool>? SetForTests { get; set; }

    /// <summary>Only Windows has such a protection; macOS knows "Sicher anschließen" while ThixRescue runs, nothing for single disks.</summary>
    public static bool IsSupported => SetForTests is not null || OperatingSystem.IsWindows();

    /// <summary>Holds these disks back, or lets them go; Windows asks for administrator rights once.</summary>
    public static async Task SetAsync(IReadOnlyCollection<DiskDevice> devices, bool isHeldBack)
    {
        AccessPolicy.EnsureConfigurationEditable();
        if (ExaminationService.IsBusy || ImagingService.IsBusy || SearchService.IsBusy || RescueService.IsBusy || TableService.IsBusy)
        {
            throw new BusinessException(T("Bitte zuerst warten, bis alle Platten in Ruhe sind.", "Please wait until all disks are at rest."));
        }

        var meant = devices.Where(device => device is { IsFile: false, IsSystem: false } && device.IsHeldBack != isHeldBack).ToList();
        if (meant.Count == 0)
        {
            return;
        }

        if (!await ApplyAsync(meant, isHeldBack))
        {
            throw new BusinessException(T("Ohne Administratorrechte lässt sich das nicht ändern.", "This cannot be changed without administrator rights."));
        }

        await Task.Run(DiskService.Refresh);
        var failed = meant.Where(device => DiskService.Connected.FirstOrDefault(now => now.Id == device.Id && now.Serial == device.Serial && now.Size == device.Size) is not { } now || now.IsHeldBack != isHeldBack).ToList();
        if (failed.Count > 0)
        {
            throw new BusinessException(F("Windows hat es bei {0} nicht geändert: {1}", "Windows did not change it for {0}: {1}", Count(failed.Count), string.Join(", ", failed.Select(device => device.Model))));
        }
    }

    /// <summary>The elevated part: each disk is checked by its size and serial number before it is changed. Exit code: how many were not changed (2 for nonsense).</summary>
    internal static int RunElevated(IReadOnlyList<string> arguments)
    {
        if (arguments.Count < 4 || arguments[0] is not ("0" or "1") || (arguments.Count - 1) % 3 != 0 || !OperatingSystem.IsWindows())
        {
            return 2;
        }

        var failed = 0;
        for (var index = 1; index + 2 < arguments.Count; index += 3)
        {
            var serial = "";
            var isKnown = long.TryParse(arguments[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var size) && TryUnhex(arguments[index + 2], out serial);
            failed += isKnown && WindowsDisks.SetHeldBack(arguments[index], size, serial, arguments[0] == "1") ? 0 : 1;
        }

        return failed;
    }

    private static async Task<bool> ApplyAsync(IReadOnlyList<DiskDevice> devices, bool isHeldBack)
    {
        if (SetForTests is { } set)
        {
            devices.ToList().ForEach(device => set(device, isHeldBack));
            return true;
        }

        string[] arguments = [isHeldBack ? "1" : "0", .. devices.SelectMany(device => new[] { device.Id, device.Size.ToString(CultureInfo.InvariantCulture), Convert.ToHexString(Encoding.UTF8.GetBytes(device.Serial)) })];
        if (DiskAccess.IsElevated)
        {
            await Task.Run(() => RunElevated(arguments));
            return true;
        }

        try
        {
            using var process = DiskAccess.StartElevated("", [Argument, .. arguments]);
            if (process is null)
            {
                return false;
            }

            await process.WaitForExitAsync();
            return true; // what was not changed, the list tells
        }
        catch (System.ComponentModel.Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            return false;
        }
    }

    private static bool TryUnhex(string text, out string value)
    {
        try
        {
            value = Encoding.UTF8.GetString(Convert.FromHexString(text));
            return true;
        }
        catch (FormatException)
        {
            value = "";
            return false;
        }
    }

    private static string Count(int count) => count == 1 ? T("einer Platte", "one disk") : F("{0} Platten", "{0} disks", count);
}
