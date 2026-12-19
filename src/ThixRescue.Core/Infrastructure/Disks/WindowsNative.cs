using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>The Windows calls for drives and volumes (kernel32: CreateFile, DeviceIoControl, the volume functions).</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsNative
{
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint FileShareRead = 0x1;
    public const uint FileShareWrite = 0x2;
    public const uint OpenExisting = 3;
    public const uint FileFlagNoBuffering = 0x20000000;
    public const uint FileFlagWriteThrough = 0x80000000;

    public const uint IoctlStorageQueryProperty = 0x002D1400;
    public const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;
    public const uint IoctlDiskGetLengthInfo = 0x0007405C;
    public const uint IoctlDiskUpdateProperties = 0x00070140;
    public const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition,
        uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, byte[]? inBuffer, int inBufferSize, byte[]? outBuffer, int outBufferSize,
        out int bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindFirstVolumeW(char[] volumeName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindNextVolumeW(IntPtr findVolume, char[] volumeName, int bufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindVolumeClose(IntPtr findVolume);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetVolumePathNamesForVolumeNameW(string volumeName, char[] pathNames, int bufferLength, out int returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetVolumeInformationW(string rootPath, char[] volumeName, int volumeNameSize, out uint serialNumber, out uint maximumComponentLength,
        out uint fileSystemFlags, char[] fileSystemName, int fileSystemNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetDiskFreeSpaceExW(string directory, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, char[] volumeName, int bufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint SetErrorMode(uint mode);

    /// <summary>A handle for questions only (no reading, no writing: works without administrator rights).</summary>
    public static SafeFileHandle OpenForQuery(string path) =>
        CreateFileW(path, 0, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);

    /// <summary>An IOCTL with an answer of up to <paramref name="size"/> bytes (null when it fails).</summary>
    public static byte[]? Query(SafeFileHandle handle, uint code, int size, byte[]? input = null)
    {
        var output = new byte[size];
        return DeviceIoControl(handle, code, input, input?.Length ?? 0, output, output.Length, out var returned, IntPtr.Zero) ? output[..returned] : null;
    }

    /// <summary>Every volume of the system (\\?\Volume{…}\).</summary>
    public static List<string> Volumes()
    {
        var volumes = new List<string>();
        var buffer = new char[300];
        var find = FindFirstVolumeW(buffer, buffer.Length);
        if (find == new IntPtr(-1))
        {
            return volumes;
        }

        try
        {
            do
            {
                volumes.Add(new string(buffer, 0, Array.IndexOf(buffer, '\0')));
            }
            while (FindNextVolumeW(find, buffer, buffer.Length));
        }
        finally
        {
            FindVolumeClose(find);
        }

        return volumes;
    }

    /// <summary>The disks a volume lies on (\\?\Volume{…}\ → 3).</summary>
    public static List<int> DiskNumbersOf(string volume)
    {
        var numbers = new List<int>();
        using var handle = OpenForQuery(volume.TrimEnd('\\'));
        if (handle.IsInvalid)
        {
            return numbers;
        }

        var answer = Query(handle, IoctlVolumeGetVolumeDiskExtents, 1024);
        if (answer is null || answer.Length < 8)
        {
            return numbers;
        }

        var count = BitConverter.ToInt32(answer, 0);
        for (var index = 0; index < count && 8 + index * 24 + 4 <= answer.Length; index++)
        {
            numbers.Add(BitConverter.ToInt32(answer, 8 + index * 24));
        }

        return numbers;
    }

    /// <summary>The drive letters and folders a volume is mounted at ("E:\").</summary>
    public static List<string> MountPointsOf(string volume)
    {
        var buffer = new char[1024];
        if (!GetVolumePathNamesForVolumeNameW(volume, buffer, buffer.Length, out var length) || length <= 1)
        {
            return [];
        }

        return new string(buffer, 0, length).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    /// <summary>The name and file system of a mounted volume (empty when it has none or is not readable).</summary>
    public static (string Label, string FileSystem, long Size) InformationOf(string root)
    {
        var label = new char[261];
        var fileSystem = new char[261];
        var previous = SetErrorMode(0x0001 | 0x8000); // no "insert a disk" box for an empty card reader
        try
        {
            var size = GetDiskFreeSpaceExW(root, out _, out var total, out _) ? (long)total : 0;
            return GetVolumeInformationW(root, label, label.Length, out _, out _, out _, fileSystem, fileSystem.Length)
                ? (Text(label), Text(fileSystem), size)
                : ("", "", size);
        }
        finally
        {
            SetErrorMode(previous);
        }
    }

    /// <summary>The volume name of a mount point ("C:\" → \\?\Volume{…}\), or null.</summary>
    public static string? VolumeOf(string mountPoint)
    {
        var buffer = new char[300];
        return GetVolumeNameForVolumeMountPointW(mountPoint, buffer, buffer.Length) ? Text(buffer) : null;
    }

    private static string Text(char[] buffer)
    {
        var end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? buffer.Length : end);
    }

    /// <summary>A UTF-8/ANSI string at an offset of a descriptor (0: none).</summary>
    public static string AsciiAt(byte[] buffer, int offset)
    {
        if (offset <= 0 || offset >= buffer.Length)
        {
            return "";
        }

        var end = Array.IndexOf(buffer, (byte)0, offset);
        return Encoding.ASCII.GetString(buffer, offset, (end < 0 ? buffer.Length : end) - offset).Trim();
    }
}
