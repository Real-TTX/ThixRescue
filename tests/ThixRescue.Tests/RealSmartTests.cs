using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;
using ThixRescue.Core.Reading;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Tests;

/// <summary>
/// The real questions to the devices of a system. Only runs in .github/workflows/smart-check.yml: on a throw-away computer of GitHub with administrator rights, at its own disks and at a virtual one that the
/// workflow made. Everywhere else it does nothing – no test ever asks a real disk.
/// </summary>
public sealed class RealSmartTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task Every_question_goes_to_a_disk_of_the_system_and_changes_nothing()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" || Environment.GetEnvironmentVariable("THIXRESCUE_SMART_DISK") is not { Length: > 0 } id)
        {
            return;
        }

        var disks = SystemDisks.List();
        var made = disks.Single(disk => disk.Id == id);
        Assert.True(made is { Bus: DiskBus.Virtual, IsSystem: false } && made.Size < 1L << 30, $"{made.Bus} {made.Size}");
        var before = Sum(id);
        foreach (var disk in disks)
        {
            using var port = WindowsSmartPort.Open(disk.Id);
            Assert.NotNull(port);
            var identity = port.ReadScsi(SmartCommand.Identity);
            Assert.True(identity is { Length: >= 16 } && (identity[0] & 0x1F) == 0, $"{disk.Id} does not say what it is"); // the way to the disk works
            output.WriteLine($"{disk.Id} {disk.Model}, {disk.Bus}: {System.Text.Encoding.ASCII.GetString(identity, 8, Math.Min(24, identity.Length - 8)).Trim()}");
            foreach (var table in Enum.GetValues<SmartTable>())
            {
                output.WriteLine($"  {table}: ATA {Show(port.ReadAta(table))}, SAT 16 {Show(port.ReadScsi(SmartCommand.Packed(table)))}, SAT 12 {Show(port.ReadScsi(SmartCommand.PackedShort(table)))}");
            }

            foreach (var page in Enum.GetValues<SasPage>())
            {
                output.WriteLine($"  {page}: {Show(port.ReadScsi(SmartCommand.Log(page)))}");
            }

            output.WriteLine($"  defects: {Show(port.ReadScsi(SmartCommand.GrownDefects(false)))}, {Show(port.ReadScsi(SmartCommand.GrownDefects(true)))}; stuck: {port.IsStuck}");
            var health = SmartReader.ReadDirectly(port, DiskBus.Sas);
            output.WriteLine($"  in all: {health.Source}, {health.Verdict}, {health.Values.Count} values, {health.Temperature} °C, {health.PowerOnHours} h; without rights: {SystemDisks.ReadHealth(disk.Id).Source}");
        }

        Assert.Equal(before, Sum(id));

        // the program itself, as the app starts it
        var name = $"thixrescue-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var program = Process.Start(Path.Combine(AppContext.BaseDirectory, "ThixRescue.exe"), [SmartHost.Argument, name]);
        await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(30));
        using (var client = new ReaderClient(server))
        {
            Assert.Equal("This disk is not asked directly.", Assert.Throws<IOException>(() => client.AskHealth(made)).Message);
            foreach (var disk in disks.Where(SmartReader.MayAskDirectly))
            {
                var health = client.AskHealth(disk);
                output.WriteLine($"{disk.Id} through the program: {health.Source}, {health.Verdict}, {health.Values.Count} values");
            }
        }

        await program.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); // it goes with the app
        Assert.Equal(0, program.ExitCode);
        Assert.Equal(before, Sum(id));
    }

    private static string Show(byte[]? answer) => answer is null ? "–" : $"{answer.Length} bytes {Convert.ToHexString(answer.AsSpan(0, Math.Min(12, answer.Length)))}";

    private static string Sum(string id)
    {
        using var source = SystemDisks.Open(id);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long offset = 0; offset < source.Length; offset += 1 << 20)
        {
            hash.AppendData(((IBlockSource)source).Read(offset, (int)Math.Min(1 << 20, source.Length - offset)));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
