using System.Net;
using System.Security.Cryptography;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Sharing;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Business;

/// <summary>A volume that is shown by the system itself.</summary>
/// <param name="Path">Where: "R:\" or a folder of macOS.</param>
public sealed record MountedVolume(Volume Volume, string Path, string Share);

/// <summary>
/// Shows opened volumes in the Explorer or Finder, read-only, so that every program can read them. ThixRescue serves the files itself (<see cref="SmbServer"/>) and lets the system connect to it as
/// to a network drive. It lasts as long as the source is open.
/// </summary>
public static class MountService
{
    /// <summary>The first Windows that connects to a network drive at another port than the usual one, which belongs to Windows itself (11, version 24H2).</summary>
    private const int FirstBuild = 26100;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(40);
    private static readonly SemaphoreSlim Working = new(1, 1);
    private static SmbServer? _server;
    private static volatile IReadOnlyList<MountedVolume> _mounted = [];

    /// <summary>A volume was shown or taken away (any thread).</summary>
    public static event EventHandler? Changed;

    public static IReadOnlyList<MountedVolume> Mounted => _mounted;

    /// <summary>Whether this system can do it at all.</summary>
    public static bool IsSupported => SupportedForTests ?? (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() && Environment.OSVersion.Version.Build >= FirstBuild);

    internal static bool? SupportedForTests { get; set; }

    public static MountedVolume? Of(Volume? volume) => volume is null ? null : _mounted.FirstOrDefault(mounted => mounted.Volume == volume);

    public static bool CanMount(Volume? volume) => volume is { HasFiles: true };

    /// <summary>Shows a volume; returns where.</summary>
    public static async Task<MountedVolume> MountAsync(Volume volume)
    {
        AccessPolicy.EnsureReadingAllowed();
        if (!IsSupported)
        {
            throw new BusinessException(OperatingSystem.IsLinux() ? T("Unter Linux geht das noch nicht. Kopiere die Dateien mit „Speichern nach …“.", "This does not work on Linux yet. Copy the files with “Save to …”.")
                : T("Das geht erst ab Windows 11, Version 24H2. Kopiere die Dateien mit „Speichern nach …“.", "This needs Windows 11, version 24H2, or later. Copy the files with “Save to …”."));
        }

        if (RescueService.Current?.Volumes.Contains(volume) != true || !CanMount(volume))
        {
            throw new BusinessException(T("Dieses Laufwerk ist nicht mehr geöffnet.", "This volume is no longer open."));
        }

        await Working.WaitAsync();
        try
        {
            if (Of(volume) is { } already)
            {
                return already;
            }

            return await Task.Run(() =>
            {
                var tree = volume.IsFound ? volume.Files : volume.Present; // deleted files would stand among the others without saying so
                tree.List(tree.Root);
                var label = new[] { volume.Label, volume.Name, "ThixRescue" }.First(name => name.Length > 0);
                var share = ShareName(label);
                _server ??= Start();
                _server.Add(new SharedFolder(share, label, tree));
                try
                {
                    var mounted = new MountedVolume(volume, OperatingSystem.IsWindows() ? ConnectWindows(_server, share) : ConnectMac(_server, share), share);
                    _mounted = [.. _mounted, mounted];
                    return mounted;
                }
                catch
                {
                    _server.Remove(share);
                    throw;
                }
            });
        }
        catch (IOException exception)
        {
            throw new BusinessException(RescueService.ReasonOf(exception));
        }
        finally
        {
            Working.Release();
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    public static async Task UnmountAsync(MountedVolume mounted)
    {
        await Working.WaitAsync();
        try
        {
            await Task.Run(() => Disconnect(mounted));
        }
        finally
        {
            Working.Release();
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>
    /// The start of ThixRescue: what is left of a run that did not end by itself (a crash, a cut power line) goes. The system would go on waiting for a server that is no longer there.
    /// </summary>
    public static void CleanUp()
    {
        if (!Directory.Exists(Folder) || _mounted.Count > 0)
        {
            return;
        }

        try
        {
            foreach (var note in OperatingSystem.IsWindows() ? Directory.GetFiles(Folder, "*.txt") : [])
            {
                // the letter may belong to another drive by now
                var (letter, remote) = ($"{Path.GetFileNameWithoutExtension(note)}:", File.ReadAllText(note).Trim());
                if (letter.Length == 2 && remote.StartsWith(@"\\", StringComparison.Ordinal) && ProcessRunner.Run("net.exe", ["use", letter], Patience).Output.Contains(remote, StringComparison.OrdinalIgnoreCase))
                {
                    ProcessRunner.Run("net.exe", ["use", letter, "/delete", "/y"], Patience);
                }

                File.Delete(note);
            }

            foreach (var folder in OperatingSystem.IsWindows() ? [] : Directory.GetDirectories(Folder))
            {
                ProcessRunner.Run("/sbin/umount", ["-f", folder], Patience);
                Directory.Delete(folder); // only an empty one goes
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"What an earlier run had shown could not be taken away: {exception.Message}");
        }
    }

    /// <summary>On macOS the volumes appear in here, on Windows a note for every letter tells what it stands for.</summary>
    private static string Folder => Path.Combine(AppPaths.DataDirectory, "mounts");

    private static string NoteOf(string letter) => Path.Combine(Folder, $"{letter[0]}.txt");

    /// <summary>Takes everything away (another source is opened, ThixRescue ends).</summary>
    internal static void UnmountAll()
    {
        if (_mounted.Count == 0 && _server is null)
        {
            return;
        }

        Working.Wait();
        try
        {
            foreach (var mounted in _mounted)
            {
                Disconnect(mounted);
            }

            _server?.Dispose();
            _server = null;
        }
        finally
        {
            Working.Release();
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    private static SmbServer Start()
    {
        return new SmbServer(IPAddress.Loopback, "thixrescue", RandomNumberGenerator.GetString("abcdefghijkmnopqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789", 32));
    }

    private static string ConnectWindows(SmbServer server, string share)
    {
        var used = Environment.GetLogicalDrives().Select(drive => char.ToUpperInvariant(drive[0])).ToHashSet();
        var letter = "RSTUVWXYZQPONMLKJIHGFED".FirstOrDefault(candidate => !used.Contains(candidate));
        if (letter == default)
        {
            throw new BusinessException(T("Es ist kein Laufwerksbuchstabe mehr frei.", "No drive letter is free any more."));
        }

        // Windows allows one user for each name of a computer, and somebody may be connected to the first one already; other addresses of the loopback it does not reach
        ProcessResult result = null!;
        foreach (var host in new[] { "127.0.0.1", "localhost" })
        {
            result = ProcessRunner.Run("net.exe", ["use", $"{letter}:", $@"\\{host}\{share}", server.Password, $"/user:{server.User}", $"/tcpport:{server.Port}", "/persistent:no"], Patience);
            if (result.Succeeded)
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllText(NoteOf($"{letter}"), $@"\\{host}\{share}");
                return $@"{letter}:\";
            }
        }

        throw Failed(result);
    }

    private static string ConnectMac(SmbServer server, string share)
    {
        var folder = Path.Combine(Folder, share);
        Directory.CreateDirectory(folder);
        var result = ProcessRunner.Run("/sbin/mount_smbfs", ["-o", "rdonly", $"//{server.User}:{server.Password}@127.0.0.1:{server.Port}/{share}", folder], Patience);
        return result.Succeeded ? folder : throw Failed(result);
    }

    private static BusinessException Failed(ProcessResult result)
    {
        Log.Warning($"The volume could not be shown by the system: {result.Message}");
        return new BusinessException(F("Das System zeigt das Laufwerk nicht an ({0}).", "The system does not show the volume ({0}).", result.Message.ReplaceLineEndings(" ")));
    }

    private static void Disconnect(MountedVolume mounted)
    {
        // programs that still have files open lose them: that is what the person asked for
        var result = OperatingSystem.IsWindows() ? ProcessRunner.Run("net.exe", ["use", mounted.Path.TrimEnd('\\'), "/delete", "/y"], Patience) : ProcessRunner.Run("/sbin/umount", ["-f", mounted.Path], Patience);
        if (!result.Succeeded)
        {
            Log.Warning($"{mounted.Path} could not be taken away: {result.Message}");
        }
        else
        {
            Forget(mounted.Path);
        }

        _server?.Remove(mounted.Share);
        _mounted = [.. _mounted.Where(other => other != mounted)];
    }

    private static void Forget(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                File.Delete(NoteOf(path));
            }
            else
            {
                Directory.Delete(path); // only an empty one goes
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"{path} stays behind: {exception.Message}");
        }
    }

    /// <summary>A name both systems take in an address: letters and digits, and none twice.</summary>
    private static string ShareName(string label)
    {
        var clean = string.Concat(label.Normalize(System.Text.NormalizationForm.FormD).Where(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'));
        clean = clean.Length == 0 ? "Laufwerk" : clean[..Math.Min(clean.Length, 24)];
        return CopyJob.Unique(clean, name => _mounted.Any(mounted => mounted.Share.Equals(name.Replace(" ", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase))).Replace(" (", "-", StringComparison.Ordinal).Replace(")", "", StringComparison.Ordinal);
    }
}
