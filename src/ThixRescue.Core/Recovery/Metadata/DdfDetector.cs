using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// DDF of SNIA (LSI and Dell PERC controllers, also mdadm). An anchor in the last sector of the disk points to a primary and a secondary header; some
/// controllers put it a little further to the front. Each header is followed by the same sections: the controller, all physical disks, all virtual disks,
/// and – only those this disk takes part in – the configurations of the virtual disks. Big endian.
/// </summary>
internal static class DdfDetector
{
    private const int Sector = MetadataArea.Sector;
    private const int GuidLength = 24;
    private const uint Unused = 0xFFFFFFFF;

    private const uint HeaderMagic = 0xDE11DE11;
    private const uint ControllerMagic = 0xAD111111;
    private const uint PhysicalMagic = 0x22222222;
    private const uint VirtualMagic = 0xDDDDDDDD;
    private const uint DataMagic = 0x33333333;
    private const uint ConfigurationMagic = 0xEEEEEEEE;
    private const uint SpareMagic = 0x55555555;

    private const byte TypeAnchor = 0;

    private const int MaximumSection = 4096 * Sector;
    private const int MaximumEntries = 4096;
    private const int MaximumArrays = 64;
    private const int RecordHeader = 512;

    private const int SearchLength = 32 * 1024 * 1024;
    private const int SearchBlock = 1024 * 1024;

    private const ushort TypeGlobalSpare = 4;
    private const ushort TypeSpare = 8;

    private const ushort StateFailed = 2;
    private const ushort StateRebuilding = 4;
    private const ushort StateMissing = 64;

    /// <summary>Times count from 1980.</summary>
    private const ulong Epoch = 315_532_800;

    private sealed record PhysicalDisk(uint Reference, ushort Type, ushort State);

    private sealed record VirtualDisk(string Guid, int Index, string Name);

    /// <summary>The sections behind one header.</summary>
    private sealed record Content(Fields Header, string Vendor, uint? Own, Dictionary<uint, PhysicalDisk> Disks, List<VirtualDisk> Arrays, List<Fields> Configurations, List<Fields> Spares);

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        if (!area.IsDisk || (ReadHeader(area, area.EvenLength - Sector) ?? SearchHeader(area)) is not { } anchor)
        {
            return [];
        }

        foreach (var (header, position) in Headers(area, anchor))
        {
            if (Describe(area, ReadContent(area, header, position)) is { Count: > 0 } memberships)
            {
                return memberships;
            }
        }

        return [];
    }

    // ---- Headers -----------------------------------------------------------------------------------------------------

    private static Fields? ReadHeader(MetadataArea area, long offset)
    {
        var header = area.ReadFields(offset, Sector, isBigEndian: true);
        return header.UInt32(0) == HeaderMagic && IsIntact(header.Bytes, header.UInt32(4)) ? header : null;
    }

    /// <summary>Every structure carries its CRC (from zero, without the final inversion) in the second word and counts that as FF.</summary>
    private static bool IsIntact(ReadOnlySpan<byte> structure, uint checksum) => Checksums.Crc32(0, structure, 4, 0xFF) == checksum;

    /// <summary>Looks for a header backwards from the end. The anchor is preferred, but the other headers hold the same positions.</summary>
    private static Fields? SearchHeader(MetadataArea area)
    {
        var limit = Math.Max(0, area.EvenLength - SearchLength);
        Fields? found = null;
        for (var end = area.EvenLength; end > limit;)
        {
            var size = (int)Math.Min(SearchBlock, end - limit);
            end -= size;
            if (area.Read(end, size) is not { } block)
            {
                break; // a defect: a dying disk is not read further for a guess
            }

            for (var offset = size - Sector; offset >= 0; offset -= Sector)
            {
                if (block[offset] != HeaderMagic >> 24 || ReadHeader(area, end + offset) is not { } header)
                {
                    continue;
                }

                if (header.UInt8(112) == TypeAnchor)
                {
                    return header;
                }

                found ??= header;
            }
        }

        return found;
    }

    /// <summary>
    /// The headers in the order to try them: the newer of primary and secondary (the primary when in doubt, a header that was open for writing last), and
    /// at last the anchor in place of a damaged header: the sections behind it may still be there.
    /// </summary>
    private static IEnumerable<(Fields Header, long Position)> Headers(MetadataArea area, Fields anchor)
    {
        var primaryPosition = Units.Bytes(anchor.UInt64(96));
        var secondaryPosition = Units.Bytes(anchor.UInt64(104));
        var primary = ReadCopy(area, anchor, primaryPosition);
        var secondary = ReadCopy(area, anchor, secondaryPosition);
        var isSecondaryNewer = primary is { } first && secondary is { } second && second.UInt8(48) == 0
            && (second.UInt32(40) > first.UInt32(40) || second.UInt32(40) == first.UInt32(40) && first.UInt8(48) != 0);
        (Fields? Header, long Position)[] copies = isSecondaryNewer ? [(secondary, secondaryPosition), (primary, primaryPosition)] : [(primary, primaryPosition), (secondary, secondaryPosition)];
        return [.. copies.OrderBy(copy => copy.Header is null).Select(copy => (copy.Header ?? anchor, copy.Position))];
    }

    private static Fields? ReadCopy(MetadataArea area, Fields anchor, long position) =>
        position > 0 && ReadHeader(area, position) is { } header && header.Slice(8, GuidLength).SequenceEqual(anchor.Slice(8, GuidLength)) ? header : null;

    // ---- Sections ----------------------------------------------------------------------------------------------------

    private static Content ReadContent(MetadataArea area, Fields header, long position)
    {
        Fields Section(int field, uint magic, int limit = MaximumSection)
        {
            var section = ReadSection(area, header, position, field, limit);
            var hasMagic = section.UInt32(0) == magic || magic == PhysicalMagic && section.UInt32(0) == DataMagic; // a mistake of mdadm before 2011
            return hasMagic && IsIntact(section.Bytes, section.UInt32(4)) ? section : new Fields([], true);
        }

        var controller = Section(192, ControllerMagic, Sector);
        var data = Section(224, DataMagic, Sector);
        var (configurations, spares) = ReadRecords(ReadSection(area, header, position, 216, MaximumSection), header);
        return new Content(
            header,
            controller.Text(8, 8),
            data.Length > 0 ? data.UInt32(32) : null,
            ReadDisks(Section(200, PhysicalMagic)),
            ReadArrays(Section(208, VirtualMagic)),
            configurations,
            spares);
    }

    private static Fields ReadSection(MetadataArea area, Fields header, long position, int field, int limit)
    {
        var offset = header.UInt32(field);
        var length = Units.Bytes(header.UInt32(field + 4));
        return offset == Unused || position <= 0 || length is 0 or > MaximumSection
            ? new Fields([], true)
            : area.ReadFields(position + Units.Bytes(offset), (int)Math.Min(length, limit), isBigEndian: true);
    }

    private static Dictionary<uint, PhysicalDisk> ReadDisks(Fields section)
    {
        var disks = new Dictionary<uint, PhysicalDisk>();
        for (var offset = 64; offset + 64 <= section.Length && disks.Count < MaximumEntries; offset += 64)
        {
            var entry = section.At(offset);
            if (entry.UInt32(24) != Unused)
            {
                disks.TryAdd(entry.UInt32(24), new PhysicalDisk(entry.UInt32(24), entry.UInt16(28), entry.UInt16(30)));
            }
        }

        return disks;
    }

    private static List<VirtualDisk> ReadArrays(Fields section)
    {
        var arrays = new List<VirtualDisk>();
        for (var offset = 64; offset + 64 <= section.Length && arrays.Count < MaximumEntries; offset += 64)
        {
            var entry = section.At(offset);
            if (entry.Slice(0, GuidLength).ContainsAnyExcept((byte)0xFF, (byte)0))
            {
                arrays.Add(new VirtualDisk(FormatGuid(entry), (offset - 64) / 64, entry.Text(48, 16)));
            }
        }

        return arrays;
    }

    /// <summary>The records of the configuration section: virtual disks and dedicated spares (the records of vendors are left out).</summary>
    private static (List<Fields> Configurations, List<Fields> Spares) ReadRecords(Fields section, Fields header)
    {
        var configurations = new List<Fields>();
        var spares = new List<Fields>();
        var size = header.UInt16(134) * Sector;
        for (var offset = 0; size > RecordHeader && offset + size <= section.Length && configurations.Count + spares.Count < MaximumArrays * 2; offset += size)
        {
            var record = new Fields(section.Slice(offset, size).ToArray(), true);
            var list = record.UInt32(0) switch
            {
                ConfigurationMagic => configurations,
                SpareMagic => spares,
                _ => null,
            };
            if (list is not null && IsIntact(record.Bytes, record.UInt32(4)))
            {
                list.Add(record);
            }
        }

        return (configurations, spares);
    }

    private static string FormatGuid(Fields structure) => structure.Hex(0, GuidLength, 4);

    // ---- Memberships -------------------------------------------------------------------------------------------------

    private static List<Membership> Describe(MetadataArea area, Content content)
    {
        var memberships = new List<Membership>();
        foreach (var records in content.Configurations.GroupBy(record => FormatGuid(record.At(8))).Take(MaximumArrays))
        {
            // an array in two levels (RAID 10, 50, 60) has a record per lower array: the one with this disk tells the place
            var sorted = records.OrderByDescending(record => record.UInt32(36)).ToList();
            var own = sorted.FindIndex(record => content.Own is { } reference && References(record, content.Header).Contains(reference));
            memberships.Add(Describe(area, content, sorted[Math.Max(0, own)], records.Key));
        }

        return memberships.Count > 0 ? memberships : DescribeSpare(area, content);
    }

    /// <summary>The references of the disks of a record in their order; unused entries may lie between them.</summary>
    private static List<uint> References(Fields record, Fields header)
    {
        var references = new List<uint>();
        var count = record.UInt16(64);
        for (var index = 0; index < header.UInt16(136) && references.Count < count && RecordHeader + (index + 1) * 4 <= record.Length; index++)
        {
            if (record.UInt32(RecordHeader + index * 4) is not Unused and var reference)
            {
                references.Add(reference);
            }
        }

        return references;
    }

    /// <summary>The first sector of the array on a disk of the record: a second table behind the one of the references.</summary>
    private static ulong FirstSector(Fields record, Fields header, uint reference)
    {
        for (var index = 0; index < header.UInt16(136) && RecordHeader + (index + 1) * 4 <= record.Length; index++)
        {
            if (record.UInt32(RecordHeader + index * 4) == reference)
            {
                return record.UInt64(RecordHeader + header.UInt16(136) * 4 + index * 8);
            }
        }

        return 0;
    }

    private static Membership Describe(MetadataArea area, Content content, Fields record, string guid)
    {
        var references = References(record, content.Header);
        var index = content.Own is { } own ? references.IndexOf(own) : -1;
        var members = record.UInt16(64);
        var isNested = record.UInt8(69) is > 1 and not 0xFF;
        var groups = isNested ? record.UInt8(69) : 1;
        var (level, layout) = Level(record.UInt8(67), record.UInt8(68), isNested ? record.UInt8(71) : null);
        if (level == RaidLevel.Raid10)
        {
            layout = 0x100 | members; // a mirror of two or three next to the other
        }

        var disk = index >= 0 ? content.Disks.GetValueOrDefault(references[index]) : null;
        var place = index < 0 ? -1 : index + (isNested ? record.UInt8(70) * members : 0);
        var memberSize = Units.Bytes(record.UInt64(72));
        var array = content.Arrays.Find(candidate => candidate.Guid == guid);
        return new Membership
        {
            Kind = MetadataKind.Ddf,
            ArrayId = IdOf(content, guid, array),
            ArrayName = array?.Name ?? "",
            Level = level,
            Layout = level switch
            {
                RaidLevel.Raid50 => LinuxRaidLayout.Parity(RaidLevel.Raid5, layout),
                RaidLevel.Raid60 => LinuxRaidLayout.Parity(RaidLevel.Raid6, layout),
                _ => LinuxRaidLayout.Parity(level, layout),
            },
            MdLayout = layout,
            Places = members * groups,
            Place = place < members * groups ? place : -1,
            Role = index < 0 ? MemberRole.Unknown : RoleOf(disk),
            ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.ShiftedChunk(Sector, record.UInt8(66)) : 0,
            Events = SequenceOf(content.Header),
            Updated = TimeOf(content.Header, record),
            MemberId = content.Own is { } reference ? $"{reference:x8}" : "",
            MemberIds = [.. references.Select(member => $"{member:x8}")],
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = index < 0 ? area.Start : area.ToDisk(Units.Bytes(FirstSector(record, content.Header, references[index]))),
            DataLength = memberSize,
            ArraySize = isNested ? Units.Times(NestedMemberSize(level, members, memberSize), groups) : Units.Bytes(record.UInt64(80)),
            Format = FormatOf(content.Header),
        };
    }

    /// <summary>A disk without a configuration: a spare for certain arrays (they are named), or for all of the controller.</summary>
    private static List<Membership> DescribeSpare(MetadataArea area, Content content)
    {
        var type = content.Own is { } own && content.Disks.TryGetValue(own, out var disk) ? disk.Type : 0;
        var guids = content.Spares.SelectMany(record => Enumerable.Range(0, Math.Min((int)record.UInt16(20), MaximumArrays)).Select(index => record.At(32 + index * 32)))
            .Where(entry => entry.Length >= GuidLength).Select(FormatGuid).ToHashSet();
        if (guids.Count == 0 && (type & (TypeGlobalSpare | TypeSpare)) == 0)
        {
            return [];
        }

        return [.. content.Arrays.Where(array => guids.Count == 0 || guids.Contains(array.Guid)).Take(MaximumArrays).Select(array => new Membership
        {
            Kind = MetadataKind.Ddf,
            ArrayId = IdOf(content, array.Guid, array),
            ArrayName = array.Name,
            Role = MemberRole.Spare,
            Events = SequenceOf(content.Header),
            Updated = TimeOf(content.Header, new Fields([], true)),
            MemberId = content.Own is { } reference ? $"{reference:x8}" : "",
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.Start,
            Format = FormatOf(content.Header),
        })];
    }

    /// <summary>
    /// The GUID of the virtual disk. LSI controllers change it at every start, so a disk that was left behind would look like one of another array: there the
    /// GUID of the header with the number and name of the array stands for it.
    /// </summary>
    private static string IdOf(Content content, string guid, VirtualDisk? array) =>
        content.Vendor == "LSI" && array is not null ? $"{FormatGuid(content.Header.At(8))}/{array.Index}/{array.Name.ToLowerInvariant()}" : guid;

    private static MemberRole RoleOf(PhysicalDisk? disk)
    {
        if (disk is null)
        {
            return MemberRole.Active;
        }

        return (disk.State & (StateFailed | StateMissing)) != 0 ? MemberRole.Failed
            : (disk.State & StateRebuilding) != 0 ? MemberRole.Spare
            : MemberRole.Active;
    }

    private static (RaidLevel Level, int Layout) Level(byte primary, byte qualifier, byte? secondary)
    {
        var (level, layout) = (primary, qualifier) switch
        {
            (0x00, _) => (RaidLevel.Raid0, -1),
            (0x01, _) => (RaidLevel.Raid1, -1),
            (0x04, _) => (RaidLevel.Raid4, -1),
            (0x05 or 0x15, 0) => (RaidLevel.Raid5, LinuxRaidLayout.RightAsymmetric), // 0x15 (RAID 5E) keeps its spare space behind a normal RAID 5
            (0x05 or 0x15, 2) => (RaidLevel.Raid5, LinuxRaidLayout.LeftAsymmetric),
            (0x05 or 0x15, 3) => (RaidLevel.Raid5, LinuxRaidLayout.LeftSymmetric),
            (0x05 or 0x15, _) => (RaidLevel.Raid5, -1),
            (0x06, 1) => (RaidLevel.Raid6, LinuxRaidLayout.Raid6ZeroRestart),
            (0x06, 2) => (RaidLevel.Raid6, LinuxRaidLayout.Raid6LastRestart),
            (0x06, 3) => (RaidLevel.Raid6, LinuxRaidLayout.Raid6LastContinue),
            (0x06, _) => (RaidLevel.Raid6, -1),
            (0x11, 0) => (RaidLevel.Raid1E, LinuxRaidLayout.TwoNearCopies),
            (0x11, 1) => (RaidLevel.Raid1E, LinuxRaidLayout.TwoOffsetCopies),
            (0x11, _) => (RaidLevel.Raid1E, -1),
            (0x0F or 0x1F, _) => (RaidLevel.Linear, -1),
            _ => (RaidLevel.Unknown, -1),
        };
        return secondary switch
        {
            null => (level, layout),
            0 or 3 => level switch // striped or spanned over the lower arrays
            {
                RaidLevel.Raid1 => (RaidLevel.Raid10, LinuxRaidLayout.TwoNearCopies),
                RaidLevel.Raid5 => (RaidLevel.Raid50, layout),
                RaidLevel.Raid6 => (RaidLevel.Raid60, layout),
                _ => (RaidLevel.Unknown, -1),
            },
            _ => (RaidLevel.Unknown, -1),
        };
    }

    private static long NestedMemberSize(RaidLevel level, int members, long memberSize) => level switch
    {
        RaidLevel.Raid10 => memberSize,
        RaidLevel.Raid50 => Units.Times(memberSize, members - 1),
        RaidLevel.Raid60 => Units.Times(memberSize, members - 2),
        _ => 0,
    };

    private static long SequenceOf(Fields header) => header.UInt32(40) is not Unused and var sequence ? sequence : 0;

    private static DateTimeOffset? TimeOf(Fields header, Fields record)
    {
        var times = new[] { header.UInt32(44), record.UInt32(32) }.Where(time => time is not (0 or Unused)).ToList();
        return times.Count == 0 ? null : Units.FromUnixSeconds(Epoch + times.Max());
    }

    /// <summary>"01.02.00" is DDF 1.2.</summary>
    private static string FormatOf(Fields header)
    {
        var parts = header.Text(32, 8).Split('.');
        return parts.Length >= 2 && int.TryParse(parts[0], out var major) && int.TryParse(parts[1], out var minor) ? $"DDF {major}.{minor}" : "DDF";
    }
}
