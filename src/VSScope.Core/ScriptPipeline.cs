using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VSScope.Core;

public sealed record PipelineNode(
    string Name,
    int LineNumber,
    string Summary = "",
    bool IsOutputTarget = false,
    bool IsBypassed = false);

public static partial class ScriptPipeline
{
    public const string BypassPrefix = "# [vsscope:bypass] ";
    public const string BypassAliasMarker = "# [vsscope:bypass-alias]";

    private static readonly HashSet<string> IgnoredAssignees = new(StringComparer.Ordinal)
    {
        "core", "vs", "vapoursynth", "os", "sys", "path", "Path"
    };

    [GeneratedRegex(@"^([A-Za-z_][A-Za-z0-9_]*)\s*=(?!=)\s*(.+)$")]
    private static partial Regex TopLevelAssignRegex();

    [GeneratedRegex(@"(?:\bline\s+(?<num>\d+)\b|第\s*(?<num>\d+)\s*行)", RegexOptions.IgnoreCase)]
    private static partial Regex PythonErrorLineRegex();

    [GeneratedRegex(@"(?:[rRuUfFbB]{0,2})(?:""(?<dq>[^""\r\n]+)""|'(?<sq>[^'\r\n]+)')")]
    private static partial Regex PythonStringLiteralRegex();

    /// <summary>
    /// Extracts the first existing media path referenced in a VapourSynth script.
    /// Set <paramref name="containerOnly"/> to true when probing container metadata (e.g. ffprobe embedded chapters).
    /// </summary>
    public static string? ExtractPrimarySourceMediaPath(string? script, string? scriptPath = null, bool containerOnly = true)
    {
        if (string.IsNullOrWhiteSpace(script)) return null;
        var baseDir = !string.IsNullOrWhiteSpace(scriptPath) ? Path.GetDirectoryName(scriptPath) : null;
        foreach (var rawLine in script.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = rawLine.TrimStart();
            if (trimmed.Length == 0 || trimmed[0] == '#') continue;
            var code = StripInlineComment(trimmed);
            foreach (Match m in PythonStringLiteralRegex().Matches(code))
            {
                var rawVal = m.Groups["dq"].Success ? m.Groups["dq"].Value : m.Groups["sq"].Value;
                if (string.IsNullOrWhiteSpace(rawVal)) continue;
                var matchesExt = containerOnly
                    ? ChapterHelper.IsChapterMediaContainer(rawVal)
                    : MediaFormatCatalog.IsScriptSourceMedia(rawVal);
                if (!matchesExt) continue;

                var candidate = rawVal.Replace("\\\\", "\\");
                try
                {
                    if (!Path.IsPathRooted(candidate) && !string.IsNullOrWhiteSpace(baseDir))
                    {
                        candidate = Path.GetFullPath(Path.Combine(baseDir, candidate));
                    }
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }
        return null;
    }

    public static IReadOnlyList<PipelineNode> ExtractNodes(string script)
    {
        if (string.IsNullOrWhiteSpace(script)) return [];

        var nodes = new List<PipelineNode>();
        var knownClips = new HashSet<string>(StringComparer.Ordinal);
        var lines = script.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            if (string.IsNullOrWhiteSpace(raw) || char.IsWhiteSpace(raw[0]))
            {
                continue;
            }
            if (raw.StartsWith("def ", StringComparison.Ordinal) || raw.StartsWith("class ", StringComparison.Ordinal))
            {
                continue;
            }

            if (raw.Contains(BypassAliasMarker, StringComparison.Ordinal))
            {
                continue;
            }

            var isBypassed = false;
            var candidate = raw;
            if (raw.StartsWith(BypassPrefix, StringComparison.Ordinal))
            {
                isBypassed = true;
                candidate = raw[BypassPrefix.Length..];
                if (candidate.Length == 0 || char.IsWhiteSpace(candidate[0]) || candidate[0] == '#')
                {
                    continue;
                }
            }
            else if (raw[0] == '#')
            {
                continue;
            }

            var match = TopLevelAssignRegex().Match(candidate);
            if (!match.Success) continue;

            var name = match.Groups[1].Value;
            var rhs = match.Groups[2].Value.Trim();
            if (IgnoredAssignees.Contains(name)
                || name.StartsWith('_')
                || name.EndsWith("_enabled", StringComparison.Ordinal)
                || rhs.StartsWith("vs.core", StringComparison.Ordinal))
            {
                continue;
            }

            var strippedRhs = StripInlineComment(rhs).Trim();
            var isClipExpr = LooksLikeClipExpression(rhs) || knownClips.Contains(strippedRhs);
            if (!isClipExpr)
            {
                continue;
            }

            // Unwrap managed guard block summary (e.g. `sample = src` + `if sample_enabled:\n    sample = core.std.SelectRangeEvery(...)`)
            var displayRhs = strippedRhs;
            if (!isBypassed && knownClips.Contains(strippedRhs))
            {
                var guardInner = TryExtractManagedGuardSummary(lines, i, name);
                if (!string.IsNullOrWhiteSpace(guardInner))
                {
                    displayRhs = guardInner;
                }
            }

            knownClips.Add(name);
            var summary = displayRhs.Length <= 42 ? displayRhs : displayRhs[..39] + "...";
            nodes.Add(new PipelineNode(name, i + 1, summary, IsOutputTarget: false, IsBypassed: isBypassed));
        }

        if (nodes.Count > 0)
        {
            var target = SmartScriptEditor.ResolveExplicitSetOutput(script, 0);
            var targetIdx = target is not null
                ? nodes.FindLastIndex(n => !n.IsBypassed && n.Name == target.VariableName && n.LineNumber <= target.SetOutputLineIndex + 1)
                : nodes.FindLastIndex(static n => !n.IsBypassed);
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
            if (!node.IsBypassed && node.LineNumber <= lineNumber)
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
        var endLine = ExtendForManagedGuard(lines, FindStatementEndLine(lines, startIdx), node.Name);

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
        char? tripleQuote = null;
        for (var i = startIdx; i < lines.Length; i++)
        {
            var line = lines[i];
            var inSingle = false;
            var inDouble = false;
            for (var c = 0; c < line.Length; c++)
            {
                var ch = line[c];
                if (tripleQuote.HasValue)
                {
                    if (ch == '\\') { c++; continue; }
                    if (ch == tripleQuote.Value && c + 2 < line.Length && line[c + 1] == ch && line[c + 2] == ch)
                    {
                        tripleQuote = null;
                        c += 2;
                    }
                    continue;
                }
                if (ch == '\\' && (inSingle || inDouble))
                {
                    c++;
                    continue;
                }
                if (ch == '\'' && !inDouble)
                {
                    if (!inSingle && c + 2 < line.Length && line[c + 1] == '\'' && line[c + 2] == '\'')
                    {
                        tripleQuote = '\'';
                        c += 2;
                    }
                    else
                    {
                        inSingle = !inSingle;
                    }
                }
                else if (ch == '"' && !inSingle)
                {
                    if (!inDouble && c + 2 < line.Length && line[c + 1] == '"' && line[c + 2] == '"')
                    {
                        tripleQuote = '"';
                        c += 2;
                    }
                    else
                    {
                        inDouble = !inDouble;
                    }
                }
                else if (!inSingle && !inDouble)
                {
                    if (ch == '#') break;
                    if (ch is '(' or '[' or '{') depth++;
                    else if (ch is ')' or ']' or '}' && depth > 0) depth--;
                }
            }

            var continues = tripleQuote.HasValue || depth > 0 || line.TrimEnd().EndsWith('\\');
            if (!continues) return i;
        }
        return lines.Length - 1;
    }

    public static string BuildDraftForMediaFile(string filePath, IReadOnlySet<string>? loadedPlugins = null)
    {
        var literal = FormatPythonPathLiteral(filePath);
        var ext = Path.GetExtension(filePath);
        var category = MediaFormatCatalog.Classify(ext);
        string loaderCall;
        if (ext.Equals(".dgi", StringComparison.OrdinalIgnoreCase))
        {
            loaderCall = "core.dgdecodenv.DGSource(file)";
        }
        else if (ext.Equals(".d2v", StringComparison.OrdinalIgnoreCase))
        {
            loaderCall = "core.d2v.Source(file)";
        }
        else if (category == MediaSourceCategory.Image)
        {
            loaderCall = "core.imwri.Read(file)";
        }
        else if (loadedPlugins is { Count: > 0 })
        {
            // Raw elementary / unindexed streams (.avc/.264/.hevc/.265/.ivf/.obu/.y4m/etc.) lack container
            // seek tables, causing BestSource linear seeks and FFMS2 stalls; route them to L-SMASH first.
            if (category == MediaSourceCategory.RawOrUnindexedStream)
            {
                if (loadedPlugins.Contains("lsmas")) loaderCall = "core.lsmas.LWLibavSource(file)";
                else if (loadedPlugins.Contains("bs")) loaderCall = "core.bs.VideoSource(file, cachemode=3, showprogress=True)";
                else if (loadedPlugins.Contains("ffms2")) loaderCall = "core.ffms2.Source(file)";
                else loaderCall = "core.lsmas.LWLibavSource(file)";
            }
            else
            {
                // Containerized & transport media (.mkv/.mp4/.m2ts/etc.): prefer BestSource (frame-accurate) -> lsmas -> ffms2
                if (loadedPlugins.Contains("bs")) loaderCall = "core.bs.VideoSource(file, cachemode=3, showprogress=True)";
                else if (loadedPlugins.Contains("lsmas")) loaderCall = "core.lsmas.LWLibavSource(file)";
                else if (loadedPlugins.Contains("ffms2")) loaderCall = "core.ffms2.Source(file)";
                else loaderCall = "core.lsmas.LWLibavSource(file)";
            }
        }
        else
        {
            loaderCall = "core.lsmas.LWLibavSource(file)";
        }

        return $$"""
            import vapoursynth as vs

            core = vs.core
            file = {{literal}}
            src = {{loaderCall}}
            src.set_output()
            """;
    }

    private static string FormatPythonPathLiteral(string path) =>
        path.IndexOfAny(['"', '\r', '\n']) >= 0 || path.EndsWith('\\')
            ? $"\"{EscapePythonString(path)}\""
            : $"r\"{path}\"";

    private static string EscapePythonString(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");

    public static string BuildCompareDraft(string pathA, string pathB) =>
        BuildMultiSourceDraft([pathA, pathB]);

    public static string BuildMultiSourceDraft(IReadOnlyList<string> paths)
    {
        var sb = new StringBuilder();
        sb.AppendLine("import vapoursynth as vs");
        sb.AppendLine("try:");
        sb.AppendLine("    from vsview import set_output");
        sb.AppendLine("except ImportError:");
        sb.AppendLine("    def set_output(clip, name=None, index=0, **kw): clip.set_output(index)");
        sb.AppendLine();
        sb.AppendLine("core = vs.core");
        sb.AppendLine();
        sb.AppendLine("def _open_src(p, is_img=False):");
        sb.AppendLine("    if is_img and hasattr(core, \"imwri\"):");
        sb.AppendLine("        return core.imwri.Read(p)");
        sb.AppendLine("    pl = p.lower()");
        sb.AppendLine("    if pl.endswith(\".dgi\") and hasattr(core, \"dgdecodenv\"):");
        sb.AppendLine("        return core.dgdecodenv.DGSource(p)");
        sb.AppendLine("    if pl.endswith(\".d2v\") and hasattr(core, \"d2v\"):");
        sb.AppendLine("        return core.d2v.Source(p)");
        sb.AppendLine("    errs = []");
        sb.AppendLine("    # Comparison draft: prefer FFMS2 for standard indexed containers,");
        sb.AppendLine("    # and L-SMASH / BestSource for transport & raw/unindexed streams.");
        sb.AppendLine($"    is_ts_or_raw = pl.endswith({MediaFormatCatalog.PythonNonStandardContainerTuple})");
        sb.AppendLine("    loaders = (");
        sb.AppendLine("        (\"lsmas\", lambda: core.lsmas.LWLibavSource(p)),");
        sb.AppendLine("        (\"bs\", lambda: core.bs.VideoSource(p, cachemode=3, showprogress=True)),");
        sb.AppendLine("        (\"ffms2\", lambda: core.ffms2.Source(p)),");
        sb.AppendLine("    ) if is_ts_or_raw else (");
        sb.AppendLine("        (\"ffms2\", lambda: core.ffms2.Source(p)),");
        sb.AppendLine("        (\"lsmas\", lambda: core.lsmas.LWLibavSource(p)),");
        sb.AppendLine("        (\"bs\", lambda: core.bs.VideoSource(p, cachemode=3, showprogress=True)),");
        sb.AppendLine("    )");
        sb.AppendLine("    for name, fn in loaders:");
        sb.AppendLine("        if hasattr(core, name):");
        sb.AppendLine("            try:");
        sb.AppendLine("                return fn()");
        sb.AppendLine("            except Exception as e:");
        sb.AppendLine("                errs.append(f\"{name}: {e}\")");
        sb.AppendLine("    raise RuntimeError(\"; \".join(errs) if errs else \"No source plugin found (install lsmas, bestsource, or ffms2).\")");
        sb.AppendLine();

        for (var i = 0; i < paths.Count; i++)
        {
            var esc = EscapePythonString(paths[i]);
            var name = EscapePythonString(Path.GetFileName(paths[i]));
            var varName = paths.Count == 1 ? "src" : $"src_{(char)('a' + Math.Min(i, 25))}{(i >= 26 ? i.ToString() : string.Empty)}";
            var label = paths.Count == 1 ? name : $"{(char)('A' + Math.Min(i, 25))}: {name}";
            var isImg = MediaFormatCatalog.IsImage(paths[i]) ? "True" : "False";
            sb.AppendLine($"{varName} = _open_src(\"{esc}\", is_img={isImg})");
            sb.AppendLine($"set_output({varName}, \"{label}\", index={i})");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Wraps the active script and appends a single dropped video/image as Output #1
    /// for non-destructive Quick Compare against the current script output (Output #0).
    /// </summary>
    public static string BuildScriptVsFileCompareScript(string currentScript, int outputIndex, string mediaPath)
    {
        var esc = EscapePythonString(mediaPath);
        var fileName = EscapePythonString(Path.GetFileName(mediaPath));
        var isImg = MediaFormatCatalog.IsImage(mediaPath);
        var sb = new StringBuilder(currentScript.Length + 512);
        var trimmedScript = currentScript.TrimEnd();
        sb.AppendLine(trimmedScript);
        if (trimmedScript.EndsWith('\\'))
        {
            sb.AppendLine();
        }
        sb.AppendLine();
        sb.AppendLine("# --- VSScope Quick Compare Wrapper (non-destructive) ---");
        sb.AppendLine("import vapoursynth as __vsscope_qc_vs");
        sb.AppendLine("from vsview import set_output as __vsscope_qc_out");
        sb.AppendLine($"__vsscope_qc_outs = __vsscope_qc_vs.get_outputs()");
        sb.AppendLine($"__vsscope_qc_a = __vsscope_qc_outs.get({outputIndex}) or next(iter(__vsscope_qc_outs.values()), None)");
        sb.AppendLine("if __vsscope_qc_a is None:");
        sb.AppendLine("    raise RuntimeError(\"Current script has no output to compare against.\")");
        sb.AppendLine("__vsscope_qc_clip_a = __vsscope_qc_a.clip if hasattr(__vsscope_qc_a, \"clip\") else __vsscope_qc_a");
        sb.AppendLine("__vsscope_qc_alpha_a = getattr(__vsscope_qc_a, \"alpha\", None)");
        sb.AppendLine("__vsscope_qc_core = __vsscope_qc_vs.core");
        sb.AppendLine("def __vsscope_qc_open(p, is_img=False):");
        sb.AppendLine("    if is_img and hasattr(__vsscope_qc_core, \"imwri\"):");
        sb.AppendLine("        return __vsscope_qc_core.imwri.Read(p)");
        sb.AppendLine("    pl = p.lower()");
        sb.AppendLine("    if pl.endswith(\".dgi\") and hasattr(__vsscope_qc_core, \"dgdecodenv\"):");
        sb.AppendLine("        return __vsscope_qc_core.dgdecodenv.DGSource(p)");
        sb.AppendLine("    if pl.endswith(\".d2v\") and hasattr(__vsscope_qc_core, \"d2v\"):");
        sb.AppendLine("        return __vsscope_qc_core.d2v.Source(p)");
        sb.AppendLine("    errs = []");
        sb.AppendLine($"    is_ts_or_raw = pl.endswith({MediaFormatCatalog.PythonNonStandardContainerTuple})");
        sb.AppendLine("    loaders = (");
        sb.AppendLine("        (\"lsmas\", lambda: __vsscope_qc_core.lsmas.LWLibavSource(p)),");
        sb.AppendLine("        (\"bs\", lambda: __vsscope_qc_core.bs.VideoSource(p, cachemode=3, showprogress=True)),");
        sb.AppendLine("        (\"ffms2\", lambda: __vsscope_qc_core.ffms2.Source(p)),");
        sb.AppendLine("    ) if is_ts_or_raw else (");
        sb.AppendLine("        (\"ffms2\", lambda: __vsscope_qc_core.ffms2.Source(p)),");
        sb.AppendLine("        (\"lsmas\", lambda: __vsscope_qc_core.lsmas.LWLibavSource(p)),");
        sb.AppendLine("        (\"bs\", lambda: __vsscope_qc_core.bs.VideoSource(p, cachemode=3, showprogress=True)),");
        sb.AppendLine("    )");
        sb.AppendLine("    for name, fn in loaders:");
        sb.AppendLine("        if hasattr(__vsscope_qc_core, name):");
        sb.AppendLine("            try:");
        sb.AppendLine("                return fn()");
        sb.AppendLine("            except Exception as e:");
        sb.AppendLine("                errs.append(f\"{name}: {e}\")");
        sb.AppendLine("    raise RuntimeError(\"; \".join(errs) if errs else \"No source plugin found (install lsmas, bestsource, or ffms2).\")");
        sb.AppendLine($"__vsscope_qc_clip_b = __vsscope_qc_open(\"{esc}\", is_img={(isImg ? "True" : "False")})");
        sb.AppendLine("__vsscope_qc_vs.clear_outputs()");
        sb.AppendLine("__vsscope_qc_out(__vsscope_qc_clip_a, \"A: Script\", index=0, alpha=__vsscope_qc_alpha_a)");
        sb.AppendLine($"__vsscope_qc_out(__vsscope_qc_clip_b, \"B: {fileName}\", index=1)");
        return sb.ToString();
    }

    public static bool TryParseErrorLine(string? errorMessage, out int lineNumber)
    {
        lineNumber = 0;
        if (string.IsNullOrWhiteSpace(errorMessage)) return false;

        var matches = PythonErrorLineRegex().Matches(errorMessage);
        if (matches.Count == 0) return false;
        return int.TryParse(matches[^1].Groups["num"].Value, out lineNumber) && lineNumber > 0;
    }

    private static string? TryExtractManagedGuardSummary(string[] lines, int assignIdx, string varName)
    {
        var next = assignIdx + 1;
        while (next < lines.Length && string.IsNullOrWhiteSpace(lines[next])) next++;
        if (next >= lines.Length || !Regex.IsMatch(lines[next], $@"^[ \t]*if[ \t]+{Regex.Escape(varName)}_enabled[ \t]*:"))
        {
            return null;
        }
        for (var j = next + 1; j < lines.Length; j++)
        {
            if (string.IsNullOrWhiteSpace(lines[j])) continue;
            if (!char.IsWhiteSpace(lines[j][0])) break;
            var m = TopLevelAssignRegex().Match(lines[j].Trim());
            if (m.Success && string.Equals(m.Groups[1].Value, varName, StringComparison.Ordinal))
            {
                return StripInlineComment(m.Groups[2].Value).Trim();
            }
        }
        return null;
    }

    private static int ExtendForManagedGuard(string[] lines, int endLine, string varName)
    {
        var next = endLine + 1;
        while (next < lines.Length && string.IsNullOrWhiteSpace(lines[next])) next++;
        if (next >= lines.Length || !Regex.IsMatch(lines[next], $@"^[ \t]*if[ \t]+{Regex.Escape(varName)}_enabled[ \t]*:"))
        {
            return endLine;
        }
        var blockEnd = next;
        for (var j = next + 1; j < lines.Length; j++)
        {
            if (string.IsNullOrWhiteSpace(lines[j])) continue;
            if (char.IsWhiteSpace(lines[j][0])) blockEnd = j;
            else break;
        }
        return blockEnd;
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
