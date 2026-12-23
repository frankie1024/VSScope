using System.Text;

namespace VSScope.Core;

public static class RepairScriptBuilder
{
    public static bool HasRepairableFindings(DirtyEdgeReport report) =>
        !report.Crop.IsEmpty || report.DirtyLeft > 0 || report.DirtyRight > 0 || report.DirtyTop > 0 || report.DirtyBottom > 0;

    public static string BuildRepairSnippet(DirtyEdgeReport report, bool useFillBorders = true)
    {
        var lines = new List<string>();
        var cur = "{var}";
        if (!report.Crop.IsEmpty)
        {
            lines.Add($"{{target}} = core.std.CropRel({cur}, left={report.Crop.Left}, right={report.Crop.Right}, top={report.Crop.Top}, bottom={report.Crop.Bottom})");
            cur = "{target}";
        }

        if (report.DirtyLeft > 0 || report.DirtyRight > 0 || report.DirtyTop > 0 || report.DirtyBottom > 0)
        {
            if (useFillBorders)
            {
                lines.Add($"{{target}} = core.fb.FillBorders({cur}, left={report.DirtyLeft}, right={report.DirtyRight}, top={report.DirtyTop}, bottom={report.DirtyBottom}, mode=\"fixborders\")");
            }
            else
            {
                lines.Add($"{{target}} = core.std.CropRel({cur}, left={report.DirtyLeft}, right={report.DirtyRight}, top={report.DirtyTop}, bottom={report.DirtyBottom})");
            }
        }

        return string.Join('\n', lines);
    }

    public static SmartScriptEditResult ApplyRepair(string script, int outputIndex, DirtyEdgeReport report, bool useFillBorders = true)
    {
        var snippet = BuildRepairSnippet(report, useFillBorders);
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
