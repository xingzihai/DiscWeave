using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DiscImageStudio.Iso;
using MixedFile = DiscImageStudio.Iso.Iso9660ImageWriter.MixedFile;

namespace DiscImageStudio.Dvd;

// A sequential file stream striped through gray 8-byte groups. The ISO view
// exposes ordinary contiguous parts, a checked index, and the portable decoder.
internal sealed class SlotArchive : IDisposable
{
    private readonly BootIsoLayout? ram;
    private bool GuardedFiles => config.Format is "guard-archive" or "linux-live";
    private readonly LivePrefix? prefix;
    private uint IndexLba => prefix?.IndexLba ?? (ram == null ? 64u : 816u);
    private const int PartBytes = 1 << 30;
    private readonly DvdBlend.Request config;
    private readonly UdfImageWriter.LayoutPlan source;
    private readonly MixedFile[] files;
    private readonly string[] directories;
    private readonly string[] hashes;
    private readonly int end;
    private readonly byte[] mask;
    private int first, current;
    private long remaining;
    private StreamProtection? protection;
    private FileStream? input;
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    internal SlotArchive(DvdBlend.Request request, CancellationToken token, BootIsoLayout? ram = null)
    {
        this.ram = ram;
        config = request;
        end = request.Geometry.Sectors;
        source = UdfImageWriter.PlanMixed(request.Inputs, (uint)end, request.Label);
        files = UdfImageWriter.MixedFiles(source).ToArray();
        directories = source.Nodes.Skip(1).Where(n => n.IsDirectory).Select(UdfImageWriter.RelativeName).ToArray();
        foreach (var path in directories.Concat(files.Select(f => f.RelativePath)))
            if (path.Length > 4096 || path.Contains('\\') || path.Contains(':'))
                throw new ArgumentException($"归档解码器不支持该文件名或路径长度。{path}");
        hashes = Enumerable.Repeat(new string('0', 64), files.Length).ToArray();
        remaining = source.FileBytes;
        if (GuardedFiles) protection = new StreamProtection(remaining);
        if (request.Format == "linux-live")
            prefix = new LivePrefix(request.BootPrefix!, remaining, protection!);
        mask = new byte[checked(end * 32)];
        UdfImageWriter.ValidateSources(source, token);
    }

    private byte[] Manifest()
    {
        var entries = files.Select((f,i) => new { path = f.RelativePath, size = f.Length, sha256 = hashes[i] });
        if (GuardedFiles)
            return JsonSerializer.SerializeToUtf8Bytes(new { directories, files = entries, guard = protection!.ArchiveInfo() });
        return JsonSerializer.SerializeToUtf8Bytes(new { directories, files = entries });
    }

    internal void Export(string preview, string map, string report, string? target,
        Action<double,string> progress, CancellationToken token)
    {
        var art = new BlendArtwork(config.Geometry);
        progress(.08, "按 8 字节采样全尺寸图案");
        int stop = ram?.End ?? end;
        double zoom = config.FitInk ? art.FitInk(config, stop) : 1;
        art.Sample(config with { Scale = zoom }, 0, end, token);
        ram?.PlaceBootstrap(art.Cost);
        int bootStart = ram?.RamStart ?? end, bootStop = ram?.RamStop ?? end;
        int level = 0;
        long initialInk = GuardedFiles ? art.Cost.Sum(x => (long)x) : 0;
        if (GuardedFiles) remaining += protection!.Extra;
        int manifestSize = Manifest().Length;
        if (manifestSize > (32 << 20)) throw new ArgumentException("归档清单过大。");
        byte[] index;
        int indexSize, indexSectors;
        while (true)
        {
            progress(.23, level == 0 ? "压缩灰色位置索引" : "灰区不足，均匀增加灰色采样并重新核算容量");
            if (level > 0) art.AddGray(level,token);
            Parallel.For(0, stop, new ParallelOptions { CancellationToken = token }, lba =>
            {
                if (lba >= bootStart && lba < bootStop) return;
                var span = mask.AsSpan(lba * 32, 32);
                if (art.Cost[lba] == 0) { span.Fill(255); return; }
                if (art.Cost[lba] == 256) return;
                for (int bin = 0; bin < 256; bin++)
                    if (art.IsGray(lba, bin)) span[bin >> 3] |= (byte)(1 << (bin & 7));
            });
            using var packed = new MemoryStream();
            using (var z = new ZLibStream(packed, CompressionLevel.Fastest, true)) z.Write(mask);
            index = packed.ToArray();
            indexSize = checked(56 + index.Length + manifestSize);
            indexSectors = (indexSize+2047)/2048;
            first = (int)IndexLba + indexSectors * (GuardedFiles ? 2 : 1);
            if (!GuardedFiles || !config.AutoGray) break;
            if (remaining > (end - (long)IndexLba)*2048)
                throw new ArgumentException("原始文件和校验数据已经超出整张光盘容量。");
            long ink = 0;
            for (int i=first; i<end; i++) ink += art.Cost[i];
            long shortage = remaining - ((end - (long)first)*2048 - ink*8);
            if (shortage <= 0 || level == 256) break;
            level = (int)Math.Min(256,level + Math.Max(1,(shortage*32 + initialInk-1)/Math.Max(1,initialInk)));
        }
        if (first >= bootStart) throw new ArgumentException("索引超出盘片容量。");
        long converted = GuardedFiles ? initialInk - art.Cost.Sum(x => (long)x) : 0;
        if (initialInk > 0 && initialInk == converted)
            throw new ArgumentException("数据占满了所有笔画，请减少文件后再试。");
        int lastInk = Array.FindLastIndex(art.Cost, cost => cost > 0);
        double outerMarginMm = lastInk < 0 ? config.Geometry.Outer - config.Geometry.Inner :
            config.Geometry.Outer - art.Radius(lastInk + 1);
        int gray = 0, largest = 0, run = 0, usedSectors = 0, shared = 0;
        long marked = 0, capacity = 0, mixedBytes = 0, outside = 0;
        var used = new byte[end];
        for (int i = 0; i < first; i++) { used[i] = 2; outside += art.Cost[i]; }
        if (prefix != null) Array.Fill(used, (byte)1, 0, (int)IndexLba-1);
        for (int i = stop; i < end; i++) { used[i] = 1; outside += art.Cost[i]; }
        if (ram != null && outside != 0)
            throw new ArgumentException($"引导区与 {outside:N0} 个笔画采样点重叠。请在画布内外边缘留出灰色。");
        for (int i = first; i < stop; i++)
        {
            if (i >= bootStart && i < bootStop)
            {
                used[i] = 1;
                run = 0;
                continue;
            }
            int ink = art.Cost[i];
            if (ink == 0) { gray++; largest = Math.Max(largest, ++run); } else run = 0;
            marked += ink;
            int slots = (256 - ink) * 8;
            if (slots > 0 && capacity < remaining)
            {
                used[i] = 3;
                usedSectors++;
                if (ink != 0) { shared++; mixedBytes += Math.Min(remaining - capacity, slots); }
            }
            capacity += slots;
        }
        if (remaining > capacity)
            throw new ArgumentException($"原尺寸灰色空间仅 {capacity:N0} 字节，还缺 {remaining - capacity:N0} 字节。请减少文件或扩大灰区。");
        if (config.Format == "guard-boot")
        {
            protection = new StreamProtection(mask, first, end, indexSize, capacity, remaining, used);
            remaining += protection.Extra;
            usedSectors = used.Count(v => v == 3);
        }
        progress(.38, protection == null ? "预览笔画与归档数据共用的扇区" : $"已预留 {protection.K}+5 纠错组和双份索引");
        art.Render(preview, map, used, token);
        bool saved = target != null;
        if (target != null)
        {
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            art.Write(output, used, first, stop, v => progress(.48 + v * .47, protection == null ? "交织写入图案和原始文件" : "交织写入图案、文件与纠删码"), token, this);
            if (remaining != 0) throw new InvalidDataException("Incomplete archive stream");
            ReadPayload(Span<byte>.Empty, token);
            UdfImageWriter.ValidateSources(source, token);
            byte[] manifest = Manifest();
            if (manifest.Length != manifestSize) throw new InvalidDataException("Manifest length changed");
            WriteHeader(output, manifest, index, token);
            output.Flush(true);
        }
        var stats = new { fileBytes = source.FileBytes, fileCount = files.Length, selectedScale = zoom, outerMarginMm, lastInk,
            strategy = "archive", totalSectors = end, metadataSectors = first + end - stop + bootStop - bootStart,
            bootstrapStart = prefix == null ? bootStart : 0, bootstrapEnd = prefix == null ? bootStop : (int)IndexLba-1,
            bootProfile = config.BootProfile, indexLba = IndexLba, graySectors = gray,
            largestGrayRun = largest, placedSectors = usedSectors, changedSectors = 0, markedSamples = marked,
            lostSamples = 0, reservedSamples = outside, sharedSectors = shared, mixedBytes,
            recoveryBytes = GuardedFiles ? protection!.Extra : protection?.ReservedBytes ?? 0,
            protectionBlock = protection?.Block, protectionColumns = protection?.K, protectionGroups = protection?.Groups,
            indexCopies = protection == null ? 1 : 2, convertedSamples = converted, initialInk,
            grayBytes = capacity, indexBytes = indexSize, maskBytes = mask.Length, compressedMaskBytes = index.Length };
        File.WriteAllText(report, JsonSerializer.Serialize(new { format = config.Format, stats, first, end,
            geometry = config.Geometry, label = config.Label, bytesPerSample = 8, directories,
            files = files.Select((f,i) => new { relativePath = f.RelativePath, length = f.Length, sha256 = saved ? hashes[i] : null }) }));
    }

    private void ReadPayload(Span<byte> dest, CancellationToken token)
    {
        while (current < files.Length)
        {
            var f = files[current];
            if (dest.IsEmpty && f.Length != 0) return;
            token.ThrowIfCancellationRequested();
            input ??= new FileStream(f.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.SequentialScan);
            if (input.Length != f.Length) throw new IOException("归档时输入文件大小发生改变。");
            int n = (int)Math.Min(dest.Length, f.Length - input.Position);
            input.ReadExactly(dest[..n]);
            protection?.Append(dest[..n], token);
            hash.AppendData(dest[..n]);
            dest = dest[n..];
            remaining -= n;
            if (input.Position != f.Length) return;
            input.Dispose();
            input = null;
            hashes[current++] = Convert.ToHexString(hash.GetHashAndReset());
        }
        if (!dest.IsEmpty)
        {
            if (protection == null) throw new EndOfStreamException();
            protection.Read(dest);
            remaining -= dest.Length;
        }
    }

    internal void Fill(byte[] bytes, int start, int stop, CancellationToken token)
    {
        // Batch adjacent gray runs to avoid one read per sampling point.
        int begin = -1;
        int from = start * 32, to = stop * 32;
        for (int p = from; p < to && remaining > 0; p++)
        {
            int offset = (p - from) * 64;
            int bits = mask[p];
            if (bits == 255) { if (begin < 0) begin = offset; continue; }
            if (bits == 0 && begin < 0) continue;
            for (int j = 0; j < 8; j++, offset += 8)
            {
                if ((bits & (1 << j)) != 0) { if (begin < 0) begin = offset; }
                else if (begin >= 0)
                {
                    ReadPayload(bytes.AsSpan(begin, (int)Math.Min(remaining, offset - begin)), token);
                    begin = -1;
                }
            }
        }
        if (begin >= 0 && remaining > 0)
            ReadPayload(bytes.AsSpan(begin, (int)Math.Min(remaining, (to - from) * 64 - begin)), token);
    }

    private void WriteHeader(FileStream output, byte[] manifest, byte[] index, CancellationToken token)
    {
        using var stream = typeof(SlotArchive).Assembly.GetManifestResourceStream("restore.py")!;
        using var reader = new MemoryStream();
        stream.CopyTo(reader);
        var entries = new Dictionary<string,(uint Start,int Length)>();
        void Put(string name, uint sector, byte[] data)
        {
            entries.Add(name,(sector,data.Length));
            output.Position = (long)sector * 2048;
            output.Write(data);
        }
        Put("README.TXT", 32, Encoding.UTF8.GetBytes(
            (GuardedFiles ? "Disc Image Studio  |  Protected archive v2. Keep both INDEX.BIN and BACKUP.BIN.\r\n" :
                            "Disc Image Studio  |  Gray archive v1\r\n") +
            "Keep all parts together. With Python 3.10+ run: python3 RESTORE.PY NEW_FOLDER\r\n" +
            "Or use a trusted local restore.py NEW_FOLDER --image disc.iso\r\n" +
            "The destination must be new. Each file is checked using SHA-256.\r\n" +
            "这是数据归档盘。请将所有分卷与索引放在同一目录，用 Python 3 运行 RESTORE.PY 并指定新目录。\r\n" +
            (GuardedFiles ? "本盘有纠错数据。还原时会自动尝试修复并核验文件，请保留两份索引。\r\n" : "")));
        if (reader.Length > (63-36)*2048) throw new InvalidDataException("还原工具超出预留空间。");
        Put("RESTORE.PY", 36, reader.ToArray());
        byte[] header = new byte[56 + manifest.Length + index.Length];
        if (GuardedFiles) "DISGRAY2"u8.CopyTo(header);
        else "DISGRAY1"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), first);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), end);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), manifest.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(20), index.Length);
        manifest.CopyTo(header, 56);
        index.CopyTo(header, 56 + manifest.Length);
        SHA256.HashData(header).CopyTo(header, 24);
        Put("INDEX.BIN", IndexLba, header);
        if (GuardedFiles)
        {
            uint copy = IndexLba + (uint)((header.Length + 2047) / 2048);
            Put("BACKUP.BIN", copy, header);
            Span<byte> locator = stackalloc byte[16];
            "DISDIR02"u8.CopyTo(locator);
            BinaryPrimitives.WriteUInt32LittleEndian(locator[8..],copy);
            BinaryPrimitives.WriteUInt32LittleEndian(locator[12..],~copy);
            output.Position = (IndexLba-1)*2048L;
            output.Write(locator);
        }
        if (prefix != null)
        {
            prefix.Write(output, header, hashes[0]);
            return;
        }
        if (ram != null)
        {
            ram.WriteRam(output, token);
            protection?.WriteMetadata(output, header, hashes[0]);
            return;
        }
        int part = 0;
        for (int sector = first; sector < end; sector += PartBytes / 2048)
            entries.Add($"SLOT{part++:00}.BIN", ((uint)sector, (int)Math.Min(PartBytes, (long)(end - sector) * 2048)));
        Iso9660ImageWriter.WriteArchiveDirectory((uint)end, config.Label, output, entries, token);
    }

    public void Dispose() { input?.Dispose(); hash.Dispose(); }
}
