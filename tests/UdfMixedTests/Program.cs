// Offline synthetic fixtures only. Add --stress for 200001 extents and ~1.2 GB temporary space.
// Supply a new directory after --stress to retain the fixture for other readers.
using static DiscImageStudio.Iso.UdfImageWriter;
using static System.Buffers.Binary.BinaryPrimitives;
using Part = DiscImageStudio.Iso.Iso9660ImageWriter.MixedExtent;

bool stress = args.Contains("--stress");
string? target = args.SingleOrDefault(arg => arg != "--stress");
if (target != null && Directory.Exists(target)) throw new ArgumentException("Target directory already exists.");
var temp = target != null ? Directory.CreateDirectory(target) : Directory.CreateTempSubdirectory("mixed-udf-");
try
{
    var folder = temp.CreateSubdirectory("sample").FullName;
    var large = Path.Combine(temp.FullName, "chain.bin");
    File.WriteAllBytes(Path.Combine(folder, "空.txt"), []);
    WriteData(Path.Combine(folder, "边界.bin"), 487);
    WriteData(large, stress ? 200001 : 234);
    uint count = stress ? 410000u : 4096u;
    var plan = PlanMixed([folder, large], count, "CHAIN");
    var files = MixedFiles(plan);
    Expect<ArgumentException>(() => PlanMixed([folder, folder], count, "CHAIN"));
    Expect<ArgumentException>(() => PlanMixed([folder, large], MinimumVolumeSectors, "CHAIN"));

    // The shared directory writer still supports the original forward-only layouts.
    foreach (bool outer in new[] { false, true })
    {
        var legacy = Plan(folder, 4096, "SEQUENTIAL", filesAtOuterRing: outer);
        using MemoryStream sequential = new();
        WriteSequentialPrefix(legacy, sequential, legacy.DrawingStartLba);
        sequential.Position = (long)legacy.DrawingEndLbaExclusive * LogicalSectorBytes;
        WriteSequentialSuffix(legacy, sequential, legacy.DrawingEndLbaExclusive);
        Check(sequential.Length == 4096L * LogicalSectorBytes);
        CheckTag(sequential.GetBuffer().AsSpan(256 * LogicalSectorBytes, LogicalSectorBytes).ToArray(), 2, 256);
    }

    uint start = plan.DrawingStartLba;
    Dictionary<string, Part[]> extents = [];
    foreach (var f in files)
    {
        extents.Add(f.RelativePath, Enumerable.Range(0, (int)f.Sectors)
            .Select(i => new Part(start + 2 * (uint)i, 1)).ToArray());
        start += 2 * f.Sectors;
    }
    using FileStream image = new(Path.Combine(temp.FullName, "chain.udf"), FileMode.CreateNew, FileAccess.ReadWrite);
    image.SetLength((long)count * LogicalSectorBytes);
    byte[] pattern = Enumerable.Repeat((byte)0x5a, 128 * 1024).ToArray();
    for (long i = 0; i < image.Length; i += pattern.Length)
        image.Write(pattern.AsSpan(0, (int)Math.Min(image.Length - i, pattern.Length)));
    void Invalid(params Part[] invalid)
    {
        var bad = new Dictionary<string, Part[]>(extents) { ["sample/边界.bin"] = invalid };
        Expect<ArgumentException>(() => WriteMixedExtents(plan, bad, image));
        Check(image.Position == image.Length);
    }
    Invalid(new Part(start, 486));
    Invalid(new Part(start, 488));
    Invalid(new Part(plan.DrawingStartLba, 487));
    Invalid(new Part(1, 487));
    Invalid(new Part(plan.DrawingEndLbaExclusive - 486, 487));
    Invalid(new Part(start, 0));
    Expect<OperationCanceledException>(() => WriteMixedExtents(plan, extents, image, new CancellationToken(true)));
    WriteMixedExtents(plan, extents, image);
    image.Flush();

    // Walk file entries and continuation blocks directly from the image. These fixtures
    // all have distinct file sizes, so no directory parser is needed to match a source.
    byte[] page = new byte[LogicalSectorBytes], payload = new byte[LogicalSectorBytes];
    byte[] expected = new byte[LogicalSectorBytes];
    bool[] used = new bool[count];
    HashSet<uint> seen = [];
    int verified = 0;
    for (uint i = 2; i < plan.FileCount + plan.DirectoryCount + 2; i++)
    {
        uint lbn = i;
        ReadBlock(image, plan.PartitionStartLba + lbn, page);
        CheckTag(page, 261, lbn);
        if (page[27] != 5) continue;
        var file = files.Single(f => (ulong)f.Length == ReadUInt64LittleEndian(page.AsSpan(56)));
        Check(ReadUInt64LittleEndian(page.AsSpan(64)) == file.Sectors);
        using var input = File.OpenRead(file.SourcePath);
        int header = 176, index = 0;
        while (true)
        {
            int end = header + (int)ReadUInt32LittleEndian(page.AsSpan(header - 4));
            Check(end <= LogicalSectorBytes && end == 16 + ReadUInt16LittleEndian(page.AsSpan(10)));
            uint next = 0;
            for (int pos = header; pos < end; pos += 8)
            {
                uint length = ReadUInt32LittleEndian(page.AsSpan(pos));
                uint address = ReadUInt32LittleEndian(page.AsSpan(pos + 4));
                if (length == 0xc0000800)
                {
                    Check(pos + 8 == end && address > 0 && seen.Add(address));
                    next = address;
                    break;
                }
                uint sector = plan.PartitionStartLba + address;
                Check(sector == extents[file.RelativePath][index++].Start && !used[sector]);
                used[sector] = true;
                Check(length == Math.Min(input.Length - input.Position, LogicalSectorBytes));
                input.ReadExactly(expected.AsSpan(0, (int)length));
                expected.AsSpan((int)length).Clear();
                ReadBlock(image, sector, payload);
                Check(payload.AsSpan().SequenceEqual(expected));
            }
            if (next == 0) break;
            header = 24;
            ReadBlock(image, plan.PartitionStartLba + next, page);
            CheckTag(page, 258, next);
            Check(ReadUInt32LittleEndian(page.AsSpan(16)) == 0);
        }
        Check(index == file.Sectors && input.Position == input.Length);
        verified++;
    }
    Check(verified == files.Count);
    for (uint pos = plan.DrawingStartLba; pos < plan.DrawingEndLbaExclusive; pos++)
    {
        if (used[pos]) continue;
        ReadBlock(image, pos, payload);
        Check(!payload.AsSpan().ContainsAnyExcept((byte)0x5a));
    }
    Console.WriteLine($"Verified {verified} UDF files, {seen.Count} AED blocks and all unused picture sectors.");
    if (target == null)
    {
        File.AppendAllText(large, "changed");
        Expect<IOException>(() => WriteMixedExtents(plan, extents, image));
    }
}
finally
{
    if (target == null) temp.Delete(recursive: true);
}

static void ReadBlock(FileStream image, uint lba, byte[] data)
{
    image.Position = (long)lba * LogicalSectorBytes;
    image.ReadExactly(data);
}

static void CheckTag(byte[] page, ushort tag, uint lbn)
{
    Check(ReadUInt16LittleEndian(page) == tag && ReadUInt32LittleEndian(page.AsSpan(12)) == lbn);
    Check((byte)(page.Take(16).Sum(b => b) - page[4]) == page[4]);
    int end = 16 + ReadUInt16LittleEndian(page.AsSpan(10));
    Check(!page.AsSpan(end).ContainsAnyExcept((byte)0));
    ushort crc = 0;
    for (int i = 16; i < end; i++)
    {
        crc ^= (ushort)(page[i] << 8);
        for (int j = 0; j < 8; j++)
            crc = (ushort)((crc << 1) ^ ((crc & 0x8000) != 0 ? 0x1021 : 0));
    }
    Check(crc == ReadUInt16LittleEndian(page.AsSpan(8)));
}

static void Check(bool ok)
{
    if (!ok) throw new InvalidDataException("UDF mixed-layout verification failed.");
}

static void Expect<T>(Action action) where T: Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T)}");
}

static void WriteData(string path, int sectors)
{
    using FileStream output = new(path, FileMode.CreateNew, FileAccess.Write);
    byte[] buffer = new byte[LogicalSectorBytes];
    Random random = new(42);
    for (int i = 0; i < sectors; i++)
    {
        random.NextBytes(buffer);
        output.Write(buffer.AsSpan(0, i + 1 == sectors ? buffer.Length - 17 : buffer.Length));
    }
}
