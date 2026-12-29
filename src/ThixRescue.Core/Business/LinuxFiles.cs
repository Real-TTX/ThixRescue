// LinuxFiles 1 – a copy from MatLauncher tools/linux/LinuxFiles.cs (docs/LINUX.md); the same in every app, only the namespace differs
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;

namespace ThixRescue.Core.Business;

/// <summary>
/// Linux: temporary files of one user, and files handed to other programs. A program from the Snap Store – Ubuntu's Firefox and Thunderbird are – sees neither the folder for
/// temporary files nor a hidden folder of the home: it gets a copy in its own folder.
/// </summary>
internal static class LinuxFiles
{
    private const UnixFileMode UserOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static readonly string[] Browsers = ["firefox", "chrom", "brave", "edge", "opera", "vivaldi", "epiphany", "falkon", "librewolf"];

    private static readonly Dictionary<string, string> Substitutes = [];

    /// <summary>The desktop entries of the programs from the Snap Store (tests: a folder of theirs).</summary>
    internal static string SnapEntries { get; set; } = "/var/lib/snapd/desktop/applications";

    /// <summary>The programs from the Snap Store themselves (tests: a folder of theirs).</summary>
    internal static string Snaps { get; set; } = "/snap";

    /// <summary>The home folder (tests: a folder of theirs).</summary>
    internal static string Home { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // ---------------------------------------------------------------- temporary files

    /// <summary>
    /// The folder <paramref name="name"/> for temporary files. Windows and macOS have one per user, /tmp of Linux belongs to everybody: a folder that one user made there is closed to
    /// the next one, and everybody can read what lies in it. So it carries the name of the user on Linux, and only they may enter it.
    /// </summary>
    public static string TemporaryFolder(string name)
    {
        if (!OperatingSystem.IsLinux())
        {
            return Path.Combine(Path.GetTempPath(), name);
        }

        var folder = Path.Combine(Path.GetTempPath(), $"{name}-{Environment.UserName}");
        try
        {
            Directory.CreateDirectory(folder, UserOnly);
            if (new DirectoryInfo(folder).LinkTarget is null)
            {
                File.SetUnixFileMode(folder, UserOnly); // the folder of somebody else refuses it
                return folder;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // not ours: one that nobody knows, the same until the program ends
        }

        lock (Substitutes)
        {
            if (!Substitutes.TryGetValue(name, out var substitute) || !Directory.Exists(substitute))
            {
                Substitutes[name] = substitute = Directory.CreateTempSubdirectory(name + "-").FullName;
            }

            return substitute;
        }
    }

    // ---------------------------------------------------------------- other programs

    /// <summary>
    /// Opens a file, a folder or an address with the program the desktop has for it. For a file of the app's own that a snap would not see, the desktop is asked first which program that
    /// is; this takes a moment and does not hold the caller up.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static void Open(string pathOrAddress)
    {
        if (IsOutOfSight(pathOrAddress))
        {
            _ = Task.Run(() => Start("xdg-open", ForProgram(pathOrAddress, ProgramFor(Ask("filetype", pathOrAddress)))));
        }
        else
        {
            Start("xdg-open", pathOrAddress);
        }
    }

    /// <summary>
    /// Opens a prepared mail as a new one in the mail program of the desktop; not for the UI thread. <paramref name="eml"/> is the whole mail with <c>X-Unsent</c>: Thunderbird takes it, but
    /// drops a file that a mailto address names. The others are told what is in it (xdg-email; checked with Evolution and KMail): Evolution shows nothing for such a file. False: there is
    /// no mail program that takes a file.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static bool OpenMail(string eml, string attachment, IEnumerable<string> to, IEnumerable<string> cc, string subject, string text)
    {
        var program = ProgramFor("x-scheme-handler/mailto");
        if (program.Length == 0 || Browsers.Any(name => program.Contains(name, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (IsThunderbird(program))
        {
            // another program may be the one for .eml files: Thunderbird is then started by its entry
            var file = ForProgram(eml, program);
            return (!IsThunderbird(ProgramFor("message/rfc822")) && EntryOf(program) is { } entry && TryStart("gio", "launch", entry, file)) || TryStart("xdg-open", file);
        }

        return TryStart("xdg-email", ["--utf8", .. cc.SelectMany(address => new[] { "--cc", address }), "--subject", subject, "--body", text, "--attach", ForProgram(attachment, program), .. to]);
    }

    /// <summary>
    /// The file as <paramref name="program"/> (its desktop entry) can read it: itself, or for a snap a copy in the folder of that snap, kept for a day. The copy is read-only, so that nobody
    /// works on something that is thrown away.
    /// </summary>
    [SupportedOSPlatform("linux")]
    internal static string ForProgram(string file, string program)
    {
        if (!IsOutOfSight(file) || SnapOf(program) is not { } snap)
        {
            return file;
        }

        try
        {
            var folder = Path.Combine(Home, "snap", snap, "common", AppDomain.CurrentDomain.FriendlyName);
            if (Directory.Exists(folder))
            {
                foreach (var old in Directory.GetDirectories(folder).Where(old => Directory.GetCreationTimeUtc(old) < DateTime.UtcNow.AddDays(-1)))
                {
                    Directory.Delete(old, recursive: true);
                }
            }

            var copy = Path.Combine(folder, Guid.NewGuid().ToString("N")[..8], Path.GetFileName(file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
            File.SetUnixFileMode(copy, UnixFileMode.UserRead);
            return copy;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return file;
        }
    }

    /// <summary>A file in the folder for temporary files or in a hidden one of the home, on a computer with programs from the Snap Store.</summary>
    internal static bool IsOutOfSight(string path)
    {
        if (!Directory.Exists(SnapEntries) || !File.Exists(path))
        {
            return false;
        }

        var full = Path.GetFullPath(path);
        var home = Path.TrimEndingDirectorySeparator(Home) + "/";
        return full.StartsWith(home, StringComparison.Ordinal)
            ? full[home.Length..].Split('/').SkipLast(1).Any(part => part.StartsWith('.'))
            : full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.Ordinal);
    }

    private static bool IsThunderbird(string program) =>
        program.Contains("thunderbird", StringComparison.OrdinalIgnoreCase) || program.Contains("betterbird", StringComparison.OrdinalIgnoreCase);

    /// <summary>The name of the snap an entry starts; null for any other program and for a "classic" snap (Visual Studio Code), which sees everything.</summary>
    private static string? SnapOf(string program)
    {
        const string key = "X-SnapInstanceName=";
        var entry = Path.Combine(SnapEntries, program);
        if (program.Length == 0 || !File.Exists(entry) || File.ReadLines(entry).FirstOrDefault(line => line.StartsWith(key, StringComparison.Ordinal)) is not { } line)
        {
            return null;
        }

        var snap = line[key.Length..].Trim();
        var about = Path.Combine(Snaps, snap, "current", "meta", "snap.yaml");
        return File.Exists(about) && File.ReadLines(about).Contains("confinement: classic") ? null : snap;
    }

    private static string? EntryOf(string program) =>
        new[] { Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } data ? data : Path.Combine(Home, ".local", "share") }
            .Concat((Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } folders ? folders : "/usr/local/share:/usr/share").Split(':', StringSplitOptions.RemoveEmptyEntries))
            .Select(folder => Path.Combine(folder, "applications", program))
            .Append(Path.Combine(SnapEntries, program))
            .FirstOrDefault(File.Exists);

    /// <summary>The desktop entry of the program for a kind of file or address ("thunderbird_thunderbird.desktop"), empty without one.</summary>
    private static string ProgramFor(string kind) => kind.Length == 0 ? "" : Ask("default", kind).Split(';')[0];

    private static string Ask(string question, string about)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("xdg-mime", ["query", question, about]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            var answer = process.StandardOutput.ReadToEndAsync();
            if (process.WaitForExit(10_000))
            {
                return answer.GetAwaiter().GetResult().Trim();
            }

            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            // no xdg-utils: nothing to ask
        }

        return "";
    }

    private static bool TryStart(string program, params string[] arguments)
    {
        try
        {
            Start(program, arguments);
            return true;
        }
        catch (Win32Exception)
        {
            return false; // not on this computer
        }
    }

    private static void Start(string program, params string[] arguments) => Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false })?.Dispose();
}
