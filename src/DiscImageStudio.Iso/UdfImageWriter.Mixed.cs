using System.Collections;
using MixedExtent = DiscImageStudio.Iso.Iso9660ImageWriter.MixedExtent;
using MixedFile = DiscImageStudio.Iso.Iso9660ImageWriter.MixedFile;

namespace DiscImageStudio.Iso;

public static partial class UdfImageWriter
{
    private const int FileEntryHeader = 176, AllocationHeader = 24, ShortAdSize = 8;
    private const int InlineSlots = (LogicalSectorBytes - FileEntryHeader) / ShortAdSize;
    private const int ExtraSlots = (LogicalSectorBytes - AllocationHeader) / ShortAdSize - 1;
    private readonly record struct RecordedExtent(uint Start, uint Bytes);

    /// <summary>Plan a closed UDF 2.01 volume. Only the half-open DrawingStartLba to
    /// DrawingEndLbaExclusive interval may contain file payloads or artwork.</summary>
    public static LayoutPlan PlanMixed(IReadOnlyList<string> inputs, uint volumeSectors, string volumeLabel)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(volumeLabel);
        if (volumeSectors < MinimumVolumeSectors || volumeSectors > int.MaxValue || volumeSectors % 16 != 0)
            throw new ArgumentOutOfRangeException(nameof(volumeSectors));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<Node> nodes = [new Node("", "", true, null) { Timestamp = now }];
        List<FileSystemInfo> selected = new(inputs.Count);
        foreach (string input in inputs)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(input);
            if (!Path.IsPathFullyQualified(input))
                throw new ArgumentException($"Expected an absolute input path: {input}", nameof(inputs));
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
            if (Path.GetFileName(path).Length == 0)
                throw new ArgumentException($"Select a named folder rather than a filesystem root: {input}", nameof(inputs));
            RejectLinkedParents(path);
            selected.Add((File.GetAttributes(path) & FileAttributes.Directory) != 0
                ? new DirectoryInfo(path) : new FileInfo(path));
        }
        PopulateTree(nodes, selected);
        return PlanEntries(nodes, volumeSectors, volumeLabel, now, 0);
    }

    private static LayoutPlan PlanEntries(List<Node> nodes, uint volumeSectors, string volumeLabel,
        DateTimeOffset now, uint bootEnd)
    {
        uint table = AssignMetadata(nodes, mixed: true, bootEnd == 0 ? FirstPartitionLba + 2 : 816);
        // One short_ad per sector is the worst case. Chaining replaces one of
        // the FE's 234 slots, then contributes 252 net slots per extra block.
        long tables = 0, payload = 0;
        foreach (var file in nodes.Where(n => !n.IsDirectory))
        {
            long sectors = SectorCount(file.DataLength);
            payload += sectors;
            if (sectors > InlineSlots)
                tables += (sectors - InlineSlots + ExtraSlots - 1) / ExtraSlots;
        }
        long start = (table + tables + 15) / 16 * 16;
        uint end = bootEnd == 0 ? (volumeSectors - 257) / 16 * 16 : bootEnd;
        if (start >= end || start + payload > end)
            throw new ArgumentException("Files and UDF metadata exceed the available drawing volume.");
        string label = FitDstring(string.IsNullOrWhiteSpace(volumeLabel) ? "DVD_IMAGE" : volumeLabel, 128);
        return new LayoutPlan("", volumeSectors, label, now, nodes, FirstPartitionLba, end,
            (uint)start, end, filesAtOuterRing: false) { AllocationTableLba = table, BootBridge = bootEnd != 0 };
    }

    private static void RejectLinkedParents(string path)
    {
        for (DirectoryInfo? parent = Directory.GetParent(path); parent != null; parent = parent.Parent)
            RejectReparsePoint(parent.FullName);
    }

    internal static string RelativeName(Node file)
    {
        Stack<string> path = new();
        for (Node? item = file; item?.Parent != null; item = item.Parent) path.Push(item.Name);
        return string.Join('/', path);
    }

    public static IReadOnlyList<MixedFile> MixedFiles(LayoutPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!plan.IsMixed) throw new ArgumentException("A mixed UDF layout is required.", nameof(plan));
        return plan.Nodes.Where(n => !n.IsDirectory).Select(file => new MixedFile(RelativeName(file),
            file.SourcePath, file.DataLength, SectorCount(file.DataLength))).ToArray();
    }

    /// <summary>Patch a pre-sized image. Extents are in source order, each empty file
    /// requires an empty array. Discard the output if writing fails or is cancelled.</summary>
    public static void WriteMixedExtents(LayoutPlan plan, IReadOnlyDictionary<string, MixedExtent[]> extents,
        Stream output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(extents);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();
        if (!plan.IsMixed) throw new ArgumentException("A mixed UDF layout is required.", nameof(plan));
        if (!output.CanSeek || !output.CanWrite || output.Length != (long)plan.VolumeSectors * LogicalSectorBytes)
            throw new ArgumentException("Expected a seekable, writable, pre-sized disc image.", nameof(output));
        if (extents.Count != plan.FileCount)
            throw new ArgumentException("Provide exactly one extent list per file.", nameof(extents));
        BitArray used = new((int)(plan.DrawingEndLbaExclusive - plan.PartitionStartLba));
        Dictionary<Node, RecordedExtent[]> placements = new(plan.FileCount);
        foreach (Node file in plan.Nodes.Where(n => !n.IsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = RelativeName(file);
            if (!extents.TryGetValue(path, out var supplied) || supplied == null)
                throw new ArgumentException($"Missing UDF extents: {path}", nameof(extents));
            long left = file.Link == null ? file.DataLength : 0;
            uint minimum = plan.BootBridge && path == BiosPath ? 799 : plan.DrawingStartLba;
            List<RecordedExtent> parts = [];
            foreach (var extent in supplied)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (extent == null || extent.Sectors == 0 || extent.Sectors > SectorCount(left) ||
                    extent.Start < minimum || extent.Start >= plan.DrawingEndLbaExclusive ||
                    extent.Sectors > plan.DrawingEndLbaExclusive - extent.Start)
                    throw new ArgumentException($"Invalid UDF extent: {path}", nameof(extents));
                if (minimum == 799 && (extent.Start != 799 || extent.Sectors != 16))
                    throw new ArgumentException("Unexpected BIOS allocation");
                int offset = (int)(extent.Start - plan.PartitionStartLba);
                int end = offset + (int)extent.Sectors;
                for (int i = offset; i < end; i++)
                {
                    if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                    if (used[i]) throw new ArgumentException($"Overlapping UDF extents: {path}", nameof(extents));
                    used[i] = true;
                }
                long remaining = Math.Min(left, (long)extent.Sectors * LogicalSectorBytes);
                left -= remaining;
                uint pos = extent.Start;
                // Coalesce adjacent runs, respecting the short_ad 30-bit byte length.
                if (parts.Count > 0 && parts[^1].Start + SectorCount(parts[^1].Bytes) == pos
                    && parts[^1].Bytes < MaximumExtentBytes)
                {
                    var previous = parts[^1];
                    pos = previous.Start;
                    remaining += previous.Bytes;
                    parts.RemoveAt(parts.Count - 1);
                }
                while (remaining > 0)
                {
                    uint bytes = (uint)Math.Min(remaining, MaximumExtentBytes);
                    parts.Add(new RecordedExtent(pos, bytes));
                    pos += SectorCount(bytes);
                    remaining -= bytes;
                }
            }
            if (left != 0) throw new ArgumentException($"Incomplete UDF extents: {path}", nameof(extents));
            placements.Add(file, parts.ToArray());
        }

        if (plan.BootBridge)
        {
            WriteBridgeMetadata(plan, placements, new SequentialWriter(output, 0, cancellationToken));
            return;
        }
        foreach (var item in plan.Nodes[0].Children) RejectLinkedParents(item.SourcePath);
        ValidateSources(plan, cancellationToken);
        SequentialWriter writer = new(output, 0, cancellationToken);
        writer.SeekToLba(0);
        WriteVolumeHead(plan, writer);
        WritePartition(plan, writer, placements);
        foreach (var (file, parts) in placements) writer.WriteFile(file, parts);
        writer.SeekToLba(plan.DrawingEndLbaExclusive);
        WriteVolumeTail(plan, writer);
        ValidateSources(plan, cancellationToken);
    }

    // ECMA TR/112-4 (UDF 2.01), 2.3.10–11. Every continuation points to a
    // single block in the same partition. PreviousAllocationExtentLocation is zero.
    private static void WriteAllocations(LayoutPlan plan, Node file, byte[] page,
        RecordedExtent[] parts, List<byte[]> additional)
    {
        int index = 0, header = FileEntryHeader;
        uint location = file.EntryLba - plan.PartitionStartLba;
        while (true)
        {
            int slots = (LogicalSectorBytes - header) / ShortAdSize;
            bool more = parts.Length - index > slots;
            int count = more ? slots - 1 : parts.Length - index;
            int offset = header;
            for (int i = 0; i < count; i++)
            {
                var part = parts[index++];
                Extent(page.AsSpan(offset, ShortAdSize), part.Bytes, part.Start - plan.PartitionStartLba);
                offset += ShortAdSize;
            }
            uint next = plan.AllocationTableLba + (uint)additional.Count - plan.PartitionStartLba;
            if (more)
            {
                if (next >= plan.DrawingStartLba - plan.PartitionStartLba)
                    throw new InvalidOperationException("UDF allocation table exhausted.");
                Extent(page.AsSpan(offset, ShortAdSize), 0xc0000000u | LogicalSectorBytes, next);
                offset += ShortAdSize;
            }
            U32(page, header - 4, (uint)(offset - header));
            SetTag(page, header == FileEntryHeader ? (ushort)261 : (ushort)258, location, offset);
            if (!more) return;
            location = next;
            page = new byte[LogicalSectorBytes];
            additional.Add(page);
            header = AllocationHeader;
        }
    }
}
