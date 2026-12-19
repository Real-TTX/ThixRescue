using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ThixRescue.Core.Business;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Search;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>
/// The deep search: files of every kind as the programs of people write them, and disks that Linux, Windows and macOS have formatted over (tests/fixtures/search, formatted, apfs). What is
/// found is compared by its checksum.
/// </summary>
public sealed class SearchTests
{
    // ---- By content ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void One_file_of_every_kind_is_found_to_the_last_byte()
    {
        var array = FixtureArray.Load("types");
        var (result, tree) = Search("types");
        var found = tree.All.ToDictionary(entry => HashOf(tree, entry));
        var expected = array.Files.Where(file => file.Volume == "types").ToList();
        Assert.Equal(61, expected.Count);
        foreach (var file in expected)
        {
            Assert.True(found.TryGetValue(file.Sha256, out var entry), $"{file.Name} ({file.Size}) is not among\n{string.Join("\n", tree.All.Select(entry => $"{entry.Path} {entry.Size} {entry.Condition}"))}");
            Assert.Equal((file.Name, Path.GetExtension(file.Name)), (file.Name, Path.GetExtension(entry.Name)));
            Assert.Equal(FileCondition.ByContent, entry.Condition);
        }

        // nothing that is not there, and nothing inside of something else
        Assert.Equal((61, 0, false), (result.Files.Count, result.Named, result.IsStopped));

        // a picture of a camera stands in its year, music and letters have their title
        string[] names = ["Fotos/2019/2019-08-14 12.33.05 Testkamera X100.jpg", "Musik und Ton/Die Band - Ein Lied.mp3", "Dokumente/EML/Testnachricht.eml", "Dokumente/HTML/Seite.html"];
        Assert.All(names, name => Assert.Contains(tree.All, entry => entry.Path == $"Am Inhalt erkannt/{name}"));
    }

    [Fact]
    public void A_file_around_other_ones_is_whole_when_only_the_free_space_is_searched()
    {
        var picture = Sample("foto.jpg");
        var random = new Random(4);
        var image = new SparseImage();
        image.Write(0, new byte[4 << 20]);
        var noise = new byte[64 * 1024];
        random.NextBytes(noise);
        // the picture lies in three pieces around two files that are still there
        var ranges = new List<(long, long)> { (0, 1 << 20) };
        var (written, place) = (0, (1 << 20) - 8192L);
        foreach (var length in new[] { 8192, 40960, picture.Length })
        {
            var count = Math.Min(length, picture.Length - written);
            image.Write(place, picture.AsSpan(written, count));
            (written, place) = (written + count, place + count);
            if (written < picture.Length)
            {
                image.Write(place, noise);
                place += noise.Length;
                ranges.Add((place, 40960));
            }
        }

        ranges[^1] = (ranges[^1].Item1, image.Length - ranges[^1].Item1);
        var space = new SearchSpace(image, ranges);
        var content = new SearchContent(space);
        var found = FileKinds.Examine(content, (1 << 20) - 8192, content.From((1 << 20) - 8192))!;
        Assert.Equal((picture.Length, false), (found.Length, found.IsCut));
        var runs = space.RunsOf(found.Start, found.Length);
        Assert.Equal(3, runs.Count);
        using var stream = ClusterStream.Open(image, runs, found.Length, found.Length);
        Assert.Equal(SHA256.HashData(picture), SHA256.HashData(stream));
        Assert.Equal((space.ToSource(found.Start), found.Start), (runs[0].Start, space.ToSpace(runs[0].Start)));
        Assert.Equal(-1, space.ToSpace(1 << 20)); // in use
    }

    [Fact]
    public void A_picture_that_breaks_off_says_so()
    {
        var picture = Sample("foto.jpg");
        var image = new byte[1 << 20];
        new Random(5).NextBytes(image);
        picture.AsSpan(0, 81920).CopyTo(image.AsSpan(65536)); // the rest lay elsewhere
        var content = new SearchContent(new MemorySource(image));
        var found = FileKinds.Examine(content, 65536, content.From(65536))!;
        Assert.True(found.IsCut);
        Assert.InRange(found.Length, 81920, 81920 + 8192);

        var result = DeepSearch.Run(new DeepSearchScope(new MemorySource(image), ContentKind.Unknown, null, IsOnlyFree: true), null, CancellationToken.None);
        Assert.Equal(FileCondition.Cut, Assert.Single(result.Files, file => file.Start == 65536).Condition);
    }

    /// <summary>Kinds whose programs cannot be had for a test: built by hand from what is known of them.</summary>
    [Theory]
    [InlineData("nef", ".nef")]
    [InlineData("cr2", ".cr2")]
    [InlineData("arw", ".arw")]
    [InlineData("dng", ".dng")]
    [InlineData("raf", ".raf")]
    [InlineData("rar4", ".rar")]
    [InlineData("rar5", ".rar")]
    [InlineData("pst", ".pst")]
    [InlineData("mid", ".mid")]
    [InlineData("aac", ".aac")]
    public void Kinds_that_were_made_by_hand_are_known_with_their_length(string kind, string ending)
    {
        var file = Made(kind);
        var image = new byte[file.Length + 3 * 4096];
        new Random(6).NextBytes(image.AsSpan(file.Length + 4096));
        file.CopyTo(image, 0);
        var content = new SearchContent(new MemorySource(image));
        var found = FileKinds.Examine(content, 0, content.From(0));
        Assert.NotNull(found);
        Assert.Equal((ending, (long)file.Length, false), (found.Ending, found.Length, found.IsCut));
        if (kind is "nef" or "cr2" or "arw" or "dng")
        {
            Assert.Equal((FoundGroup.Photo, new DateTime(2021, 3, 4, 5, 6, 7)), (found.Group, found.Time!.Value.DateTime));
        }
    }

    private static byte[] Made(string kind)
    {
        var file = new MemoryStream();
        switch (kind)
        {
            case "nef" or "cr2" or "arw" or "dng":
                return Raw(kind);
            case "raf":
                var head = new byte[160];
                "FUJIFILMCCD-RAW 0201FF383501X-T30"u8.CopyTo(head);
                var preview = Sample("foto.jpg");
                foreach (var (at, value) in new[] { (84, 160), (88, preview.Length), (92, 160 + preview.Length), (96, 1000), (100, 160 + preview.Length + 1000), (104, 50_000) })
                {
                    BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(at), value);
                }

                return [.. head, .. preview, .. new byte[51_000]];
            case "rar4":
                file.Write([0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00]);
                file.Write([0, 0, 0x73, 0, 0, 13, 0, 0, 0, 0, 0, 0, 0]);
                file.Write([0, 0, 0x74, 0x00, 0x80, 40, 0, 0x88, 0x13, 0, 0, .. new byte[29], .. new byte[5000]]); // 5000 packed bytes
                file.Write([0, 0, 0x7B, 0, 0x40, 7, 0]);
                return file.ToArray();
            case "rar5":
                file.Write([0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00]);
                file.Write([0, 0, 0, 0, 3, 1, 0, 0]);
                file.Write([0, 0, 0, 0, 10, 2, 2, 0x88, 0x27, .. new byte[6], .. new byte[5000]]);
                file.Write([0, 0, 0, 0, 3, 5, 0, 0]);
                return file.ToArray();
            case "pst":
                var mail = new byte[300_032];
                "!BDN"u8.CopyTo(mail);
                BinaryPrimitives.WriteUInt16LittleEndian(mail.AsSpan(8), 0x4D53);
                BinaryPrimitives.WriteUInt16LittleEndian(mail.AsSpan(10), 23);
                BinaryPrimitives.WriteInt64LittleEndian(mail.AsSpan(184), mail.Length);
                return mail;
            case "mid":
                return [.. "MThd"u8, 0, 0, 0, 6, 0, 1, 0, 2, 0, 96, .. "MTrk"u8, 0, 0, 0, 4, 0, 0xFF, 0x2F, 0, .. "MTrk"u8, 0, 0, 1, 0, .. new byte[256]];
            default:
                for (var frame = 0; frame < 20; frame++)
                {
                    file.Write([0xFF, 0xF1, 0x50, 0x80, 0x19, 0x1F, 0xFC, .. new byte[193]]); // 200 bytes each
                }

                return file.ToArray();
        }
    }

    /// <summary>A raw picture as the cameras write it: a list with the camera, a small preview, and the picture in a list of its own.</summary>
    private static byte[] Raw(string kind)
    {
        var isBig = kind == "nef";
        var data = new byte[200_000];
        var at = kind == "cr2" ? 16 : 8;
        void Short(int place, int value) => (isBig ? (Action)(() => BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(place), (ushort)value)) : () => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(place), (ushort)value))();
        void Long(int place, int value) => (isBig ? (Action)(() => BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(place), value)) : () => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(place), value))();
        (isBig ? "MM\0*"u8 : "II*\0"u8).CopyTo(data);
        Long(4, at);
        if (kind == "cr2")
        {
            "CR"u8.CopyTo(data.AsSpan(8));
        }

        var text = 1000;
        void List(int place, params (int Tag, int Kind, int Count, int Value)[] entries)
        {
            Short(place, entries.Length);
            for (var index = 0; index < entries.Length; index++)
            {
                var (tag, width, count, value) = entries[index];
                Short(place + 2 + index * 12, tag);
                Short(place + 4 + index * 12, width);
                Long(place + 6 + index * 12, count);
                if (width == 3)
                {
                    Short(place + 10 + index * 12, value);
                }
                else
                {
                    Long(place + 10 + index * 12, value);
                }
            }
        }

        int Text(string value)
        {
            var place = text;
            Encoding.ASCII.GetBytes(value).CopyTo(data, place);
            text += value.Length + 8;
            return place;
        }

        var make = kind switch { "nef" => "NIKON CORPORATION", "cr2" => "Canon", "arw" => "SONY", _ => "Testkamera" };
        (int, int, int, int)[] first = [(271, 2, make.Length + 1, Text(make)), (272, 2, 12, Text("Modell 1000")), (330, 4, 1, 400), (34665, 4, 1, 600)];
        List(at, kind == "dng" ? [.. first, (50706, 1, 4, 1)] : first);
        List(400, (256, 4, 1, 6000), (257, 4, 1, 4000), (262, 3, 1, 32803), (273, 4, 1, 20_000), (279, 4, 1, 180_000));
        List(600, (36867, 2, 20, Text("2021:03:04 05:06:07")));
        return data;
    }

    // ---- Old names and folders ------------------------------------------------------------------------------------------------------------------

    /// <param name="lost">Files nobody can find again: the first folder or the first records went with the format, and their content says nothing – or they lay in many pieces.</param>
    [Theory]
    [InlineData("formatted-ntfs", 70, "")]
    [InlineData("formatted-fat32", 74, "stueckweise.bin daneben.bin")]
    [InlineData("formatted-exfat", 74, "stueckweise.bin daneben.bin")]
    [InlineData("win-formatted-ntfs", 169, "bleibt.txt gross.txt liste.txt brief.txt leer.txt bleibt_auch.bin stueckweise.bin bild1.bin daten.bin")]
    [InlineData("win-formatted-fat32", 376, "bleibt.txt gross.txt stueckweise.bin bleibt_auch.bin")]
    [InlineData("win-formatted-exfat", 376, "bleibt.txt gross.txt stueckweise.bin bleibt_auch.bin")]
    [InlineData("apfs-deleted", 5, "")]
    [InlineData("apfs-formatted", 5, "")]
    public void After_a_format_the_files_come_back_with_their_names(string name, int withName, string lost)
    {
        var array = FixtureArray.Load(name);
        var (result, tree) = Search(name);
        var found = tree.All.Where(entry => entry.Condition != FileCondition.NameOnly).ToLookup(entry => HashOf(tree, entry));
        var all = string.Join("\n", tree.All.Take(100).Select(entry => $"{entry.Path} {entry.Size} {entry.Condition}"));
        var named = 0;
        foreach (var file in array.Files.Where(file => file.Volume is "before" or "deleted"))
        {
            var fileName = file.Name[(file.Name.LastIndexOf('/') + 1)..];
            var entries = found[file.Sha256].ToList();
            Assert.True(entries.Count > 0 || lost.Split(' ').Contains(fileName.Replace(' ', '_')), $"{file.Name} {file.Size} is not among\n{all}");
            if (entries.Find(entry => entry.Name == fileName) is { } same)
            {
                named++;
                Assert.True(same.Condition is FileCondition.Deleted or FileCondition.Uncertain, $"{same.Path} {same.Condition}");
            }
        }

        Assert.Equal((name, withName), (name, named));

        // the folders below the outermost ones have their names, too; and what is there now is not found a second time
        Assert.Contains(tree.All, entry => entry.Path.EndsWith(name switch { "formatted-ntfs" or "formatted-fat32" or "formatted-exfat" => "/Briefe/Brief 1.txt", "apfs-deleted" or "apfs-formatted" => "/Alt/Unterordner/liste.txt", _ => "/100KAMERA/IMG_0007.JPG" }, StringComparison.Ordinal));
        Assert.DoesNotContain(tree.All, entry => entry.Name is "neu.txt" or "bleibt.txt" && entry.Condition == FileCondition.Deleted && entry.Path.Split('/').Length == 2);
        Assert.Equal((result.Files.Count, false), (tree.All.Count, result.IsStopped));
    }

    [Theory]
    [InlineData("win-formatted-ntfs")]
    [InlineData("win-formatted-fat32")]
    [InlineData("win-formatted-exfat")]
    public void The_old_names_are_found_without_knowing_where_the_partition_was(string name)
    {
        // the volume lies anywhere on a larger disk, and its new file system is damaged: everything is worked out from the remains
        const long Start = 37 * 4096 + 512 * 7;
        var volume = VolumeOf(name);
        var disk = new SparseImage();
        for (long position = 0; position < volume.Length; position += 1 << 20)
        {
            disk.Write(Start + position, volume.Read(position, 1 << 20));
        }

        disk.Write(Start, new byte[8192]);
        var result = DeepSearch.Run(new DeepSearchScope(disk, ContentKind.Unknown, null, IsOnlyFree: false), null, CancellationToken.None);
        var tree = new FoundTree(result.Files);
        var pictures = FixtureArray.Load(name).Files.Where(file => file.Name.StartsWith("DCIM/", StringComparison.Ordinal)).ToList();
        Assert.Equal(40, pictures.Count);
        foreach (var picture in pictures)
        {
            var entry = Assert.Single(tree.All, entry => entry.Name == picture.Name[(picture.Name.LastIndexOf('/') + 1)..]);
            Assert.Equal((picture.Name, picture.Sha256, FileCondition.Deleted), (picture.Name, HashOf(tree, entry), entry.Condition));
        }
    }

    [Fact]
    public void An_NTFS_whose_beginning_is_gone_gives_its_files_back_with_their_folders()
    {
        // no boot sector, no copy of it, no first records of the MFT: nothing opens it any more
        var array = FixtureArray.Load("win-ntfs");
        var source = VolumeOf("win-ntfs");
        var volume = new NtfsVolume(source);
        var table = Enumerable.Range(0, (int)(source.Length / 4096)).Select(block => block * 4096L).First(place => source.Read(place, 4) is [0x46, 0x49, 0x4C, 0x45] && new NtfsVolume(source).ReadTable(0, 1024).AsSpan(48, 100).SequenceEqual(source.Read(place, 1024).AsSpan(48, 100)));
        var damaged = Copy(source);
        damaged.Write(0, new byte[1 << 20]);
        damaged.Write(table, new byte[24 * volume.RecordSize]);
        damaged.Write(damaged.Length - 4096, new byte[4096]);
        Assert.Throws<IOException>(() => NtfsTree.Open(damaged));
        var tree = new FoundTree(DeepSearch.Run(new DeepSearchScope(damaged, ContentKind.Unknown, null, IsOnlyFree: false), null, CancellationToken.None).Files);
        var missing = array.Files.Where(file => file.Volume == "live" && file.Size > 0 && file.Name != "Dokumente/zweiter Name.txt" /* the second name of bleibt.txt */ && !tree.All.Any(entry => entry.Path == $"Mit alten Namen/{file.Name}" && entry.Size == file.Size && HashOf(tree, entry) == file.Sha256)).Select(file => file.Name).ToList();
        Assert.True(missing.Count == 0, string.Join("\n", missing));
    }

    // ---- The way of a person ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_search_becomes_a_volume_is_kept_and_goes_on_after_it_was_stopped()
    {
        using var data = new TestData();
        var image = (SparseImage)FixtureArray.Load("win-formatted-exfat").Disks[0].Source!;
        var device = data.Connect("KARTE9", image);
        await ExaminationService.RunAsync([device]);
        var opened = await RescueService.OpenAsync(Assert.Single(RescueService.Sources()));
        var places = SearchService.DeepPlaces(opened);
        Assert.Equal((2, true, false), (places.Count, places[0].KnowsFreeSpace, places[1].KnowsFreeSpace)); // the volume, the whole disk
        Assert.Null(SearchService.Earlier(opened, places[0], isOnlyFree: true));

        // stopped in the middle: what it has found until then is there
        var isStopping = false;
        data.BeforeRead = (_, offset) =>
        {
            if (offset > 60 << 20 && !isStopping)
            {
                isStopping = true;
                SearchService.Stop();
            }
        };
        var first = await SearchService.SearchDeepAsync(places[0], isOnlyFree: true, isGoingOn: false);
        data.BeforeRead = null;
        Assert.True(first.IsStopped);
        var earlier = SearchService.Earlier(opened, places[0], isOnlyFree: true)!;
        Assert.InRange(earlier.Fraction, 0.01, 0.99);

        var read = image.BytesRead;
        var second = await SearchService.SearchDeepAsync(places[0], isOnlyFree: true, isGoingOn: true);
        Assert.Equal((false, 378, 378), (second.IsStopped, second.Found, second.Named));
        Assert.Equal(1, SearchService.Earlier(opened, places[0], isOnlyFree: true)!.Fraction);
        Assert.Null(SearchService.Earlier(opened, places[1], isOnlyFree: false));

        // the same as in one go, and the finished one shows its result without reading it all again
        read = image.BytesRead;
        var third = await SearchService.SearchDeepAsync(places[0], isOnlyFree: true, isGoingOn: true);
        Assert.Equal(second with { Volume = null }, third with { Volume = null });
        Assert.True(image.BytesRead - read < 60 << 20, $"{image.BytesRead - read >> 20} MB");

        // one volume behind the one that was searched, saved into the old folders
        Assert.Equal([false, true], opened.Volumes.Select(volume => volume.IsFound));
        Assert.Same(third.Volume, opened.Volumes[1]);
        Assert.DoesNotContain(SearchService.DeepPlaces(opened), place => place.Volume == third.Volume);
        var target = Path.Combine(data.Folder, "Ziel");
        Directory.CreateDirectory(target);
        var finished = new TaskCompletionSource<CopyOutcome>();
        void OnFinished(object? sender, CopyOutcome outcome) => finished.TrySetResult(outcome);
        RescueService.Finished += OnFinished;
        RescueService.Save(third.Volume!, [], target);
        var saved = await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        RescueService.Finished -= OnFinished;
        Assert.Equal((null, 378L), (saved.Problem, saved.Saved + saved.Doubtful));
        Assert.Equal(40, Directory.GetFiles(target, "IMG_*.JPG", SearchOption.AllDirectories).Length);

        // who forgets a disk forgets what was found on it
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(data.Folder, "searches")));
        DiskService.Forget(DiskService.Entries().Single());
        Assert.Empty(Directory.GetFiles(Path.Combine(data.Folder, "searches")));
    }

    [Fact]
    public async Task A_disk_that_is_pulled_out_is_no_disk_with_defects_and_the_search_goes_on_later()
    {
        using var data = new TestData();
        var device = data.Connect("KARTE3", (SparseImage)FixtureArray.Load("types").Disks[0].Source!);
        await ExaminationService.RunAsync([device]);
        var opened = await RescueService.OpenAsync(Assert.Single(RescueService.Sources()));
        var place = SearchService.DeepPlaces(opened)[0];
        data.BeforeRead = (_, offset) =>
        {
            if (offset > 70 << 20)
            {
                data.Disks.Remove(device);
                throw new IOException("The device is not ready.");
            }
        };
        var problem = await Assert.ThrowsAsync<BusinessException>(() => SearchService.SearchDeepAsync(place, isOnlyFree: true, isGoingOn: false));
        Assert.Contains("antwortet nicht mehr", problem.Message, StringComparison.Ordinal);
        data.BeforeRead = null;
        data.Disks.Add(device);
        DiskService.Refresh();

        opened = await RescueService.OpenAsync(RescueService.Sources().Single());
        place = SearchService.DeepPlaces(opened)[0];
        Assert.InRange(SearchService.Earlier(opened, place, isOnlyFree: true)!.Fraction, 0.3, 0.6);
        var outcome = await SearchService.SearchDeepAsync(place, isOnlyFree: true, isGoingOn: true);
        Assert.Equal((61, 0L, false), (outcome.Found, outcome.Unreadable, outcome.IsStopped));
    }

    [Theory]
    [InlineData("del-ntfs")]
    [InlineData("del-fat32")]
    [InlineData("del-exfat")]
    [InlineData("del-ext4")]
    [InlineData("apfs-states")]
    public void Files_that_were_only_deleted_keep_their_names_in_a_deep_search(string name)
    {
        var (result, tree) = Search(name);
        foreach (var file in FixtureArray.Load(name).Files.Where(file => file.Volume == "deleted"))
        {
            Assert.True(tree.All.Any(entry => entry.Path == $"Mit alten Namen/{file.Name}" && entry.Size == file.Size && HashOf(tree, entry) == file.Sha256), $"{file.Name} is not among\n{string.Join("\n", tree.All.Select(entry => $"{entry.Path} {entry.Size} {entry.Condition}"))}");
        }

        Assert.DoesNotContain(tree.All, entry => entry.Name == "bleibt.txt");
        Assert.Equal(result.Named, tree.All.Count(entry => entry.Path.StartsWith("Mit alten Namen/", StringComparison.Ordinal)));
    }

    [Fact]
    public void Unreadable_places_are_counted_and_the_search_goes_on()
    {
        var image = ((SparseImage)FixtureArray.Load("types").Disks[0].Source!).Copy();
        var (whole, _) = Search("types");
        var place = whole.Files.Single(file => file.Name.EndsWith(".wmv", StringComparison.Ordinal)).Start;
        image.Defects.Add((place, 4096));
        var result = DeepSearch.Run(new DeepSearchScope(image, ContentKind.Unknown, null, IsOnlyFree: false), null, CancellationToken.None);
        Assert.Equal(4096, result.Unreadable);
        Assert.Equal(60, result.Files.Count(file => file.Condition == FileCondition.ByContent && whole.Files.Any(other => other.Start == file.Start && other.Size == file.Size)));
    }

    [Fact]
    public void What_was_saved_of_a_search_is_read_as_it_was()
    {
        using var data = new TestData();
        Guid[] disks = [Guid.NewGuid(), Guid.NewGuid()];
        var state = new DeepSearchState
        {
            Position = 12_345_678, Length = 99_999_999_999, Places = [1, 5_000_000_000],
            Contents = [new FoundContent(512, 4096, ".jpg", FoundGroup.Photo) { Title = "Kamera Ä", Time = new DateTimeOffset(2019, 8, 14, 12, 0, 0, TimeSpan.Zero) }, new FoundContent(9_000_000_000, 77, ".mp4", FoundGroup.Film, IsCut: true) { IsProven = false }],
        };
        DeepSearchStore.Save(disks, "here", state);
        var loaded = DeepSearchStore.Load(disks.Reverse(), "here")!.State;
        Assert.Equal((state.Position, state.Length), (loaded.Position, loaded.Length));
        Assert.Equal(state.Contents, loaded.Contents);
        Assert.Equal(state.Places, loaded.Places);
        Assert.Null(DeepSearchStore.Load(disks, "there"));
        Assert.Null(DeepSearchStore.Load([disks[0]], "here"));

        // a damaged file is no search
        var file = Assert.Single(Directory.GetFiles(Path.Combine(data.Folder, "searches")));
        File.WriteAllBytes(file, [.. File.ReadAllBytes(file).Take(40)]);
        Assert.Null(DeepSearchStore.Load(disks, "here"));
        DeepSearchStore.Delete(disks[1]);
        Assert.False(File.Exists(file));
    }

    // ---- Apple ----------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_lost_container_of_macOS_is_found_with_all_its_volumes()
    {
        var image = Copy(FixtureArray.Load("apfs-files").Disks[0].Source!);
        var table = PartitionReader.Read(image);
        image.Write(0, new byte[34 * 512]);
        image.Write(image.Length - 33 * 512, new byte[33 * 512]);
        var result = PartitionFinder.Quick(new PartitionContainer("", image, PartitionReader.Read(image), [], null), null, CancellationToken.None);
        var found = Assert.Single(result.Partitions);
        Assert.Equal((ContentKind.Apfs, table.Partitions.Single().Start), (found.Kind, found.Start));
        Assert.InRange(found.Size, table.Partitions[0].Length - 4096, table.Partitions[0].Length);
        Assert.Equal(["Daten", "Geheim", "Genau"], VolumeBuilder.ContainerVolumes(found.Source, "", 0, found.Size).Select(volume => volume.Label).Order(StringComparer.Ordinal));

        // and goes back into the table as what it is
        var areas = TableBuilder.Add(image, [new TableEntry(found.Start, found.Size, found.Kind, found.Label)]);
        foreach (var area in areas)
        {
            image.Write(area.Offset, area.After);
        }

        Assert.Equal(("7c3457ef-0000-11aa-aa11-00306543ecac", table.Partitions[0].Start), (PartitionReader.Read(image).Partitions.Single().TypeId, PartitionReader.Read(image).Partitions.Single().Start));
    }

    [Fact]
    public void Files_of_another_volume_in_the_container_are_not_lost()
    {
        // both volumes have left old blocks behind, and nothing was deleted in either
        foreach (var volume in VolumeBuilder.Build(FixtureArray.Load("apfs-files").Disks).Volumes.Where(volume => volume.HasFiles))
        {
            var result = DeepSearch.Run(new DeepSearchScope(volume.Devices[0], volume.Kind, volume.Files, IsOnlyFree: true), null, CancellationToken.None);
            Assert.Equal((volume.Label, ""), (volume.Label, string.Join(", ", result.Files.Where(file => !file.Name.StartsWith('.')).Select(file => $"{file.Folder}/{file.Name}"))));
        }
    }

    [Fact]
    public void The_two_disks_of_a_Fusion_Drive_belong_together()
    {
        // what Apple's documentation says of them: no system makes them any more
        var number = Guid.NewGuid().ToByteArray(bigEndian: true);
        var disks = new[] { false, true }.Select((isSlow, index) =>
        {
            var image = Copy(FixtureArray.Load("apfs-deleted").Disks[0].Source!);
            var start = PartitionReader.Read(image).Partitions.Single().Start;
            var super = image.Read(start, 4096);
            number.CopyTo(super, 1280);
            super[1280] = (byte)(number[0] & 0x7F | (isSlow ? 0x80 : 0));
            Seal(super);
            image.Write(start, super);
            return FixtureArray.Examine(image, index);
        }).ToList();
        Assert.All(disks, disk => Assert.Equal((MetadataKind.AppleFusion, 2), (disk.Memberships.Single().Kind, disk.Memberships[0].Places)));
        Assert.Equal(disks[0].Memberships[0].ArrayId, disks[1].Memberships[0].ArrayId);
        Assert.Equal([0, 1], disks.Select(disk => disk.Memberships[0].Place));
        var result = VolumeBuilder.Build(disks);
        Assert.Equal((OpenProblem.Unsupported, "Fusion Drive"), (Assert.Single(result.Volumes).Problem, result.Volumes[0].Detail));
    }

    private static void Seal(byte[] block)
    {
        const ulong Modulus = 0xFFFFFFFF;
        ulong first = 0, second = 0;
        for (var at = 8; at < block.Length; at += 4)
        {
            first = (first + BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(at))) % Modulus;
            second = (second + first) % Modulus;
        }

        var low = Modulus - (first + second) % Modulus;
        BinaryPrimitives.WriteUInt64LittleEndian(block, Modulus - (first + low) % Modulus << 32 | low);
    }

    // ---- Help -------------------------------------------------------------------------------------------------------------------------------------------

    private static (DeepSearchResult Result, FoundTree Tree) Search(string name)
    {
        var volume = VolumeBuilder.Build(FixtureArray.Load(name).Disks).Volumes.First(volume => volume.HasFiles);
        var result = DeepSearch.Run(new DeepSearchScope(volume.Devices[0], volume.Kind, volume.Files, IsOnlyFree: true), null, CancellationToken.None);
        return (result, new FoundTree(result.Files));
    }

    private static IBlockSource VolumeOf(string name) => VolumeBuilder.Build(FixtureArray.Load(name).Disks).Volumes.First(volume => volume.HasFiles).Devices[0];

    /// <summary>A file of the disk with one of every kind.</summary>
    private static byte[] Sample(string name)
    {
        var expected = FixtureArray.Load("types").Files.Single(file => file.Name == name);
        var (_, tree) = Search("types");
        var entry = tree.All.Single(entry => entry.Size == expected.Size && HashOf(tree, entry) == expected.Sha256);
        using var content = tree.Open(entry);
        var data = new byte[entry.Size];
        content.ReadExactly(data);
        return data;
    }

    private static SparseImage Copy(IBlockSource source)
    {
        var image = new SparseImage();
        for (long position = 0; position < source.Length; position += 1 << 20)
        {
            image.Write(position, source.Read(position, 1 << 20));
        }

        return image;
    }

    private static string HashOf(IFileTree tree, FileEntry entry)
    {
        using var content = tree.Open(entry);
        return Convert.ToHexStringLower(SHA256.HashData(content));
    }
}
