using System.Text;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// LVM2: a label in one of the first four sectors of the physical volume (nearly always the second) names the volume and its metadata areas. Such an area
/// (normally 1 MiB from 4 KiB on) is a ring of texts: every change of the volume group writes the whole description behind the last one, and the sector at
/// the start of the area points to the newest. When that pointer is damaged, the newest text of the ring that knows this volume is taken.
/// </summary>
internal static class LvmDetector
{
    private const int Sector = MetadataArea.Sector;
    private const int IdLength = 32;
    private const int MaximumText = 2 * 1024 * 1024;
    private const int MaximumLocations = 16;
    private const int MaximumCandidates = 4;
    private const uint InitialCrc = 0xF597A6CF;

    /// <summary>A pointer into an area that LVM no longer keeps up to date.</summary>
    private const uint LocationIgnored = 1;

    /// <summary>In the extension of the header: the volume belongs to a group.</summary>
    private const uint VolumeInUse = 1;

    private static ReadOnlySpan<byte> LabelSignature => "LABELONE"u8;

    private static ReadOnlySpan<byte> LabelType => "LVM2 001"u8;

    private static ReadOnlySpan<byte> AreaSignature => " LVM2 x[5A%r0N*>"u8;

    private sealed record Location(long Offset, long Size);

    private sealed record Label(string VolumeId, IReadOnlyList<Location> Areas, bool? IsInUse);

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        if (ReadLabel(area) is not { } label)
        {
            return [];
        }

        var group = FindGroup(area, label);
        if (group is null && label.IsInUse == false)
        {
            return []; // taken out of its group on purpose: the old texts in the ring no longer count
        }

        return [group is null ? DescribeWithoutGroup(area, label) : Describe(area, label, group)];
    }

    /// <summary>The volume group as the physical volume in this area describes it, with its logical volumes.</summary>
    public static LvmVolumeGroup? ReadGroup(MetadataArea area) => ReadLabel(area) is { } label ? FindGroup(area, label) : null;

    private static LvmVolumeGroup? FindGroup(MetadataArea area, Label label)
    {
        var group = label.Areas.Select(location => ReadGroup(area, location)).OfType<LvmVolumeGroup>().MaxBy(candidate => candidate.Sequence);
        return group is not null || label.IsInUse == false ? group
            : label.Areas.SelectMany(location => SearchGroups(area, location, label.VolumeId)).MaxBy(candidate => candidate.Sequence);
    }

    // ---- Label -----------------------------------------------------------------------------------------------------

    private static Label? ReadLabel(MetadataArea area)
    {
        for (var sector = 0; sector < 4; sector++)
        {
            var label = area.ReadFields(sector * Sector, Sector);
            if (label.StartsWith(LabelSignature) && label.Slice(24, 8).SequenceEqual(LabelType) && label.UInt64(8) == (ulong)sector
                && Checksums.Crc32(InitialCrc, label.Bytes[20..]) == label.UInt32(16))
            {
                return ParseVolume(label.At((int)Math.Min(label.UInt32(20), Sector)));
            }
        }

        return null;
    }

    /// <summary>The header of the volume: its id, its size, the list of its data areas, the list of its metadata areas, an extension.</summary>
    private static Label? ParseVolume(Fields header)
    {
        var id = FormatId(header.Slice(0, IdLength));
        if (id.Length == 0)
        {
            return null;
        }

        var (_, afterData) = ReadLocations(header, IdLength + 8);
        var (areas, afterAreas) = ReadLocations(header, afterData);
        var extension = header.UInt32(afterAreas);
        bool? isInUse = extension >= 2 ? (header.UInt32(afterAreas + 4) & VolumeInUse) != 0 : null;
        return new Label(id, areas, isInUse);
    }

    /// <summary>A list of areas that ends with an empty entry, and where it ends.</summary>
    private static (List<Location> Locations, int End) ReadLocations(Fields header, int offset)
    {
        var locations = new List<Location>();
        while (locations.Count < MaximumLocations && header.UInt64(offset) is > 0 and <= long.MaxValue and var start)
        {
            locations.Add(new Location((long)start, Units.Bytes(header.UInt64(offset + 8), 1)));
            offset += 16;
        }

        return (locations, offset + 16);
    }

    /// <summary>The id as the tools of LVM write it: 6-4-4-4-4-4-6 characters.</summary>
    private static string FormatId(ReadOnlySpan<byte> id)
    {
        if (id.Length != IdLength || id.ContainsAnyExceptInRange((byte)'!', (byte)'z'))
        {
            return "";
        }

        var text = Encoding.ASCII.GetString(id);
        return $"{text[..6]}-{text[6..10]}-{text[10..14]}-{text[14..18]}-{text[18..22]}-{text[22..26]}-{text[26..]}";
    }

    // ---- Metadata area -----------------------------------------------------------------------------------------------

    /// <summary>The text the header of the area points to.</summary>
    private static LvmVolumeGroup? ReadGroup(MetadataArea area, Location location)
    {
        var header = area.ReadFields(location.Offset, Sector);
        if (!header.Slice(4, 16).SequenceEqual(AreaSignature) || Checksums.Crc32(InitialCrc, header.Bytes[4..]) != header.UInt32(0))
        {
            return null;
        }

        var size = Units.Bytes(header.UInt64(32), 1);
        var text = header.At(40);
        if ((text.UInt32(20) & LocationIgnored) != 0 || text.UInt64(8) is 0 or > MaximumText)
        {
            return null;
        }

        return ReadText(area, location.Offset, size, Units.Bytes(text.UInt64(0), 1), (int)text.UInt64(8)) is { } bytes
               && Checksums.Crc32(InitialCrc, bytes) == text.UInt32(16)
            ? LvmText.Parse(bytes)
            : null;
    }

    /// <summary>A text of the ring; what reaches over the end of the area goes on behind its header.</summary>
    private static byte[]? ReadText(MetadataArea area, long areaOffset, long areaSize, long textOffset, int textSize)
    {
        if (textOffset < Sector || textOffset >= areaSize || textSize > areaSize - Sector)
        {
            return null;
        }

        var first = (int)Math.Min(textSize, areaSize - textOffset);
        if (area.Read(areaOffset + textOffset, first) is not { } head)
        {
            return null;
        }

        if (first == textSize)
        {
            return head;
        }

        return area.Read(areaOffset + Sector, textSize - first) is { } rest ? [.. head, .. rest] : null;
    }

    /// <summary>All texts begin at a sector with the name of the group; the ones with the highest sequence numbers are read whole.</summary>
    private static IEnumerable<LvmVolumeGroup> SearchGroups(MetadataArea area, Location location, string volumeId)
    {
        var size = (int)Math.Min(MaximumText, Math.Max(0, Math.Min(location.Size, area.Length - location.Offset)) / Sector * Sector);
        if (size <= Sector || area.Read(location.Offset, size) is not { } ring)
        {
            return [];
        }

        var candidates = new List<(int Offset, ulong Sequence)>();
        for (var offset = Sector; offset < size; offset += Sector)
        {
            if (SequenceAt(ring.AsSpan(offset, Math.Min(Sector, size - offset))) is { } sequence)
            {
                candidates.Add((offset, sequence));
            }
        }

        return candidates.OrderByDescending(candidate => candidate.Sequence).Take(MaximumCandidates)
            .Select(candidate => LvmText.Parse([.. ring.AsSpan(candidate.Offset), .. ring.AsSpan(Sector, candidate.Offset - Sector)]))
            .OfType<LvmVolumeGroup>()
            .Where(group => group.PhysicalVolumes.Any(volume => volume.Id == volumeId));
    }

    /// <summary>The sequence number of a text that begins here; null: none does.</summary>
    private static ulong? SequenceAt(ReadOnlySpan<byte> sector)
    {
        var brace = sector.IndexOf(" {\n"u8);
        var key = sector.IndexOf("\nseqno = "u8);
        if (brace <= 0 || key < brace || sector[..brace].ContainsAnyExceptInRange((byte)'!', (byte)'z'))
        {
            return null;
        }

        ulong sequence = 0;
        foreach (var digit in sector[(key + 9)..])
        {
            if (digit is < (byte)'0' or > (byte)'9' || sequence > uint.MaxValue)
            {
                break;
            }

            sequence = sequence * 10 + (ulong)(digit - '0');
        }

        return sequence;
    }

    // ---- Membership --------------------------------------------------------------------------------------------------

    private static Membership Describe(MetadataArea area, Label label, LvmVolumeGroup group)
    {
        var place = group.PhysicalVolumes.Select(volume => volume.Id).ToList().IndexOf(label.VolumeId);
        var own = place < 0 ? new LvmPhysicalVolume("", "") : group.PhysicalVolumes[place];
        var extentSize = Units.Bytes(group.ExtentSize);
        return new Membership
        {
            Kind = MetadataKind.Lvm,
            ArrayId = group.Id.ToLowerInvariant(),
            ArrayName = group.Name,
            Level = RaidLevel.Pool,
            Places = group.PhysicalVolumes.Count,
            Place = place,
            Role = place < 0 ? MemberRole.Unknown : MemberRole.Active,
            Events = Units.Counter(group.Sequence),
            Updated = Units.FromUnixSeconds(group.Created),
            MemberId = label.VolumeId,
            MemberIds = [.. group.PhysicalVolumes.Select(volume => volume.Id)],
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.ToDisk(Units.Bytes(own.ExtentStart)),
            DataLength = Units.Times(extentSize, Units.Counter(own.ExtentCount)),
            ArraySize = Units.Times(extentSize, group.PhysicalVolumes.Aggregate(0L, (sum, volume) => Units.Plus(sum, Units.Counter(volume.ExtentCount)))),
            Format = "LVM2",
        };
    }

    /// <summary>A volume without metadata of its own (damaged, or set up that way): only the other volumes know its group – by this id.</summary>
    private static Membership DescribeWithoutGroup(MetadataArea area, Label label) => new()
    {
        Kind = MetadataKind.Lvm,
        ArrayId = $"pv:{label.VolumeId.ToLowerInvariant()}",
        Level = RaidLevel.Pool,
        Role = MemberRole.Unknown,
        MemberId = label.VolumeId,
        AreaStart = area.Start,
        AreaLength = area.Length,
        DataStart = area.Start,
        Format = "LVM2",
    };
}
