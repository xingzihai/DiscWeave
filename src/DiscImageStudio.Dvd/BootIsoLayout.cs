using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DiscImageStudio.Iso;
using MixedFile = DiscImageStudio.Iso.Iso9660ImageWriter.MixedFile;
using Extent = DiscImageStudio.Iso.Iso9660ImageWriter.MixedExtent;

namespace DiscImageStudio.Dvd;

/// <summary>Import the validated Ubuntu Server hybrid layout. All payload and
/// boot code comes from the original file. Never extract files or execute them.</summary>
internal sealed partial class BootIsoLayout : IDisposable
{
    internal const string SourceDigest = "CC8A95CDE20F6CED61A322420DE00F10CC3C90CED545DAA46CB9C1A117F1D927";
    private const int Size = 2048;
    private const int OldEfi = 1426880;
    private const int TailSectors = 2740;
    private const int Catalog = 798;
    private const int Bios = 799;
    // The catalog and GRUB BIOS extent stay at their original addresses.
    internal const int First = 815;
    private readonly FileStream source;
    private const int Chunk = 256 * 1024;
    private readonly byte[]? chunkHashes;
    private readonly byte[] header = new byte[First * Size];
    private readonly byte[] tail;
    private readonly Dictionary<int, List<(int Record, int Origin)>> links = [];
    private readonly Dictionary<int, MixedFile> files = [];
    private readonly HashSet<int> visited = [];
    private readonly int volume;
    internal int End => volume - tail.Length / Size;
    internal int DrawingStart => (int?)bridge?.DrawingStartLba ?? First;
    internal string Label => Encoding.ASCII.GetString(header, 16 * Size + 40, 32).TrimEnd();
    internal IReadOnlyList<MixedFile> Files { get; }

    internal BootIsoLayout(string path, int sectors, CancellationToken token, bool hybrid = false, bool onDemand = false)
    {
        if (sectors < OldEfi + TailSectors)
            throw new ArgumentException("启动 ISO 超过盘片容量。");
        volume = sectors;
        if (onDemand) chunkHashes = new byte[32 * (((OldEfi + TailSectors) * (long)Size + Chunk - 1) / Chunk)];
        // Leave a gap after the EFI system partition for the second UDF anchor.
        tail = new byte[(TailSectors + (hybrid ? 128 : 0)) * Size];
        source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            CheckOriginal(token);
            source.Position = 0;
            source.ReadExactly(header);
            source.Position = (long)OldEfi * Size;
            source.ReadExactly(tail.AsSpan(0, TailSectors * Size));
            if (hybrid)
            {
                tail.AsSpan(TailSectors * Size - 512, 512).CopyTo(tail.AsSpan(tail.Length - 512));
                tail.AsSpan(2574 * Size, (TailSectors - 2574) * Size).Clear();
            }
            foreach (var (vd, origin) in new[] { (18, 0), (16, 0), (32, 16), (33, 16) })
            {
                visited.Clear();
                ReadDirectory(vd * Size + 156, origin, "", vd == 18);
            }
            if (files.Count != 828 || links.Count != files.Count ||
                links.Values.Any(records => records.Count != 4))
                throw new InvalidDataException("启动 ISO 的四棵目录树不匹配。");
            Files = files.Values.OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToArray();
            if (hybrid) bridge = UdfImageWriter.PlanBootBridge(Files, (uint)sectors, (uint)End, Label);
        }
        catch { source.Dispose(); throw; }
    }

    private void CheckOriginal(CancellationToken token)
    {
        if (source.Length == (long)(OldEfi + TailSectors) * Size)
        {
            source.Position = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[chunkHashes == null ? 1024 * 1024 : Chunk];
            int n, part = 0;
            while ((n = source.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)) > 0)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, n);
                if (chunkHashes != null)
                    SHA256.HashData(buffer.AsSpan(0, n), chunkHashes.AsSpan(32 * part++, 32));
            }
            if (Convert.ToHexString(hash.GetHashAndReset()) == SourceDigest) return;
        }
        throw new InvalidDataException("尚未支持该启动布局。请选择 Ubuntu Server 26.04.1 LTS amd64 官方原版 ISO。");
    }

    private void ReadDirectory(int record, int origin, string prefix, bool names)
    {
        int start = (origin + Read32(record + 2)) * Size;
        int end = start + Read32(record + 10);
        if (end > Catalog * Size || !visited.Add(start))
            throw new InvalidDataException("无效的目录范围。");
        for (int i = start; i < end;)
        {
            int length = header[i];
            if (length == 0) { i = (i / Size + 1) * Size; continue; }
            int pos = i;
            i += length;
            int n = header[pos + 32];
            if (n == 1 && header[pos + 33] <= 1) continue;
            string name = names ? prefix + Encoding.BigEndianUnicode.GetString(header, pos + 33, n) : "";
            if ((header[pos + 25] & 2) != 0)
            {
                ReadDirectory(pos, origin, name + "/", names);
                continue;
            }
            int lba = origin + Read32(pos + 2);
            int bytes = Read32(pos + 10);
            if (bytes == 0 || lba is Catalog or Bios) continue;
            uint sectors = (uint)((bytes + Size - 1L) / Size);
            if (lba < First || lba + sectors > OldEfi)
                throw new InvalidDataException("文件落在保留区。");
            if (names)
            {
                files.Add(lba, new MixedFile(name, source.Name, bytes, sectors));
                links.Add(lba, []);
            }
            if (!files.TryGetValue(lba, out var item) || item.Length != bytes)
                throw new InvalidDataException("目录引用不一致。");
            links[lba].Add((pos + 2, origin));
        }
    }

    private int Read32(int offset) => BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(offset));
    private void Both32(int offset, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(offset), value);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(offset + 4), value);
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xedb88320u;
        }
        return ~crc;
    }

    private void UpdatePartitions()
    {
        long last = volume * 4L - 1;
        long efi = End * 4L;
        // Keep the protective MBR partition's starting LBA (1) at offset 454.
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(458), (uint)last);
        Both32(16 * Size + 80, volume);
        Both32(18 * Size + 80, End);
        Both32(32 * Size + 80, End - 16);
        Both32(33 * Size + 80, End - 16);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(Catalog * Size + 104), End);
        var table = header.AsSpan(1024, 248 * 128);
        BinaryPrimitives.WriteInt64LittleEndian(table[40..], efi - 1);
        BinaryPrimitives.WriteInt64LittleEndian(table[160..], efi);
        BinaryPrimitives.WriteInt64LittleEndian(table[168..], efi + 10295);
        BinaryPrimitives.WriteInt64LittleEndian(table[288..], efi + 10296);
        BinaryPrimitives.WriteInt64LittleEndian(table[296..], last - 64);
        table.CopyTo(tail.AsSpan(tail.Length - 63 * 512));
        uint crc = Crc32(table);
        foreach (bool primary in new[] { true, false })
        {
            var h = primary ? header.AsSpan(512, 92) : tail.AsSpan(tail.Length - 512, 92);
            BinaryPrimitives.WriteInt64LittleEndian(h[24..], primary ? 1 : last);
            BinaryPrimitives.WriteInt64LittleEndian(h[32..], primary ? last : 1);
            BinaryPrimitives.WriteInt64LittleEndian(h[48..], last - 63);
            BinaryPrimitives.WriteInt64LittleEndian(h[72..], primary ? 2 : last - 62);
            BinaryPrimitives.WriteUInt32LittleEndian(h[88..], crc);
            h.Slice(16, 4).Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(h[16..], Crc32(h));
        }
    }

    internal void Write(IReadOnlyDictionary<string, Extent[]> extents, Stream output, CancellationToken token)
    {
        if (bridge != null)
        {
            WriteHybrid(extents, output, token);
            return;
        }
        var buffer = new byte[1024 * 1024];
        uint next = First;
        foreach (var (old, file) in files.OrderBy(p => extents[p.Value.RelativePath].Single().Start))
        {
            var e = extents[file.RelativePath].Single();
            if (e.Start < next || e.Sectors != file.Sectors || e.Start + e.Sectors > End)
                throw new InvalidDataException("启动 ISO 文件位置无效。");
            next = e.Start + e.Sectors;
            foreach (var (offset, origin) in links[old])
                Both32(offset, (int)e.Start - origin);
            source.Position = (long)old * Size;
            output.Position = (long)e.Start * Size;
            for (long left = (long)e.Sectors * Size; left > 0;)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(left, buffer.Length);
                source.ReadExactly(buffer.AsSpan(0, count));
                output.Write(buffer, 0, count);
                left -= count;
            }
        }
        CheckOriginal(token);
        UpdatePartitions();
        output.Position = 0;
        output.Write(header);
        output.Position = (long)End * Size;
        output.Write(tail);
    }

    public void Dispose() => source.Dispose();
}
