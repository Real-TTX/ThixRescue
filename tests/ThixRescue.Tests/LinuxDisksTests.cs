using System.Diagnostics;
using ThixRescue.Core.Infrastructure.Disks;

namespace ThixRescue.Tests;

/// <summary>What lsblk says becomes disks, and the ones the system needs are never offered.</summary>
public sealed class LinuxDisksTests
{
    private const string Listing = """
        {"blockdevices":[
          {"name":"/dev/nvme0n1","size":1000204886016,"type":"disk","model":"Samsung SSD 990 PRO","serial":"S1","tran":"nvme","rota":false,"rm":false,"ro":false,"log-sec":512,"pttype":"gpt","children":[
            {"name":"/dev/nvme0n1p1","size":536870912,"type":"part","fstype":"vfat","mountpoint":"/boot/efi"},
            {"name":"/dev/nvme0n1p2","size":999000000000,"type":"part","fstype":"crypto_LUKS","children":[
              {"name":"/dev/mapper/root","size":999000000000,"type":"crypt","fstype":"btrfs","uuid":"abc","mountpoint":"/"}]}]},
          {"name":"/dev/sda","size":4000787030016,"type":"disk","vendor":"ATA","model":"WDC WD40","serial":"S2","tran":"sata","rota":true,"rm":false,"ro":false,"log-sec":512,"fstype":"btrfs","uuid":"abc"},
          {"name":"/dev/sdb","size":2000398934016,"type":"disk","vendor":"ATA","model":"ST2000","serial":"S3","tran":"sata","rota":true,"rm":false,"ro":false,"log-sec":512,"children":[
            {"name":"/dev/sdb1","size":2000398934016,"type":"part","fstype":"ext4","label":"Alt","mountpoint":"/mnt/my disk"}]},
          {"name":"/dev/sdc","size":31457280000,"type":"disk","vendor":"SanDisk","model":"Ultra","serial":"S4","tran":"usb","rota":true,"rm":true,"ro":false,"log-sec":512},
          {"name":"/dev/sdd","size":0,"type":"disk","model":"Card Reader","tran":"usb","rm":true}]}
        """;

    private const string Mounts = "/dev/mapper/root / btrfs rw 0 0\n/dev/nvme0n1p1 /boot/efi vfat rw 0 0\n/dev/sdb1 /mnt/my\\040disk ext4 rw 0 0\n";

    [Fact]
    public void Disks_of_the_system_are_needed_and_the_others_are_not()
    {
        var disks = LinuxDisks.Parse(Listing, Mounts);
        Assert.Equal(["/dev/sda", "/dev/sdb", "/dev/sdc", "/dev/nvme0n1"], disks.Select(disk => disk.Id)); // the empty reader is left out
        Assert.True(disks.Single(disk => disk.Id == "/dev/nvme0n1").IsNeeded); // through the encryption
        Assert.True(disks.Single(disk => disk.Id == "/dev/sda").IsNeeded); // the second disk of the same btrfs, mounted nowhere itself
        Assert.False(disks.Single(disk => disk.Id == "/dev/sdb").IsNeeded);
        Assert.False(disks.Single(disk => disk.Id == "/dev/sdc").IsNeeded);
    }

    [Fact]
    public void A_folder_somebody_needs_makes_its_disk_needed()
    {
        Assert.True(LinuxDisks.Parse(Listing, Mounts, "/mnt/my disk/images").Single(disk => disk.Id == "/dev/sdb").IsNeeded);
        Assert.False(LinuxDisks.Parse(Listing, Mounts, "/home/anna").Single(disk => disk.Id == "/dev/sdb").IsNeeded);
    }

    [Fact]
    public void Without_a_known_root_every_fixed_disk_is_needed()
    {
        var disks = LinuxDisks.Parse(Listing.Replace("\"mountpoint\":\"/\"", "\"mountpoint\":null"), "overlay / overlay rw 0 0\n");
        Assert.All(disks.Where(disk => disk.Bus != "usb"), disk => Assert.True(disk.IsNeeded, disk.Id));
    }

    [Theory]
    [InlineData("/dev/sda", true)]
    [InlineData("/dev/nvme0n1", true)]
    [InlineData("/dev/sda1", false)]
    [InlineData("/dev/nvme0n1p2", false)]
    [InlineData("/dev/loop0", false)]
    [InlineData("/dev/sda; rm", false)]
    [InlineData("/etc/passwd", false)]
    public void Only_a_whole_disk_is_a_disk(string id, bool isDisk) => Assert.Equal(isDisk, LinuxDisks.IsDevice(id));

    /// <summary>pkexec asks the system to end it together with the thread that started it; setpriv does the same without asking for a password.</summary>
    [Fact]
    public void The_password_question_stays_when_the_thread_behind_it_ends()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var start = new ProcessStartInfo("setpriv", ["--pdeathsig", "TERM", "sh", "-c", "sleep 1; echo done"]) { UseShellExecute = false, RedirectStandardOutput = true };
        Process? process = null;
        var thread = new Thread(() => process = LinuxDisks.StartAndStay(start));
        thread.Start();
        thread.Join();
        using (process)
        {
            Assert.Equal("done", process!.StandardOutput.ReadToEnd().Trim());
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
    }
}
