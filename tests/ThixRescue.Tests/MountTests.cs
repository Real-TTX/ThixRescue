using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ThixRescue.Core.Business;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Sharing;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>
/// Volumes as a network drive. Here a small client of the test talks to the server; the real ones of Windows and macOS do it on throw-away computers (.github/workflows/mount-check.yml).
/// </summary>
public sealed class MountTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void Keys_are_made_of_a_password_as_everybody_does_it()
    {
        Assert.Equal("a448017aaf21d8525fc10ae87aa6729d", Convert.ToHexStringLower(Md4.Hash("abc"u8))); // RFC 1320
        Assert.Equal("e33b4ddc9c38f2199c3e7b164fcc0536", Convert.ToHexStringLower(Md4.Hash("12345678901234567890123456789012345678901234567890123456789012345678901234567890"u8)));
        Assert.Equal("bbf316e8d940af0ad3", Convert.ToHexStringLower(Ntlm.Rc4("Key"u8.ToArray(), "Plaintext"u8.ToArray())));
    }

    [Fact]
    public void Files_are_listed_and_read_by_their_names()
    {
        var array = FixtureArray.Load("many-files");
        var volume = VolumeBuilder.Build(array.Disks).Volumes.Single(volume => volume.Label == "ext4");
        using var server = new SmbServer(IPAddress.Loopback, "thixrescue", "geheim");
        server.Add(new SharedFolder("Daten", "Daten", volume.Files));
        using var client = new Client(server, "geheim");
        client.Connect("Daten");

        // a folder of 400 files comes in several answers
        var root = client.List("");
        Assert.Contains(root, entry => entry is { Name: "viele", IsFolder: true });
        Assert.DoesNotContain(root, entry => entry.Name is "link.bin" or "loop" or "far"); // links lead out of it
        var many = client.List("viele");
        Assert.Equal(400, many.Count);
        Assert.Equal(3, client.List("viele", "00?*").Count(entry => entry.Name.StartsWith("007", StringComparison.Ordinal) || entry.Name.StartsWith("008", StringComparison.Ordinal) || entry.Name.StartsWith("009", StringComparison.Ordinal)));
        foreach (var file in array.Files.Where(file => file.Volume == "ext4" && !file.Name.EndsWith('/')))
        {
            Assert.Equal(file.Sha256, Convert.ToHexStringLower(SHA256.HashData(client.Read(file.Name.Replace('/', '\\')))));
        }

        // upper and lower case are the same, what is not there is not there, and nothing is written
        Assert.NotEmpty(client.Read("PIECES.BIN"));
        Assert.Equal(SmbStatus.ObjectNameNotFound, client.Open("gibt es nicht.txt").Status);
        Assert.Equal(SmbStatus.MediaWriteProtected, client.Open("pieces.bin", access: 0x40000000).Status);
        Assert.Equal(SmbStatus.MediaWriteProtected, client.Open("neu.txt", disposition: 2).Status);
        Assert.Equal(SmbStatus.MediaWriteProtected, client.Open("pieces.bin", options: 0x1000).Status);
        Assert.Equal(SmbStatus.BadNetworkName, client.TryConnect("Anderes"));

        server.Remove("Daten");
        Assert.Equal(SmbStatus.NetworkNameDeleted, client.Open("pieces.bin").Status);
    }

    [Fact]
    public void Nobody_gets_in_without_the_password_and_from_nowhere_else()
    {
        using var server = new SmbServer(IPAddress.Loopback, "thixrescue", "geheim");
        server.Add(new SharedFolder("Daten", "Daten", VolumeBuilder.Build(FixtureArray.Load("many-files").Disks).Volumes.Single(volume => volume.Label == "ext4").Files));
        Assert.Throws<UnauthorizedAccessException>(() => new Client(server, "falsch"));
        using var nobody = new Client(server, null);
        Assert.Equal(SmbStatus.UserSessionDeleted, nobody.TryConnect("Daten"));
        Assert.Throws<ArgumentException>(() => new SmbServer(IPAddress.Any, "a", "b"));
    }

    [Fact]
    public void Names_the_system_does_not_take_are_changed_and_still_lead_to_their_file()
    {
        var names = new[] { "a:b.txt", "A:B.TXT", "CON", "ende.", "grün.txt" };
        var share = new SharedFolder("x", "x", new Names(names));
        var entries = share.List("", share.Root);
        Assert.Equal(names.Length, entries.Count);
        Assert.All(entries.Keys, name => Assert.True(CopyJob.SafeName(name) == name, name));
        Assert.Equal(names.Order(StringComparer.Ordinal), entries.Values.Select(entry => entry.File.Name).Order(StringComparer.Ordinal));
        Assert.Equal("gru\u0308n.txt".Normalize(NormalizationForm.FormC), share.Find("gru\u0308n.txt")!.Name); // macOS takes letters apart
    }

    private sealed class Names(string[] names) : IFileTree
    {
        public FileEntry Root { get; } = new() { Name = "", Kind = FileKind.Folder };

        public IReadOnlyList<FileEntry> List(FileEntry folder) => folder == Root ? [.. names.Select(name => new FileEntry { Name = name, Path = name })] : [];

        public Stream Open(FileEntry file) => new MemoryStream();

        public void Dispose()
        {
        }
    }

    [Fact]
    public void Nonsense_never_ends_the_server()
    {
        var array = FixtureArray.Load("many-files");
        using var server = new SmbServer(IPAddress.Loopback, "thixrescue", "geheim");
        server.Add(new SharedFolder("Daten", "Daten", VolumeBuilder.Build(array.Disks).Volumes.Single(volume => volume.Label == "ext4").Files));
        var random = new Random(9);
        for (var round = 0; round < 60; round++)
        {
            using var client = new Client(server, "geheim");
            client.Connect("Daten");
            client.Scramble(random, 1 + round % 5);
            for (var step = 0; step < 12; step++)
            {
                try
                {
                    client.List(step % 2 == 0 ? "" : "viele");
                    client.Read("pieces.bin");
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    break; // it may refuse such a client, or hang up on it
                }
            }
        }

        using var last = new Client(server, "geheim");
        last.Connect("Daten");
        Assert.Equal(400, last.List("viele").Count);
    }

    [Fact]
    public async Task A_volume_is_shown_by_the_system_and_taken_away_again()
    {
        using var data = new TestData();
        MountService.SupportedForTests = true;
        var calls = new List<string>();
        ProcessRunner.ForTests = (program, arguments) =>
        {
            calls.Add($"{Path.GetFileName(program)} {string.Join(' ', arguments)}");
            return new ProcessResult(0, "", "");
        };
        try
        {
            await ExaminationService.RunAsync([data.Connect("VIELE", FixtureArray.Load("many-files").Disks[0].Source!)]);
            var source = RescueService.Sources().Single();
            var opened = await RescueService.OpenAsync(source);
            var volume = opened.Volumes.Single(volume => volume.Label == "ext4");
            calls.Clear();
            var mounted = await MountService.MountAsync(volume);
            Assert.Same(mounted, await MountService.MountAsync(volume));
            Assert.Equal((mounted, 1), (MountService.Of(volume), MountService.Mounted.Count));
            Assert.Contains("ext4", Assert.Single(calls), StringComparison.Ordinal);
            Assert.Contains(OperatingSystem.IsWindows() ? "/persistent:no" : "rdonly", calls[0], StringComparison.Ordinal);

            // another source is not opened while a program may still read this one
            var problem = await Assert.ThrowsAsync<BusinessException>(() => RescueService.OpenAsync(source));
            Assert.Contains("im System", problem.Message, StringComparison.Ordinal);
            await MountService.UnmountAsync(mounted);
            Assert.Empty(MountService.Mounted);
            Assert.Equal(2, calls.Count);

            // the end of ThixRescue takes the others away, too
            await MountService.MountAsync(volume);
            RescueService.Close(TimeSpan.FromSeconds(5));
            Assert.Empty(MountService.Mounted);

            MountService.SupportedForTests = false;
            await RescueService.OpenAsync(source);
            await Assert.ThrowsAsync<BusinessException>(() => MountService.MountAsync(RescueService.Current!.Volumes[0]));
        }
        finally
        {
            MountService.SupportedForTests = null;
        }
    }

    /// <summary>After a crash the system still has a drive whose server is gone. It is taken away – but not when the letter belongs to another drive by now.</summary>
    [Fact]
    public void What_a_crash_left_behind_is_taken_away_at_the_next_start()
    {
        using var data = new TestData();
        var mounts = Directory.CreateDirectory(Path.Combine(data.Folder, "mounts")).FullName;
        var calls = new List<string>();
        ProcessRunner.ForTests = (_, arguments) =>
        {
            calls.Add(string.Join(' ', arguments));
            return new ProcessResult(0, arguments.Contains("R:") ? @"Remotename  \\127.0.0.1\Daten" : @"Remotename  \\nas\fotos", "");
        };
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(mounts, "R.txt"), @"\\127.0.0.1\Daten");
            File.WriteAllText(Path.Combine(mounts, "S.txt"), @"\\127.0.0.1\Fotos");
            MountService.CleanUp();
            Assert.Equal(["use R:", "use R: /delete /y", "use S:"], calls);
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(mounts, "Daten"));
            Directory.CreateDirectory(Path.Combine(mounts, "Fotos", "noch da"));
            MountService.CleanUp();
            Assert.Equal(2, calls.Count);
            Assert.True(Directory.Exists(Path.Combine(mounts, "Fotos", "noch da")));
        }

        Assert.False(File.Exists(Path.Combine(mounts, "R.txt")) || Directory.Exists(Path.Combine(mounts, "Daten")));
    }

    /// <summary>The real client of the system, on a throw-away computer of GitHub: every file by its checksum, through a drive letter or a folder.</summary>
    [Fact]
    public async Task The_system_itself_reads_the_files()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" || Environment.GetEnvironmentVariable("THIXRESCUE_MOUNT_CHECK") != "true")
        {
            return;
        }

        using var data = new TestData();
        ProcessRunner.ForTests = null; // the real programs, this once
        foreach (var (name, label) in new[] { ("many-files", "ext4"), ("btrfs-packed", "packed"), ("types", ""), ("win-ntfs", "windows") })
        {
            var array = FixtureArray.Load(name);
            await ExaminationService.RunAsync([data.Connect(name, array.Disks[0].Source!)]);
            var opened = await RescueService.OpenAsync(RescueService.Sources().Single(source => source.Disk?.Serial == name));
            var volume = opened.Volumes.First(volume => volume.HasFiles && (label.Length == 0 || volume.Label == label));
            if (name == "types")
            {
                volume = (await SearchService.SearchDeepAsync(SearchService.DeepPlaces(opened)[0], isOnlyFree: true, isGoingOn: false)).Volume!;
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var mounted = await MountService.MountAsync(volume);
            output.WriteLine($"{name}: {mounted.Path} after {watch.ElapsedMilliseconds} ms");
            var expected = All(volume.IsFound ? volume.Files : volume.Present, (volume.IsFound ? volume.Files : volume.Present).Root).ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
            var found = Directory.GetFiles(mounted.Path, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 });
            output.WriteLine($"{found.Length} of {expected.Count} files are listed");
            long bytes = 0;
            foreach (var path in found)
            {
                var relative = Path.GetRelativePath(mounted.Path, path).Replace('\\', '/').Normalize(NormalizationForm.FormC);
                Assert.True(expected.Remove(relative, out var entry), relative);
                await using var stream = File.OpenRead(path);
                using var content = (volume.IsFound ? volume.Files : volume.Present).Open(entry);
                Assert.Equal((relative, Convert.ToHexString(SHA256.HashData(content))), (relative, Convert.ToHexString(SHA256.HashData(stream))));
                bytes += entry.Size;
            }

            Assert.True(expected.Count == 0, string.Join(", ", expected.Keys.Take(5)));
            var read = watch.Elapsed.TotalSeconds;
            output.WriteLine($"{bytes >> 20} MB in {read:0.0} s");
            Assert.ThrowsAny<Exception>(() => File.WriteAllText(Path.Combine(mounted.Path, "neu.txt"), "x"));
            await MountService.UnmountAsync(mounted);
            Assert.False(OperatingSystem.IsWindows() ? Directory.Exists(mounted.Path) : Directory.EnumerateFileSystemEntries(mounted.Path).Any());
        }
    }

    private static IEnumerable<FileEntry> All(IFileTree tree, FileEntry folder) => tree.List(folder).SelectMany(entry => entry.IsFolder ? All(tree, entry) : entry.Kind == FileKind.File ? [entry] : []);

    // ---- A client ---------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>As much of a client of SMB 2.1 as the tests need.</summary>
    private sealed class Client : IDisposable
    {
        private readonly TcpClient _client = new();
        private readonly NetworkStream _stream;
        private ulong _message;
        private ulong _session;
        private uint _tree;
        private byte[]? _key;
        private (Random Random, int Strength)? _damage;

        public sealed record Entry(string Name, bool IsFolder, long Size);

        public Client(SmbServer server, string? password)
        {
            _client.Connect(IPAddress.Loopback, server.Port);
            _client.ReceiveTimeout = 20_000;
            _stream = _client.GetStream();
            var (status, body) = Ask(0, new SmbWriter().U16(36).U16(2).U16(1).U16(0).U32(0).Zeros(16).U64(0).U16(0x0202).U16(0x0210).ToArray());
            Assert.Equal((SmbStatus.Success, (ushort)0x0210), (status, BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4))));
            if (password is null)
            {
                return;
            }

            byte[] first = [.. "NTLMSSP\0"u8, 1, 0, 0, 0, .. BitConverter.GetBytes(0xE2088297), .. new byte[24]];
            (status, body) = SetUp(first);
            Assert.Equal(SmbStatus.MoreProcessingRequired, status);
            var challenge = Ntlm.MessageIn(body)!;
            var information = challenge.AsSpan(BitConverter.ToInt32(challenge, 44), BitConverter.ToUInt16(challenge, 40)).ToArray();
            var user = Encoding.Unicode.GetBytes("thixrescue");
            var domain = Encoding.Unicode.GetBytes("PC");
            var key = HMACMD5.HashData(Md4.Hash(Encoding.Unicode.GetBytes(password)), (byte[])[.. Encoding.Unicode.GetBytes("THIXRESCUE"), .. domain]);
            byte[] blob = [1, 1, 0, 0, 0, 0, 0, 0, .. BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()), .. RandomNumberGenerator.GetBytes(8), 0, 0, 0, 0, .. information, 0, 0, 0, 0];
            var proof = HMACMD5.HashData(key, (byte[])[.. challenge.AsSpan(24, 8), .. blob]);
            var session = RandomNumberGenerator.GetBytes(16);
            var wrapped = Ntlm.Rc4(HMACMD5.HashData(key, proof), session);
            byte[] answer = [.. proof, .. blob];
            var head = new SmbWriter().Bytes("NTLMSSP\0"u8).U32(3);
            var at = 88;
            foreach (var part in new[] { [], answer, domain, user, domain, wrapped })
            {
                head.U16(part.Length).U16(part.Length).U32((uint)at);
                at += part.Length;
            }

            (status, _) = SetUp([.. head.U32(0xE2088297).Zeros(24).ToArray(), .. answer, .. domain, .. user, .. domain, .. wrapped]);
            _key = status == SmbStatus.Success ? session : throw new UnauthorizedAccessException($"{status:X}");
        }

        public void Scramble(Random random, int strength) => _damage = (random, strength);

        public void Dispose() => _client.Dispose();

        private (uint, byte[]) SetUp(byte[] token) => Ask(1, new SmbWriter().U16(25).U8(0).U8(1).U32(0).U32(0).U16(88).U16(token.Length).U64(0).Bytes(token).ToArray());

        public void Connect(string share) => Assert.Equal(SmbStatus.Success, TryConnect(share));

        public uint TryConnect(string share)
        {
            var path = SmbWriter.Text($@"\\127.0.0.1\{share}");
            return Ask(3, new SmbWriter().U16(9).U16(0).U16(72).U16(path.Length).Bytes(path).ToArray()).Status;
        }

        public (uint Status, byte[] Id, long Size) Open(string path, uint access = 0x00120089, uint disposition = 1, uint options = 0)
        {
            var name = SmbWriter.Text(path);
            var (status, body) = Ask(5, new SmbWriter().U16(57).U8(0).U8(0).U32(2).U64(0).U64(0).U32(access).U32(0).U32(7).U32(disposition).U32(options).U16(120).U16(name.Length).U32(0).U32(0).Bytes(name).Zeros(1).ToArray());
            return status != SmbStatus.Success ? (status, [], 0) : (status, body.AsSpan(64, 16).ToArray(), BitConverter.ToInt64(body, 48));
        }

        public byte[] Read(string path)
        {
            var (status, id, size) = Open(path);
            Assert.Equal((path, SmbStatus.Success), (path, status));
            var content = new MemoryStream();
            while (true)
            {
                (status, var body) = Ask(8, new SmbWriter().U16(49).U16(0).U32(300_000).U64(content.Length).Bytes(id).U32(0).U32(0).U32(0).U32(0).U8(0).ToArray());
                if (status == SmbStatus.EndOfFile)
                {
                    break;
                }

                Assert.Equal((path, SmbStatus.Success), (path, status));
                content.Write(body.AsSpan(16, BitConverter.ToInt32(body, 4)));
            }

            Close(id);
            return content.Length == size ? content.ToArray() : throw new InvalidDataException($"{content.Length} of {size}");
        }

        public List<Entry> List(string path, string pattern = "*")
        {
            var (status, id, _) = Open(path, options: 1);
            Assert.Equal((path, SmbStatus.Success), (path, status));
            var found = new List<Entry>();
            while (true)
            {
                var name = SmbWriter.Text(pattern);
                (status, var body) = Ask(14, new SmbWriter().U16(33).U8(37).U8(0).U32(0).Bytes(id).U16(96).U16(name.Length).U32(16_384).Bytes(name).ToArray());
                if (status != SmbStatus.Success)
                {
                    Assert.True(status is SmbStatus.NoMoreFiles or SmbStatus.NoSuchFile, $"{status:X}");
                    break;
                }

                for (int at = 8, next = -1; next != 0; at += next)
                {
                    next = BitConverter.ToInt32(body, at);
                    var entry = Encoding.Unicode.GetString(body, at + 104, BitConverter.ToInt32(body, at + 60));
                    if (entry is not ("." or ".."))
                    {
                        found.Add(new Entry(entry, (BitConverter.ToUInt32(body, at + 56) & 0x10) != 0, BitConverter.ToInt64(body, at + 40)));
                    }
                }
            }

            Close(id);
            return found;
        }

        private void Close(byte[] id) => Assert.Equal(SmbStatus.Success, Ask(6, new SmbWriter().U16(24).U16(0).U32(0).Bytes(id).ToArray()).Status);

        private (uint Status, byte[] Body) Ask(ushort command, byte[] body)
        {
            byte[] message = [.. new SmbHead(1, command, 31, 0, 0, _message++, _tree, _session).Write(0), .. body];
            if (_damage is { } damage)
            {
                for (var change = 0; change < damage.Strength; change++)
                {
                    message[damage.Random.Next(4, message.Length)] = (byte)damage.Random.Next(256);
                }
            }
            else if (_key is not null)
            {
                Sign(message, _key);
            }

            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, message.Length);
            _stream.Write(length);
            _stream.Write(message);
            _stream.ReadExactly(length);
            var answer = new byte[BinaryPrimitives.ReadInt32BigEndian(length)];
            _stream.ReadExactly(answer);
            var head = SmbHead.Read(new Core.Recovery.Metadata.Fields(answer));
            if (_key is not null && _damage is null)
            {
                var signature = answer.AsSpan(48, 16).ToArray();
                Sign(answer, _key);
                Assert.Equal(signature, answer.AsSpan(48, 16).ToArray()); // every answer is signed
            }

            (_tree, _session) = (head.Tree, head.Session);
            return (BitConverter.ToUInt32(answer, 8), answer[64..]);
        }

        private static void Sign(byte[] message, byte[] key)
        {
            message[16] |= 8;
            message.AsSpan(48, 16).Clear();
            HMACSHA256.HashData(key, message).AsSpan(0, 16).CopyTo(message.AsSpan(48));
        }
    }
}
