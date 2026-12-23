using MixedFile = DiscImageStudio.Iso.Iso9660ImageWriter.MixedFile;

namespace DiscImageStudio.Dvd;

/// <summary>Deterministic, offline size search. Evaluate actual sector placements,
/// not a pixel histogram. A zero-loss original is never resized.</summary>
internal static class BlendOptimizer
{
    internal sealed record Trial(double Scale, long Marked, long Lost)
    {
        public double LossRatio => Marked == 0 ? 0 : Lost / (double)Marked;
        // Trading ten percentage points of size should recover at least one
        // percentage point of lost ink. Never reward a vanished picture.
        internal double Score => Marked == 0 ? double.MaxValue : LossRatio + .1 * (1 - Scale);
    }

    internal sealed record Result(Trial Best, BlendPlacement Placement, List<Trial> Trials);

    internal static Result Choose(BlendArtwork art, IReadOnlyList<MixedFile> files,
        DvdBlend.Request request, int first, int end, Action<double, string> progress, CancellationToken token)
    {
        // The bridge uses strict uniform scaling for comparison with the
        // original 89% capacity estimate, including the inner radius.
        bool hybrid = request.Format is "hybrid" or "hybrid-full";
        var artworkRequest = hybrid ? request with { Strategy = "original" } : request;
        var trials = new List<Trial>();
        bool spread = request.Strategy is "spread" or "auto";
        Result Try(double scale)
        {
            token.ThrowIfCancellationRequested();
            if (trials.Count > 0)
                progress(.08 + .04 * trials.Count, $"第 {trials.Count + 1} 次试排 · 图案尺寸 {scale * 100:F0}%");
            art.Sample(artworkRequest with { Scale = scale }, first, end, token);
            var cost = art.Cost;
            var layout = request.Format == "udf" || hybrid
                ? UdfScatter.Place(files, first, end, cost, request.Strategy == "spread", token, hybrid, request.Format == "hybrid-full")
                : BlendPlacement.Choose(files, first, end == cost.Length ? cost : cost[..end],
                    spread, request.MultiExtent, token);
            long marked = 0;
            for (int i = first; i < end; i++) marked += cost[i];
            var trial = new Trial(scale, marked, layout.Lost);
            trials.Add(trial);
            return new(trial, layout, trials);
        }

        Result best = Try(request.Scale);
        if (request.Format == "hybrid-full" || request.Strategy != "auto" || best.Best.Lost == 0) return best;

        // A trailing band holding all data would start at this approximate
        // normalized radius. Estimate only the first trial with the area law.
        // All decisions below use exact cost maps including variable pitch.
        var disc = request.Geometry;
        double inner = disc.Inner / disc.Outer;
        double data = files.Sum(x => (long)x.Sectors);
        int min = Math.Max(68, (int)Math.Ceiling(100 * inner) + 5);
        if (min > 98) return best;
        double guess = Math.Sqrt(inner * inner + (1 - inner * inner) * (end - data) / disc.Sectors);
        int low = min - 1, high = 100;
        int next = Math.Clamp((int)Math.Floor(guess * 100), min, 98);
        for (int step = 0; step < 6 && low + 1 < high; step++)
        {
            Result candidate = Try(next / 100.0);
            if (candidate.Best.Marked > 0 &&
                ((candidate.Best.Lost == 0 && best.Best.Lost > 0 && candidate.Best.Score < trials[0].Score) ||
                 (best.Best.Lost > 0 && candidate.Best.Score < best.Best.Score) ||
                 (candidate.Best.Lost == 0 && best.Best.Lost == 0 && candidate.Best.Scale > best.Best.Scale)))
                best = candidate;
            if (candidate.Best.Lost == 0 && candidate.Best.Marked > 0)
                low = next;
            else
                high = next;
            next = (low + high) / 2;
        }
        if (best.Best != trials[^1])
        {
            progress(.33, "正在还原选中的盘面");
            art.Sample(artworkRequest with { Scale = best.Best.Scale }, first, end, token);
        }
        return best;
    }
}
