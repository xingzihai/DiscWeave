using System.Text;

namespace DiscImageStudio.Iso;

public static partial class Iso9660ImageWriter
{
    /// <summary>One file. RelativePath is a slash-separated ISO path without a leading slash.</summary>
    public sealed record MixedFile(string RelativePath, string SourcePath, long Length, uint Sectors);

    /// <summary>A sector-aligned part of a file, in source order rather than LBA order.</summary>
    public sealed record MixedExtent(uint Start, uint Sectors);

    private readonly record struct FileSection(uint Start, uint Sectors, uint Bytes);

    /// <summary>
    /// Build a virtual root containing the selected files and directories themselves.
    /// Reserve at most one record per 32 sectors (rounded up), capped by maxParts (1 to 32).
    /// A zero-byte file still needs one directory record.
    /// </summary>
    public static LayoutPlan PlanMixed(IReadOnlyList<string> inputs, uint volumeSectors, string volumeLabel,
        int maxParts = 1)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(volumeLabel);
        if (maxParts is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(maxParts));
        if (volumeSectors <= FirstMetadataLba)
            throw new ArgumentOutOfRangeException(nameof(volumeSectors), "ISO volume too small for metadata.");

        string label = ValidateJolietVolumeLabel(volumeLabel);
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;
        IsoNode root = new(string.Empty, string.Empty, isDirectory: true, parent: null) { Timestamp = timestamp };
        List<FileSystemInfo> entries = new(inputs.Count);
        foreach (string input in inputs)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(input);
            if (!Path.IsPathFullyQualified(input))
                throw new ArgumentException($"Expected an absolute input path: {input}", nameof(inputs));
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
            if (Path.GetFileName(path).Length == 0)
                throw new ArgumentException($"Select a named directory rather than a filesystem root: {input}", nameof(inputs));
            FileAttributes attributes = File.GetAttributes(path);
            RejectLinkedParents(path);
            entries.Add((attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(path) : new FileInfo(path));
        }

        foreach (FileSystemInfo entry in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            AddSource(root, entry);

        List<IsoNode> directories = AssignDirectoryNumbers(root);
        foreach (IsoNode directory in directories)
        {
            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            foreach (IsoNode child in directory.Children)
            {
                if (!child.IsDirectory)
                {
                    int groups = (int)((SectorCount(child.DataLength) + 31) / 32);
                    child.RecordLimit = Math.Clamp(groups, 1, maxParts);
                }

                // The legacy single-directory authoring mode can shorten or rename identifiers.
                // In mixed mode the planner, UI and Joliet tree must agree on each name.
                string name = child.Name.Normalize(NormalizationForm.FormC);
                int limit = MaximumJolietIdentifierCharacters - (child.IsDirectory ? 0 : 2);
                if (name.Length > limit || name != NormalizeJolietText(name)
                    || name.Any(char.IsControl) || name.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0
                    || name.EndsWith('.') || name.EndsWith(' '))
                    throw new ArgumentException($"Unsupported Joliet name (maximum {limit} UCS-2 characters): {child.SourcePath}", nameof(inputs));
                if (!names.Add(name))
                    throw new ArgumentException($"Duplicate name in the same ISO directory: {child.SourcePath}", nameof(inputs));
            }
        }

        AssignIdentifiers(directories);
        Layout layout = BuildLayout(directories, volumeSectors, filesAtOuterRing: false);
        return new LayoutPlan(string.Empty, volumeSectors, root, directories, layout,
            NormalizePrimaryIdentifier(volumeLabel, 32, "DVD_IMAGE"), label, timestamp);
    }

    private static void RejectLinkedParents(string path)
    {
        for (DirectoryInfo? parent = Directory.GetParent(path); parent is not null; parent = parent.Parent)
        {
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Linked directories are not supported in mixed input: {parent.FullName}");
        }
    }

    private static IEnumerable<(string Path, IsoNode File)> MixedEntries(IsoNode directory, string prefix = "")
    {
        foreach (IsoNode child in directory.Children)
        {
            string path = prefix + child.Name.Normalize(NormalizationForm.FormC);
            if (!child.IsDirectory)
                yield return (path, child);
            else
                foreach (var nested in MixedEntries(child, path + "/"))
                    yield return nested;
        }
    }

    public static IReadOnlyList<MixedFile> MixedFiles(LayoutPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return MixedEntries(plan._root).Select(entry => new MixedFile(entry.Path, entry.File.SourcePath,
            entry.File.DataLength, SectorCount(entry.File.DataLength))).ToArray();
    }

    /// <summary>
    /// Patch a pre-sized image in place. Validate the complete allocation and source snapshot
    /// before writing. Every file needs a key, including empty files (use LBA 0 for those).
    /// A failed or cancelled stream must be discarded by the caller.
    /// </summary>
    public static void WriteMixed(LayoutPlan plan, IReadOnlyDictionary<string, uint> starts,
        Stream output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(starts);
        if (starts.Count != plan.FileCount)
            throw new ArgumentException("Provide exactly one start LBA for each file.", nameof(starts));
        WriteMixedCore(plan, output, cancellationToken, (path, sectors) =>
        {
            if (!starts.TryGetValue(path, out uint start))
                throw new ArgumentException($"Missing start LBA: {path}", nameof(starts));
            if (start >= plan.VolumeSectors || (sectors != 0 && start < plan.MetadataEndLbaExclusive)
                || sectors > plan.VolumeSectors - start)
                throw new ArgumentOutOfRangeException(nameof(starts), $"File outside the data area: {path}");
            return sectors == 0 ? [] : [new MixedExtent(start, sectors)];
        });
    }

    /// <summary>
    /// Write ISO 9660 Level 3 file sections in the supplied order. Each non-final section
    /// contains whole sectors. Empty files require an empty array. Discard a failed output.
    /// </summary>
    public static void WriteMixedExtents(LayoutPlan plan, IReadOnlyDictionary<string, MixedExtent[]> extents,
        Stream output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(extents);
        if (extents.Count != plan.FileCount)
            throw new ArgumentException("Provide one list of extents per file.", nameof(extents));
        WriteMixedCore(plan, output, cancellationToken, (path, _) =>
            extents.TryGetValue(path, out var parts) && parts != null ? parts :
                throw new ArgumentException($"Missing extents: {path}", nameof(extents)));
    }

    private static void WriteMixedCore(LayoutPlan plan, Stream output, CancellationToken cancellationToken,
        Func<string, uint, MixedExtent[]> getExtents)
    {
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();
        if (!output.CanSeek || !output.CanWrite || output.Length != (long)plan.VolumeSectors * LogicalSectorBytes)
            throw new ArgumentException("Mixed ISO output must be a seekable, writable, pre-sized disc image.", nameof(output));

        // Snapshot the validated sections once for both directory trees and the payload writer.
        Dictionary<IsoNode, FileSection[]> placements = new(plan.FileCount);
        foreach ((string path, IsoNode file) in MixedEntries(plan._root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            uint sectors = SectorCount(file.DataLength);
            var parts = getExtents(path, sectors);
            if (parts.Length > file.RecordLimit || (parts.Length == 0) != (sectors == 0))
                throw new ArgumentException($"Invalid extent count for {path} (limit {file.RecordLimit}).");
            if (sectors == 0)
            {
                placements.Add(file, [new FileSection(0, 0, 0)]);
                continue;
            }

            FileSection[] sections = new FileSection[parts.Length];
            long remaining = file.DataLength;
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                if (part == null || part.Sectors == 0 || part.Start < plan.MetadataEndLbaExclusive ||
                    part.Start >= plan.VolumeSectors || part.Sectors > plan.VolumeSectors - part.Start)
                    throw new ArgumentException($"Invalid extent or extent outside data area: {path}");
                if (part.Sectors > sectors)
                    throw new ArgumentException($"Too many sectors allocated to {path}.");
                sectors -= part.Sectors;
                uint bytes = checked((uint)Math.Min(remaining, (long)part.Sectors * LogicalSectorBytes));
                sections[i] = new FileSection(part.Start, part.Sectors, bytes);
                remaining -= bytes;
            }
            if (sectors != 0) throw new ArgumentException($"Not enough sectors allocated to {path}.");
            placements.Add(file, sections);
        }

        uint next = plan.MetadataEndLbaExclusive;
        foreach (var part in placements.Values.SelectMany(parts => parts).Where(p => p.Sectors > 0).OrderBy(p => p.Start))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (part.Start < next) throw new ArgumentException($"Overlapping file extents at LBA {part.Start}.");
            next = checked(part.Start + part.Sectors);
        }

        foreach (IsoNode entry in plan._root.Children)
            RejectLinkedParents(entry.SourcePath);
        foreach (IsoNode directory in plan._directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (directory.Parent is null) continue;
            FileAttributes attributes = File.GetAttributes(directory.SourcePath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException($"Source directory changed after ISO planning: {directory.SourcePath}");
        }
        ValidateSources(plan, cancellationToken);

        SequentialIsoWriter writer = new(output, cancellationToken);
        writer.SeekToLba(0);
        WriteMetadata(plan, writer, placements);
        writer.PadToLba(plan.MetadataEndLbaExclusive);
        foreach (var (file, sections) in placements.OrderBy(p => p.Value[0].Start))
            writer.WriteFileAtLba(file, sections);
    }
}
