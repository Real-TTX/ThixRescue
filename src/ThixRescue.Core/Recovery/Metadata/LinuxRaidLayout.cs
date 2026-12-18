using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// The numbers of Linux md for levels and layouts. Other formats are translated to them as well (<see cref="Membership.MdLayout"/>), because they tell every
/// known arrangement apart.
/// </summary>
internal static class LinuxRaidLayout
{
    public const int LeftAsymmetric = 0;
    public const int RightAsymmetric = 1;
    public const int LeftSymmetric = 2;

    /// <summary>RAID 6 as DDF describes it: the parity wanders as in RAID 5, but Q follows at another place than in md's own RAID 6.</summary>
    public const int Raid6ZeroRestart = 8;
    public const int Raid6LastRestart = 9;
    public const int Raid6LastContinue = 10;

    /// <summary>RAID 10 with two copies side by side.</summary>
    public const int TwoNearCopies = 0x102;

    /// <summary>RAID 10 with the second copy one stripe further and one disk on.</summary>
    public const int TwoOffsetCopies = 0x10201;

    public static RaidLevel Level(int level) => level switch
    {
        -1 => RaidLevel.Linear,
        0 => RaidLevel.Raid0,
        1 => RaidLevel.Raid1,
        4 => RaidLevel.Raid4,
        5 => RaidLevel.Raid5,
        6 => RaidLevel.Raid6,
        10 => RaidLevel.Raid10,
        _ => RaidLevel.Unknown,
    };

    /// <summary>The wandering of the parity. RAID 6 has variants that only differ in where Q lies (8–10, 16–20): they fall together here.</summary>
    public static ParityLayout Parity(RaidLevel level, int layout) => level switch
    {
        RaidLevel.Raid4 => ParityLayout.ParityLast,
        RaidLevel.Raid5 or RaidLevel.Raid6 => layout switch
        {
            0 or 9 or 16 => ParityLayout.LeftAsymmetric,
            1 or 8 or 17 => ParityLayout.RightAsymmetric,
            2 or 10 or 18 => ParityLayout.LeftSymmetric,
            3 or 19 => ParityLayout.RightSymmetric,
            4 or 20 => ParityLayout.ParityFirst,
            5 => ParityLayout.ParityLast,
            _ => ParityLayout.Unknown,
        },
        _ => ParityLayout.Unknown,
    };

    /// <summary>Levels whose layout number says something (the others store zero or leftovers).</summary>
    public static bool HasLayout(RaidLevel level) => level is RaidLevel.Raid5 or RaidLevel.Raid6 or RaidLevel.Raid10;

    public static bool HasChunks(RaidLevel level) => level is not (RaidLevel.Raid1 or RaidLevel.Linear);

    /// <summary>The usable size of an array whose members give <paramref name="memberSize"/> bytes each; 0 for RAID 0 and linear, whose members may differ.</summary>
    public static long ArraySize(RaidLevel level, int layout, int places, long memberSize)
    {
        switch (level)
        {
            case RaidLevel.Raid1:
                return memberSize;
            case RaidLevel.Raid4 or RaidLevel.Raid5:
                return Units.Times(memberSize, places - 1);
            case RaidLevel.Raid6:
                return Units.Times(memberSize, places - 2);
            case RaidLevel.Raid10:
                var copies = (layout & 0xFF) * ((layout >> 8) & 0xFF);
                return copies == 0 ? 0 : Units.Times(memberSize, places) / copies;
            default:
                return 0;
        }
    }
}
