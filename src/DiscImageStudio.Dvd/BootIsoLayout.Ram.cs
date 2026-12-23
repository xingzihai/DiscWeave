using System.Text;
using MixedFile = DiscImageStudio.Iso.Iso9660ImageWriter.MixedFile;

namespace DiscImageStudio.Dvd;

internal sealed partial class BootIsoLayout
{
    private byte[]? ramArchive;
    private byte[] RamArchive => ramArchive ??= PremountArchive(
        Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Resource(chunkHashes == null ? "ram-premount.sh" : "stream-premount.sh")).ReplaceLineEndings("\n") + "\n"),
        Resource(chunkHashes == null ? "dis-restore" : "dis-stream"), chunkHashes);

    private static byte[] Resource(string name)
    {
        using var stream = typeof(BootIsoLayout).Assembly.GetManifestResourceStream(name)
            ?? throw new NotSupportedException("8 字节混排启动需要 Linux x64 版本的还原器。");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static bool Bootstrap(MixedFile f) =>
        f.RelativePath.StartsWith("boot/", StringComparison.Ordinal) ||
        f.RelativePath.StartsWith("EFI/", StringComparison.OrdinalIgnoreCase) ||
        f.RelativePath is "casper/initrd" or "casper/vmlinuz" or ".disk/info";

    private int BootLength(MixedFile f) => checked(f.RelativePath == "casper/initrd"
        ? (((int)f.Length + 3) & ~3) + RamArchive.Length : (int)f.Length);

    internal int RamStart { get; private set; }
    internal int RamStop { get; private set; }

    internal void PlaceBootstrap(ushort[] ink)
    {
        int length = Files.Where(Bootstrap).Sum(f => (BootLength(f) + Size - 1) / Size);
        // Prefer the outer gap when it exists. Otherwise tuck the boot
        // tree into a complete gray run, leaving the EFI partition fixed.
        int run = 0;
        for (int i = End - 1; i >= First; i--)
        {
            run = ink[i] == 0 ? run + 1 : 0;
            if (run < length) continue;
            RamStart = i;
            RamStop = i + length;
            return;
        }
        throw new ArgumentException("没有足够的连续灰区存放启动文件。请在内圈或外圈留出灰色。");
    }

    // Four ISO directory trees describe just the conventional bootstrap.
    // After the kernel starts, casper sees the restored, unmodified original.
    internal void WriteRam(Stream output, CancellationToken token)
    {
        int sector = RamStart;
        var omit = new HashSet<int>();
        var buffer = new byte[1024 * 1024];
        foreach (var (old, file) in files)
        {
            if (!Bootstrap(file))
            {
                foreach (var (offset, _) in links[old]) omit.Add(offset - 2);
                continue;
            }
            int length = BootLength(file);
            foreach (var (offset, origin) in links[old])
            {
                Both32(offset, sector - origin);
                Both32(offset + 8, length);
            }
            source.Position = (long)old * Size;
            output.Position = (long)sector * Size;
            for (long left = file.Length; left > 0;)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(left, buffer.Length);
                source.ReadExactly(buffer.AsSpan(0, count));
                output.Write(buffer, 0, count);
                left -= count;
            }
            if (file.RelativePath == "casper/initrd")
            {
                while (output.Position % 4 != 0) output.WriteByte(0);
                output.Write(RamArchive);
            }
            sector += (length + Size - 1) / Size;
        }
        if (sector != RamStop) throw new InvalidDataException("引导区长度不匹配。");
        CheckOriginal(token);
        UpdatePartitions();
        CompactRecords(omit);
        output.Position = 0;
        output.Write(header);
        output.Position = (long)End * Size;
        output.Write(tail);
    }
}
