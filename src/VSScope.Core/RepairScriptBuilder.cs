namespace VSScope.Core;

public static class RepairScriptBuilder
{
    public static bool HasRepairableFindings(DirtyEdgeReport report) =>
        !report.Crop.IsEmpty || report.DirtyLeft > 0 || report.DirtyRight > 0 || report.DirtyTop > 0 || report.DirtyBottom > 0;

    public static string BuildRepairSnippet(DirtyEdgeReport report, bool useFillBorders = true, uint subsamplingW = 1, uint subsamplingH = 1)
    {
        var lines = new List<string>();
        var cur = "{var}";
        if (!useFillBorders)
        {
            var modX = 1u << (int)Math.Min(subsamplingW, 3);
            var modY = 1u << (int)Math.Min(subsamplingH, 3);
            static uint AlignUp(uint v, uint m) => v == 0 || m <= 1 ? v : ((v + m - 1) / m) * m;
            var totalL = AlignUp(report.Crop.Left + report.DirtyLeft, modX);
            var totalR = AlignUp(report.Crop.Right + report.DirtyRight, modX);
            var totalT = AlignUp(report.Crop.Top + report.DirtyTop, modY);
            var totalB = AlignUp(report.Crop.Bottom + report.DirtyBottom, modY);
            if (totalL > 0 || totalR > 0 || totalT > 0 || totalB > 0)
            {
                lines.Add($"{{target}} = core.std.CropRel({cur}, left={totalL}, right={totalR}, top={totalT}, bottom={totalB})");
            }
            return string.Join('\n', lines);
        }

        if (!report.Crop.IsEmpty)
        {
            lines.Add($"{{target}} = core.std.CropRel({cur}, left={report.Crop.Left}, right={report.Crop.Right}, top={report.Crop.Top}, bottom={report.Crop.Bottom})");
            cur = "{target}";
        }

        if (report.DirtyLeft > 0 || report.DirtyRight > 0 || report.DirtyTop > 0 || report.DirtyBottom > 0)
        {
            lines.Add($"{{target}} = core.fb.FillBorders({cur}, left={report.DirtyLeft}, right={report.DirtyRight}, top={report.DirtyTop}, bottom={report.DirtyBottom}, mode=\"fixborders\")");
        }

        return string.Join('\n', lines);
    }

    public static SmartScriptEditResult ApplyRepair(string script, int outputIndex, DirtyEdgeReport report, bool useFillBorders = true, uint subsamplingW = 1, uint subsamplingH = 1)
    {
        var snippet = BuildRepairSnippet(report, useFillBorders, subsamplingW, subsamplingH);
        if (string.IsNullOrWhiteSpace(snippet))
        {
            var noop = SmartScriptEditor.ResolveOutputTarget(script, outputIndex);
            return new SmartScriptEditResult(script, Math.Max(1, noop.SetOutputLineIndex), noop.VariableName, false, false);
        }

        return SmartScriptEditor.ApplyFilterTemplate(
            script,
            outputIndex,
            snippet,
            derivedVar: "repaired");
    }
}
