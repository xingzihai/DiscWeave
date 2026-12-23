using System.Runtime.InteropServices;
using DiscImageStudio.Core;
using DiscImageStudio.ImageIO;
using DvdImageSolver.Encoding;
using DvdImageSolver.Solver;

namespace DiscImageStudio.Dvd;

/// <summary>One common quantized spiral for the allocator, proof and writer. Each
/// two-bit tone controls eight consecutive payload bytes (about 17 microns).</summary>
internal sealed class BlendArtwork
{
    private const int Bins = 256;
    private const int Bits = DvdEccBlockEncoder.ChannelBitsPerSector;
    private const int Side = 1536;
    private readonly DvdBlend.Geometry disc;
    private readonly DvdTrackGeometry spiral;
    private readonly double[] offsets = new double[Bins];
    private readonly double sectorLength;
    private readonly ulong[] packed;
    private readonly ushort[] cost;
    internal ushort[] Cost => cost;

    internal BlendArtwork(DvdBlend.Geometry geometry)
    {
        disc = geometry;
        double mm = disc.BitNm * 1e-6;
        sectorLength = Bits * mm;
        spiral = DvdTrackGeometry.Create(disc.Inner, disc.Outer, (disc.TotalSectors ?? disc.Sectors) * sectorLength,
            disc.Linear, disc.Quadratic, disc.Cubic);
        cost = new ushort[disc.Sectors];
        packed = new ulong[disc.Sectors * (Bins / 32)];
        // Include the header, parity and SYNC gaps in the position of each group.
        for (int i = 0; i < Bins; i++)
            offsets[i] = (DvdEccBlockEncoder.PayloadDirectChannelOffset(i * 8 + 4) - Bits * .5) * mm;
    }

    // Clockwise, positive Y down. Evaluate the spiral exactly at the sector midpoint.
    // Across +/-2.58 mm its radial drift is <0.02 µm on a DVD-5. Taylor rotation
    // over this short arc avoids trigonometry per sample.
    private readonly record struct Arc(double Radius, double X, double Y)
    {
        public (double X, double Y) Point(double offset)
        {
            double t = offset / Radius, t2 = t * t;
            double sin = t * (1 + t2 * (-1.0/6 + t2/120));
            double cos = 1 + t2 * (-.5 + t2 * (1.0/24 - t2/720));
            return (X * cos - Y * sin, X * sin + Y * cos);
        }
    }

    private Arc At(int lba, double scale, double bias = 0)
    {
        var (r, a) = spiral.AtArcLengthFast((lba + .5) * sectorLength);
        var (s, c) = Math.SinCos(a);
        double pixels = r * scale + bias;
        return new(r, pixels * c, pixels * s);
    }

    private byte[]? source;
    private int width, height;

    private byte[] Quantize(DvdBlend.Request request)
    {
        var image = RasterCodec.LoadBgra32(request.Image, 256L << 20, 64L << 20);
        width = image.Width;
        height = image.Height;
        var palette = new byte[width * height];
        for (int i = 0; i < palette.Length; i++)
        {
            var p = image.Pixels.AsSpan(i * 4, 4);
            double y = 128 + (.0722 * p[0] + .7152 * p[1] + .2126 * p[2] - 128) * p[3] / 255;
            palette[i] = (byte)(y < request.Low ? 1 : y > request.High ? 2 : 0);
        }

        return palette;
    }

    // Keep the spatial period short so the slot mask remains compressible.
    // Increasing the level only converts additional ink samples to mid-gray.
    internal void AddGray(int level, CancellationToken token)
    {
        Parallel.For(0, disc.Sectors, new ParallelOptions { CancellationToken = token }, lba =>
        {
            if (cost[lba] == 0) return;
            int phase = (lba % 16) * 47;
            for (int j=0; j<Bins; j++)
            {
                if (((j*159+phase)&255) >= level) continue;
                int at = lba*8+j/32;
                ulong bits = 3UL << ((j%32)*2);
                if ((packed[at] & bits) == 0) continue;
                packed[at] &= ~bits;
                cost[lba]--;
            }
        });
    }

    internal double Radius(int sector) => spiral.RadiusAtArcLength(sector * sectorLength);

    // Measure the farthest corner of each quantized ink pixel. Gray canvas
    // padding is irrelevant. Do not enlarge content hidden behind the hub.
    internal double FitInk(DvdBlend.Request request, int limit)
    {
        var palette = source ??= Quantize(request);
        double half = Math.Min(width, height) * .5;
        double max = 0;
        for (int i = 0; i < palette.Length; i++)
        {
            if (palette[i] == 0) continue;
            double x = Math.Abs(i % width + .5 - width * .5) + .5;
            double y = Math.Abs(i / width + .5 - height * .5) + .5;
            max = Math.Max(max, x * x + y * y);
        }
        if (max == 0 || Math.Sqrt(max) * disc.Outer <= half * disc.Inner) return 1;
        return Math.Max(1, (Radius(limit) - .005) * half / (disc.Outer * Math.Sqrt(max)));
    }

    internal void Sample(DvdBlend.Request request, int first, int end, CancellationToken token)
    {
        var palette = source ??= Quantize(request);
        // Optional annular fit for a boot master with a reserved drawing interval.
        double startRadius = spiral.RadiusAtArcLength(first * sectorLength);
        double finishRadius = spiral.RadiusAtArcLength(end * sectorLength);
        double half = Math.Min(width, height) * .5;
        double scale = half / disc.Outer, bias = 0;
        if (request.FitAnnulus)
        {
            scale = half * (request.OuterFraction - request.InnerFraction) / (finishRadius - startRadius);
            bias = half * request.InnerFraction - scale * startRadius;
        }

        Parallel.For(first, end, new ParallelOptions { CancellationToken = token }, lba =>
        {
            var arc = At(lba, scale, bias);
            // During auto-fit anchor the inner edge. Smoothly ease off the
            // correction to keep the outer part of the artwork undistorted.
            bool auto = request.Strategy == "auto" && request.Scale < 1;
            if (auto)
            {
                double u = arc.Radius / disc.Outer, inner = disc.Inner / disc.Outer;
                if (u > request.Scale)
                {
                    packed.AsSpan(lba * 8, 8).Clear();
                    cost[lba] = 0;
                    return;
                }
                double t = Math.Clamp((u - inner) / ((request.Scale - inner) * .24), 0, 1);
                double mapped = u / request.Scale - inner * (1 / request.Scale - 1) * (1 - t) * (1 - t);
                arc = new Arc(arc.Radius, arc.X * mapped / u, arc.Y * mapped / u);
            }
            // An optional planar panel keeps circular subjects round inside an
            // otherwise radially fitted design. Split only across blank space.
            double ratio = arc.Radius / (arc.Radius * scale + bias) / disc.Outer;
            double planar = request.UpperScale > 0 ? half / request.UpperScale : 0;
            int marked = 0;
            for (int group = 0; group < Bins / 32; group++)
            {
                ulong word = 0;
                for (int j = 0; j < 32; j++)
                {
                    var (x, y) = arc.Point(offsets[group * 32 + j]);
                    if (planar > 0)
                    {
                        double topY = (y * ratio - request.UpperShift) * planar;
                        if (topY < request.SplitY * half)
                        {
                            x *= ratio * planar;
                            y = topY;
                            if (Math.Abs(x) >= half || Math.Abs(y) >= half) continue;
                        }
                        else if (y < request.SplitY * half) continue;
                    }
                    if (!auto && request.Scale != 1)
                    {
                        x /= request.Scale;
                        y /= request.Scale;
                        if (Math.Abs(x) >= width * .5 || Math.Abs(y) >= height * .5) continue;
                    }
                    int xx = Math.Clamp((int)(width * .5 + x), 0, width - 1);
                    int yy = Math.Clamp((int)(height * .5 + y), 0, height - 1);
                    byte tone = palette[yy * width + xx];
                    if (tone != 0) marked++;
                    word |= (ulong)tone << (j * 2);
                }
                packed[lba * (Bins / 32) + group] = word;
            }
            cost[lba] = (ushort)marked;
        });
    }

    internal bool IsGray(int sector, int bin) =>
        ((packed[sector * 8 + bin / 32] >> ((bin & 31) * 2)) & 3) == 0;

    // Project from actual spiral addresses, including file overwrites. The map
    // highlights even a single file hit, which would be subpixel at proof scale.
    internal void Render(string proof, string map, byte[] used, CancellationToken token)
    {
        var counts = new int[Side * Side];
        var sums = new int[counts.Length];
        var hits = new bool[counts.Length];
        double scale = Side * .5 / disc.Outer;
        for (int lba = 0; lba < disc.Sectors; lba++)
        {
            if ((lba & 4095) == 0) token.ThrowIfCancellationRequested();
            // Include gray filler and gray file sectors with equal weight.
            // Otherwise assigning a file changes anti-aliasing at stroke edges.
            var arc = At(lba, scale);
            for (int i = 1; i < Bins; i += 3)
            {
                var (x, y) = arc.Point(offsets[i]);
                int xx = (int)(Side * .5 + x), yy = (int)(Side * .5 + y);
                if ((uint)xx >= Side || (uint)yy >= Side) continue;
                int pos = yy * Side + xx;
                int tone = (int)(packed[lba * 8 + i / 32] >> (2 * (i % 32))) & 3;
                if (used[lba] == 1 || (used[lba] == 3 && tone == 0)) hits[pos] = true;
                if (used[lba] is 1 or 2) tone = 0;
                sums[pos] += tone == 1 ? 0 : tone == 2 ? 255 : 128;
                counts[pos]++;
            }
        }
        byte[] pixels = new byte[Side * Side * 4];
        for (int i = 0; i < counts.Length; i++)
        {
            double x = i % Side + .5 - Side * .5, y = i / Side + .5 - Side * .5;
            double r = Math.Sqrt(x * x + y * y) / scale;
            if (r < disc.Inner || r > disc.Outer) continue;
            byte level = counts[i] == 0 ? (byte)128 : (byte)(sums[i] / counts[i]);
            pixels[4*i] = pixels[4*i+1] = pixels[4*i+2] = level;
            pixels[4*i+3] = 255;
        }
        RasterCodec.SavePng(proof, Side, Side, pixels, false);
        for (int i = 0; i < hits.Length; i++)
        {
            if (!hits[i]) continue;
            pixels[4*i] = 174;
            pixels[4*i+1] = 201;
            pixels[4*i+2] = 40;
        }
        RasterCodec.SavePng(map, Side, Side, pixels, false);
    }

    private static ulong[][] Templates(byte tone)
    {
        // The DVD scrambler depends only on PSN bits 4..7. The Light guard
        // is independent of zone and resets its insert phase on each sector.
        var templates = new ulong[16][];
        byte[] ownership = new byte[2048];
        Array.Fill(ownership, (byte)1);
        for (int i = 0; i < 16; i++)
        {
            uint lba = (uint)i * 16;
            var bytes = new byte[2048];
            Array.Fill(bytes, tone);
            DvdDataFrameBuilder.TransformPayloadScrambling(bytes, lba + 0x30000);
            DvdReadCompatibilityGuard.ApplyWriteSafeSector(bytes,
                DvdDataFrameBuilder.PayloadScramblerMask(lba + 0x30000),
                ownership, lba, DvdReadCompatibilityModes.WriteSafeLight);
            templates[i] = MemoryMarshal.Cast<byte, ulong>(bytes).ToArray();
        }
        return templates;
    }

    // SplitMix64 indexed by the absolute payload word. Filler is reproducible,
    // and no part of a source file is ever transformed.
    private static ulong Gray(ulong index)
    {
        ulong z = unchecked(index + 0x9e3779b97f4a7c15UL);
        z = unchecked((z ^ (z >> 30)) * 0xbf58476d1ce4e5b9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94d049bb133111ebUL);
        return z ^ (z >> 31);
    }

    internal void Write(Stream output, byte[] used, int first, int end, Action<double> progress,
        CancellationToken token, SlotArchive? archive = null)
    {
        var black = Templates(DvdGrayscalePalette.BlackScrambledByte);
        var white = Templates(DvdGrayscalePalette.WhiteScrambledByte);
        const int batch = 4096;
        var buffer = new byte[batch * 2048];
        output.SetLength((long)disc.Sectors * 2048);
        output.Position = (long)first * 2048;
        var options = new ParallelOptions { CancellationToken = token };
        for (int start = first; start < end; start += batch)
        {
            int stop = Math.Min(end, start + batch);
            Parallel.For(start, stop, options, lba =>
            {
                var sector = MemoryMarshal.Cast<byte, ulong>(buffer.AsSpan((lba - start) * 2048, 2048));
                if (used[lba] is 1 or 2) { sector.Clear(); return; }
                int phase = lba >> 4 & 15;
                ulong index = (ulong)lba * Bins;
                for (int g = 0; g < Bins / 32; g++)
                {
                    ulong word = packed[lba * 8 + g];
                    for (int j = g * 32; j < (g + 1) * 32; j++, word >>= 2)
                        sector[j] = (word & 3) switch {
                            1 => black[phase][j], 2 => white[phase][j], _ => Gray(index + (uint)j)
                        };
                }
            });
            archive?.Fill(buffer, start, stop, token);
            output.Write(buffer, 0, (stop - start) * 2048);
            if (((start - first) / batch) % 8 == 0) progress((stop - first) / (double)(end - first));
        }
    }
}
