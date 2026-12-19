using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Search;

/// <summary>
/// The records of an NTFS that is no longer there: it was formatted over, or its beginning is damaged. Every record of the MFT is complete in itself – name, folder, times, places of the
/// content – and formatting only overwrites the first of them. Blocks of folders name the folders whose own records are gone.
/// </summary>
internal sealed class NtfsRemains
{
    private const int MaximumRecords = 3_000_000;
    private const int FirstOwnRecord = 24;
    private const int MaximumDepth = 128;
    private const int SystemFolder = 11;

    /// <summary>Only to understand single records: what they say of places is not used from it.</summary>
    private readonly NtfsVolume _reader;

    private readonly IBlockSource _source;
    private readonly List<Found> _files = [];
    private readonly Dictionary<(long Number, long Base), List<Found>> _pieces = [];
    private readonly Dictionary<long, List<Folder>> _folders = [];
    private readonly HashSet<(long, ushort, string)> _named = [];

    /// <param name="Base">Where record 0 would lie: the records of one piece of the MFT have it in common.</param>
    private sealed record Found(long Place, long Base, int RecordSize, long Number, ushort Sequence, string Name, long Parent, ushort ParentSequence, long Size, DateTimeOffset? Modified, long FirstCluster);

    private sealed record Folder(string Name, long Parent, ushort ParentSequence, ushort Sequence, bool IsInUse, long Base, bool IsRecord);

    public NtfsRemains(IBlockSource source) => (_source, _reader) = (source, new NtfsVolume(source, 512, 1024));

    public int Count => _files.Count;

    /// <summary>Looks at a sector that begins with "FILE".</summary>
    /// <returns>The length of the record, 0 when it is none.</returns>
    public int AddRecord(long place, ReadOnlySpan<byte> data)
    {
        if (data.Length < 1024)
        {
            return 0;
        }

        var size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data[28..]);
        if (size is not (1024 or 2048 or 4096) || data.Length < size || _files.Count >= MaximumRecords)
        {
            return 0;
        }

        var record = data[..size].ToArray();
        var number = (long)new Fields(record).UInt32(44);
        if (_reader.Parse(record, number, out var owner) is not { } file)
        {
            return 0;
        }

        var start = place - number * size;
        var first = file.Data?.Parts.SelectMany(part => part.Runs).FirstOrDefault(run => run.Cluster >= 0, (Cluster: -1, Count: 0)).Cluster ?? -1;
        var found = new Found(place, start, size, number, file.Sequence, file.Name, file.Parent, file.ParentSequence, file.Data?.Size ?? -1, file.Modified, first);
        if (owner is { } main)
        {
            if (!_pieces.TryGetValue((main, start), out var pieces))
            {
                _pieces[(main, start)] = pieces = [];
            }

            pieces.Add(found);
        }
        else if (file.IsFolder)
        {
            if (file.Name.Length > 0 && number != NtfsVolume.RootRecord)
            {
                AddFolder(number, new Folder(file.Name, file.Parent, file.ParentSequence, file.Sequence, file.IsInUse, start, IsRecord: true));
            }
        }
        else if (number >= FirstOwnRecord && file.Name.Length > 0 && file.Data is not null && !NtfsReparse.IsLink(_reader.ReparseOf(file)) && file.Parent != SystemFolder)
        {
            _files.Add(found);
        }

        return size;
    }

    /// <summary>Looks at a sector that begins with "INDX": a block of a folder. The folders in it are named there, too.</summary>
    public int AddFolderBlock(ReadOnlySpan<byte> data)
    {
        const int Size = 4096;
        const uint FolderFlag = 0x10000000;
        if (data.Length < Size)
        {
            return 0;
        }

        var entries = NtfsVolume.ReadIndexBlock(data[..Size].ToArray());
        foreach (var entry in entries)
        {
            var name = entry.At(16);
            var reference = entry.UInt64(0);
            var number = (long)(reference & 0xFFFF_FFFF_FFFF);
            if ((name.UInt32(56) & FolderFlag) != 0 && NtfsVolume.RankOf(name.UInt8(65)) > 1 && number >= FirstOwnRecord && NtfsVolume.NameOf(name) is { Length: > 0 } text && _named.Count < MaximumRecords)
            {
                var sequence = (ushort)(reference >> 48);
                if (_named.Add((number, sequence, text)))
                {
                    AddFolder(number, new Folder(text, (long)(name.UInt64(0) & 0xFFFF_FFFF_FFFF), name.UInt16(6), sequence, IsInUse: true, -1, IsRecord: false));
                }
            }
        }

        return entries.Count > 0 ? Size : 0;
    }

    private void AddFolder(long number, Folder folder)
    {
        if (!_folders.TryGetValue(number, out var known))
        {
            _folders[number] = known = [];
        }

        known.Add(folder);
    }

    /// <param name="present">Cluster size of the file system that is there now, when it is an NTFS.</param>
    public IReadOnlyList<DeletedFile> Files(RemainsContext context, int? present)
    {
        if (_files.Count == 0)
        {
            return [];
        }

        var clues = _files.Where(file => file.FirstCluster >= 0 && file.Size > 0).Select(file => new GeometryFinder.Clue(file.Name, file.Size, file.FirstCluster)).ToList();
        var geometry = GeometryFinder.Find(context, clues, [(0, present ?? 4096), (0, 4096), .. new[] { 512, 1024, 2048, 8192, 16384, 32768, 65536 }.Select(size => (0L, size))]) ?? new OldGeometry(0, 4096, IsSure: false);
        if (geometry.Start >= _source.Length)
        {
            return [];
        }

        // a file system that began in front of what is searched: its clusters count from there all the same
        var range = new ShiftedSource(_source, geometry.Start);
        var volumes = _files.Select(file => file.RecordSize).Distinct().ToDictionary(size => size, size => new NtfsVolume(range, geometry.Cluster, size));
        var found = new List<DeletedFile>();
        var chosen = _files.Select(file => (File: file, Path: PathOf(file.Parent, file.ParentSequence, file.Base, 0))).Where(file => !file.Path.StartsWith('$'))
            .GroupBy(file => ($"{file.Path}/{file.File.Name}", file.File.Size, file.File.FirstCluster)).Select(group => group.First()).OrderBy(file => file.File.Place).ToList();
        foreach (var (file, path) in chosen)
        {
            var volume = volumes[file.RecordSize];
            if (Read(volume, file, context.Read) is { Data: { } data })
            {
                var runs = data.Resident is not null ? [] : data.Parts.OrderBy(part => part.First).SelectMany(part => part.Runs).Where(run => run.Cluster >= 0).Select(run => (geometry.PlaceOf(run.Cluster), run.Count * geometry.Cluster)).ToList();
                var condition = !data.HasStart ? FileCondition.NameOnly : context.ConditionOf(data.IsCompressed || data.IsEncrypted ? "" : file.Name, runs, geometry.IsSure || data.Resident is not null);
                found.Add(new DeletedFile(file.Name, path, data.Size, file.Modified, condition, condition == FileCondition.NameOnly ? null : () => volume.OpenContent(Read(volume, file, _source.ReadExactly) ?? throw new IOException("The record of the file cannot be read any more.")))
                {
                    Start = runs.Count > 0 ? runs[0].Item1 : -1,
                });
            }
        }

        return found;
    }

    /// <summary>The record again, with the further ones of a file in many pieces.</summary>
    private NtfsFile? Read(NtfsVolume volume, Found file, Func<long, int, byte[]> read)
    {
        var whole = volume.Parse(read(file.Place, file.RecordSize), file.Number, out _);
        foreach (var piece in whole is null ? [] : _pieces.GetValueOrDefault((file.Number, file.Base)) ?? [])
        {
            if (volume.Parse(read(piece.Place, piece.RecordSize), piece.Number, out _) is { } more)
            {
                whole!.Add(more);
            }
        }

        return whole;
    }

    /// <summary>The folder a file was in. Where the record of one is gone, its number stands for the name.</summary>
    private string PathOf(long number, ushort sequence, long start, int depth)
    {
        if (number == NtfsVolume.RootRecord || depth > MaximumDepth)
        {
            return "";
        }

        var fits = (_folders.GetValueOrDefault(number) ?? []).Where(folder => folder.Sequence == sequence || folder.IsRecord && !folder.IsInUse && folder.Sequence == (ushort)(sequence + 1)).ToList();
        if (fits.Count == 0)
        {
            return F("Ordner {0}", "Folder {0}", number);
        }

        // the records of an even older file system have the same numbers: the one from the same piece of the MFT counts
        var folder = fits.Find(folder => folder.Base == start) ?? fits.Find(folder => folder.IsRecord) ?? fits[0];
        var parent = PathOf(folder.Parent, folder.ParentSequence, start, depth + 1);
        return parent.Length == 0 ? folder.Name : $"{parent}/{folder.Name}";
    }
}

/// <summary>A source that is counted from another place; the place may lie in front of it.</summary>
internal sealed class ShiftedSource(IBlockSource source, long start) : IBlockSource
{
    public long Length => Math.Max(0, source.Length - start);

    public int SectorSize => source.SectorSize;

    public byte[] Read(long offset, int count) => offset < 0 || count <= 0 ? [] : source.Read(start + offset, count);
}
