using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ThixRescue.Core.Business;
using ThixRescue.Core.Encryption;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Search;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>Disks that Linux (LUKS) and Windows (BitLocker) have encrypted, with their keys (tests/fixtures/crypt and bitlocker): opened with the right one, closed for every other.</summary>
public sealed class CryptTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void Argon2_gives_the_published_results()
    {
        // RFC 9106, 5.2 and 5.3
        static byte[] Times(byte value, int count) => [.. Enumerable.Repeat(value, count)];
        string Derive(int kind) => Convert.ToHexStringLower(Argon2.Derive(Times(1, 32), Times(2, 16), kind, passes: 3, memory: 32, lanes: 4, length: 32, Times(3, 8), Times(4, 12)));
        Assert.Equal("c814d9d1dc7f37aa13f0d77f2494bda1c8de6b016dd388d29952a4c4672b6ce8", Derive(1));
        Assert.Equal("0d640df58d78766c08c037a34a8b53c9d01ef0452d75b65eb52520e96b01e659", Derive(2));
    }

    [Theory]
    [InlineData("luks1-xts", "passphrase")]
    [InlineData("luks1-cbc", "passphrase")] // AES-CBC with ESSIV, SHA-1
    [InlineData("luks2", "passphrase")] // Argon2id
    [InlineData("luks2-4k", "passphrase")] // sectors of 4096 bytes, SHA-512
    [InlineData("luks-lvm", "passphrase")] // a partition, LUKS in it, a volume group in that
    [InlineData("luks-raid", "passphrase")] // LUKS on a RAID 5
    [InlineData("luks-btrfs", "passphrase")] // one Btrfs over two encrypted disks
    [InlineData("bl-xts128", "password")]
    [InlineData("bl-xts256", "password")]
    [InlineData("bl-cbc256", "password")]
    [InlineData("bl-xts128", "recovery")]
    [InlineData("bl-xts256", "recovery")]
    [InlineData("bl-cbc256", "recovery")]
    public void An_encrypted_disk_opens_with_its_key_and_with_no_other(string name, string key)
    {
        var array = FixtureArray.Load(name);
        var opened = Open(array);
        Assert.DoesNotContain(opened.Volumes, volume => volume.HasFiles && volume.Label != "boot");
        Assert.All(Closed(opened), volume => Assert.Null(volume.Lock!.Open("falsch")));
        foreach (var volume in Closed(opened))
        {
            opened.AddUnlocked(volume, volume.Lock!.Open(array.Reports[key])!);
        }

        Assert.Empty(Closed(opened));
        CheckFiles(array, opened);
    }

    [Theory]
    [InlineData("luks1-xts", "keyfile")]
    [InlineData("luks2", "keyfile")] // Argon2i
    [InlineData("bl-xts128", "startupKey")]
    [InlineData("bl-cbc256", "startupKey")]
    public void A_key_file_opens_it_as_well(string name, string key)
    {
        var array = FixtureArray.Load(name);
        var opened = Open(array);
        var volume = Assert.Single(Closed(opened));
        Assert.Null(volume.Lock!.Open(new byte[4096]));
        opened.AddUnlocked(volume, volume.Lock.Open(Convert.FromBase64String(array.Reports[key]))!);
        CheckFiles(array, opened);
        if (name.StartsWith("luks", StringComparison.Ordinal))
        {
            // a passphrase in a text file, with the end of a line behind it
            Assert.NotNull(volume.Lock.Open(System.Text.Encoding.UTF8.GetBytes(array.Reports["passphrase"] + "\n")));
        }
    }

    [Fact]
    public void A_suspended_BitLocker_needs_no_key()
    {
        var array = FixtureArray.Load("bl-cbc128");
        var opened = Open(array);
        Assert.Empty(Closed(opened));
        Assert.True(Assert.Single(opened.Volumes).IsDecrypted);
        CheckFiles(array, opened);
    }

    /// <summary>
    /// Windows stopped in the middle: some chunks are encrypted, the others not yet, and a map tells which. Made here of a volume that is encrypted as a whole, with the map as Windows 11 writes it; a real one,
    /// too large to keep, is read in crypt-check.yml.
    /// </summary>
    [Fact]
    public void A_volume_that_is_encrypted_only_in_parts_is_read_by_its_map()
    {
        const int Chunk = 4 * 1024 * 1024;
        var array = FixtureArray.Load("bl-xts128");
        var image = ((SparseImage)array.Disks[0].Source!).Copy();
        var partition = PartitionReader.Read(image).Partitions[^1];
        var (volume, before) = (new BlockRange(image, partition.Start, partition.Length), new BlockRange(array.Disks[0].Source!, partition.Start, partition.Length));
        var readable = VolumeLock.Read(ContentKind.BitLocker, before)!.Open(array.Reports["password"])!;
        var chunks = (int)((partition.Length - 8192 + Chunk - 1) / Chunk);
        bool IsEncrypted(int chunk) => chunk is < 3 or 5 or 9 or 10 || chunk == chunks - 1;
        var map = new byte[(chunks + 7) / 8];
        for (var chunk = 0; chunk < chunks; chunk++)
        {
            map[chunk / 8] |= (byte)(IsEncrypted(chunk) ? 1 << chunk % 8 : 0);
            var (start, end) = (8192L + chunk * (long)Chunk, Math.Min(partition.Length, 8192L + (chunk + 1) * (long)Chunk));
            for (var at = start; !IsEncrypted(chunk) && at < end; at += 65536)
            {
                image.Write(partition.Start + at, readable.Read(at, (int)Math.Min(65536, end - at)));
            }
        }

        // the descriptions stay where they are, and the beginning that was moved away lies open like its chunk
        var descriptions = Enumerable.Range(0, 3).Select(copy => BitConverter.ToInt64(before.Read(176 + copy * 8, 8))).ToList();
        descriptions.ForEach(at => image.Write(partition.Start + at, before.Read(at, 65536)));
        var beginning = BitConverter.ToInt64(before.Read(descriptions[0] + 56, 8));
        image.Write(partition.Start + beginning, IsEncrypted((int)((beginning - 8192) / Chunk)) ? before.Read(beginning, 8192) : readable.Read(0, 8192));

        // the map stands where nothing else does
        var place = Enumerable.Range(1, 60).Select(number => partition.Length - number * 65536L).First(at => !volume.Read(at, 65536).AsSpan().ContainsAnyExcept((byte)0));
        image.Write(partition.Start + 160, new Guid("92a84d3b-dd80-4d0e-9e4e-b1e3284eaed8").ToByteArray());
        image.Write(partition.Start + 200, BitConverter.GetBytes(place));
        image.Write(partition.Start + 208, BitConverter.GetBytes(place));
        image.Write(partition.Start + place, [.. "FVE-EOW\0"u8, 56, 0, 64, 0, .. BitConverter.GetBytes(512), .. BitConverter.GetBytes(512), .. BitConverter.GetBytes(Chunk), .. new byte[8], 1, 0, 0, 0, .. new byte[20], .. BitConverter.GetBytes(place + 4096)]);
        image.Write(partition.Start + place + 4096, [.. "FVE-EOWBM\0"u8, 60, 0, .. BitConverter.GetBytes(1536), 0, 0, 0, 0, .. BitConverter.GetBytes(8192L), .. BitConverter.GetBytes(partition.Length - 8192), .. new byte[8], 0, 2, 0, 0, 0, 4, 0, 0, 0, 2, 0, 0]);
        byte[] Record(int number, byte[] bits) => [.. "FVE-EOWBR\0"u8, 36, 0, 0, 2, 0, 0, .. BitConverter.GetBytes(chunks), .. BitConverter.GetBytes(number), .. new byte[12], .. bits];
        image.Write(partition.Start + place + 4096 + 512, Record(7, map));
        image.Write(partition.Start + place + 4096 + 1024, Record(6, new byte[map.Length])); // the older one

        var opened = new OpenedSource(new RescueSource(null, null), null, VolumeBuilder.Build([FixtureArray.Examine(image, 0)]));
        var closed = Assert.Single(Closed(opened));
        opened.AddUnlocked(closed, closed.Lock!.Open(array.Reports["password"])!);
        CheckFiles(array, opened);

        // without its map nobody can tell: that is said, and no wrong files are shown
        image.Write(partition.Start + place + 4096, new byte[4096]);
        Assert.Throws<UnknownEncryptionException>(() => VolumeLock.Read(ContentKind.BitLocker, volume)!.Open(array.Reports["password"]));
    }

    [Fact]
    public void The_volume_says_which_keys_it_takes()
    {
        var array = FixtureArray.Load("bl-xts128");
        var volume = Assert.Single(Closed(Open(array)));
        Assert.Equal(("AES-XTS 128", ContentKind.BitLocker, OpenProblem.Encrypted), (volume.Cipher, volume.Kind, volume.Problem));
        Assert.Equal([LockKeyKind.Password, LockKeyKind.RecoveryKey, LockKeyKind.KeyFile], volume.Keys.Select(key => key.Kind).Order());
        Assert.Equal(array.Reports["recoveryId"], $"{{{volume.Keys.Single(key => key.Kind == LockKeyKind.RecoveryKey).Id}}}");

        // a typing error is found without trying the key
        var key = array.Reports["recovery"];
        Assert.Equal((true, 0), (BitLockerVolume.IsRecoveryKey(key), BitLockerVolume.WrongGroup(key)));
        Assert.Equal((true, 0), (BitLockerVolume.IsRecoveryKey(key.Replace("-", " ", StringComparison.Ordinal)), BitLockerVolume.WrongGroup(key.Replace('-', ' '))));
        var digit = key[16] == '9' ? '8' : (char)(key[16] + 1);
        Assert.Equal(3, BitLockerVolume.WrongGroup(key[..16] + digit + key[17..]));
        Assert.False(BitLockerVolume.IsRecoveryKey("Ein Passwort mit Ümlaut 7"));
    }

    [Fact]
    public void LUKS_2_opens_by_its_second_description_and_BitLocker_by_any_of_three()
    {
        var luks = ((SparseImage)FixtureArray.Load("luks2").Disks[0].Source!).Copy();
        luks.Write(0, new byte[4096]);
        var volume = Assert.Single(VolumeBuilder.Build([FixtureArray.Examine(luks, 0)]).Volumes);
        Assert.Equal((ContentKind.Luks, OpenProblem.Encrypted), (volume.Kind, volume.Problem));
        Assert.NotNull(volume.Lock!.Open(FixtureArray.Load("luks2").Reports["passphrase"]));

        var array = FixtureArray.Load("bl-xts128");
        var start = PartitionReader.Read(array.Disks[0].Source!).Partitions[^1].Start;
        var places = Enumerable.Range(0, 3).Select(copy => BitConverter.ToInt64(array.Disks[0].Source!.Read(start + 176 + copy * 8, 8))).ToList();
        for (var left = 0; left < 3; left++)
        {
            var image = ((SparseImage)array.Disks[0].Source!).Copy();
            foreach (var place in places.Where((_, index) => index != left))
            {
                image.Write(start + place, new byte[65536]);
            }

            Assert.NotNull(Assert.Single(VolumeBuilder.Build([FixtureArray.Examine(image, 0)]).Volumes).Lock!.Open(array.Reports["password"]));
        }
    }

    /// <summary>Written by Windows 7; today's Windows can only read it. Enciphered here the way its inventor describes it, and read back.</summary>
    [Fact]
    public void The_diffuser_of_Windows_7_is_undone()
    {
        var random = new Random(8);
        var (key, mixKey, plain) = (new byte[16], new byte[16], new byte[2048]);
        random.NextBytes(key);
        random.NextBytes(mixKey);
        random.NextBytes(plain);
        var data = (byte[])plain.Clone();
        const long Position = 512 * 12345;
        using var aes = Aes.Create();
        using var mix = Aes.Create();
        (aes.Key, mix.Key) = (key, mixKey);
        for (var at = 0; at < data.Length; at += 512)
        {
            byte[] number = [.. BitConverter.GetBytes(Position + at), .. new byte[8]], second = [.. number[..15], 0x80];
            byte[] mask = [.. mix.EncryptEcb(number, PaddingMode.None), .. mix.EncryptEcb(second, PaddingMode.None)];
            var words = new uint[128];
            for (var index = 0; index < 512; index++)
            {
                data[at + index] ^= mask[index % 32];
            }

            Buffer.BlockCopy(data, at, words, 0, 512);
            Turn(words, 5, -2, -5, [9, 0, 13, 0]);
            Turn(words, 3, 2, 5, [0, 10, 0, 25]);
            Buffer.BlockCopy(words, 0, data, at, 512);
            aes.EncryptCbc(data.AsSpan(at, 512), aes.EncryptEcb(number, PaddingMode.None), data.AsSpan(at, 512), PaddingMode.None);
        }

        Assert.NotEqual(plain, data);
        new DiffusedCipher(key, mixKey, 512).Decrypt(data, Position);
        Assert.Equal(plain, data);

        static void Turn(uint[] words, int cycles, int first, int second, int[] turns)
        {
            for (var step = cycles * words.Length - 1; step >= 0; step--)
            {
                var index = step % words.Length;
                words[index] -= words[(index + first + words.Length) % words.Length] ^ System.Numerics.BitOperations.RotateLeft(words[(index + second + words.Length) % words.Length], turns[index % 4]);
            }
        }
    }

    /// <summary>The table is gone, then the beginning of the partition, too: both descriptions know their places.</summary>
    [Theory]
    [InlineData("bl-xts128", "password", true)]
    [InlineData("bl-cbc256", "recovery", true)]
    [InlineData("bl-xts256", "password", true)]
    [InlineData("luks-lvm", "passphrase", false)]
    public void A_lost_encrypted_partition_is_found_and_opens(string name, string key, bool knowsSize)
    {
        var array = FixtureArray.Load(name);
        var partition = PartitionReader.Read(array.Disks[0].Source!).Partitions[^1];
        foreach (var isDamaged in new[] { false, true }.Where(isDamaged => !isDamaged || knowsSize))
        {
            var image = ((SparseImage)array.Disks[0].Source!).Copy();
            image.Write(0, new byte[17408]);
            image.Write(image.Length - 16896, new byte[16896]);
            if (isDamaged)
            {
                image.Write(partition.Start, new byte[4096]);
            }

            foreach (var isThorough in new[] { false, true })
            {
                var opened = new OpenedSource(new RescueSource(null, null), null, VolumeBuilder.Build([FixtureArray.Examine(image, 0)]));
                var container = Assert.Single(opened.Containers);
                var found = isThorough ? PartitionFinder.Thorough(container, null, CancellationToken.None) : PartitionFinder.Quick(container, null, CancellationToken.None);
                opened.AddLost(container, found.Partitions);
                if (isDamaged && !isThorough)
                {
                    continue; // its descriptions stand in the middle, where the quick search does not look
                }

                var closed = Assert.Single(Closed(opened));
                Assert.Equal((partition.Start, true, isDamaged, !knowsSize), (closed.Start, closed.IsLost, closed.IsFromCopy, closed.IsSizeGuessed));
                Assert.True(knowsSize ? closed.Size == partition.Length : closed.Size >= partition.Length, $"{closed.Size} of {partition.Length}");
                Assert.Equal(knowsSize, TableService.CanEnter(new Volume { IsLost = true, Kind = closed.Kind, IsSizeGuessed = closed.IsSizeGuessed, Container = container with { DiskId = Guid.NewGuid() } }));
                opened.AddUnlocked(closed, closed.Lock!.Open(array.Reports[key])!);
                Assert.Contains(closed, opened.Volumes);
                CheckFiles(array, opened);
            }
        }
    }

    [Fact]
    public void LUKS_2_is_found_by_its_second_description()
    {
        var whole = (SparseImage)FixtureArray.Load("luks2").Disks[0].Source!;
        var image = new SparseImage();
        const int Start = 4 * 1024 * 1024;
        for (var at = 0L; at < whole.Length; at += 1024 * 1024)
        {
            image.Write(Start + at, whole.Read(at, (int)Math.Min(1024 * 1024, whole.Length - at)));
        }

        image.Write(Start, new byte[4096]);
        image.Write(Start + whole.Length + 4 * 1024 * 1024, new byte[512]);
        var opened = new OpenedSource(new RescueSource(null, null), null, VolumeBuilder.Build([FixtureArray.Examine(image, 0)]));
        opened.AddLost(opened.Containers[0], PartitionFinder.Quick(opened.Containers[0], null, CancellationToken.None).Partitions);
        var closed = Assert.Single(Closed(opened));
        Assert.Equal((Start, true, true), (closed.Start, closed.IsFromCopy, closed.IsSizeGuessed));
        Assert.NotNull(closed.Lock!.Open(FixtureArray.Load("luks2").Reports["passphrase"]));
    }

    /// <summary>Bytes of the descriptions changed at random: an answer, or an <see cref="IOException"/>, and soon.</summary>
    [Theory]
    [InlineData("luks1-cbc", "passphrase")]
    [InlineData("luks2-4k", "passphrase")]
    [InlineData("bl-xts128", "password")]
    [InlineData("bl-cbc256", "recovery")]
    public void Damaged_descriptions_never_end_in_more_than_an_io_error(string name, string key)
    {
        var array = FixtureArray.Load(name);
        var disk = (SparseImage)array.Disks[0].Source!;
        var start = PartitionReader.Read(disk).Partitions.LastOrDefault()?.Start ?? 0;
        var kind = name.StartsWith("bl", StringComparison.Ordinal) ? ContentKind.BitLocker : ContentKind.Luks;
        var places = kind == ContentKind.BitLocker ? [.. Enumerable.Range(0, 3).Select(copy => BitConverter.ToInt64(disk.Read(start + 176 + copy * 8, 8)))] : name.StartsWith("luks2", StringComparison.Ordinal) ? [0, 16384] : new long[] { 0 };
        var random = new Random(6);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (opened, refused) = (0, 0);

        // ten seconds, but on a slow computer as long as it takes to have seen both: the first rounds only damage a little
        for (var round = 0; round < 400 && (watch.Elapsed < TimeSpan.FromSeconds(10) || opened <= 3 || refused <= 3); round++)
        {
            var image = disk.Copy();
            for (var change = 0; change < 1 + round / 60; change++)
            {
                // the same change in every copy: else the good one answers
                var (at, value) = (random.Next(round % 2 == 0 ? 700 : 4096), (byte)random.Next(256));
                foreach (var place in places)
                {
                    image.Write(start + place + at, [value]);
                }
            }

            foreach (var place in places.Length == 2 ? places : [])
            {
                // whoever wants to do harm gets the checksum right
                var size = (int)Math.Clamp(BinaryPrimitives.ReadInt64BigEndian(image.Read(place + 8, 8)), 4096, 1 << 20);
                image.Write(place + 448, new byte[64]);
                image.Write(place + 448, SHA256.HashData(image.Read(place, size)));
            }

            var source = new BlockRange(image, start, disk.Length - start);
            try
            {
                var content = VolumeLock.Read(kind, source)?.Open(array.Reports[key]);
                if (content is null)
                {
                    refused++;
                }
                else
                {
                    content.Read(0, 65536);
                    content.Read(content.Length / 2 / 4096 * 4096, 65536);
                    opened++;
                }
            }
            catch (IOException)
            {
                refused++;
            }
        }

        Assert.True(opened > 3 && refused > 3, $"{opened} opened, {refused} refused");
    }

    // ---- The way of a person ----------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_key_opens_the_volume_in_place_and_the_second_disk_with_it()
    {
        using var data = new TestData();
        var array = FixtureArray.Load("luks-btrfs");
        var devices = array.Disks.Select((disk, index) => data.Connect($"LUKS{index}", disk.Source!)).ToList();
        await ExaminationService.RunAsync(devices);
        foreach (var source in RescueService.Sources())
        {
            var opened = await RescueService.OpenAsync(source);
            var closed = Assert.Single(opened.Volumes);
            await Assert.ThrowsAsync<BusinessException>(() => RescueService.UnlockAsync(closed, ""));
            var wrong = await Assert.ThrowsAsync<BusinessException>(() => RescueService.UnlockAsync(closed, "falsch"));
            Assert.Equal(("Dieser Schlüssel passt nicht.", "Key"), (wrong.Message, wrong.Field));
            Assert.Same(closed, Assert.Single(opened.Volumes));

            var inside = Assert.Single(await RescueService.UnlockAsync(closed, array.Reports["passphrase"]));
            Assert.Equal((ContentKind.Btrfs, true, true), (inside.Kind, inside.IsDecrypted, inside.HasFiles));
            Assert.Same(inside, Assert.Single(opened.Volumes));
        }

        // what a person types is kept nowhere
        Assert.DoesNotContain(Directory.GetFiles(data.Folder, "*", SearchOption.AllDirectories).Where(file => !file.EndsWith("-shm", StringComparison.Ordinal)), file => ReadShared(file).AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(array.Reports["passphrase"])) >= 0);
    }

    [Fact]
    public async Task Deleted_files_and_the_deep_search_work_inside_of_an_encrypted_volume()
    {
        using var data = new TestData();
        var array = FixtureArray.Load("bl-xts128");
        await ExaminationService.RunAsync([data.Connect("BL1", array.Disks[0].Source!)]);
        var opened = await RescueService.OpenAsync(Assert.Single(RescueService.Sources()));
        var closed = opened.Volumes.Single(volume => volume.Kind == ContentKind.BitLocker);
        var typing = await Assert.ThrowsAsync<BusinessException>(() => RescueService.UnlockAsync(closed, "111111-222222-333333-444444-555555-666666-777777-000001"));
        Assert.Contains("Tippfehler", typing.Message, StringComparison.Ordinal);
        var inside = Assert.Single(await RescueService.UnlockAsync(closed, array.Reports["recovery"]));
        await SearchService.SearchDeletedAsync(inside);
        var place = SearchService.DeepPlaces(opened).First(place => place.Volume == inside);
        Assert.True(place.KnowsFreeSpace);
        Assert.False((await SearchService.SearchDeepAsync(place, isOnlyFree: true, isGoingOn: false)).IsStopped);
        Assert.Contains(inside, opened.Volumes);
    }

    private static byte[] ReadShared(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var content = new byte[stream.Length];
        stream.ReadExactly(content);
        return content;
    }

    // ---- Too large to keep: .github/workflows/crypt-check.yml -----------------------------------------------------------------------------------------------

    [Fact]
    public void Large_encrypted_disks_are_read_where_they_were_made()
    {
        foreach (var folder in FixtureArray.Large is { } large ? Directory.GetDirectories(large) : [])
        {
            var array = FixtureArray.Load(Path.GetFileName(folder));
            foreach (var key in new[] { "password", "recovery" })
            {
                var opened = Open(array);
                var volume = Assert.Single(Closed(opened));
                opened.AddUnlocked(volume, volume.Lock!.Open(array.Reports[key])!);
                CheckFiles(array, opened);
                output.WriteLine($"{array.Reports["status"]}: {key} opens it, {array.Files.Count} files are right");
            }
        }
    }

    /// <summary>The images come with a list: their passwords and the checksum of the whole readable volume. Two have none: they were paused in the middle, and their maps are empty.</summary>
    [Fact]
    public void Images_of_cryptsetup_are_read_as_cryptsetup_reads_them()
    {
        if (Environment.GetEnvironmentVariable("THIXRESCUE_BITLK_IMAGES") is not { Length: > 0 } root)
        {
            return;
        }

        var lists = Directory.GetFiles(root, "*.conf", SearchOption.AllDirectories);
        var values = new Dictionary<string, Dictionary<string, string>>();
        var section = "";
        foreach (var line in File.ReadLines(Assert.Single(lists)).Select(line => line.Trim()))
        {
            if (line.StartsWith('['))
            {
                section = line.Trim('[', ']');
                values[section] = [];
            }
            else if (line.IndexOf('=') is > 0 and var at && section.Length > 0)
            {
                values[section][line[..at].Trim()] = line[(at + 1)..].Trim().Trim('"', '\'');
            }
        }

        var problems = new List<string>();
        foreach (var file in Directory.GetFiles(root, "*.img", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var known = values.GetValueOrDefault(name) ?? [];
            var source = new MemorySource(File.ReadAllBytes(file));
            var closed = VolumeLock.Read(ContentKind.BitLocker, source);
            var keys = closed is null ? "" : string.Join(", ", closed.Keys.Select(key => key.Kind).Distinct());
            var results = new List<string>();
            foreach (var key in new[] { "PW", "RP" }.Where(key => known.GetValueOrDefault(key) is { Length: > 0 }))
            {
                try
                {
                    var opened = closed?.OpenWithoutKey() ?? closed?.Open(known[key]);
                    if (opened is null)
                    {
                        results.Add($"{key} closed");
                    }
                    else if (known.GetValueOrDefault("SHA256SUM") is { Length: > 0 } sum)
                    {
                        results.Add($"{key} {(Convert.ToHexStringLower(SHA256.HashData(opened.AsStream())) == sum ? "right" : "wrong")}");
                    }
                    else
                    {
                        if (ContentReader.Read(opened, 0) is not { } content)
                        {
                            results.Add($"{key} nothing in it");
                            continue;
                        }

                        using var tree = FileTrees.Open(content.Kind, opened);
                        results.Add($"{key} {ReadAll(tree, tree.Root)} files, right");
                    }
                }
                catch (IOException exception)
                {
                    results.Add($"{key} {exception.Message}");
                }
            }

            output.WriteLine($"{name}: {closed?.Cipher ?? "no lock"} [{keys}] {string.Join("; ", results)}");
            problems.AddRange(results.Where(result => !result.EndsWith(name.EndsWith("-eow", StringComparison.Ordinal) || name.Contains("partially", StringComparison.Ordinal) ? "Encrypt on Write" : "right", StringComparison.Ordinal)).Select(result => $"{name} {result}"));
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>Nothing that is encrypted can be packed. Before a disk is kept as a fixture, the space its files do not use is emptied: THIXRESCUE_TRIM_FIXTURES=folder of the artifact.</summary>
    [Fact]
    public void Fixtures_are_made_small()
    {
        foreach (var folder in Environment.GetEnvironmentVariable("THIXRESCUE_TRIM_FIXTURES") is { Length: > 0 } root ? Directory.GetDirectories(root) : [])
        {
            using var expected = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "expected.json")));
            var reports = expected.RootElement.GetProperty("reports");
            var key = (reports.TryGetProperty("passphrase", out var text) ? text : reports.GetProperty("password")).GetString()!;
            foreach (var file in Directory.GetFiles(folder, "*.img.gz"))
            {
                var image = SparseImage.Unpack(file);
                foreach (var (outer, size) in PartitionReader.Read(image).Partitions.Select(partition => (partition.Start, partition.Length)).DefaultIfEmpty((0, image.Length)))
                {
                    var source = new BlockRange(image, outer, size);
                    if (ContentReader.Read(source, 0) is not { Kind: ContentKind.Luks or ContentKind.BitLocker } content || VolumeLock.Read(content.Kind, source)?.Open(key) is not { } inside)
                    {
                        continue;
                    }

                    // both count the same way, apart from the head of LUKS
                    var kind = ContentReader.Read(inside, 0)?.Kind ?? ContentKind.Unknown;
                    var head = content.Kind == ContentKind.Luks ? source.Length - inside.Length : 0;
                    foreach (var (start, length) in FreeSpace.Find(kind, inside, CancellationToken.None) ?? Empty(inside))
                    {
                        for (var place = start; place < start + length; place += 1 << 20)
                        {
                            image.Write(outer + head + place, new byte[(int)Math.Min(1 << 20, start + length - place)]);
                        }
                    }
                }

                using var packed = new GZipStream(File.Create(file), CompressionLevel.SmallestSize);
                for (long position = 0; position < image.Length; position += 1 << 20)
                {
                    packed.Write(image.Read(position, 1 << 20));
                }
            }
        }
    }

    /// <summary>Reads every file to its end; how many there are.</summary>
    private static int ReadAll(IFileTree tree, FileEntry folder)
    {
        var count = 0;
        foreach (var entry in tree.List(folder))
        {
            if (entry.IsFolder)
            {
                count += ReadAll(tree, entry);
            }
            else if (entry.Kind == FileKind.File)
            {
                using var content = tree.Open(entry);
                content.CopyTo(Stream.Null);
                count++;
            }
        }

        return count;
    }

    /// <summary>For what does not say which space is free: stretches in which nothing stands.</summary>
    private static IReadOnlyList<(long Start, long Length)> Empty(IBlockSource source) =>
        [.. Enumerable.Range(0, (int)(source.Length / 262144)).Select(block => block * 262144L).Where(place => !source.Read(place, 262144).AsSpan().ContainsAnyExcept((byte)0)).Select(place => (place, 262144L))];

    // ---- Help ---
    /// <summary>A lock that only says which keys it takes.</summary>
    internal sealed class Keyless(IReadOnlyList<LockKeyKind> kinds) : VolumeLock
    {
        public override ContentKind Kind => ContentKind.BitLocker;

        public override string Cipher => "AES-XTS 128";

        public override IReadOnlyList<LockKey> Keys => [.. kinds.Select(kind => new LockKey(kind))];

        public override IBlockSource? Open(string key) => null;

        public override IBlockSource? Open(byte[] file) => null;
    }

    // ---- What the tests share -------------------------------------------------------------------------------------------------------------------------

    private static OpenedSource Open(FixtureArray array) => new(new RescueSource(null, null), null, VolumeBuilder.Build(array.Disks));

    private static List<Volume> Closed(OpenedSource opened) => [.. opened.Volumes.Where(volume => volume.Problem == OpenProblem.Encrypted)];

    private static void CheckFiles(FixtureArray array, OpenedSource opened)
    {
        foreach (var files in array.Files.GroupBy(file => file.Volume))
        {
            var volume = opened.Volumes.Single(volume => volume.HasFiles && (volume.Name == files.Key || volume.Label.Equals(files.Key, StringComparison.OrdinalIgnoreCase)));
            var tree = volume.Files;
            var found = AllFiles(tree, tree.Root).Where(file => !file.Path.StartsWith("System Volume", StringComparison.Ordinal) && !file.Path.StartsWith("$RECYCLE", StringComparison.OrdinalIgnoreCase)).ToDictionary(file => file.Path);
            Assert.Equal(files.Select(file => file.Name).Order(StringComparer.Ordinal), found.Keys.Order(StringComparer.Ordinal));
            Assert.All(files, file => Assert.Equal((file.Name, file.Size, file.Sha256), (file.Name, found[file.Name].Size, HashOf(tree, found[file.Name]))));
        }
    }

    private static string HashOf(IFileTree tree, FileEntry file)
    {
        using var content = tree.Open(file);
        return Convert.ToHexStringLower(SHA256.HashData(content));
    }

    private static IEnumerable<FileEntry> AllFiles(IFileTree tree, FileEntry folder) => tree.List(folder).SelectMany(entry => entry.IsFolder ? AllFiles(tree, entry) : entry.Kind == FileKind.File ? [entry] : []);
}
