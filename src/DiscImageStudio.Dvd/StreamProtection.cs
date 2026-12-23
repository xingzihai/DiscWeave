// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace DiscImageStudio.Dvd;

// DISFEC01 v1. The conventional reader ignores everything after the inner ISO.
// Only complete aligned gray windows may store the two recovery directories.
internal sealed class StreamProtection
{
    private const long BootLength = 2_927_861_760L;
    private readonly long Length;
    private const int Sector = 2048, Window = 16, Unit = Window * Sector;
    private const int M = 5;
    internal readonly int Block, K, Groups;
    private readonly int Column, Padding, TableSize;
    internal readonly int Extra;
    private readonly int[] anchors;
    private readonly int[][] index;
    private readonly int[][][] tables;
    private readonly int end;
    private readonly List<int> windows;
    private byte[] column = [], tail = [];
    private readonly byte[] hashes;
    internal ReadOnlySpan<byte> BlockDigests => hashes;
    private bool finalized;
    private int filled, processed, sent;
    internal int ReservedBytes => Extra + (windows.Count + 2) * Unit;

    // Shorten small groups rather than padding every archive to the Ubuntu size.
    // The original boot reader still requires its exact 100 x 447 matrix.
    internal StreamProtection(long payload)
    {
        if (payload < 0 || payload > 2300000L * Sector) throw new ArgumentException("文件超过 DVD 容量。");
        Length = payload;
        int block = Sector;
        while (block < 65536 && payload > 100L*block) block *= 2;
        Block = block;
        int blocks = (int)Math.Max(1, (payload + Block - 1) / Block);
        Groups = (blocks + 99) / 100;
        K = (blocks + Groups - 1) / Groups;
        Column = Block * Groups;
        Padding = (int)((long)Column * K - Length);
        TableSize = (K + M) * Groups * 32;
        Extra = Padding + M * Column;
        hashes = new byte[TableSize];
        anchors = [];
        index = [];
        tables = [];
        windows = [];
    }

    internal object ArchiveInfo() => new { version = 2, block = Block, k = K, m = M, groups = Groups,
                                          padding = Padding, digests = hashes };

    internal StreamProtection(byte[] mask, int first, int end, int indexSize,
                              long capacity, long payload, byte[] used) : this(payload)
    {
        this.end = end;
        if (payload != BootLength || K != 100 || Groups != 447 || end < 16384 || end % Window != 0)
            throw new ArgumentException("自动修复仅支持已验证的 Ubuntu Server 26.04.1 amd64 和完整 DVD 布局。");
        int indexCount = (indexSize + Unit - 1) / Unit;
        int tableCount = (TableSize + Unit - 1) / Unit;
        int need = indexCount + tableCount * 2 + 2;
        long deficit = Length + Extra + need * Unit - capacity;
        if (deficit > 0)
            throw new ArgumentException($"加入 100+5 校验和备用索引还缺 {deficit:N0} 字节，请扩大灰色区域。");
        long offset = 0;
        int stop = first;
        for (; stop < end && offset < Length + Extra; stop++)
        {
            int count = 0;
            for (int i = 0; i < 32; i++) count += BitOperations.PopCount((uint)mask[stop*32+i]);
            if (count > 0) used[stop] = 3;
            offset += count * 8;
        }
        if (offset < Length + Extra) throw new InvalidDataException("灰区索引长度不符。");
        var slots = new List<int>();
        for (int i = Math.Max((stop + Window - 1) / Window * Window, end - 16384); i < end; i += Window)
            if (!mask.AsSpan(i*32, Window*32).ContainsAnyExcept((byte)255)) slots.Add(i);
        if (slots.Count < need)
            throw new ArgumentException($"盘尾 32 MiB 内还缺 {(need-slots.Count)*Unit:N0} 字节的对齐灰区，请增加外圈的连续灰色。");
        anchors = [slots[0], slots[^1]];
        windows = slots.GetRange(1, need - 2);
        foreach (int lba in anchors.Concat(windows)) Array.Fill(used, (byte)3, lba, Window);
        int cursor = 0;
        int[][] Runs(int count)
        {
            var runs = new List<int[]>();
            for (int i = 0; i < count; i++)
            {
                int lba = windows[cursor++];
                if (runs.Count != 0 && runs[^1][1] == lba) runs[^1][1] += Window;
                else runs.Add([lba, lba + Window]);
            }
            return runs.ToArray();
        }
        index = Runs(indexCount);
        tables = [Runs(tableCount), Runs(tableCount)];
        if (112 + windows.Count * 2 > Sector || Header(indexSize, new byte[32], new byte[32]).Length > Unit-Sector)
            throw new ArgumentException("盘尾元数据过于零散，无法保存修复目录。");
    }

    private static byte Multiply(int a, int b)
    {
        int result = 0;
        for (; b != 0; b >>= 1)
        {
            if ((b & 1) != 0) result ^= a;
            a <<= 1;
            if ((a & 256) != 0) a ^= 0x11d;
        }
        return (byte)result;
    }

    private void DigestColumn(byte[] data, int offset, byte[] table, int col)
    {
        for (int g = 0; g < Groups; g++)
            SHA256.HashData(data.AsSpan(offset + g*Block, Block), table.AsSpan((col*Groups+g)*32,32));
    }

    // Accumulate one column as SlotArchive reads the source. No extra input pass.
    internal void Append(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        if (bytes.IsEmpty) return;
        if (column.Length == 0)
        {
            column = new byte[Column];
            tail = new byte[Extra];

        }
        while (!bytes.IsEmpty)
        {
            int n = Math.Min(bytes.Length, Column-filled);
            bytes[..n].CopyTo(column.AsSpan(filled));
            bytes = bytes[n..];
            filled += n;
            if (processed == K-1 && filled == Column-Padding)
            {
                column.AsSpan(filled).Clear();
                filled = Column;
            }
            if (filled != Column) continue;
            if (processed >= K) throw new InvalidDataException("纠错组输入超长。");
            DigestColumn(column, 0, hashes, processed);
            Parallel.For(0, M, new ParallelOptions { CancellationToken = token }, row =>
            {
                int inverse = 1;
                while (Multiply((K+row)^processed, inverse) != 1) inverse++;
                Span<byte> lut = stackalloc byte[256];
                for (int j = 0; j < 256; j++) lut[j] = Multiply(j, inverse);
                var dst = tail.AsSpan(Padding + row*Column,Column);
                for (int j = 0; j < dst.Length; j++) dst[j] ^= lut[column[j]];
            });
            filled = 0;
            processed++;
        }
    }

    internal void Read(Span<byte> dest)
    {
        if (!finalized)
        {
            if (Length == 0)
            {
                tail = new byte[Extra];
                DigestColumn(tail,0,hashes,0);
                processed = 1;
            }
            if (processed != K || filled != 0) throw new InvalidDataException("纠错数据未完整生成。");
            for (int p = 0; p < M; p++) DigestColumn(tail, Padding + p*Column, hashes, K+p);
            column = [];
            finalized = true;
        }
        tail.AsSpan(sent, dest.Length).CopyTo(dest);
        sent += dest.Length;
    }

    // Preserve the Python decoder's canonical JSON field order.
    private byte[] Header(int size, byte[] indexDigest, byte[] tableDigest)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new {
            anchors, block = Block, bytes = Length, end, groups = Groups, index, index_bytes = size,
            index_sha256 = Convert.ToHexStringLower(indexDigest), k = K, m = M,
            source = BootIsoLayout.SourceDigest.ToLowerInvariant(),
            table_sha256 = Convert.ToHexStringLower(tableDigest), tables, version = 1
        });
        byte[] header = new byte[44 + data.Length];
        "DISFEC01"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), data.Length);
        SHA256.HashData(data, header.AsSpan(12,32));
        data.CopyTo(header,44);
        return header;
    }

    internal void WriteMetadata(Stream output, byte[] primary, string sourceHash)
    {
        if (sent != Extra || sourceHash != BootIsoLayout.SourceDigest)
            throw new InvalidDataException("纠错数据不完整或源 ISO 已变化。");
        int cursor = 0;
        void Save(ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                output.Position = (long)windows[cursor++] * Sector;
                int n = Math.Min(Unit,data.Length);
                output.Write(data[..n]);
                data = data[n..];
            }
        }
        Save(primary);
        Save(hashes);
        Save(hashes);
        byte[] indexHash = SHA256.HashData(primary), tableHash = SHA256.HashData(hashes);
        var header = Header(primary.Length, indexHash, tableHash);
        byte[] live = new byte[Sector];
        "DISLIVE1"u8.CopyTo(live);
        BinaryPrimitives.WriteInt32LittleEndian(live.AsSpan(40), end);
        BinaryPrimitives.WriteInt32LittleEndian(live.AsSpan(44), primary.Length);
        indexHash.CopyTo(live,48);
        tableHash.CopyTo(live,80);
        for (int i=0; i<windows.Count; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(live.AsSpan(112+2*i), checked((ushort)((windows[i]-end+16384)/Window)));
        SHA256.HashData(live.AsSpan(40), live.AsSpan(8,32));
        foreach (int start in anchors)
        {
            output.Position = (long)start * Sector;
            output.Write(header);
            output.Position = (long)(start + Window - 1) * Sector;
            output.Write(live);
        }
    }
}
