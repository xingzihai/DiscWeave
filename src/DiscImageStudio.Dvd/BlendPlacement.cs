using MixedFile = DiscImageStudio.Iso.Iso9660ImageWriter.MixedFile;
using Extent = DiscImageStudio.Iso.Iso9660ImageWriter.MixedExtent;

namespace DiscImageStudio.Dvd;

/// <summary>Compare whole-file and bounded multi-extent layouts on the same cost map.
/// File order is always ascending LBA within a file, including its partial last sector.</summary>
internal sealed record BlendPlacement(Dictionary<string, Extent[]> Files, long Lost)
{
    internal static BlendPlacement Choose(IReadOnlyList<MixedFile> files, int first, ushort[] cost,
        bool spread, bool allowParts, CancellationToken token)
    {
        var whole = BlendAllocator.Place(files, first, cost, token, spread);
        var single = files.ToDictionary(f => f.RelativePath,
            f => f.Sectors == 0 ? Array.Empty<Extent>() : [new Extent(whole[f.RelativePath], f.Sectors)]);
        long Loss(Dictionary<string, Extent[]> layout)
        {
            long loss = 0;
            foreach (var extents in layout.Values)
            foreach (var e in extents)
                for (uint i = e.Start; i < e.Start + e.Sectors; i++) loss += cost[i];
            return loss;
        }

        var baseline = new BlendPlacement(single, Loss(single));
        if (!allowParts || files.All(f => f.Sectors <= 32)) return baseline;

        var equal = Split(files, first, cost, spread, 0, token);
        var alternative = new BlendPlacement(equal, Loss(equal));
        // Large equal pieces can miss every short grey run between brushstrokes.
        // Also try leaving a long main extent with small pieces that fit real gaps.
        if (alternative.Lost > 0 && files.Any(f => f.Sectors > 1024))
        {
            int spareParts = files.Where(f => f.Sectors > 1024).Sum(_ => 31);
            int[] histogram = new int[257];
            int run = 0;
            for (int i = first; i < cost.Length; i++)
            {
                if (cost[i] == 0) { run++; continue; }
                if (run > 0) histogram[Math.Min(run, 256)]++;
                run = 0;
            }
            int target = 256;
            while (target > 0 && (spareParts -= histogram[target]) > 0) target--;
            if (target > 0)
            {
                var tailored = Split(files, first, cost, spread, target, token);
                long lost = Loss(tailored);
                if (lost < alternative.Lost) alternative = new(tailored, lost);
            }
        }
        return alternative.Lost < baseline.Lost || (spread && alternative.Lost == baseline.Lost)
            ? alternative : baseline;
    }

    private static Dictionary<string, Extent[]> Split(IReadOnlyList<MixedFile> files, int first,
        ushort[] cost, bool spread, int target, CancellationToken token)
    {
        // Reserve bounded, sector-aligned pieces. Their keys are private allocator
        // identifiers only; no synthetic filename enters either directory tree.
        List<MixedFile> parts = [];
        int[] indices = new int[files.Count + 1];
        for (int i = 0; i < files.Count; i++)
        {
            var f = files[i];
            int count = (int)Math.Min(32u, (f.Sectors + 31) / 32);
            for (int j = 0; j < count; j++)
            {
                uint sectors = (uint)(f.Sectors / count + (j < f.Sectors % count ? 1 : 0));
                if (target > 0 && f.Sectors > target * count)
                    sectors = j == 0 ? f.Sectors - (uint)(target * (count - 1)) : (uint)target;
                parts.Add(new MixedFile($"{i:D8}-{j:D2}", f.SourcePath, sectors * 2048L, sectors));
            }
            indices[i + 1] = parts.Count;
        }

        var located = BlendAllocator.Place(parts, first, cost, token, spread);
        var split = new Dictionary<string, Extent[]>(files.Count, StringComparer.Ordinal);
        for (int i = 0; i < files.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var runs = new List<Extent>();
            foreach (var part in parts.GetRange(indices[i], indices[i+1] - indices[i])
                                      .OrderBy(p => located[p.RelativePath]))
            {
                uint start = located[part.RelativePath];
                if (runs.Count != 0 && runs[^1].Start + runs[^1].Sectors == start)
                    runs[^1] = new Extent(runs[^1].Start, runs[^1].Sectors + part.Sectors);
                else
                    runs.Add(new Extent(start, part.Sectors));
            }
            split.Add(files[i].RelativePath, runs.ToArray());
        }
        return split;
    }
}
