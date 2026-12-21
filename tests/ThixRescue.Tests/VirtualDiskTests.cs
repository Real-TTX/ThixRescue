using System.IO.Pipes;
using System.Text.Json;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;
using ThixRescue.Core.Reading;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>
/// The real writer on a device of the system. Only runs in .github/workflows/table-check.yml: on a throw-away computer of GitHub, with a virtual disk that the workflow made, with
/// administrator rights. Everywhere else it does nothing – no test ever opens a real disk.
/// </summary>
public sealed class VirtualDiskTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static string? Variable(string name) => Environment.GetEnvironmentVariable(name);

    /// <summary>The workflow left the disk read-only, as "Sicher anschließen" does: the protection of Windows is set whole and taken away again, and nothing on the disk changes.</summary>
    [Fact]
    public void Windows_holds_a_virtual_disk_back_and_lets_it_go()
    {
        if (Variable("GITHUB_ACTIONS") != "true" || !OperatingSystem.IsWindows() || Variable("THIXRESCUE_VIRTUAL_DISK") is not { Length: > 0 } id || Variable("THIXRESCUE_VIRTUAL_DISK_STEP") != "guard")
        {
            return;
        }

        DiskDevice Disk() => SystemDisks.List().Single(disk => disk.Id == id);
        var device = Disk();
        output.WriteLine($"guard: held back {device.IsHeldBack}, port {device.Port}, slot {device.Slot}, solid state {device.IsSolidState}");
        Assert.True(device is { Bus: DiskBus.Virtual, IsSystem: false, IsHeldBack: true });
        Assert.False(WindowsDisks.SetHeldBack(id, device.Size + 512, device.Serial, isHeldBack: false)); // another size: another disk
        Assert.True(WindowsDisks.SetHeldBack(id, device.Size, device.Serial, isHeldBack: true));
        Assert.True(Disk().IsHeldBack);
        Assert.True(WindowsDisks.SetHeldBack(id, device.Size, device.Serial, isHeldBack: false));
        Assert.False(Disk().IsHeldBack);
    }

    [Fact]
    public async Task Lost_partitions_are_entered_on_a_virtual_disk_of_the_system()
    {
        if (Variable("GITHUB_ACTIONS") != "true" || Variable("THIXRESCUE_VIRTUAL_DISK") is not { Length: > 0 } id || Variable("THIXRESCUE_VIRTUAL_DISK_STEP") is not { } step || step == "guard")
        {
            return;
        }

        long size;
        IReadOnlyList<TableEntry> entries;
        using (var source = SystemDisks.Open(id))
        {
            size = source.Length;
            Assert.InRange(size, 1, 1L << 30); // the virtual ones are small
            var table = PartitionReader.Read(source);
            var container = new PartitionContainer("", source, table, [.. table.Partitions.Select(partition => (partition.Start, partition.End))], null);
            var found = PartitionFinder.Quick(container, null, CancellationToken.None).Partitions;
            output.WriteLine($"{table.Style}, {table.Partitions.Count} partitions; found: {string.Join(", ", found.Select(partition => $"{partition.Kind} {partition.Label} {partition.Start} {partition.Size} copy: {partition.FromCopy}"))}");
            entries = [.. found.Select(partition => new TableEntry(partition.Start, partition.Size, partition.Kind, partition.Label))];
        }

        var device = OperatingSystem.IsWindows() ? SystemDisks.List().Single(disk => disk.Id == id) : new DiskDevice { Id = id, Size = size };
        Assert.True(OperatingSystem.IsMacOS() || device is { Bus: DiskBus.Virtual, IsSystem: false }, $"{device.Bus}");
        var memory = Path.Combine(Variable("RUNNER_TEMP")!, "thixrescue-table.json");
        var request = new TableRequest(id, device.Size, device.Serial, step == "undo" ? [] : entries, step != "undo" ? [] : JsonSerializer.Deserialize<List<TableArea>>(await File.ReadAllTextAsync(memory), RescueStore.Json)!);

        var name = OperatingSystem.IsWindows() ? $"thixrescue-test-{Guid.NewGuid():N}" : Path.Combine("/tmp", $"thixrescue-test-{Guid.NewGuid():N}");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var host = Task.Run(() =>
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            client.Connect(5000);
            TableWriterHost.Serve(client, () => [device], SystemDisks.OpenForTable);
        });
        await server.WaitForConnectionAsync();
        var answer = TableWriterHost.Ask(server, request, areas => File.WriteAllText(memory, JsonSerializer.Serialize(areas, RescueStore.Json)));
        await host;
        if (step == "protected") // Windows was told to keep the disk read-only
        {
            Assert.Equal((TableProblem.ReadOnly, false, true), (answer.Problem, answer.IsDone, answer.IsUnchanged));
            return;
        }

        Assert.True(answer.IsDone, $"{answer.Problem} {answer.Error}");

        using var after = SystemDisks.Open(id);
        var now = PartitionReader.Read(after);
        output.WriteLine($"{now.Style}, {now.Partitions.Count} partitions: {string.Join(", ", now.Partitions.Select(partition => $"{partition.Start} {partition.Length} {partition.TypeId} {partition.Name}"))}");
        Assert.False(now.IsFromBackup);
        Assert.Equal(step == "enter", entries.Count > 0 && entries.All(entry => now.Partitions.Any(partition => partition.Start == entry.Start && partition.Length == entry.Length)));
    }

    /// <summary>For the macOS part of the workflow: a fixture as an image file that hdiutil can attach.</summary>
    [Fact]
    public void A_fixture_becomes_an_image_file()
    {
        if (Variable("GITHUB_ACTIONS") != "true" || Variable("THIXRESCUE_UNPACK") is not { Length: > 0 } target)
        {
            return;
        }

        var image = (SparseImage)FixtureArray.Load("win-exfat").Disks[0].Source!;
        using var file = File.Create(target);
        for (long offset = 0; offset < image.Length; offset += 1 << 20)
        {
            file.Write(image.Read(offset, 1 << 20));
        }
    }
}
