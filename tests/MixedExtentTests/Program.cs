// Run dotnet run --project tests/MixedExtentTests [-- --external].
// External checks require xorriso and 7z in PATH. Only generated test files are used.
using System.Diagnostics;
using System.Security.Cryptography;
using static DiscImageStudio.Iso.Iso9660ImageWriter;

const int Sector = LogicalSectorBytes, Count = 4096;
var temp = Directory.CreateTempSubdirectory("mixed-extent-");
try
{
    string folder = temp.CreateSubdirectory("TEST").FullName;
    var random = new Random(42);
    void Add(string name, int size)
    {
        byte[] content = new byte[size];
        random.NextBytes(content);
        File.WriteAllBytes(Path.Combine(folder, name), content);
    }

    const string large = "TEST/LARGE_PARTS_BOUNDARY_TEST.BIN";
    Add(Path.GetFileName(large), 1024 * Sector - 13);
    Add("OTHER_FILE_LONG_NAME.BIN", 1024 * Sector);
    Add("EMPTY", 0);
    Add("SMALL", 32 * Sector);
    Add("月.TXT", 32 * Sector + 1);
    var single = PlanMixed([folder], Count, "TEST");
    var plan = PlanMixed([folder], Count, "TEST", maxParts: 32);
    Check(plan.MetadataEndLbaExclusive > single.MetadataEndLbaExclusive);
    var files = MixedFiles(plan);
    var parts = new Dictionary<string, MixedExtent[]>
    {
        [large] = Enumerable.Range(0,32).Select(i => new MixedExtent((uint)(100 + (31-i)*40), 32)).ToArray(),
        ["TEST/OTHER_FILE_LONG_NAME.BIN"] = [new(1600, 1024)],
        ["TEST/EMPTY"] = [],
        ["TEST/SMALL"] = [new(2700,32)],
        ["TEST/月.TXT"] = [new(2800,32),new(3000,1)]
    };
    byte[] disc = new byte[Count * Sector];
    using MemoryStream stream = new(disc);
    Array.Fill(disc, (byte)0xAC);
    void Invalid(string path, params MixedExtent[] invalid)
    {
        var changed = new Dictionary<string, MixedExtent[]>(parts) { [path] = invalid };
        Expect<ArgumentException>(() => WriteMixedExtents(plan, changed, stream));
        Check(!disc.AsSpan().ContainsAnyExcept((byte)0xAC));
    }

    Invalid("TEST/EMPTY", new MixedExtent(100,0));
    Invalid("TEST/SMALL", new(3300,16),new(3400,16));
    Invalid("TEST/月.TXT", new(3000,0),new(3300,33));
    Invalid("TEST/月.TXT", new(2800,1),new(2800,32));
    Invalid("TEST/月.TXT", new MixedExtent(2701,33));
    Invalid("TEST/月.TXT", new MixedExtent(1,33));
    Invalid("TEST/月.TXT", new MixedExtent(4090,33));
    Invalid("TEST/月.TXT", new MixedExtent(3000,32));
    Invalid("TEST/月.TXT", new MixedExtent(3000,34));
    Invalid(large, Enumerable.Repeat(new MixedExtent(200,1),33).ToArray());
    Expect<ArgumentException>(() => WriteMixedExtents(single,parts,stream));
    Expect<ArgumentException>(() => PlanMixed([folder], Count, "TEST",33));
    Expect<OperationCanceledException>(() => WriteMixedExtents(plan,parts,stream,new CancellationToken(true)));
    Check(!disc.AsSpan().ContainsAnyExcept((byte)0xAC));

    WriteMixedExtents(plan,parts,stream);
    bool[] used = new bool[Count];
    foreach (var file in files)
    {
        byte[] data = File.ReadAllBytes(file.SourcePath);
        int offset = 0;
        foreach (var part in parts[file.RelativePath])
        {
            var span = disc.AsSpan((int)part.Start*Sector,(int)part.Sectors*Sector);
            int size = Math.Min(data.Length-offset,span.Length);
            Check(span[..size].SequenceEqual(data.AsSpan(offset,size)));
            Check(!span[size..].ContainsAnyExcept((byte)0));
            offset += size;
            Array.Fill(used, true, (int)part.Start,(int)part.Sectors);
        }
        Check(offset == data.Length);
    }
    for (int i = (int)plan.MetadataEndLbaExclusive; i < Count; i++)
        if (!used[i]) Check(!disc.AsSpan(i*Sector,Sector).ContainsAnyExcept((byte)0xAC));

    if (args.Contains("--external"))
    {
        string iso = Path.Combine(temp.FullName,"image.iso");
        File.WriteAllBytes(iso,disc);
        foreach (var mode in new[] { "ecma119","norock","7z" })
        {
            string output = Path.Combine(temp.FullName,mode);
            if (mode == "7z") Run("7z","x",iso,"-o" + output);
            else Run("xorriso","-read_fs",mode,"-indev","stdio:" + iso,"-osirrox","on","-extract","/",output);
            foreach (var file in files)
            {
                string path = mode == "ecma119" ? file.RelativePath.Replace('月', '_') : file.RelativePath;
                Check(Hash(file.SourcePath).SequenceEqual(Hash(Path.Combine(output, path))));
            }
            Check(Directory.GetFiles(output, "*", SearchOption.AllDirectories).Length == files.Count);
            Console.WriteLine($"All {files.Count} files matched after extraction ({mode}).");
        }
    }

    // The old API must match a one-section call against the same immutable layout.
    uint cursor = plan.MetadataEndLbaExclusive;
    var starts = new Dictionary<string,uint>();
    foreach (var file in files)
    {
        starts[file.RelativePath] = file.Sectors == 0 ? 0 : cursor;
        cursor += file.Sectors;
    }
    var contiguous = files.ToDictionary(f => f.RelativePath,
        f => f.Sectors == 0 ? Array.Empty<MixedExtent>() : [new MixedExtent(starts[f.RelativePath], f.Sectors)]);
    using var copy = new MemoryStream((byte[])disc.Clone());
    WriteMixed(plan,starts,stream);
    WriteMixedExtents(plan,contiguous,copy);
    Check(disc.SequenceEqual(copy.ToArray()));
    File.AppendAllText(Path.Combine(folder, "SMALL"), "changed");
    Expect<IOException>(() => WriteMixedExtents(plan,parts,stream));
    Check(disc.SequenceEqual(copy.ToArray()));
    Console.WriteLine("ISO multi-extent tests passed.");
}
finally
{
    // xorriso restores the ISO directories with read-only permissions.
    if (!OperatingSystem.IsWindows())
        foreach (var dir in temp.EnumerateDirectories("*", SearchOption.AllDirectories))
            dir.UnixFileMode |= UnixFileMode.UserWrite;
    temp.Delete(recursive:true);
}

static void Check(bool ok)
{
    if (!ok) throw new InvalidOperationException("ISO verification failed.");
}

static void Expect<T>(Action action) where T:Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T)}");
}

static byte[] Hash(string path) => SHA256.HashData(File.ReadAllBytes(path));

static void Run(string tool, params string[] args)
{
    ProcessStartInfo start = new(tool) { UseShellExecute = false };
    foreach (var arg in args) start.ArgumentList.Add(arg);
    using var p = Process.Start(start)!;
    p.WaitForExit();
    Check(p.ExitCode == 0);
}
