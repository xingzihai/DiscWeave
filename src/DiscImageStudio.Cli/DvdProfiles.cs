// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using DiscImageStudio.Core;
using DiscImageStudio.Core.Calibration;
using DiscImageStudio.Dvd;

namespace DiscImageStudio.Cli;

internal static class DvdProfiles
{
    internal static string Read(string path)
    {
        var profiles = new List<object>();
        void Add(string name, long total, long available, double inner, double outer,
                 double linear, double quadratic, double cubic)
        {
            if (available < 256 || available % 16 != 0 || available > total ||
                total > 2300000 || inner < 10 || outer > 60 || inner >= outer)
                throw new ArgumentException($"超出单层 DVD 支持范围。{name}");
            const double bitNm = 133.3;
            DvdTrackGeometry.Create(inner, outer, total * (38688 * (bitNm * 1e-6)), linear, quadratic, cubic);
            profiles.Add(new { name, inner, outer, sectors = available, totalSectors = total,
                               linear, quadratic, cubic, bitNm });
        }
        if (path.EndsWith(".calibration.json", StringComparison.OrdinalIgnoreCase))
        {
            var session = CalibrationSessionJson.Load(path);
            var fit = session.ConfirmedFit;
            var p = fit == null ? session.Target.Parameters : fit.Result.Candidates[fit.SelectedCandidateIndex].Parameters;
            if (p.Kind != CalibrationDiscKind.Dvd) throw new ArgumentException("请选择 DVD 标定会话。");
            Add((fit == null ? "初始参数 · " : "已确认 · ") + Path.GetFileNameWithoutExtension(path),
                p.Sectors, p.OutputSectors, p.InnerRadiusMm, p.OuterRadiusMm, p.PitchLinear, p.PitchQuadratic, p.PitchCubic);
        }
        else
        {
            var doc = DiscPresetJsonStore.Load(path);
            foreach (var p in doc.DvdPresets)
                if (doc.DisabledDvdPresetIds?.Contains(p.Id, StringComparer.OrdinalIgnoreCase) != true)
                    Add(p.DisplayName, p.TotalSectors, DvdDiscPreset.ResolveUsableSectors(p.TotalSectors,p.UsableSectors),
                        p.InnerRadiusMm, p.OuterRadiusMm, p.PitchLinear, p.PitchQuadratic, p.PitchCubic);
        }
        if (profiles.Count == 0) throw new ArgumentException("文件中没有启用的 DVD 预设。");
        return JsonSerializer.Serialize(profiles);
    }
}
