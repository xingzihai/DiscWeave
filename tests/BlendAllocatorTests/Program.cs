// Offline, in-memory tests. Run with dotnet run -c Release --project tests/BlendAllocatorTests
using System.Diagnostics;
using DiscImageStudio.Dvd;
using MixedFile = DiscImageStudio.Iso.Iso9660ImageWriter.MixedFile;

static void Check(bool valid)
{
    if (!valid) throw new InvalidOperationException("Allocator invariant failed.");
}

static int[] Compare(ushort[] cost, int first, IEnumerable<int> sizes, string? label = null)
{
    var files = sizes.Select((n,i) => new MixedFile($"{i:D6}", "", n * 2048L, (uint)n)).ToArray();
    ushort[] original = (ushort[])cost.Clone();
    var timer = Stopwatch.StartNew();
    var packed = BlendAllocator.Place(files, first, cost, default);
    long packedTime = timer.ElapsedMilliseconds;
    timer.Restart();
    var spread = BlendAllocator.Place(files, first, cost, default, spread: true);
    long spreadTime = timer.ElapsedMilliseconds;
    var repeat = BlendAllocator.Place(files.Reverse().ToArray(), first, cost, default, true);
    Check(original.SequenceEqual(cost));
    Check(packed.Count == files.Length && spread.Count == files.Length);
    bool[] used = new bool[cost.Length];
    int[] before = new int[32], after = new int[32];
    long lost = 0;
    foreach (var file in files)
    {
        int a = (int)packed[file.RelativePath], b = (int)spread[file.RelativePath];
        Check(b == repeat[file.RelativePath]);
        if (file.Sectors == 0)
        {
            Check(a == 0 && b == 0);
            continue;
        }
        Check(b >= first && b + file.Sectors <= cost.Length);
        for (int i = 0; i < file.Sectors; i++)
        {
            Check(!used[b+i]);
            used[b+i] = true;
            Check(a == b || (cost[a+i] == 0 && cost[b+i] == 0));
            lost += cost[b+i];
            before[(a+i-first)*32/(cost.Length-first)]++;
            after[(b+i-first)*32/(cost.Length-first)]++;
        }
    }
    if (label != null)
        Console.WriteLine($"{label}: {before.Count(x => x > 0)} -> {after.Count(x => x > 0)} bins, " +
            $"peak {before.Max()} -> {after.Max()}, lost {lost} both, {packedTime} -> {spreadTime} ms");
    return after;
}

Compare([], 0, [0,0]);
Compare(new ushort[121], 20, [100,1,0]);
Compare([0,0,1,0,1,0], 0, [1,1,1,1]);
Compare(Enumerable.Repeat((ushort)1, 8192).ToArray(), 9, Enumerable.Range(1,90), "Distinct sizes");
var random = new Random(476);
for (int n = 0; n < 3000; n++)
{
    int first = random.Next(30), remaining = random.Next(1,800);
    ushort[] map = new ushort[remaining + first];
    for (int i = first; i < map.Length; i++)
        if (random.Next(1 + n % 30) == 0) map[i] = (ushort)random.Next(1,257);
    List<int> sizes = [0];
    while (remaining > 0 && random.Next(30) > 0)
    {
        int size = random.Next(1,Math.Min(remaining,30)+1);
        sizes.Add(size);
        remaining -= size;
    }
    Compare(map,first,sizes);
}
Console.WriteLine("3000 randomized layouts passed.");
const int firstSector = 8192;
var disc = new ushort[firstSector + 2_240_000];
var bins = Compare(disc,firstSector,Enumerable.Repeat(1,83),"Grey, 83 files");
Check(bins.Max() - bins.Min() <= 1);
bins = Compare(disc,firstSector,Enumerable.Repeat(1,83).Prepend(70000),"Grey, one large + 83 tiny");
Check(bins.All(x => x > 0));
bins = Compare(disc,firstSector,Enumerable.Repeat(1,100000),"Grey, 100k files");
Check(bins.Max() == bins.Min());
for (int i = firstSector; i < disc.Length; i += 1000)
    Array.Fill(disc,(ushort)256,i+500,500);
bins = Compare(disc,firstSector,Enumerable.Repeat(1,100000),"Striped, 100k files");
Check(bins.Max() - bins.Min() <= 5);
for (int i = firstSector; i < disc.Length; i++) disc[i] = (ushort)(i % 2);
Compare(disc,firstSector,Enumerable.Repeat(1,100000),"Alternating, 100k files");
