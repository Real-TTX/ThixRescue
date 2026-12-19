using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>
/// Asks a disk under Windows directly, past the storage stack that hides the SMART values of docks and SAS controllers (ATA and SCSI pass-through). Windows wants a handle for it that may write; nothing
/// here writes: there is only <see cref="SmartTable"/> and <see cref="SmartCommand"/> to send. Only the process of <see cref="Reading.SmartHost"/> makes one.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsSmartPort : ISmartPort, IDisposable
{
    private const uint IoctlAtaPassThrough = 0x0004D02C;
    private const uint IoctlScsiPassThrough = 0x0004D004;

    /// <summary>A disk may have to start its motor first.</summary>
    private const int TimeoutSeconds = 15;

    private readonly SafeFileHandle _handle;

    private WindowsSmartPort(SafeFileHandle handle) => _handle = handle;

    public bool IsStuck { get; private set; }

    /// <summary>Null: Windows does not open the disk this way.</summary>
    public static WindowsSmartPort? Open(string id)
    {
        var handle = WindowsNative.CreateFileW(id, WindowsNative.GenericRead | WindowsNative.GenericWrite, WindowsNative.FileShareRead | WindowsNative.FileShareWrite, IntPtr.Zero, WindowsNative.OpenExisting, 0, IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            return new WindowsSmartPort(handle);
        }

        handle.Dispose();
        return null;
    }

    public byte[]? ReadAta(SmartTable table)
    {
        // ATA_PASS_THROUGH_EX (64 bit): Length at 0, AtaFlags at 2 (DRDY_REQUIRED, DATA_IN), DataTransferLength at 8, TimeOutValue at 12, DataBufferOffset at 24, the registers at 40
        const int head = 48;
        const int status = 46;
        var buffer = new byte[head + SmartReader.Size];
        BitConverter.TryWriteBytes(buffer.AsSpan(0), (ushort)head);
        BitConverter.TryWriteBytes(buffer.AsSpan(2), (ushort)(0x01 | 0x02));
        BitConverter.TryWriteBytes(buffer.AsSpan(8), SmartReader.Size);
        BitConverter.TryWriteBytes(buffer.AsSpan(12), TimeoutSeconds);
        BitConverter.TryWriteBytes(buffer.AsSpan(24), (long)head);
        byte[] registers = [(byte)table, 1, 0, 0x4F, 0xC2, 0xA0, 0xB0, 0];
        registers.CopyTo(buffer, 40);
        return Send(IoctlAtaPassThrough, buffer, out var returned) && returned == buffer.Length && (buffer[status] & 0x01) == 0 ? buffer[head..] : null;
    }

    public byte[]? ReadScsi(SmartCommand command)
    {
        // SCSI_PASS_THROUGH (64 bit): Length at 0, ScsiStatus at 2, CdbLength at 6, SenseInfoLength at 7, DataIn at 8, DataTransferLength at 12, TimeOutValue at 16, DataBufferOffset at 24,
        // SenseInfoOffset at 32, the command at 36
        const int head = 56;
        const int sense = 32;
        var buffer = new byte[head + sense + command.Answer];
        BitConverter.TryWriteBytes(buffer.AsSpan(0), (ushort)head);
        buffer[6] = (byte)command.Bytes.Length;
        buffer[7] = sense;
        buffer[8] = 1; // SCSI_IOCTL_DATA_IN
        BitConverter.TryWriteBytes(buffer.AsSpan(12), command.Answer);
        BitConverter.TryWriteBytes(buffer.AsSpan(16), TimeoutSeconds);
        BitConverter.TryWriteBytes(buffer.AsSpan(24), (long)(head + sense));
        BitConverter.TryWriteBytes(buffer.AsSpan(32), head);
        command.Bytes.CopyTo(buffer.AsSpan(36));
        if (!Send(IoctlScsiPassThrough, buffer, out _) || buffer[2] != 0)
        {
            return null;
        }

        var received = Math.Min(command.Answer, BitConverter.ToInt32(buffer, 12));
        return received > 0 ? buffer[(head + sense)..(head + sense + received)] : null;
    }

    public void Dispose() => _handle.Dispose();

    private bool Send(uint code, byte[] buffer, out int returned)
    {
        var watch = Stopwatch.StartNew();
        var isAnswered = WindowsNative.DeviceIoControl(_handle, code, buffer, buffer.Length, buffer, buffer.Length, out returned, IntPtr.Zero);
        IsStuck |= !isAnswered && watch.Elapsed > TimeSpan.FromSeconds(TimeoutSeconds / 3.0);
        return isAnswered;
    }
}
