using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VSScope.Core;

public sealed record PipelineNode(string Name, int LineNumber, string Summary = "", bool IsOutputTarget = false);

public static partial class ScriptPipeline
{
    private static readonly HashSet<string> IgnoredAssignees = new(StringComparer.Ordinal)
    {
        "core", "vs", "vapoursynth", "os", "sys", "path", "Path"
    };

    [GeneratedRegex(@"^([A-Za-z_][A-Za-z0-9_]*)\s*=(?!=)\s*(.+)$")]
    private static partial Regex TopLevelAssignRegex();

    [GeneratedRegex(@"\bline\s+(\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PythonErrorLineRegex();

    public static IReadOnlyList<PipelineNode> ExtractNodes(string script)
    {
        if (string.IsNullOrWhiteSpace(script)) return [];

        var nodes = new List<PipelineNode>();
        var lines = script.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            if (raw.Length == 0 || char.IsWhiteSpace(raw[0]) || raw[0] == '#')
            {
                continue;
            }

            var match = TopLevelAssignRegex().Match(raw);
            if (!match.Success) continue;

            var name = match.Groups[1].Value;
            var rhs = match.Groups[2].Value.Trim();
            if (IgnoredAssignees.Contains(name) || rhs.StartsWith("vs.core", StringComparison.Ordinal))
            {
                continue;
            }
            if (!LooksLikeClipExpression(rhs))
            {
                continue;
            }

            var summary = rhs.Length <= 42 ? rhs : rhs[..39] + "...";
            nodes.Add(new PipelineNode(name, i + 1, summary, IsOutputTarget: false));
        }

        if (nodes.Count > 0)
        {
            var target = SmartScriptEditor.ResolveExplicitSetOutput(script, 0);
            var targetIdx = target is not null
                ? nodes.FindLastIndex(n => n.Name == target.VariableName && n.LineNumber <= target.SetOutputLineIndex + 1)
                : nodes.Count - 1;
            if (targetIdx >= 0)
            {
                nodes[targetIdx] = nodes[targetIdx] with { IsOutputTarget = true };
            }
        }
        return nodes;
    }

    public static PipelineNode? FindNodeAtOrBeforeLine(string script, int lineNumber)
    {
        var nodes = ExtractNodes(script);
        PipelineNode? best = null;
        foreach (var node in nodes)
        {
            if (node.LineNumber <= lineNumber)
            {
                best = node;
            }
        }
        return best;
    }

    public static string BuildNodePreviewScript(string script, PipelineNode node)
    {
        var normalized = script.Replace("\r\n", "\n");
        var lines = normalized.Split('\n');
        var startIdx = Math.Clamp(node.LineNumber - 1, 0, lines.Length - 1);
        var endLine = FindStatementEndLine(lines, startIdx);

        var sb = new StringBuilder(normalized.Length + 128);
        for (var i = 0; i <= endLine; i++)
        {
            sb.AppendLine(lines[i]);
        }
        sb.AppendLine("import vapoursynth as __vsscope_node_vs");
        sb.AppendLine("__vsscope_node_vs.clear_outputs()");
        sb.AppendLine("from vsview import set_output as __vsscope_node_out");
        sb.AppendLine($"__vsscope_node_out({node.Name}, \"{node.Name} @ L{node.LineNumber}\", index=0)");
        return sb.ToString();
    }

    private static int FindStatementEndLine(string[] lines, int startIdx)
    {
        var depth = 0;
        for (var i = startIdx; i < lines.Length; i++)
        {
            var line = lines[i];
            var inSingle = false;
            var inDouble = false;
            for (var c = 0; c < line.Length; c++)
            {
                var ch = line[c];
                if (ch == '\\' && (inSingle || inDouble))
                {
                    c++;
                    continue;
                }
                if (ch == '\'' && !inDouble) inSingle = !inSingle;
                else if (ch == '"' && !inSingle) inDouble = !inDouble;
                else if (!inSingle && !inDouble)
                {
                    if (ch == '#') break;
                    if (ch is '(' or '[' or '{') depth++;
                    else if (ch is ')' or ']' or '}' && depth > 0) depth--;
                }
            }

            var continues = depth > 0 || line.TrimEnd().EndsWith('\\');
            if (!continues) return i;
        }
        return lines.Length - 1;
    }

    public static string BuildDraftForMediaFile(string filePath)
    {
        var escapedPath = EscapePythonString(filePath);
        var escapedName = EscapePythonString(Path.GetFileName(filePath));
        return $$"""
            import vapoursynth as vs
            from vsview import set_output

            core = vs.core
            src_path = "{{escapedPath}}"
            if hasattr(core, "bs"):
                src = core.bs.VideoSource(src_path)
            elif hasattr(core, "ffms2"):
                src = core.ffms2.Source(src_path)
            elif hasattr(core, "lsmas"):
                src = core.lsmas.LWLibavSource(src_path)
            else:
                raise RuntimeError("No source plugin found (install bestsource, ffms2, or lsmas).")

            set_output(src, "{{escapedName}}")
            """;
    }

    private static string EscapePythonString(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");

    public static string BuildCompareDraft(string pathA, string pathB) =>
        BuildMultiSourceDraft([pathA, pathB]);

    public static string BuildMultiSourceDraft(IReadOnlyList<string> paths)
    {
        static string EscapePy(string p) => p.Replace("\\", "\\\\").Replace("\"", "\\\"");
        static bool IsImage(string p) => Path.GetExtension(p).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".tif" or ".tiff";

        var sb = new StringBuilder();
        sb.AppendLine("import vapoursynth as vs");
        sb.AppendLine("from vsview import set_output");
        sb.AppendLine();
        sb.AppendLine("core = vs.core");
        sb.AppendLine();
        sb.AppendLine("def _open_src(p, is_img=False):");
        sb.AppendLine("    if is_img and hasattr(core, \"imwri\"):");
        sb.AppendLine("        return core.imwri.Read(p)");
        sb.AppendLine("    if hasattr(core, \"bs\"):");
        sb.AppendLine("        return core.bs.VideoSource(p)");
        sb.AppendLine("    if hasattr(core, \"ffms2\"):");
        sb.AppendLine("        return core.ffms2.Source(p)");
        sb.AppendLine("    if hasattr(core, \"lsmas\"):");
        sb.AppendLine("        return core.lsmas.LWLibavSource(p)");
        sb.AppendLine("    raise RuntimeError(\"No source plugin found (install imwri, bestsource, ffms2, or lsmas).\")");
        sb.AppendLine();

        for (var i = 0; i < paths.Count; i++)
        {
            var esc = EscapePy(paths[i]);
            var name = EscapePy(Path.GetFileName(paths[i]));
            var varName = paths.Count == 1 ? "src" : $"src_{(char)('a' + Math.Min(i, 25))}{(i >= 26 ? i.ToString() : string.Empty)}";
            var label = paths.Count == 1 ? name : $"{(char)('A' + Math.Min(i, 25))}: {name}";
            var isImg = IsImage(paths[i]) ? "True" : "False";
            sb.AppendLine($"{varName} = _open_src(\"{esc}\", is_img={isImg})");
            sb.AppendLine($"set_output({varName}, \"{label}\", index={i})");
        }
        return sb.ToString();
    }

    public static bool TryParseErrorLine(string? errorMessage, out int lineNumber)
    {
        lineNumber = 0;
        if (string.IsNullOrWhiteSpace(errorMessage)) return false;

        var matches = PythonErrorLineRegex().Matches(errorMessage);
        if (matches.Count == 0) return false;
        return int.TryParse(matches[^1].Groups[1].Value, out lineNumber) && lineNumber > 0;
    }

    private static bool LooksLikeClipExpression(string rhs)
    {
        // Strip trailing inline comments outside string literals before classifying.
        var trimmed = StripInlineComment(rhs).Trim();
        if (trimmed.StartsWith('"') || trimmed.StartsWith('\'') || trimmed.StartsWith("r\"", StringComparison.Ordinal) || trimmed.StartsWith("r'", StringComparison.Ordinal))
        {
            return false;
        }
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{') || trimmed.StartsWith("True", StringComparison.Ordinal) || trimmed.StartsWith("False", StringComparison.Ordinal))
        {
            return false;
        }
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            return false;
        }
        return trimmed.Contains('(') || trimmed.Contains('.') || trimmed.Contains('[');
    }

    private static string StripInlineComment(string s)
    {
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch == '\\' && (inSingle || inDouble)) { i++; continue; }
            if (ch == '\'' && !inDouble) inSingle = !inSingle;
            else if (ch == '"' && !inSingle) inDouble = !inDouble;
            else if (ch == '#' && !inSingle && !inDouble) return s[..i];
        }
        return s;
    }
}
