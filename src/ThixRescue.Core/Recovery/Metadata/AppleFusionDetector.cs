using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// A Fusion Drive of Apple: one container of APFS over a fast and a slow disk. Both begin with a superblock that carries the same number; its highest bit tells which of the two it is.
/// </summary>
internal static class AppleFusionDetector
{
    private const uint Magic = 0x4253584E;

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        var super = area.ReadFields(0, 4096);
        var number = super.Slice(1280, 16);
        if (super.UInt32(32) != Magic || !number.ContainsAnyExcept((byte)0) || !FileSystems.ApfsContainer.IsWhole(super.Bytes))
        {
            return [];
        }

        var common = number.ToArray();
        var isSlow = (common[0] & 0x80) != 0;
        common[0] &= 0x7F;
        return
        [
            new Membership
            {
                Kind = MetadataKind.AppleFusion, ArrayId = new Guid(common, bigEndian: true).ToString(), Level = RaidLevel.Pool, Places = 2, Place = isSlow ? 1 : 0, Events = Units.Counter(super.UInt64(16)), MemberId = super.Guid(72, isBigEndian: true).ToString(),
                AreaStart = area.Start, AreaLength = area.Length, DataStart = area.Start, DataLength = area.Length, ArraySize = Units.Times((long)Math.Min(super.UInt64(40), long.MaxValue), super.UInt32(36)), Format = "APFS Fusion",
            },
        ];
    }
}
