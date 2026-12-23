using MixedFile = DiscImageStudio.Iso.Iso9660ImageWriter.MixedFile;
using Extent = DiscImageStudio.Iso.Iso9660ImageWriter.MixedExtent;

namespace DiscImageStudio.Dvd;

/// <summary>Minimize drawing loss at whole-sector resolution. Select the lowest
/// cost sectors first, then use long consecutive runs to break ties.</summary>
internal static class UdfScatter
{
    internal static BlendPlacement Place(IReadOnlyList<MixedFile> files, int first, int end,
        ushort[] cost, bool spread, CancellationToken token, bool boot = false, bool fullSize = false)
    {
        if (boot)
        {
            // GRUB reads only the ISO view. After the kernel mounts UDF, the
            // large base SquashFS can be read from many short extents.
            bool Scatter(MixedFile f) => BootIsoLayout.CanScatter(f, fullSize);
            var fixedFiles = files.Where(f => !Scatter(f)).ToArray();
            int count = fixedFiles.Sum(f => (int)f.Sectors);
            int start = first;
            long loss = 0;
            for (int i = first; i < first + count; i++) loss += cost[i];
            long window = loss;
            for (int pos = first + count; pos < end; pos++)
            {
                window += cost[pos] - cost[pos - count];
                if (window < loss) { loss = window; start = pos - count + 1; }
            }
            var free = (ushort[])cost.Clone();
            Array.Fill(free, (ushort)257, start, count);
            var layout = Place(files.Where(Scatter).ToArray(), first, end, free, spread && !fullSize, token);
            foreach (var file in fixedFiles)
            {
                layout.Files.Add(file.RelativePath, [new Extent((uint)start, file.Sectors)]);
                start += (int)file.Sectors;
            }
            return new(layout.Files, loss + layout.Lost);
        }
        int required = checked((int)files.Sum(f => (long)f.Sectors));
        int[] histogram = new int[257];
        for (int i = first; i < end; i++) if (cost[i] <= 256) histogram[cost[i]]++;
        int threshold = 0, tied = required;
        while (tied > histogram[threshold]) tied -= histogram[threshold++];
        bool[] chosen = new bool[end];
        var runs = new List<(int Start, int Length)>();
        // Apportion tied sectors across radial bands when requested. Within
        // each band take the longest runs first. Never join across a stroke.
        int band = spread ? 8192 : end - first;
        int passed = 0, assigned = 0;
        for (int start = first; start < end; start += band)
        {
            token.ThrowIfCancellationRequested();
            runs.Clear();
            int stop = Math.Min(start + band, end);
            for (int i = start; i < stop;)
            {
                if (cost[i] != threshold) { chosen[i] = cost[i] < threshold; i++; continue; }
                int begin = i++;
                while (i < stop && cost[i] == threshold) i++;
                runs.Add((begin, i - begin));
                passed += i - begin;
            }
            int goal = histogram[threshold] == 0 ? 0 :
                (int)(((long)tied * passed + histogram[threshold] / 2) / histogram[threshold]);
            runs.Sort((a,b) => a.Length != b.Length ? b.Length.CompareTo(a.Length) : a.Start.CompareTo(b.Start));
            foreach (var run in runs)
            {
                if (assigned == goal) break;
                int take = Math.Min(run.Length, goal - assigned);
                int from = run.Start + (spread ? (run.Length - take) / 2 : 0);
                Array.Fill(chosen, true, from, take);
                assigned += take;
            }
        }

        // Whole long spans go to large files first so they need fewer seeks.
        // The fragment pool is always returned to ascending physical order.
        runs.Clear();
        long lost = 0;
        for (int i = first; i < end;)
        {
            if (!chosen[i]) { i++; continue; }
            int begin = i;
            while (i < end && chosen[i]) lost += cost[i++];
            runs.Add((begin, i - begin));
        }
        if (!spread)
            runs.Sort((a,b) => a.Length != b.Length ? b.Length.CompareTo(a.Length) : a.Start.CompareTo(b.Start));
        Dictionary<string, Extent[]> result = new(files.Count, StringComparer.Ordinal);
        int cursor = 0, offset = 0;
        foreach (var file in files.OrderByDescending(f => f.Sectors).ThenBy(f => f.RelativePath, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            List<Extent> extents = [];
            int left = (int)file.Sectors;
            while (left > 0)
            {
                var run = runs[cursor];
                int size = Math.Min(Math.Min(run.Length - offset, left), 0x3ffff800 / 2048);
                extents.Add(new Extent((uint)(run.Start + offset), (uint)size));
                offset += size;
                left -= size;
                if (offset == run.Length) { cursor++; offset = 0; }
            }
            if (!spread) extents.Sort((a,b) => a.Start.CompareTo(b.Start));
            result.Add(file.RelativePath, extents.ToArray());
        }
        if (cursor != runs.Count || offset != 0) throw new InvalidDataException("UDF 排布未能覆盖全部文件。");
        return new(result, lost);
    }
}
