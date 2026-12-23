// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DiscImageStudio.Dvd;

// Preserve every sector of an optical ISO, including the system area and
// appended partitions. Do not infer a distro or modify its startup scripts.
internal static class OpticalPassthrough
{
    const int Sector = 2048;
    private static uint U32(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt32LittleEndian(b);
    private static ushort U16(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt16LittleEndian(b);

    private static (string Label, uint Catalog, string[] Platforms) Inspect(FileStream file)
    {
        byte[] buffer = new byte[Sector];
        long sectors = file.Length / Sector;
        string? label = null;
        uint catalog = 0;
        for (int i = 16; i < Math.Min(80, sectors); i++)
        {
            file.Position = (long)i * Sector;
            file.ReadExactly(buffer);
            if (!buffer.AsSpan(1,5).SequenceEqual("CD001"u8)) continue;
            if (buffer[0] == 255) break;
            if (buffer[0] == 1)
            {
                uint volume = U32(buffer.AsSpan(80));
                if (volume == 0 || volume > sectors || U16(buffer.AsSpan(128)) != Sector)
                    throw new InvalidDataException("ISO 9660 卷长度或扇区大小不匹配。");
                label = Encoding.ASCII.GetString(buffer,40,32).TrimEnd(' ', '\0');
            }
            if (buffer[0] == 0 && buffer.AsSpan(7,32).StartsWith("EL TORITO SPECIFICATION"u8))
                catalog = U32(buffer.AsSpan(71));
        }
        if (label == null || catalog == 0 || catalog >= sectors)
            throw new InvalidDataException("没有找到 ISO 9660 和 El Torito 光盘启动目录。若只需保存镜像，请选择纠错归档。");
        file.Position = (long)catalog * Sector;
        byte[] entries = new byte[(int)Math.Min(32 * Sector,file.Length-file.Position)];
        file.ReadExactly(entries);
        int sum = 0;
        for (int i = 0; i < 32; i+=2) sum += U16(entries.AsSpan(i));
        if ((sum & 65535) != 0 || entries[0] != 1 || entries[30] != 0x55 || entries[31] != 0xaa)
            throw new InvalidDataException("El Torito 启动目录校验失败。");
        var platforms = new HashSet<string>();
        void Entry(int at, int platform)
        {
            if (entries[at] == 0 || entries[at] == 0x44) return;
            uint lba = U32(entries.AsSpan(at+8));
            long bytes = (long)U16(entries.AsSpan(at+6))*512;
            if (entries[at] != 0x88 || lba == 0 || lba >= sectors ||
                ((long)lba * Sector + bytes > file.Length && !(platform == 0xef && bytes == 65535L*512)))
                throw new InvalidDataException("El Torito 引导项无效或越界。");
            platforms.Add(platform switch { 0 => "BIOS", 0xef => "UEFI", _ => $"ID {platform:X2}" });
        }
        Entry(32, entries[1]);
        int p = 64;
        while (p + 32 <= entries.Length && entries[p] is 0x90 or 0x91)
        {
            bool last = entries[p] == 0x91;
            int count = U16(entries.AsSpan(p+2)), platform = entries[p+1];
            p += 32;
            if (count == 0 || count > (entries.Length-p)/32)
                throw new InvalidDataException("El Torito 引导项数量超出支持范围。");
            for (int i = 0; i < count; i++,p+=32) Entry(p,platform);
            if (last) break;
        }
        if (platforms.Count == 0) throw new InvalidDataException("光盘目录没有可启动的引导项。");
        return (label,catalog,platforms.ToArray());
    }

    internal static object Export(DvdBlend.Request req, string preview, string map, string? target,
        Action<double,string> progress, CancellationToken token)
    {
        using var source = new FileStream(req.BootIso!,FileMode.Open,FileAccess.Read,FileShare.Read);
        long length = source.Length;
        int end = req.Geometry.Sectors;
        if (length % Sector != 0 || length < 18*Sector || length >= (long)end*Sector)
            throw new ArgumentException("请选择按 2048 字节对齐且小于盘片容量的可启动光盘 ISO。");
        var info = Inspect(source);
        int first = (int)(length / Sector);
        progress(.10,"解析光盘启动目录并计算外圈可绘区域");
        var art = new BlendArtwork(req.Geometry);
        art.Sample(req with { FitAnnulus=true, InnerFraction=req.Geometry.Inner/req.Geometry.Outer,
                               OuterFraction=1 },first,end,token);
        var used = new byte[end];
        Array.Fill(used,(byte)1,0,first);
        long marked = 0;
        for (int i = first; i < end; i++) marked += art.Cost[i];
        progress(.38,"预览保留原镜像后的外圈图案");
        art.Render(preview,map,used,token);
        string? digest = null;
        if (target != null)
        {
            using var output = new FileStream(target,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
            art.Write(output,used,first,end,v=>progress(.45+.30*v,"绘制外圈"),token);
            string Prefix(Stream input, bool copy)
            {
                input.Position = 0;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buf = new byte[1<<20];
                for (long left=length; left>0;)
                {
                    token.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(left,buf.Length);
                    input.ReadExactly(buf.AsSpan(0,n));
                    hash.AppendData(buf,0,n);
                    if (copy) output.Write(buf,0,n);
                    left -= n;
                }
                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            progress(.76,"逐字节保留原有启动镜像");
            output.Position = 0;
            digest = Prefix(source,true);
            output.Flush(true);
            progress(.88,"比对原镜像和成品前段 SHA-256");
            if (source.Length != length || Prefix(output,false) != digest || Prefix(source,false) != digest)
                throw new IOException("镜像源发生变化或前段校验失败。");
        }
        return new {format=req.Format, label=info.Label, catalog=info.Catalog, sha256=digest,
            first, end, geometry=req.Geometry,
            stats=new {fileBytes=length, fileCount=1, platforms=info.Platforms, artworkStartMm=art.Radius(first),
                artworkSectors=end-first, totalSectors=end, placedSectors=first, changedSectors=0, markedSamples=marked}};
    }
}
