using MixedExtent = DiscImageStudio.Iso.Iso9660ImageWriter.MixedExtent;
using MixedFile = DiscImageStudio.Iso.Iso9660ImageWriter.MixedFile;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("DiscImageStudio.Dvd")]

namespace DiscImageStudio.Iso;

public static partial class UdfImageWriter
{
    private const string BiosPath = "boot/grub/i386-pc/eltorito.img";

    // Only used with the fingerprinted Ubuntu 26.04.1 server layout. The
    // ISO and UDF namespaces share all data except ISO-only initrd padding.
    internal static LayoutPlan PlanBootBridge(IReadOnlyList<MixedFile> files,
        uint sectors, uint efi, string label)
    {
        var date = new DateTimeOffset(2026, 8, 26, 12, 54, 0, TimeSpan.Zero);
        var root = new Node("", "", true, null) { Timestamp = date };
        List<Node> nodes = [root];
        void Add(string path, long length, byte[]? link = null)
        {
            Node parent = root;
            string[] names = path.Split('/');
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i];
                bool dir = i + 1 < names.Length;
                Node? child = parent.Children.Find(n => n.Name == name);
                if (child == null)
                {
                    child = new Node("", name, dir, parent) {
                        Identifier = EncodeIdentifier(name), Timestamp = date,
                        UniqueId = checked((ulong)nodes.Count + 15),
                        Link = dir ? null : link, DataLength = dir ? 0 : length
                    };
                    nodes.Add(child);
                    parent.Children.Add(child);
                }
                else if (!dir || !child.IsDirectory) throw new InvalidDataException(path);
                parent = child;
            }
        }
        foreach (var file in files) Add(file.RelativePath, file.Length);
        Add(BiosPath, 31662);
        Add(".disk/base_installable", 0);
        Add("boot/grub/i386-pc/fdt.lst", 0);
        Add("boot/grub/x86_64-efi/fdt.lst", 0);
        Add("casper/ubuntu-server-minimal.ubuntu-server.installer.generic.manifest", 0);
        // ECMA-167 part 4 path components: 4 = current, 5 = named child.
        byte[] target = EncodeIdentifier("resolute");
        Add("ubuntu", 4, [4, 0, 0, 0]);
        foreach (string alias in new[] { "stable", "unstable" })
            Add("dists/" + alias, target.Length + 4, [5, (byte)target.Length, 0, 0, ..target]);
        return PlanEntries(nodes, sectors, label, date, efi);
    }

    internal static void WriteBootBridge(LayoutPlan plan, IReadOnlyDictionary<string, MixedExtent[]> files,
        Stream output, CancellationToken token)
    {
        if (!plan.BootBridge) throw new ArgumentException("Expected boot bridge");
        var all = new Dictionary<string, MixedExtent[]>(files, StringComparer.Ordinal);
        all.Add(BiosPath, [new MixedExtent(799, 16)]);
        foreach (Node node in plan.Nodes.Where(n => !n.IsDirectory && (n.Link != null || n.DataLength == 0)))
            all.Add(RelativeName(node), []);
        WriteMixedExtents(plan, all, output, token);
    }

    private static void WriteBridgeMetadata(LayoutPlan plan, Dictionary<Node, RecordedExtent[]> allocations,
        SequentialWriter writer)
    {
        // ISO descriptors occupy 16..19. Use space vacated by the offset-16
        // alternate tree. Do not pad over ISO directory or El Torito sectors.
        writer.SeekToLba(20);
        writer.WriteAtLba(20, VolumeRecognition("BEA01"));
        writer.WriteAtLba(21, VolumeRecognition("NSR03"));
        writer.WriteAtLba(22, VolumeRecognition("TEA01"));
        writer.SeekToLba(256);
        writer.WriteAtLba(256, Anchor(plan, 256));
        WriteVolumeDescriptors(plan, writer, plan.Vds);
        writer.WriteAtLba(plan.Integrity, IntegrityDescriptor(plan));
        writer.WriteAtLba(plan.Integrity + 1, Descriptor(8, plan.Integrity + 1, 512));
        WritePartition(plan, writer, allocations);
        // The last DVD sector belongs to backup GPT. UDF uses two anchors.
        writer.SeekToLba(plan.VolumeSectors - 257);
        writer.WriteAtLba(plan.VolumeSectors - 257, Anchor(plan, plan.VolumeSectors - 257));
        WriteVolumeDescriptors(plan, writer, plan.ReserveVdsLba);
    }
}
