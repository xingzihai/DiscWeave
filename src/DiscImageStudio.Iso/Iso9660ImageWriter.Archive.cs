namespace DiscImageStudio.Iso;

public static partial class Iso9660ImageWriter
{
    // The artwork is exposed as ordered, independently copyable 1 GiB files.
    // The decoder and map precede them so a reader can stream forward.
    internal static void WriteArchiveDirectory(uint sectors, string label, Stream output,
        IReadOnlyDictionary<string, (uint Start, int Length)> entries, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var root = new IsoNode("", "", true, null) { Timestamp = now };
        uint next = 32;
        foreach (var (name, area) in entries.OrderBy(x => x.Value.Start))
        {
            if (area.Start < next || area.Length <= 0 || area.Start + SectorCount(area.Length) > sectors)
                throw new InvalidDataException("Archive file ranges overlap or exceed the volume");
            next = area.Start + SectorCount(area.Length);
            root.Children.Add(new IsoNode("", name, false, root) { Timestamp = now, DataLength = area.Length });
        }
        var dirs = AssignDirectoryNumbers(root);
        AssignIdentifiers(dirs);
        var layout = BuildLayout(dirs, sectors, false);
        if (layout.MetadataEndLbaExclusive > 32) throw new InvalidDataException("Archive directory overflow");
        var plan = new LayoutPlan("", sectors, root, dirs, layout,
            NormalizePrimaryIdentifier(label, 32, "ART_DVD"), ValidateJolietVolumeLabel(label), now);
        foreach (var child in root.Children) child.DataLba = entries[child.Name].Start;
        var writer = new SequentialIsoWriter(output, token);
        writer.SeekToLba(0);
        WriteMetadata(plan, writer);
    }
}
