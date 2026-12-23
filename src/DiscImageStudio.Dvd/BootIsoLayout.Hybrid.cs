using System.Text;
using DiscImageStudio.Iso;
using MixedFile = DiscImageStudio.Iso.Iso9660ImageWriter.MixedFile;
using Extent = DiscImageStudio.Iso.Iso9660ImageWriter.MixedExtent;

namespace DiscImageStudio.Dvd;

internal sealed partial class BootIsoLayout
{
    private readonly UdfImageWriter.LayoutPlan? bridge;

    internal static bool IsPackage(MixedFile file) =>
        file.RelativePath.StartsWith("pool/", StringComparison.Ordinal);

    internal static bool CanScatter(MixedFile file, bool fullSize) => IsPackage(file) ||
        (fullSize && file.RelativePath == "casper/ubuntu-server-minimal.squashfs");

    private void WriteHybrid(IReadOnlyDictionary<string, Extent[]> extents, Stream output, CancellationToken token)
    {
        var buffer = new byte[1024 * 1024];
        var omit = new HashSet<int>();
        foreach (var (old, file) in files)
        {
            Extent[] parts = extents[file.RelativePath];
            long bytes = 0;
            source.Position = (long)old * Size;
            foreach (var part in parts)
            {
                if (part.Start < DrawingStart || (long)part.Start + part.Sectors > End)
                    throw new InvalidDataException("文件超出 UDF 数据区。");
                output.Position = (long)part.Start * Size;
                for (long left = (long)part.Sectors * Size; left > 0;)
                {
                    token.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(left, buffer.Length);
                    source.ReadExactly(buffer.AsSpan(0, count));
                    output.Write(buffer, 0, count);
                    left -= count;
                    bytes += count;
                }
            }
            if (bytes != (long)file.Sectors * Size) throw new InvalidDataException(file.RelativePath);
            int length = checked((int)file.Length);
            if (file.RelativePath == "casper/initrd")
            {
                // Supply a short initramfs extension in the ISO view only.
                // The mounted UDF copy still ends at the original byte count.
                byte[] extra = CasperExtension();
                int aligned = (length + 3) & ~3;
                if (aligned + extra.Length > bytes) throw new InvalidDataException("initrd padding exhausted");
                output.Position = (long)parts.Single().Start * Size + length;
                output.Write(new byte[aligned - length]);
                output.Write(extra);
                length = aligned + extra.Length;
            }
            foreach (var (offset, origin) in links[old])
            {
                if (origin != 0) continue;
                if (IsPackage(file) || parts.Length > 1) omit.Add(offset - 2);
                else
                {
                    Both32(offset, checked((int)parts.Single().Start));
                    Both32(offset + 8, length);
                }
            }
        }
        CheckOriginal(token);
        UpdatePartitions();
        // Keep ISO and Joliet directory locations and their path tables.
        // Remove records whose payload exists only in the UDF namespace.
        CompactRecords(omit);
        // Discard the redundant offset-16 ISO descriptors and trees.
        header.AsSpan(32 * Size, 3 * Size).Clear();
        header.AsSpan(238 * Size, (441 - 238) * Size).Clear();
        header.AsSpan(619 * Size, (797 - 619) * Size).Clear();
        output.Position = 0;
        output.Write(header);
        output.Position = (long)End * Size;
        output.Write(tail);
        UdfImageWriter.WriteBootBridge(bridge!, extents, output, token);
    }

    private void CompactRecords(HashSet<int> omit)
    {
        foreach (int sector in omit.Select(p => p / Size).Distinct())
        {
            int begin = sector * Size, dest = begin;
            for (int i = begin; i < begin + Size && header[i] != 0;)
            {
                int n = header[i];
                if (!omit.Contains(i))
                {
                    header.AsSpan(i, n).CopyTo(header.AsSpan(dest));
                    dest += n;
                }
                i += n;
            }
            header.AsSpan(dest, begin + Size - dest).Clear();
        }
    }

    // The stock klibc fstype helper sees CD001 first. Retain both original
    // premount hooks and ask blkid to detect the UDF view on optical drives.
    private static byte[] CasperExtension()
    {
        const string script = """
            /scripts/casper-premount/10driver_updates "$@"
            [ -e /conf/param.conf ] && . /conf/param.conf
            /scripts/casper-premount/20iso_scan "$@"
            [ -e /conf/param.conf ] && . /conf/param.conf
            modprobe udf
            get_fstype() {
                case "$1" in
                    /dev/sr*) /sbin/blkid -s TYPE -o value "$1" 2>/dev/null; return ;;
                esac
                local FSTYPE FSSIZE
                eval $(fstype < "$1")
                if [ "$FSTYPE" != unknown ]; then echo "$FSTYPE"
                else /sbin/blkid -s TYPE -o value "$1" 2>/dev/null; fi
            }
            """;
        return PremountArchive(Encoding.ASCII.GetBytes(script.ReplaceLineEndings("\n") + "\n"));
    }

    private static byte[] PremountArchive(byte[] script, byte[]? decoder = null, byte[]? chunks = null)
    {
        using var archive = new MemoryStream();
        void Pad() { while (archive.Length % 4 != 0) archive.WriteByte(0); }
        void Entry(string name, byte[] content, uint mode)
        {
            archive.Write("070701"u8);
            uint[] fields = [1, mode, 0, 0, 1, 0, (uint)content.Length, 0, 0, 0, 0, (uint)name.Length + 1, 0];
            foreach (uint field in fields) archive.Write(Encoding.ASCII.GetBytes(field.ToString("x8")));
            archive.Write(Encoding.ASCII.GetBytes(name));
            archive.WriteByte(0);
            Pad();
            archive.Write(content);
            Pad();
        }
        Entry("scripts/casper-premount/ORDER", script, 0x81a4);
        if (decoder != null)
            Entry(chunks == null ? "usr/bin/dis-restore" : "usr/bin/dis-stream", decoder, 0x81ed);
        if (chunks != null) Entry("etc/dis-chunks", chunks, 0x81a4);
        Entry("TRAILER!!!", [], 0);
        return archive.ToArray();
    }
}
