using DiscImageStudio.Iso;
using MixedFile = DiscImageStudio.Iso.Iso9660ImageWriter.MixedFile;

namespace DiscImageStudio.Dvd;

/// <summary>Keep each ISO file contiguous and minimize the artwork samples covered by its sectors.</summary>
internal static class BlendAllocator
{
    // A fresh window index is only needed for a different size that does not fit any grey gap.
    // Bound this work on collections with thousands of distinct sizes.
    private const int MaxWindowPasses = 32;
    private const ushort Occupied = ushort.MaxValue;

    internal static Dictionary<string, uint> Place(
        IReadOnlyList<Iso9660ImageWriter.MixedFile> files, int first, ushort[] cost, CancellationToken token,
        bool spread = false)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(cost);
        token.ThrowIfCancellationRequested();
        if ((uint)first > (uint)cost.Length)
            throw new ArgumentOutOfRangeException(nameof(first));

        Dictionary<string, uint> starts = new(files.Count, StringComparer.Ordinal);
        List<MixedFile> ordered = new(files.Count);
        long required = 0;
        foreach (MixedFile file in files)
        {
            token.ThrowIfCancellationRequested();
            starts.Add(file.RelativePath, 0);
            required += file.Sectors;
            if (file.Sectors != 0) ordered.Add(file);
        }
        if (required > cost.Length - first)
            throw new ArgumentException("The files exceed the available DVD data area.", nameof(files));
        if (ordered.Count == 0) return starts;

        ordered.Sort((a, b) =>
        {
            int bySize = b.Sectors.CompareTo(a.Sectors);
            return bySize != 0 ? bySize : string.CompareOrdinal(a.RelativePath, b.RelativePath);
        });

        starts = PlacePacked(ordered, first, cost, token, starts, (int)required);
        if (spread) SpreadGrey(ordered, first, cost, token, starts);
        return starts;
    }

    private static Dictionary<string, uint> PlacePacked(List<MixedFile> ordered, int first, ushort[] cost,
        CancellationToken token, Dictionary<string, uint> starts, int required)
    {
        ushort[] free = (ushort[])cost.Clone();
        SortedSet<(int Length, int Start)> grey = [];
        AddGreyRuns(free, first, free.Length, grey, token);
        int passes = 0;
        Windows? windows = null;
        for (int index = 0; index < ordered.Count; index++)
        {
            MixedFile file = ordered[index];
            token.ThrowIfCancellationRequested();
            int size = (int)file.Sectors;
            int start = TakeGrey(free, grey, size, token);
            if (start < 0)
            {
                if (windows?.Size != size)
                {
                    if (++passes > MaxWindowPasses) return FinishBatch(index);
                    windows = new Windows(free, first, size, token);
                }
                start = windows.Take();
                if (start < 0) return PackTogether();
            }
            starts[file.RelativePath] = (uint)start;
            Array.Fill(free, Occupied, start, size);
        }
        return starts;

        // Thousands of distinct lengths would each need a new scan. Retain
        // previous placements and keep fitting small files into remaining grey
        // gaps. Compare packing the overflow against starting afresh.
        Dictionary<string, uint> FinishBatch(int index)
        {
            List<MixedFile> overflow = [];
            int length = 0;
            for (; index < ordered.Count; index++)
            {
                var file = ordered[index];
                int size = (int)file.Sectors;
                int start = TakeGrey(free, grey, size, token);
                if (start < 0)
                {
                    overflow.Add(file);
                    length += size;
                    continue;
                }
                starts[file.RelativePath] = (uint)start;
                Array.Fill(free, Occupied, start, size);
            }
            if (length == 0) return starts;
            int cursor = new Windows(free, first, length, token).Take();
            if (cursor < 0) return PackTogether();
            foreach (var file in overflow)
            {
                starts[file.RelativePath] = (uint)cursor;
                cursor += (int)file.Sectors;
            }
            int combined = new Windows(cost, first, required, token).Take();
            long difference = 0;
            int offset = combined;
            foreach (var file in ordered)
            {
                int start = (int)starts[file.RelativePath];
                for (int i = 0; i < file.Sectors; i++)
                    difference += cost[start + i] - cost[offset++];
            }
            return difference > 0 ? PackTogether(combined) : starts;
        }

        // A good early placement may leave no single free extent for a later file.
        // Repack once on the unmodified cost map; the capacity check guarantees a fit.
        Dictionary<string, uint> PackTogether(int cursor = -1)
        {
            if (cursor < 0) cursor = new Windows(cost, first, required, token).Take();
            if (cursor < 0) throw new InvalidOperationException("Cannot reserve a contiguous DVD data region.");
            foreach (MixedFile file in ordered)
            {
                token.ThrowIfCancellationRequested();
                starts[file.RelativePath] = (uint)cursor;
                cursor += (int)file.Sectors;
            }
            return starts;
        }
    }

    // A leaf represents one contiguous grey run. Each parent groups adjacent runs into
    // a wider radial band. MaxFree excludes reservations for files yet to be reassigned.
    private struct Band
    {
        public int Capacity;
        public int MaxFree;
        public int Assigned;
    }

    private static void SpreadGrey(List<MixedFile> ordered, int first, ushort[] cost,
        CancellationToken token, Dictionary<string, uint> starts)
    {
        // Keep all files touching artwork exactly where the normal allocator put them.
        // Initially mark the sizes of movable files, then replace those marks by leaf IDs.
        int[] locations = new int[cost.Length];
        int smallest = int.MaxValue;
        foreach (var file in ordered)
        {
            token.ThrowIfCancellationRequested();
            int start = (int)starts[file.RelativePath], size = (int)file.Sectors;
            if (cost.AsSpan(start, size).ContainsAnyExcept((ushort)0))
                Array.Fill(locations, -1, start, size);
            else
            {
                locations[start] = size;
                smallest = size;
            }
        }
        if (smallest == int.MaxValue) return;

        List<(int Start, int Length, int Reserved)> runs = [];
        int begin = first, reserved = 0;
        for (int i = first; i <= cost.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (i < cost.Length && cost[i] == 0 && locations[i] >= 0)
            {
                if (locations[i] > 0)
                {
                    reserved += locations[i];
                    locations[i] = runs.Count;
                }
                continue;
            }
            if (i - begin >= smallest) runs.Add((begin, i - begin, reserved));
            begin = i + 1;
            reserved = 0;
        }

        int leaves = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)runs.Count);
        Band[] bands = new Band[2 * leaves];
        for (int i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            bands[leaves + i] = new Band { Capacity = run.Length, MaxFree = run.Length - run.Reserved };
        }
        for (int i = leaves - 1; i > 0; i--)
        {
            bands[i].Capacity = bands[2 * i].Capacity + bands[2 * i + 1].Capacity;
            bands[i].MaxFree = Math.Max(bands[2 * i].MaxFree, bands[2 * i + 1].MaxFree);
        }

        var slots = new (int Count, int Placed)[runs.Count];
        int released = 0;
        foreach (var file in ordered)
        {
            token.ThrowIfCancellationRequested();
            int old = (int)starts[file.RelativePath], size = (int)file.Sectors;
            if (locations[old] < 0) continue;

            // Equal-size slots are interchangeable. Release the whole size class so
            // initially full bands participate too. Smaller files keep their reservations.
            while (released < ordered.Count && ordered[released].Sectors >= size)
            {
                if ((released & 4095) == 0) token.ThrowIfCancellationRequested();
                var previous = ordered[released++];
                int run = locations[(int)starts[previous.RelativePath]];
                if (run >= 0) AdjustFree(leaves + run, (int)previous.Sectors);
            }
            int node = 1;
            bands[node].Assigned += size;
            while (node < leaves)
            {
                node *= 2;
                ref Band left = ref bands[node];
                ref Band right = ref bands[node + 1];
                // Prefer the lower fraction used, including half of the incoming file.
                if (left.MaxFree < size || (right.MaxFree >= size &&
                    (2L * left.Assigned + size) * right.Capacity > (2L * right.Assigned + size) * left.Capacity))
                    node++;
                bands[node].Assigned += size;
            }
            AdjustFree(node, -size);
            slots[node - leaves].Count++;
            locations[old] = node;
        }

        // Share each run's slack equally between files. Even with a single long
        // grey run, one giant file must not squeeze the smaller files into a single band.
        foreach (var file in ordered)
        {
            token.ThrowIfCancellationRequested();
            int node = locations[(int)starts[file.RelativePath]], size = (int)file.Sectors;
            if (node < 0) continue;
            ref Band leaf = ref bands[node];
            int used = leaf.Capacity - leaf.MaxFree;
            int before = used - leaf.Assigned;
            ref var slot = ref slots[node - leaves];
            int padding = (int)((2L * slot.Placed + 1) * leaf.MaxFree / (2L * slot.Count));
            slot.Placed++;
            starts[file.RelativePath] = (uint)(runs[node - leaves].Start + before + padding);
            leaf.Assigned -= size;
        }

        void AdjustFree(int node, int delta)
        {
            bands[node].MaxFree += delta;
            while ((node /= 2) > 0)
                bands[node].MaxFree = Math.Max(bands[2 * node].MaxFree, bands[2 * node + 1].MaxFree);
        }
    }

    private static void AddGreyRuns(ushort[] free, int start, int end,
        SortedSet<(int Length, int Start)> grey, CancellationToken token)
    {
        int run = start;
        for (int i = start; i < end; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (free[i] == 0) continue;
            if (i > run) grey.Add((i - run, run));
            run = i + 1;
        }
        if (end > run) grey.Add((end - run, run));
    }

    private static int TakeGrey(ushort[] free, SortedSet<(int Length, int Start)> grey, int size,
        CancellationToken token)
    {
        // Best fit preserves long gaps. Only repair gaps touched by a previous non-grey placement
        // if a later smaller file can actually use them.
        var candidates = grey.GetViewBetween((size, 0), (int.MaxValue, int.MaxValue));
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var gap = candidates.Min;
            if (gap.Length == 0) return -1;
            grey.Remove(gap);
            // A non-grey allocation can only enter a pure run from one of its ends.
            // Checking the endpoints avoids rescanning a long run for every tiny file.
            if (free[gap.Start] == Occupied || free[gap.Start + gap.Length - 1] == Occupied)
            {
                AddGreyRuns(free, gap.Start, gap.Start + gap.Length, grey, token);
                continue;
            }
            if (gap.Length > size) grey.Add((gap.Length - size, gap.Start + size));
            return gap.Start;
        }
    }

    /// <summary>
    /// Partition candidate start positions into tiles, keeping only the cheapest window per tile.
    /// Costs never decrease. When the cheapest window has been occupied, rescan just its tile.
    /// This yields the exact least-cost free window for every file of a repeated size.
    /// </summary>
    private sealed class Windows
    {
        private readonly ushort[] _free;
        private readonly int _width;
        private readonly CancellationToken _token;
        private readonly PriorityQueue<int, (long Cost, int Start)> _minima = new();

        internal int Size { get; }

        internal Windows(ushort[] free, int first, int size, CancellationToken token)
        {
            _free = free;
            Size = size;
            _token = token;
            _width = Math.Max(64, size);
            int last = free.Length - size;
            for (int tile = first; tile <= last; tile += _width)
                Scan(tile);
        }

        internal int Take()
        {
            while (_minima.TryPeek(out int tile, out var best))
            {
                _token.ThrowIfCancellationRequested();
                if (!_free.AsSpan(best.Start, Size).Contains(Occupied)) return best.Start;
                _minima.Dequeue();
                Scan(tile);
            }
            return -1;
        }

        private void Scan(int tile)
        {
            int end = (int)Math.Min(_free.Length, (long)tile + _width + Size - 1);
            long sum = 0, best = long.MaxValue;
            int run = 0, start = -1;
            for (int i = tile; i < end; i++)
            {
                if ((i & 4095) == 0) _token.ThrowIfCancellationRequested();
                if (_free[i] == Occupied)
                {
                    run = 0;
                    sum = 0;
                    continue;
                }
                sum += _free[i];
                if (++run > Size) sum -= _free[i - Size];
                if (run >= Size && sum < best)
                {
                    best = sum;
                    start = i - Size + 1;
                    if (sum == 0) break;
                }
            }
            if (start >= 0) _minima.Enqueue(tile, (best, start));
        }
    }
}
