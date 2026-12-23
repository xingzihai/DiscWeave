// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DiscImageStudio.Dvd;

// A GRUB DVD volume with an uncompressed newc overlay. Its fixed-size
// descriptor is filled only after encoding, before publishing any output.
internal sealed class LivePrefix
{
    private readonly byte[] image;
    private readonly int offset;
    private readonly StreamProtection protection;
    internal uint IndexLba => (uint)(image.Length/2048+1);

    internal LivePrefix(string path, long length, StreamProtection ecc)
    {
        protection = ecc;
        if (length < 8L<<20 || length%2048 != 0 || ecc.Block != 65536 ||
            new FileInfo(path).Length is < 65536 or > 536870912)
            throw new ArgumentException("启动 ISO 需至少 8 MiB，按 2048 字节对齐，外层引导区上限为 512 MiB。");
        image = File.ReadAllBytes(path);
        var magic = "DIS_LIVE_SLOT_V1"u8;
        offset = image.AsSpan().IndexOf(magic);
        if (offset < 0 || offset != image.AsSpan().LastIndexOf(magic) ||
            (long)offset+96+ecc.BlockDigests.Length > image.Length || image.Length%2048 != 0 ||
            !image.AsSpan(32768,6).SequenceEqual("\u0001CD001"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(32768+80)) != image.Length/2048 ||
            BinaryPrimitives.ReadInt64LittleEndian(image.AsSpan(offset+16)) != length ||
            image.AsSpan(offset+56,40+ecc.BlockDigests.Length).ContainsAnyExcept((byte)0))
            throw new InvalidDataException("GRUB 卷或 initramfs 定位记录与输入不匹配。");
    }

    internal void Write(Stream output, byte[] index, string digest)
    {
        var slot = image.AsSpan(offset);
        if (!Convert.FromHexString(digest).AsSpan().SequenceEqual(slot.Slice(24,32)))
            throw new IOException("生成启动环境后原始 ISO 已变化。");
        BinaryPrimitives.WriteUInt32LittleEndian(slot[56..], IndexLba);
        BinaryPrimitives.WriteInt32LittleEndian(slot[60..], index.Length);
        SHA256.HashData(index,slot.Slice(64,32));
        protection.BlockDigests.CopyTo(slot[96..]);
        output.Position = 0;
        output.Write(image);
    }
}
