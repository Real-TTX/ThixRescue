#:property PublishAot=false
#:property Nullable=disable
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

// Which disks belong together, without any metadata? Per sample window every disk is a vector over GF(2);
// the null space of these vectors IS the list of redundancy groups (mirror = 2 disks, RAID 5 = all members, RAID 6 = all members but the one holding Q).
const int DiskSize = 24 << 20, Window = 4096;
var rnd = new Random(42);
var disks = new List<(string Array, int Slot, byte[] Data)>();

byte[] Content(int size, int seed) // 25 % empty, 25 % text, 50 % compressed, in extents of 16 KiB … 1 MiB
{
    var r = new Random(seed); var b = new byte[size]; var p = 0;
    while (p < size)
    {
        var len = Math.Min(size - p, (r.Next(1, 65)) * 16384); var kind = r.Next(4);
        if (kind >= 2) r.NextBytes(b.AsSpan(p, len));
        else if (kind == 1) for (var i = 0; i < len; i++) b[p + i] = (byte)" etaoinshrdlucmf\nwypvbgkjqxz"[r.Next(28)];
        p += len;
    }
    return b;
}
static byte Mul2(byte v) => (byte)((v << 1) ^ ((v & 0x80) != 0 ? 0x1d : 0));

void Raid(string name, int n, int parity, int chunk, int seed, int missing = -1, double stale = 0)
{
    var dataDisks = n - parity; var data = Content(DiskSize * dataDisks, seed);
    var members = Enumerable.Range(0, n).Select(_ => new byte[DiskSize]).ToArray();
    for (var s = 0; s < DiskSize / chunk; s++)
    {
        var p = parity == 0 ? -1 : n - 1 - s % n; var q = parity == 2 ? (p + 1) % n : -1;
        for (var d = 0; d < dataDisks; d++)
        {
            var disk = parity == 0 ? d : ((parity == 2 ? q : p) + 1 + d) % n; // left symmetric
            Buffer.BlockCopy(data, (s * dataDisks + d) * chunk, members[disk], s * chunk, chunk);
        }
        if (parity >= 1) for (var i = 0; i < chunk; i++)
        {
            byte x = 0, y = 0;
            for (var d = dataDisks - 1; d >= 0; d--) { var v = data[(s * dataDisks + d) * chunk + i]; x ^= v; y = (byte)(Mul2(y) ^ v); }
            members[p][s * chunk + i] = x; if (q >= 0) members[q][s * chunk + i] = y;
        }
        if (rnd.NextDouble() < stale) rnd.NextBytes(members[rnd.Next(n)].AsSpan(s * chunk, chunk));
    }
    for (var i = 0; i < n; i++) if (i != missing) lock (disks) disks.Add((name, i, members[i]));
}

Raid("A: RAID5 x4, 3% stale", 4, 1, 65536, 1, stale: .03);
Raid("B: RAID6 x5", 5, 2, 131072, 2);
Raid("C: RAID5 x3", 3, 1, 524288, 3);
Raid("D: RAID5 x5, one missing", 5, 1, 65536, 4, missing: 2);
Raid("E: RAID6 x6, one missing", 6, 2, 65536, 5, missing: 1);
Raid("F: RAID0 x2", 2, 0, 65536, 6);
{ var m = Content(DiskSize, 7); disks.Add(("G: RAID1 x2", 0, m)); disks.Add(("G: RAID1 x2", 1, (byte[])m.Clone())); }
disks.Add(("H: single", 0, Content(DiskSize, 8)));
var shuffled = disks.OrderBy(_ => rnd.Next()).ToArray(); var count = shuffled.Length;

var watch = Stopwatch.StartNew(); const int Samples = 3000; var votes = new Dictionary<uint, int>(); var usable = 0;
var offsets = Enumerable.Range(0, Samples).Select(_ => rnd.Next(DiskSize / Window) * Window).ToArray();
Parallel.ForEach(offsets, offset =>
{
    var rows = new ulong[count][]; var combo = new uint[count]; var alive = new List<int>();
    for (var d = 0; d < count; d++)
    {
        var w = shuffled[d].Data.AsSpan(offset, Window);
        if (w.IndexOfAnyExcept((byte)0) < 0) continue;          // empty: says nothing
        rows[d] = MemoryMarshal.Cast<byte, ulong>(w).ToArray(); combo[d] = 1u << d; alive.Add(d);
    }
    var pivots = new List<(int Row, int Word, ulong Bit)>(); var found = new List<uint>();
    foreach (var d in alive)
    {
        foreach (var (row, word, bit) in pivots) if ((rows[d][word] & bit) != 0) { Xor(rows[d], rows[row]); combo[d] ^= combo[row]; }
        var at = Array.FindIndex(rows[d], v => v != 0);
        if (at < 0) found.Add(combo[d]); else pivots.Add((d, at, rows[d][at] & (~rows[d][at] + 1)));
    }
    lock (votes) { usable++; foreach (var f in found) votes[f] = votes.GetValueOrDefault(f) + 1; }
});
static void Xor(ulong[] a, ulong[] b) { for (var i = 0; i < a.Length; i++) a[i] ^= b[i]; }

Console.WriteLine($"{count} disks, {Samples} windows of 4 KiB = {Samples * 4 / 1024} MiB read per disk, {watch.ElapsedMilliseconds} ms of computing");
string Who(uint set) => string.Join(", ", Enumerable.Range(0, count).Where(d => (set >> d & 1) != 0).GroupBy(d => shuffled[d].Array).Select(g => $"{g.Key} slots[{string.Join(' ', g.Select(d => shuffled[d].Slot).Order())}]"));
var strong = votes.Where(v => v.Value >= Samples / 100).OrderByDescending(v => v.Value).ToList();
foreach (var v in strong) Console.WriteLine($"  {v.Value,5}x  {BitOperations.PopCount(v.Key)} disks  {Who(v.Key)}");
Console.WriteLine($"weak sets (<1%): {votes.Count - strong.Count}, most votes {votes.Where(v => v.Value < Samples / 100).Select(v => v.Value).DefaultIfEmpty(0).Max()}");
var mixed = strong.Count(v => Enumerable.Range(0, count).Where(d => (v.Key >> d & 1) != 0).Select(d => shuffled[d].Array).Distinct().Count() > 1);
Console.WriteLine($"strong sets mixing two arrays: {mixed}");
var seen = strong.Aggregate(0u, (a, v) => a | v.Key);
Console.WriteLine("without a group: " + string.Join(" | ", Enumerable.Range(0, count).Where(d => (seen >> d & 1) == 0).GroupBy(d => shuffled[d].Array).Select(g => $"{g.Key} ({g.Count()})")));
bool Mixes(uint set) => Enumerable.Range(0, count).Where(d => (set >> d & 1) != 0).Select(d => shuffled[d].Array).Distinct().Count() > 1;
Console.WriteLine($"weak sets mixing two arrays: {votes.Count(v => v.Value < Samples / 100 && Mixes(v.Key))}");
// the groups as the app would show them: strong sets that share a disk are one array
var groups = new List<uint>();
foreach (var v in strong) { var g = v.Key; foreach (var o in groups.Where(o => (o & g) != 0).ToList()) { g |= o; groups.Remove(o); } groups.Add(g); }
Console.WriteLine("groups:"); foreach (var g in groups) Console.WriteLine($"  {BitOperations.PopCount(g)} disks  {Who(g)}");
