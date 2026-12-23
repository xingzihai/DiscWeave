using System.Text.Json;
using DiscImageStudio.Core;
using DiscImageStudio.Iso;

namespace DiscImageStudio.Dvd;

public static class DvdBlend
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal sealed record Geometry(string Name, double Inner, double Outer, int Sectors,
        double Linear, double Quadratic, double Cubic, double BitNm, int? TotalSectors = null);

    internal sealed record Request(string Image, string[] Inputs, string Label, Geometry Geometry,
        string Preview, string Map, string Report, string? Output = null, int Low = 80, int High = 180,
        int First = 0, int End = 0, bool FitAnnulus = false,
        double InnerFraction = .44, double OuterFraction = .95,
        double UpperScale = 0, double UpperShift = 0, double SplitY = 0,
        double Scale = 1, bool IncludeGrayRuns = false, string? Strategy = null, bool MultiExtent = false,
        string Format = "iso", string? BootIso = null, bool FitInk = false, bool AutoGray = false,
        string? BootPrefix = null, string? BootProfile = null);

    // Optional plan diagnostics. A pure run ends when any payload sample in
    // the next sector is marked. These are pre-allocation intervals.
    private static IEnumerable<int[]> GrayRuns(ushort[] cost, int first, int end)
    {
        int i = first;
        while (i < end)
        {
            if (cost[i] != 0) { i++; continue; }
            int begin = i;
            while (i < end && cost[i] == 0) i++;
            yield return [begin, i - begin];
        }
    }

    public static void Run(string path, CancellationToken token, Action<double,string>? onProgress = null)
    {
        void Progress(double value, string message)
        {
            if (onProgress != null) onProgress(value,message);
            else Console.WriteLine(JsonSerializer.Serialize(new { value, message }, Json));
        }
        var request = JsonSerializer.Deserialize<Request>(File.ReadAllBytes(path), Json)
            ?? throw new ArgumentException("缺少排布参数。");
        var disc = request.Geometry ?? throw new ArgumentException("请选择盘片参数。");
        if (disc.Sectors is < 256 or > 2300000 || disc.Sectors % 16 != 0 ||
            (disc.TotalSectors is int total && (total < disc.Sectors || total > 2300000)) ||
            disc.Inner < 10 || disc.Outer > 60 || disc.Inner >= disc.Outer ||
            disc.BitNm is < 100 or > 160 || request.Low is < 0 or > 128 ||
            request.High is < 128 or > 255 || request.Low >= request.High ||
            request.InnerFraction < 0 || request.OuterFraction > 1 ||
            request.InnerFraction >= request.OuterFraction || request.First < 0 || request.End < 0 ||
            request.UpperScale is < 0 or > 10 || request.UpperShift is < -2 or > 2 ||
            request.SplitY is < -1 or > 1 || request.Scale is < .25 or > 4)
            throw new ArgumentException("无效的 DVD 几何、灰阶或绘图范围。");
        ArgumentNullException.ThrowIfNull(request.Inputs);
        bool startup = request.Format is "linux-live" or "keep-boot" or "boot" or "hybrid" or "hybrid-full" or "ram-boot" or "stream-boot" or "guard-boot";
        if (request.Format is not ("iso" or "udf" or "linux-live" or "keep-boot" or "boot" or "hybrid" or "hybrid-full" or "archive" or "guard-archive" or "linux-live" or "ram-boot" or "stream-boot" or "guard-boot") ||
            (request.MultiExtent && request.Format != "iso") ||
            (startup && (request.Inputs.Length != 0 || string.IsNullOrWhiteSpace(request.BootIso))) ||
            (!startup && !string.IsNullOrEmpty(request.BootIso)))
            throw new ArgumentException("镜像格式与所选输入不匹配。");
        if (request.FitInk && request.Format is not ("archive" or "guard-archive" or "linux-live" or "ram-boot" or "stream-boot" or "guard-boot"))
            throw new ArgumentException("笔画贴边仅用于 8 字节混排。");
        if (request.Strategy is not (null or "auto" or "spread" or "original"))
            throw new ArgumentException("无法识别的排布策略。");
        if (request.Strategy == "auto" && (request.Scale != 1 || request.FitAnnulus || request.UpperScale != 0))
            throw new ArgumentException("自动适配请使用原始画布，不要叠加自定义分区或缩放。");
        string? target = string.IsNullOrWhiteSpace(request.Output) ? null : Path.GetFullPath(request.Output);
        var paths = new List<string> { request.Preview, request.Map, request.Report };
        if (target != null) paths.AddRange([target + ".json", target]);
        using var results = new OutputFiles(paths, request.Inputs);
        Progress(.02, "正在检查文件和目录");
        if (request.Format == "keep-boot")
        {
            if (request.FitAnnulus || request.Scale != 1 || request.First != 0 || request.End != 0 ||
                request.UpperScale != 0) throw new ArgumentException("原版启动模式会根据剩余空间自动映射外圈。");
            var summary = OpticalPassthrough.Export(request,results[0],results[1],
                target == null ? null : results[4],Progress,token);
            File.WriteAllText(results[2],JsonSerializer.Serialize(summary,Json));
            if (target != null) File.Copy(results[2],results[3]);
            token.ThrowIfCancellationRequested();
            results.Publish();
            Progress(1,"已保留原版引导布局");
            return;
        }
        if (request.Format is "archive" or "guard-archive" or "linux-live" or "ram-boot" or "stream-boot" or "guard-boot")
        {
            if (request.First != 0 || request.End != 0 || request.FitAnnulus || request.UpperScale != 0 || request.Scale != 1)
                throw new ArgumentException("原尺寸归档使用完整画布，请移除区间与缩放参数。");
            bool onDemand = request.Format is "stream-boot" or "guard-boot";
            bool live = request.Format == "linux-live";
            if (live && (string.IsNullOrEmpty(request.BootPrefix) || request.BootProfile is not ("debian-live" or "alpine" or "casper")))
                throw new ArgumentException("请通过 Linux 工作台或 live.py 构建跨发行版启动前缀。");
            using var ram = startup && !live ? new BootIsoLayout(request.BootIso!, disc.Sectors, token, onDemand: onDemand) : null;
            var config = !startup ? request : request with { Inputs = [request.BootIso!], Label = live ? "DIS_LIVE" : onDemand ? "STREAM_BOOT" : "RAM_BOOT" };
            using var archive = new SlotArchive(config, token, ram);
            archive.Export(results[0], results[1], results[2], target == null ? null : results[4], Progress, token);
            if (target != null) File.Copy(results[2], results[3]);
            token.ThrowIfCancellationRequested();
            results.Publish();
            Progress(1, "完成");
            return;
        }
        using var boot = startup
            ? new BootIsoLayout(request.BootIso!, disc.Sectors, token, request.Format is "hybrid" or "hybrid-full") : null;
        var udf = request.Format == "udf"
            ? UdfImageWriter.PlanMixed(request.Inputs, (uint)disc.Sectors, request.Label) : null;
        var plan = request.Format == "iso"
            ? Iso9660ImageWriter.PlanMixed(request.Inputs, (uint)disc.Sectors, request.Label,
                request.MultiExtent ? 32 : 1) : null;
        var files = boot?.Files ?? (udf == null
            ? Iso9660ImageWriter.MixedFiles(plan!) : UdfImageWriter.MixedFiles(udf));
        int metadata = boot != null ? boot.DrawingStart :
            (int)(udf?.DrawingStartLba ?? plan!.MetadataEndLbaExclusive);
        int limit = boot?.End ?? (int)(udf?.DrawingEndLbaExclusive ?? (uint)disc.Sectors);
        int first = Math.Max(metadata, request.First);
        int end = request.End == 0 ? limit : request.End;
        if (end <= first || end > limit || files.Sum(x => (long)x.Sectors) > end - first)
            throw new ArgumentException("文件和目录超过可用扇区，或绘图区域无效。");

        Progress(.08, "按 DVD 螺旋轨道采样三色图案");
        var art = new BlendArtwork(disc);
        var selection = BlendOptimizer.Choose(art, files, request, first, end, Progress, token);
        Progress(.34, "核对灰色区域和文件分配");
        var cost = art.Cost;
        var layouts = selection.Placement.Files;
        byte[] used = new byte[disc.Sectors];
        Array.Fill(used, (byte)2, 0, first);
        Array.Fill(used, (byte)2, end, used.Length - end);
        int gray = 0, largest = 0, run = 0;
        long marks = 0, lost = 0;
        for (int i = first; i < end; i++)
        {
            marks += cost[i];
            if (cost[i] == 0) { gray++; largest = Math.Max(largest, ++run); }
            else run = 0;
        }

        var positions = files.Select(file =>
        {
            var extents = layouts[file.RelativePath];
            uint start = extents.Length > 0 ? extents[0].Start : 0;
            int changedSectors = 0;
            foreach (var extent in extents)
            for (uint i = extent.Start; i < extent.Start + extent.Sectors; i++)
            {
                if (used[i] != 0) throw new InvalidDataException("文件分配范围冲突。");
                used[i] = 1;
                if (cost[i] > 0) changedSectors++;
                lost += cost[i];
            }
            return new { file.RelativePath, start, file.Sectors, file.Length, changedSectors };
        }).ToArray();
        var stats = new
        {
            fileBytes = files.Sum(x => x.Length), fileCount = files.Count,
            placedSectors = files.Sum(x => (long)x.Sectors),
            changedSectors = positions.Sum(x => x.changedSectors),
            totalSectors = disc.Sectors, graySectors = gray, largestGrayRun = largest,
            metadataSectors = metadata,
            markedSamples = marks, lostSamples = lost
        };
        var report = new
        {
            stats, files = positions, geometry = disc, Label = boot?.Label ?? request.Label, first, end,
            request.Low, request.High, request.FitAnnulus, request.InnerFraction, request.OuterFraction,
            request.UpperScale, request.UpperShift, request.SplitY,
            compatibility = DvdReadCompatibilityModes.WriteSafeLight, clockwise = true,
            bytesPerSample = 8, psnOffset = 0x30000
        };
        string json = JsonSerializer.Serialize(report, Json);
        if (request.IncludeGrayRuns || request.Scale != 1 || request.Strategy != null || request.MultiExtent || request.Format != "iso")
        {
            var extended = JsonSerializer.SerializeToNode(report, Json)!.AsObject();
            extended["scale"] = selection.Best.Scale;
            extended["format"] = request.Format;
            if (request.MultiExtent || udf != null || request.Format is "hybrid" or "hybrid-full")
            {
                extended["multiExtent"] = true;
                var rows = extended["files"]!.AsArray();
                for (int i = 0; i < positions.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    rows[i]!["extents"] = JsonSerializer.SerializeToNode(layouts[positions[i].RelativePath], Json);
                }
            }
            if (request.Strategy != null)
            {
                var summary = extended["stats"]!.AsObject();
                summary["strategy"] = request.Strategy;
                summary["selectedScale"] = selection.Best.Scale;
                summary["originalMarkedSamples"] = selection.Trials[0].Marked;
                summary["originalLostSamples"] = selection.Trials[0].Lost;
                summary["trials"] = selection.Trials.Count;
                summary["splitFiles"] = layouts.Values.Count(parts => parts.Length > 1);
                summary["extentCount"] = layouts.Values.Sum(parts => parts.Length);
                extended["candidates"] = JsonSerializer.SerializeToNode(selection.Trials, Json);
            }
            if (request.IncludeGrayRuns)
                extended["grayRuns"] = JsonSerializer.SerializeToNode(GrayRuns(cost, first, end), Json);
            json = extended.ToJsonString(Json);
        }
        Progress(.37, "投影成品和实际文件落点");
        art.Render(results[0], results[1], used, token);
        File.WriteAllText(results[2], json);
        if (target != null)
        {
            File.WriteAllText(results[3], json);
            using var iso = new FileStream(results[4], FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            art.Write(iso, used, first, end, v => Progress(.5 + v * .40, "正在写入三色盘面"), token);
            Progress(.91, boot != null ? "更新启动目录与 EFI 分区，复制安装文件" :
                udf != null ? "写入 UDF 分配表和原始文件" : "写入 ISO 9660、Joliet 目录和原始文件");
            if (boot != null) boot.Write(layouts, iso, token);
            else if (udf != null) UdfImageWriter.WriteMixedExtents(udf, layouts, iso, token);
            else Iso9660ImageWriter.WriteMixedExtents(plan!, layouts, iso, token);
            iso.Flush(true);
        }
        token.ThrowIfCancellationRequested();
        results.Publish();
        Progress(1, "完成");
    }

    // Keep partial images private and never replace an existing destination.
    private sealed class OutputFiles : IDisposable
    {
        private readonly string[] paths, temp;
        internal string this[int i] => temp[i];
        internal OutputFiles(IEnumerable<string> outputs, string[] inputs)
        {
            paths = outputs.Select(Path.GetFullPath).ToArray();
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            if (paths.Distinct(comparer).Count() != paths.Length)
                throw new ArgumentException("输出路径不能重复。");
            foreach (string path in paths)
            {
                if (Path.Exists(path) || new FileInfo(path).LinkTarget != null)
                    throw new IOException($"输出已存在，请另选文件名。{path}");
                if (!Directory.Exists(Path.GetDirectoryName(path))) throw new DirectoryNotFoundException(path);
                foreach (string input in inputs.Where(Directory.Exists))
                {
                    string relative = Path.GetRelativePath(input, path);
                    if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                        throw new IOException("不能把输出写入选中的输入目录。");
                }
            }
            temp = paths.Select(p => Path.Combine(Path.GetDirectoryName(p)!, $".blend-{Guid.NewGuid():N}.tmp")).ToArray();
        }

        internal void Publish()
        {
            int done = 0;
            try
            {
                for (; done < paths.Length; done++) File.Move(temp[done], paths[done]);
            }
            catch
            {
                while (done > 0) File.Delete(paths[--done]);
                throw;
            }
        }

        public void Dispose()
        {
            foreach (var path in temp) File.Delete(path);
        }
    }
}
