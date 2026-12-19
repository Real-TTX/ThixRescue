using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ThixRescue.Core.Search;

namespace ThixRescue.Core.Infrastructure;

/// <summary>
/// What deep searches have found, one small file each in "searches": reading a large disk takes a day, and after a power cut it goes on from there. Kept are places, titles and times, never
/// contents. The file of a disk goes when the disk is forgotten.
/// </summary>
internal static class DeepSearchStore
{
    private const int Version = 1;
    private const int MaximumItems = 10_000_000;

    private static string Folder => Path.Combine(AppPaths.DataDirectory, "searches");

    /// <param name="Finished">When it was saved last.</param>
    public sealed record Saved(DeepSearchState State, DateTimeOffset Finished);

    /// <param name="disks">The disks that are searched.</param>
    /// <param name="place">What tells this search from others on the same disks.</param>
    public static void Save(IEnumerable<Guid> disks, string place, DeepSearchState state)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var path = PathOf(disks, place);
            using (var writer = new BinaryWriter(new GZipStream(File.Create(path + ".new"), CompressionLevel.Fastest), Encoding.UTF8))
            {
                writer.Write(Version);
                writer.Write(state.Position);
                writer.Write(state.Length);
                writer.Write(state.Contents.Count);
                foreach (var content in state.Contents)
                {
                    writer.Write7BitEncodedInt64(content.Start);
                    writer.Write7BitEncodedInt64(content.Length);
                    writer.Write(content.Ending);
                    writer.Write((byte)((int)content.Group | (content.IsCut ? 64 : 0) | (content.IsProven ? 128 : 0)));
                    writer.Write(content.Title);
                    writer.Write7BitEncodedInt64(content.Time?.UtcTicks ?? 0);
                }

                writer.Write(state.Places.Count);
                foreach (var found in state.Places)
                {
                    writer.Write7BitEncodedInt64(found);
                }
            }

            File.Move(path + ".new", path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"The state of the search could not be saved: {exception.Message}");
        }
    }

    /// <summary>An earlier search of the same place; null when there is none, or its file is damaged.</summary>
    public static Saved? Load(IEnumerable<Guid> disks, string place)
    {
        var path = PathOf(disks, place);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var reader = new BinaryReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress), Encoding.UTF8);
            if (reader.ReadInt32() != Version)
            {
                return null;
            }

            var (position, length) = (reader.ReadInt64(), reader.ReadInt64());
            var contents = new List<FoundContent>();
            for (var count = Math.Clamp(reader.ReadInt32(), 0, MaximumItems); count > 0; count--)
            {
                var (start, size, ending, flags, title, time) = (reader.Read7BitEncodedInt64(), reader.Read7BitEncodedInt64(), reader.ReadString(), reader.ReadByte(), reader.ReadString(), reader.Read7BitEncodedInt64());
                contents.Add(new FoundContent(start, size, ending, (FoundGroup)(flags & 63), (flags & 64) != 0) { IsProven = (flags & 128) != 0, Title = title, Time = time == 0 ? null : new DateTimeOffset(time, TimeSpan.Zero) });
            }

            var places = new List<long>();
            for (var count = Math.Clamp(reader.ReadInt32(), 0, MaximumItems); count > 0; count--)
            {
                places.Add(reader.Read7BitEncodedInt64());
            }

            return new Saved(new DeepSearchState { Position = position, Length = length, Contents = contents, Places = places }, File.GetLastWriteTimeUtc(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException)
        {
            Log.Warning($"The state of an earlier search cannot be read: {exception.Message}");
            return null;
        }
    }

    /// <summary>The disk is forgotten: so is what was found on it.</summary>
    public static void Delete(Guid disk)
    {
        try
        {
            foreach (var path in Directory.Exists(Folder) ? Directory.GetFiles(Folder, $"*{Short(disk)}*.search") : [])
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"The searches of a disk could not be deleted: {exception.Message}");
        }
    }

    /// <summary>The name tells the disks, so that they can be forgotten; what exactly was searched is a hash.</summary>
    private static string PathOf(IEnumerable<Guid> disks, string place)
    {
        var all = disks.Order().ToList();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', all) + "|" + place)))[..16];
        return Path.Combine(Folder, $"{string.Join('-', all.Take(24).Select(Short))}-{hash}.search");
    }

    private static string Short(Guid disk) => disk.ToString("N")[..8];
}
