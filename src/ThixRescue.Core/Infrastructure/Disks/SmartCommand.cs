namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>The two tables of a SATA disk: the feature register of the SMART command (B0h).</summary>
internal enum SmartTable : byte
{
    /// <summary>SMART READ DATA: the attributes.</summary>
    Values = 0xD0,

    /// <summary>SMART READ THRESHOLDS: the limits of the maker.</summary>
    Limits = 0xD1,
}

/// <summary>The log pages of a SAS disk that tell of its health.</summary>
internal enum SasPage : byte
{
    WriteErrors = 0x02,
    ReadErrors = 0x03,
    VerifyErrors = 0x05,
    Temperature = 0x0D,
    StartStops = 0x0E,
    BackgroundScan = 0x15,
}

/// <summary>
/// The SCSI commands that may go to a disk through a handle Windows would also let write. This is all of them, every one only reads, and nobody can make another: the constructor is private, the process
/// that sends them (<see cref="Reading.SmartHost"/>) is never told a command, only a disk. <c>SmartTests.Only_reading_commands_exist</c> lists them.
/// </summary>
internal sealed class SmartCommand
{
    private const byte PioDataIn = 4 << 1;

    /// <summary>Data comes from the disk, counted in blocks, the number of them stands in the sector count.</summary>
    private const byte OneBlockFromTheDisk = 0x0E;

    private readonly byte[] _bytes;

    private SmartCommand(int answer, params byte[] bytes) => (Answer, _bytes) = (answer, bytes);

    /// <summary>The most bytes of the answer.</summary>
    public int Answer { get; }

    public ReadOnlySpan<byte> Bytes => _bytes;

    /// <summary>INQUIRY: what kind of device this is.</summary>
    public static SmartCommand Identity { get; } = new(36, 0x12, 0, 0, 0, 36, 0);

    /// <summary>READ DEFECT DATA (10), only the head of the list of sectors replaced since the factory: physical addresses (8 bytes each) or short block addresses (4 bytes).</summary>
    public static SmartCommand GrownDefects(bool isByBlock) => new(4, 0x37, 0, (byte)(isByBlock ? 0x08 : 0x0C), 0, 0, 0, 0, 0, 4, 0);

    /// <summary>LOG SENSE, the values as they are now.</summary>
    public static SmartCommand Log(SasPage page) => new(252, 0x4D, 0, (byte)(0x40 | (byte)page), 0, 0, 0, 0, 0, 252, 0);

    /// <summary>ATA PASS-THROUGH (16) of SAT: the SMART command of a SATA disk packed into one of SCSI.</summary>
    public static SmartCommand Packed(SmartTable table) => new(SmartReader.Size, 0x85, PioDataIn, OneBlockFromTheDisk, 0, (byte)table, 0, 1, 0, 0, 0, 0x4F, 0, 0xC2, 0, 0xB0, 0);

    /// <summary>ATA PASS-THROUGH (12): older docks only know this one. Its number means something else to a drive for discs: <see cref="SmartReader.ReadDirectly"/> asks for the kind of device first.</summary>
    public static SmartCommand PackedShort(SmartTable table) => new(SmartReader.Size, 0xA1, PioDataIn, OneBlockFromTheDisk, (byte)table, 1, 0, 0x4F, 0xC2, 0, 0xB0, 0, 0);
}

/// <summary>A disk that is asked directly; an answer is null when the disk, its dock or the system does not know the question.</summary>
internal interface ISmartPort
{
    /// <summary>A question had no answer in all its time: the disk or its dock hangs, and nothing more is asked.</summary>
    bool IsStuck { get; }

    /// <summary>The SMART command straight to a SATA disk: 512 bytes.</summary>
    byte[]? ReadAta(SmartTable table);

    /// <summary>The answer may be shorter than asked for.</summary>
    byte[]? ReadScsi(SmartCommand command);
}
