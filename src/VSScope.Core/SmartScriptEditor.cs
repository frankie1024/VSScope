using System.Globalization;
using System.Text.RegularExpressions;

namespace VSScope.Core;

public sealed record SmartScriptOutputTarget(
    string VariableName,
    int SetOutputLineIndex,
    int OutputIndex,
    bool FoundSetOutput,
    bool IsHelperCall);

public sealed record SmartScriptEditResult(
    string UpdatedScript,
    int TargetLineNumber,
    string ResolvedVariableName,
    bool UpdatedInPlace,
    bool AddedImport);

public sealed record NodeCompareResult(
    string Script,
    string BeforeVariable,
    string AfterVariable,
    int TargetLineNumber);

public sealed record EncodePreflightReport(
    bool HasActiveSampling,
    bool HasActiveAbCompare,
    bool HasActiveManagedFrameInfo,
    bool HasManualDebugOverlay,
    int OutputCount,
    bool HasUnguardedVsviewImport)
{
    public bool HasMultipleOutputs => OutputCount > 1 && !HasActiveAbCompare;
    public bool HasAutoFixableIssues => HasActiveSampling || HasActiveAbCompare || HasActiveManagedFrameInfo;
    public bool HasAdvisoryWarnings => HasManualDebugOverlay || HasMultipleOutputs || HasUnguardedVsviewImport;
    public bool HasAnyIssue => HasAutoFixableIssues || HasAdvisoryWarnings;

    public string FormatSummary()
    {
        var items = new List<string>();
        if (HasActiveSampling) items.Add("Smart Sampling active");
        if (HasActiveAbCompare) items.Add("Before/After Compare active");
        if (HasActiveManagedFrameInfo) items.Add("Managed FrameInfo active");
        if (HasManualDebugOverlay) items.Add("Manual debug overlay detected");
        if (HasMultipleOutputs) items.Add($"{OutputCount} outputs declared");
        if (HasUnguardedVsviewImport) items.Add("Unguarded vsview/vspreview import");
        return items.Count == 0 ? "Clean for encoding" : string.Join("; ", items);
    }
}

public static partial class SmartScriptEditor
{
    private const string SmartSamplingMarker = "# [VSScope Smart Sampling]";
    private const string FrameInfoMarker = "# [VSScope FrameInfo]";
    private const string AbCompareMarker = "# [VSScope A/B Compare]";
    private const string AbCompareSavedPrefix = "# [VSScope A/B Saved] ";

    private static readonly HashSet<string> PythonKeywords = new(StringComparer.Ordinal)
    {
        "False", "None", "True", "and", "as", "assert", "async", "await",
        "break", "class", "continue", "def", "del", "elif", "else", "except",
        "finally", "for", "from", "global", "if", "import", "in", "is",
        "lambda", "nonlocal", "not", "or", "pass", "raise", "return", "try",
        "while", "with", "yield"
    };

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?<var>[A-Za-z_][A-Za-z0-9_]*)\.set_output\s*\((?<args>[^)]*)\)\s*(?:#.*)?$")]
    private static partial Regex MethodSetOutputRegex();

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?:(?:vsview|vspreview)(?:\.api)?\.)?set_output\s*\((?<args>.*)\)\s*(?:#.*)?$")]
    private static partial Regex HelperSetOutputRegex();

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?<var>[A-Za-z_][A-Za-z0-9_]*)\s*=(?!=)\s*(?<rhs>.+)$")]
    private static partial Regex AssignmentRegex();

    [GeneratedRegex(@"^[ \t]*import\s+(?<mod>[A-Za-z_][A-Za-z0-9_\.]*)(?:\s+as\s+(?<alias>[A-Za-z_][A-Za-z0-9_]*))?\s*(?:#.*)?$")]
    private static partial Regex ImportModuleRegex();

    [GeneratedRegex(@"^[ \t]*from\s+(?<mod>[A-Za-z_][A-Za-z0-9_\.]*)\s+import\s+(?<names>.+?)\s*(?:#.*)?$")]
    private static partial Regex FromImportRegex();

    [GeneratedRegex(@"^[ \t]*(?<var>[A-Za-z_]\w*)_enabled[ \t]*=[ \t]*(?<enabled>True|False)[ \t]+# \[(?:VSScope|FlowEncode) Smart Sampling\][ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex SmartSamplingSwitchRegex();

    [GeneratedRegex(@"^[ \t]*(?<var>[A-Za-z_]\w*)_enabled[ \t]*=[ \t]*(?<enabled>True|False)[ \t]+# \[(?:VSScope|FlowEncode) FrameInfo\][ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex FrameInfoSwitchRegex();

    [GeneratedRegex(@"# \[(?:VSScope|FlowEncode) A/B Compare\]")]
    private static partial Regex AbCompareMarkerRegex();

    [GeneratedRegex(@"^(?<indent>[ \t]*)# \[(?:VSScope|FlowEncode) A/B Saved\] (?<rest>.+)$")]
    private static partial Regex AbCompareSavedRegex();

    [GeneratedRegex(@"\bindex\s*=\s*(?<idx>\d+)\b")]
    private static partial Regex ExplicitIndexRegex();

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex IdentifierRegex();

    [GeneratedRegex(@"(?:(?<!\bdef[ \t]+)\b(?:FrameInfo|frame_info)\s*\(|\.(?:text\.(?:Text|ClipInfo|FrameNum|FrameProps|CoreInfo))\s*\()")]
    private static partial Regex ManualDebugOverlayRegex();

    [GeneratedRegex(@"^if\b.*\bis_preview\s*\(\s*\)\s*:")]
    private static partial Regex PreviewGuardIfRegex();

    [GeneratedRegex(@"^(?:import\s+(?:vsview|vspreview)\b|from\s+(?:vsview|vspreview)(?:\.[A-Za-z_]\w*)*\s+import\b)")]
    private static partial Regex PreviewImportRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex ValidIdentifierRegex();

    public static bool IsValidIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) && ValidIdentifierRegex().IsMatch(value.Trim()) && !PythonKeywords.Contains(value.Trim());

    public static SmartScriptOutputTarget? ResolveExplicitSetOutput(string script, int outputIndex = 0)
    {
        var lines = SplitLines(script ?? string.Empty, out _);
        SmartScriptOutputTarget? matched = null;
        SmartScriptOutputTarget? firstAny = null;
        var seenHelperCount = 0;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#')) continue;

            var m = MethodSetOutputRegex().Match(line);
            if (m.Success)
            {
                var idx = ParseSetOutputIndex(m.Groups["args"].Value, 0);
                var candidate = new SmartScriptOutputTarget(m.Groups["var"].Value, i, idx, true, false);
                firstAny ??= candidate;
                if (idx == outputIndex) matched = candidate;
                continue;
            }

            var hm = HelperSetOutputRegex().Match(line);
            if (hm.Success && TryExtractHelperSetOutputVar(hm.Groups["args"].Value, seenHelperCount, out var helperVar, out var helperIdx))
            {
                seenHelperCount++;
                var candidate = new SmartScriptOutputTarget(helperVar, i, helperIdx, true, true);
                firstAny ??= candidate;
                if (helperIdx == outputIndex) matched = candidate;
            }
        }

        return matched ?? (outputIndex == 0 ? firstAny : null);
    }

    public static SmartScriptOutputTarget ResolveOutputTarget(string script, int outputIndex = 0)
    {
        if (ResolveExplicitSetOutput(script, outputIndex) is { } explicitTarget)
        {
            return explicitTarget;
        }

        var lines = SplitLines(script ?? string.Empty, out _);
        var nodes = ScriptPipeline.ExtractNodes(script ?? string.Empty);
        var fallbackVar = nodes.Count > 0 ? nodes[^1].Name : (outputIndex == 0 ? "clip" : $"clip_{outputIndex}");
        return new SmartScriptOutputTarget(fallbackVar, lines.Count, outputIndex, false, false);
    }

    public static SmartScriptEditResult ApplyCrop(
        string script,
        int outputIndex,
        CropRect crop,
        bool isAbsolute = false,
        uint clipWidth = 0,
        uint clipHeight = 0)
    {
        var lines = SplitLines(script ?? string.Empty, out var newline);
        var addedImport = EnsureVapourSynthRuntime(lines, needsCore: true, needsVs: false, out _);
        var target = ResolveOutputTarget(string.Join(newline, lines), outputIndex);
        var varName = target.VariableName;

        string BuildStmt(string lhs, string inputClip)
        {
            if (isAbsolute && clipWidth > crop.Left + crop.Right && clipHeight > crop.Top + crop.Bottom)
            {
                var w = clipWidth - crop.Left - crop.Right;
                var h = clipHeight - crop.Top - crop.Bottom;
                return $"{lhs} = core.std.CropAbs({inputClip}, width={w}, height={h}, left={crop.Left}, top={crop.Top})";
            }
            return $"{lhs} = core.std.CropRel({inputClip}, left={crop.Left}, right={crop.Right}, top={crop.Top}, bottom={crop.Bottom})";
        }

        var existingCropRegex = new Regex(
            $@"^(?<indent>[ \t]*){Regex.Escape(varName)}\s*=\s*(?:core\.std\.Crop(?:Rel|Abs)?|(?<recv>[A-Za-z_][A-Za-z0-9_]*)\.std\.Crop(?:Rel|Abs)?)\s*\(");

        var limit = Math.Min(target.SetOutputLineIndex, lines.Count);
        for (var i = limit - 1; i >= 0; i--)
        {
            var m = existingCropRegex.Match(lines[i]);
            if (!m.Success) continue;

            var endIdx = FindStatementEndLineIndex(lines, i);
            var existingStmt = string.Join(" ", lines.Skip(i).Take(endIdx - i + 1).Select(StripInlineCommentPreserveStrings));
            var inputClip = m.Groups["recv"].Success ? m.Groups["recv"].Value : ExtractFirstClipArg(existingStmt, varName);
            lines[i] = m.Groups["indent"].Value + BuildStmt(varName, inputClip);
            if (endIdx > i) lines.RemoveRange(i + 1, endIdx - i);

            return new SmartScriptEditResult(string.Join(newline, lines), i + 1, varName, true, addedImport);
        }

        addedImport |= EnsureBaseClipIfMissing(lines, ref target, out var appendOutput);
        var oldVar = target.VariableName;
        var targetVar = ResolveUniqueVariableName("cropped", CollectBoundIdentifiers(lines, oldVar));
        var stmt = BuildStmt(targetVar, oldVar);
        var insertAt = InsertBeforeLine(lines, target.SetOutputLineIndex, [stmt]);
        FinalizeOutputLine(lines, target, insertAt, 1, oldVar, targetVar, appendOutput);

        return new SmartScriptEditResult(string.Join(newline, lines), insertAt + 1, targetVar, false, addedImport);
    }

    public static SmartScriptEditResult ApplyAlignment(
        string script,
        int outputIndex,
        int frameOffset,
        double shiftX,
        double shiftY)
    {
        var hasSubpixel = Math.Abs(shiftX) >= 0.0005 || Math.Abs(shiftY) >= 0.0005;
        if (frameOffset == 0 && !hasSubpixel)
        {
            var noopTarget = ResolveOutputTarget(script ?? string.Empty, outputIndex);
            return new SmartScriptEditResult(script ?? string.Empty, Math.Max(1, noopTarget.SetOutputLineIndex), noopTarget.VariableName, false, false);
        }

        var lines = SplitLines(script ?? string.Empty, out var newline);
        var target = ResolveOutputTarget(string.Join(newline, lines), outputIndex);
        var addedImport = EnsureBaseClipIfMissing(lines, ref target, out var appendOutput);
        var oldVar = target.VariableName;
        var targetVar = ResolveUniqueVariableName("aligned", CollectBoundIdentifiers(lines, oldVar));

        var statements = new List<string>();
        var current = oldVar;
        if (frameOffset > 0)
        {
            statements.Add($"{targetVar} = {current}[{frameOffset}:]");
            current = targetVar;
        }
        else if (frameOffset < 0)
        {
            statements.Add($"{targetVar} = {current}[0] * {-frameOffset} + {current}");
            current = targetVar;
        }

        if (hasSubpixel)
        {
            statements.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{targetVar} = {current}.resize.Spline36(src_left={shiftX:0.###}, src_top={shiftY:0.###})"));
        }

        var insertAt = InsertBeforeLine(lines, target.SetOutputLineIndex, statements);
        FinalizeOutputLine(lines, target, insertAt, statements.Count, oldVar, targetVar, appendOutput);

        return new SmartScriptEditResult(string.Join(newline, lines), insertAt + 1, targetVar, false, addedImport);
    }

    public static SmartScriptEditResult ApplyReplaceRanges(
        string script,
        int outputIndex,
        IReadOnlyList<SceneRange> ranges,
        string filteredVar = "flt")
    {
        if (ranges.Count == 0)
        {
            var noop = ResolveOutputTarget(script ?? string.Empty, outputIndex);
            return new SmartScriptEditResult(script ?? string.Empty, Math.Max(1, noop.SetOutputLineIndex), noop.VariableName, false, false);
        }

        var formatted = string.Join(", ", ranges.Select(r => $"({r.StartFrame}, {r.EndFrame})"));
        var template = $"{{target}} = replace_ranges({{var}}, {filteredVar}, [{formatted}])";
        return ApplyFilterTemplate(
            script,
            outputIndex,
            template,
            importLine: "from vstools import replace_ranges",
            derivedVar: "ranged");
    }

    public static SmartScriptEditResult ApplyFilterTemplate(
        string script,
        int outputIndex,
        string templateCode,
        string? importLine = null,
        string? derivedVar = null,
        int? insertAtLineNumber = null)
    {
        var lines = SplitLines(script ?? string.Empty, out var newline);
        var normalizedTemplate = (templateCode ?? string.Empty).ReplaceLineEndings("\n").Trim('\n');
        var rawLines = normalizedTemplate.Split('\n').Select(static l => l.Replace("{clip}", "{var}", StringComparison.Ordinal)).ToList();
        if (rawLines.Count == 0 || rawLines.All(string.IsNullOrWhiteSpace))
        {
            var noop = ResolveOutputTarget(script ?? string.Empty, outputIndex);
            return new SmartScriptEditResult(script ?? string.Empty, Math.Max(1, noop.SetOutputLineIndex), noop.VariableName, false, false);
        }

        var needsCore = rawLines.Any(static l => l.Contains("core.", StringComparison.Ordinal));
        var needsVs = rawLines.Any(static l => Regex.IsMatch(l, @"\bvs\.[A-Za-z_]\w*"));
        var addedImport = EnsureVapourSynthRuntime(lines, needsCore, needsVs, out _);

        string resolvedAlias = string.Empty;
        if (!string.IsNullOrWhiteSpace(importLine))
        {
            addedImport |= EnsureImportLine(lines, importLine.Trim(), out resolvedAlias);
        }

        var target = ResolveOutputTarget(string.Join(newline, lines), outputIndex);
        addedImport |= EnsureBaseClipIfMissing(lines, ref target, out var appendOutput);

        var oldVar = target.VariableName;
        var cleanDerived = IsValidIdentifier(derivedVar) ? derivedVar!.Trim() : null;
        var boundNames = CollectBoundIdentifiers(lines, oldVar);
        var targetVar = cleanDerived is not null ? ResolveUniqueVariableName(cleanDerived, boundNames) : oldVar;

        if (cleanDerived is not null && !rawLines.Any(static l => l.Contains("{target}", StringComparison.Ordinal)))
        {
            var lastCodeIdx = rawLines.FindLastIndex(static l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith('#'));
            if (lastCodeIdx >= 0)
            {
                var assign = AssignmentRegex().Match(rawLines[lastCodeIdx]);
                if (assign.Success)
                {
                    rawLines[lastCodeIdx] = $"{assign.Groups["indent"].Value}{{target}} = {assign.Groups["rhs"].Value}";
                }
                else if (rawLines[lastCodeIdx].Length == rawLines[lastCodeIdx].TrimStart().Length)
                {
                    rawLines[lastCodeIdx] = "{target} = " + rawLines[lastCodeIdx];
                }
            }
        }

        var rendered = rawLines.Select(line => line
            .Replace("{var}", oldVar, StringComparison.Ordinal)
            .Replace("{target}", targetVar, StringComparison.Ordinal)
            .Replace("{alias}", resolvedAlias, StringComparison.Ordinal)).ToList();

        var useCaretInsert = insertAtLineNumber is > 0;
        var insertLineIdx = useCaretInsert
            ? Math.Clamp(insertAtLineNumber!.Value - 1, 0, lines.Count)
            : target.SetOutputLineIndex;

        var insertAt = InsertBeforeLine(lines, insertLineIdx, rendered);
        if (!useCaretInsert)
        {
            FinalizeOutputLine(lines, target, insertAt, rendered.Count, oldVar, targetVar, appendOutput);
        }

        return new SmartScriptEditResult(string.Join(newline, lines), insertAt + 1, targetVar, false, addedImport);
    }

    public static bool IsSmartSamplingEnabled(string script) =>
        SmartSamplingSwitchRegex().Match(script ?? string.Empty).Groups["enabled"].Value == "True";

    public static SmartScriptEditResult ToggleSmartSampling(string script, int cycle = 500, int length = 25)
    {
        script ??= string.Empty;
        var existing = SmartSamplingSwitchRegex().Match(script);
        if (existing.Success)
        {
            var enabled = existing.Groups["enabled"];
            var next = enabled.Value == "True" ? "False" : "True";
            var updated = script[..enabled.Index] + next + script[(enabled.Index + enabled.Length)..];
            var lineNo = script[..existing.Index].Count(static c => c == '\n') + 1;
            return new SmartScriptEditResult(updated, lineNo, existing.Groups["var"].Value, true, false);
        }

        var names = CollectBoundIdentifiers(SplitLines(script, out _));
        var sampleVar = ResolveUniqueVariableName("sample", names, extraSuffix: "_enabled");
        var template = string.Join('\n',
            $"{sampleVar}_enabled = True  {SmartSamplingMarker}",
            "{target} = {var}",
            $"if {sampleVar}_enabled:",
            $"    {{target}} = core.std.SelectRangeEvery({{var}}, cycle={Math.Max(2, cycle)}, length={Math.Max(1, length)})");
        return ApplyFilterTemplate(script, 0, template, derivedVar: sampleVar);
    }

    public static bool IsFrameInfoEnabled(string script) =>
        FrameInfoSwitchRegex().Match(script ?? string.Empty).Groups["enabled"].Value == "True";

    public static SmartScriptEditResult ToggleFrameInfo(string script)
    {
        script ??= string.Empty;
        var existing = FrameInfoSwitchRegex().Match(script);
        if (existing.Success)
        {
            var enabled = existing.Groups["enabled"];
            var next = enabled.Value == "True" ? "False" : "True";
            var updated = script[..enabled.Index] + next + script[(enabled.Index + enabled.Length)..];
            var lineNo = script[..existing.Index].Count(static c => c == '\n') + 1;
            return new SmartScriptEditResult(updated, lineNo, existing.Groups["var"].Value, true, false);
        }

        var names = CollectBoundIdentifiers(SplitLines(script, out _));
        var fiVar = ResolveUniqueVariableName("frameinfo", names, extraSuffix: "_enabled");
        var template = string.Join('\n',
            $"{fiVar}_enabled = True  {FrameInfoMarker}",
            "{target} = {var}",
            $"if {fiVar}_enabled:",
            "    {target} = core.text.FrameProps({var})");
        return ApplyFilterTemplate(script, 0, template, derivedVar: fiVar);
    }

    public static bool IsBeforeAfterCompareEnabled(string script) =>
        !string.IsNullOrEmpty(script) && AbCompareMarkerRegex().IsMatch(script);

    public static SmartScriptEditResult ToggleBeforeAfterCompare(string script, int cursorLineNumber)
    {
        script ??= string.Empty;
        var lines = SplitLines(script, out var newline);

        if (IsBeforeAfterCompareEnabled(script))
        {
            var restored = new List<string>(lines.Count);
            var restoredLine = 1;
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (AbCompareMarkerRegex().IsMatch(line)) continue;

                var saved = AbCompareSavedRegex().Match(line);
                if (saved.Success)
                {
                    restoredLine = restored.Count + 1;
                    restored.Add(saved.Groups["indent"].Value + saved.Groups["rest"].Value);
                    continue;
                }
                restored.Add(line);
            }
            return new SmartScriptEditResult(string.Join(newline, restored), restoredLine, "Restored", true, false);
        }

        var nodes = ScriptPipeline.ExtractNodes(script);
        if (nodes.Count < 2)
        {
            return new SmartScriptEditResult(script, Math.Max(1, cursorLineNumber), nodes.FirstOrDefault()?.Name ?? "clip", false, false);
        }

        var targetNode = ScriptPipeline.FindNodeAtOrBeforeLine(script, cursorLineNumber) ?? nodes[^1];
        var targetNodeIdx = -1;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] == targetNode) { targetNodeIdx = i; break; }
        }
        if (targetNodeIdx <= 0)
        {
            targetNodeIdx = nodes.Count - 1;
            targetNode = nodes[targetNodeIdx];
        }

        var startIdx = Math.Clamp(targetNode.LineNumber - 1, 0, lines.Count - 1);
        var stmtEndIdx = FindStatementEndLineIndex(lines, startIdx);
        var beforeVar = ResolveBeforeVariable(lines, nodes, targetNodeIdx, startIdx, stmtEndIdx);

        for (var i = 0; i < lines.Count; i++)
        {
            if (MethodSetOutputRegex().IsMatch(lines[i]) || HelperSetOutputRegex().IsMatch(lines[i]))
            {
                var trimmedStart = lines[i].TrimStart();
                var indent = lines[i][..(lines[i].Length - trimmedStart.Length)];
                lines[i] = indent + AbCompareSavedPrefix + trimmedStart;
                if (indent.Length > 0)
                {
                    lines.Insert(i + 1, $"{indent}pass  {AbCompareMarker}");
                    if (i < startIdx) startIdx++;
                    if (i <= stmtEndIdx) stmtEndIdx++;
                    i++;
                }
            }
        }

        lines.Insert(stmtEndIdx + 1, $"_vs_after = {targetNode.Name}  {AbCompareMarker}");
        lines.Insert(startIdx, $"_vs_before = {beforeVar}  {AbCompareMarker}");
        lines.Add($"_vs_before.set_output(0)  {AbCompareMarker}");
        lines.Add($"_vs_after.set_output(1)  {AbCompareMarker}");

        return new SmartScriptEditResult(
            string.Join(newline, lines),
            startIdx + 2,
            $"{beforeVar} vs {targetNode.Name}",
            false,
            false);
    }

    public static NodeCompareResult? BuildNodeCompareScript(string script, PipelineNode node)
    {
        if (string.IsNullOrWhiteSpace(script)) return null;
        var cleanScript = IsBeforeAfterCompareEnabled(script)
            ? ToggleBeforeAfterCompare(script, node.LineNumber).UpdatedScript
            : script;

        var lines = SplitLines(cleanScript, out var newline);
        var nodes = ScriptPipeline.ExtractNodes(cleanScript);
        if (nodes.Count < 2) return null;

        var nodeIdx = -1;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Name == node.Name && nodes[i].LineNumber == node.LineNumber)
            {
                nodeIdx = i;
                break;
            }
        }
        if (nodeIdx < 0)
        {
            nodeIdx = nodes.ToList().FindLastIndex(n => n.Name == node.Name);
        }
        if (nodeIdx <= 0) return null;

        var target = nodes[nodeIdx];
        var startIdx = Math.Clamp(target.LineNumber - 1, 0, lines.Count - 1);
        var endIdx = ExtendNodeEndForManagedGuard(lines, FindStatementEndLineIndex(lines, startIdx), target.Name);
        var beforeVar = ResolveBeforeVariable(lines, nodes, nodeIdx, startIdx, endIdx);

        var kept = new List<string>(endIdx + 10);
        for (var i = 0; i < startIdx; i++)
        {
            kept.Add(CommentOutSetOutput(lines[i]));
        }
        kept.Add($"__vsscope_before = {beforeVar}");
        for (var i = startIdx; i <= endIdx && i < lines.Count; i++)
        {
            kept.Add(CommentOutSetOutput(lines[i]));
        }
        kept.Add($"__vsscope_after = {target.Name}");
        kept.Add("import vapoursynth as __vsscope_cmp_vs");
        kept.Add("__vsscope_cmp_vs.clear_outputs()");
        kept.Add("from vsview import set_output as __vsscope_cmp_out");
        var sameName = string.Equals(beforeVar, target.Name, StringComparison.Ordinal);
        var beforeLabel = sameName ? $"Before ({beforeVar})" : $"Before: {beforeVar}";
        var afterLabel = sameName ? $"After ({target.Name} @ L{target.LineNumber})" : $"After: {target.Name}";
        kept.Add($"__vsscope_cmp_out(__vsscope_before, \"{beforeLabel}\", index=0)");
        kept.Add($"__vsscope_cmp_out(__vsscope_after, \"{afterLabel}\", index=1)");

        return new NodeCompareResult(string.Join(newline, kept), beforeVar, target.Name, target.LineNumber);
    }

    public static EncodePreflightReport AnalyzeEncodePreflight(string script)
    {
        script ??= string.Empty;
        var lines = SplitLines(script, out _);
        var hasSampling = IsSmartSamplingEnabled(script);
        var hasAbCompare = IsBeforeAfterCompareEnabled(script);
        var hasManagedFrameInfo = IsFrameInfoEnabled(script);

        var fiMatch = FrameInfoSwitchRegex().Match(script);
        var fiVar = fiMatch.Success ? fiMatch.Groups["var"].Value : null;

        var hasManualOverlay = false;
        var hasUnguardedVsview = false;
        var outputs = new HashSet<int>();

        var inFiIf = false;
        var fiIfIndent = 0;
        var inPreviewIf = false;
        var previewIfIndent = 0;
        var tryIndents = new Stack<int>();

        for (var i = 0; i < lines.Count; i++)
        {
            var raw = lines[i];
            var trimmedStart = raw.TrimStart();
            if (string.IsNullOrWhiteSpace(trimmedStart) || trimmedStart.StartsWith('#')) continue;

            var indent = raw.Length - trimmedStart.Length;
            if (inFiIf && indent <= fiIfIndent) inFiIf = false;
            if (inPreviewIf && indent <= previewIfIndent) inPreviewIf = false;
            while (tryIndents.Count > 0 && indent <= tryIndents.Peek()) tryIndents.Pop();

            if (Regex.IsMatch(trimmedStart, @"^try\s*:"))
            {
                tryIndents.Push(indent);
                continue;
            }
            if (PreviewGuardIfRegex().IsMatch(trimmedStart))
            {
                inPreviewIf = true;
                previewIfIndent = indent;
                continue;
            }
            if (fiVar is not null && Regex.IsMatch(trimmedStart, $@"^if[ \t]+{Regex.Escape(fiVar)}_enabled[ \t]*:"))
            {
                inFiIf = true;
                fiIfIndent = indent;
                continue;
            }

            var endIdx = FindStatementEndLineIndex(lines, i);
            var combined = string.Join(" ", lines.Skip(i).Take(endIdx - i + 1).Select(StripCommentsAndStrings)).Trim();

            if (!inPreviewIf && tryIndents.Count == 0 && PreviewImportRegex().IsMatch(combined))
            {
                hasUnguardedVsview = true;
            }
            if (!inPreviewIf)
            {
                var mm = MethodSetOutputRegex().Match(combined);
                if (mm.Success)
                {
                    outputs.Add(ParseSetOutputIndex(mm.Groups["args"].Value, 0));
                }
                else
                {
                    var hm = HelperSetOutputRegex().Match(combined);
                    if (hm.Success && TryExtractHelperSetOutputVar(hm.Groups["args"].Value, outputs.Count, out _, out var hIdx))
                    {
                        outputs.Add(hIdx);
                    }
                }
            }
            if (!inFiIf && ManualDebugOverlayRegex().IsMatch(combined))
            {
                hasManualOverlay = true;
            }

            i = endIdx;
        }

        return new EncodePreflightReport(
            hasSampling,
            hasAbCompare,
            hasManagedFrameInfo,
            hasManualOverlay,
            outputs.Count,
            hasUnguardedVsview);
    }

    public static string AutoFixForEncode(string script)
    {
        var current = script ?? string.Empty;
        for (var guard = 0; guard < 16 && IsSmartSamplingEnabled(current); guard++)
        {
            current = ToggleSmartSampling(current).UpdatedScript;
        }
        if (IsBeforeAfterCompareEnabled(current))
        {
            current = ToggleBeforeAfterCompare(current, 1).UpdatedScript;
        }
        for (var guard = 0; guard < 16 && IsFrameInfoEnabled(current); guard++)
        {
            current = ToggleFrameInfo(current).UpdatedScript;
        }
        return ScriptCleanupHelper.CleanForEncode(current);
    }

    private static string ResolveBeforeVariable(
        List<string> lines,
        IReadOnlyList<PipelineNode> nodes,
        int targetNodeIdx,
        int startIdx,
        int endIdx)
    {
        var targetName = nodes[targetNodeIdx].Name;
        var earlier = nodes.Take(targetNodeIdx).Select(static n => n.Name).ToList();
        if (earlier.Contains(targetName, StringComparer.Ordinal))
        {
            return targetName;
        }

        var combined = string.Join(" ", lines.Skip(startIdx).Take(endIdx - startIdx + 1).Select(StripCommentsAndStrings));
        var eq = combined.IndexOf('=');
        var rhs = eq >= 0 ? combined[(eq + 1)..] : combined;
        return earlier.LastOrDefault(v => Regex.IsMatch(rhs, $@"\b{Regex.Escape(v)}\b")) ?? earlier[^1];
    }

    private static int ExtendNodeEndForManagedGuard(List<string> lines, int endIdx, string variableName)
    {
        var nextIdx = endIdx + 1;
        while (nextIdx < lines.Count && string.IsNullOrWhiteSpace(lines[nextIdx])) nextIdx++;
        if (nextIdx >= lines.Count || !Regex.IsMatch(lines[nextIdx], $@"^[ \t]*if[ \t]+{Regex.Escape(variableName)}_enabled[ \t]*:"))
        {
            return endIdx;
        }

        var ifIndent = lines[nextIdx].Length - lines[nextIdx].TrimStart().Length;
        var blockEnd = nextIdx;
        for (var j = nextIdx + 1; j < lines.Count; j++)
        {
            if (string.IsNullOrWhiteSpace(lines[j])) continue;
            var jIndent = lines[j].Length - lines[j].TrimStart().Length;
            if (jIndent > ifIndent) blockEnd = j;
            else break;
        }
        return blockEnd;
    }

    private static string CommentOutSetOutput(string line)
    {
        if (!MethodSetOutputRegex().IsMatch(line) && !HelperSetOutputRegex().IsMatch(line)) return line;
        var trimmed = line.TrimStart();
        var indent = line[..(line.Length - trimmed.Length)];
        return indent.Length > 0 ? $"{indent}pass  # [VSScope] {trimmed}" : $"# [VSScope] {line}";
    }

    private static bool EnsureVapourSynthRuntime(List<string> lines, bool needsCore, bool needsVs, out string vsAlias)
    {
        vsAlias = "vs";
        if (!needsCore && !needsVs) return false;

        var added = false;
        if (lines.Count == 1 && string.IsNullOrWhiteSpace(lines[0])) lines.Clear();

        var hasCore = lines.Any(static l => Regex.IsMatch(l, @"^[ \t]*core\s*="));
        var hasVs = false;
        foreach (var line in lines)
        {
            var m = ImportModuleRegex().Match(line);
            if (m.Success && m.Groups["mod"].Value == "vapoursynth")
            {
                vsAlias = m.Groups["alias"].Success ? m.Groups["alias"].Value : "vapoursynth";
                hasVs = true;
                break;
            }
        }

        if ((needsVs || (needsCore && !hasCore)) && !hasVs)
        {
            added |= EnsureImportLine(lines, "import vapoursynth as vs", out vsAlias);
        }
        if (needsCore && !hasCore)
        {
            lines.Insert(FindAfterLastImportIndex(lines), $"core = {vsAlias}.core");
            added = true;
        }
        return added;
    }

    private static bool EnsureImportLine(List<string> lines, string importLine, out string resolvedAlias)
    {
        resolvedAlias = string.Empty;
        var modMatch = ImportModuleRegex().Match(importLine);
        if (modMatch.Success)
        {
            var mod = modMatch.Groups["mod"].Value;
            var defAlias = modMatch.Groups["alias"].Success ? modMatch.Groups["alias"].Value : mod;
            foreach (var line in lines)
            {
                var existing = ImportModuleRegex().Match(line);
                if (existing.Success && existing.Groups["mod"].Value == mod)
                {
                    resolvedAlias = existing.Groups["alias"].Success ? existing.Groups["alias"].Value : mod;
                    return false;
                }
            }
            resolvedAlias = defAlias;
            lines.Insert(FindAfterLastImportIndex(lines), importLine);
            return true;
        }

        var fromMatch = FromImportRegex().Match(importLine);
        if (fromMatch.Success)
        {
            var mod = fromMatch.Groups["mod"].Value;
            var sym = fromMatch.Groups["names"].Value.Trim();
            resolvedAlias = sym;
            foreach (var line in lines)
            {
                var existing = FromImportRegex().Match(line);
                if (existing.Success && existing.Groups["mod"].Value == mod)
                {
                    var parts = existing.Groups["names"].Value.Split(',', StringSplitOptions.TrimEntries);
                    if (parts.Contains(sym, StringComparer.Ordinal)) return false;
                }
            }
            lines.Insert(FindAfterLastImportIndex(lines), importLine);
            return true;
        }

        if (lines.Any(l => string.Equals(l.Trim(), importLine, StringComparison.Ordinal)))
        {
            return false;
        }
        lines.Insert(FindAfterLastImportIndex(lines), importLine);
        return true;
    }

    private static bool EnsureBaseClipIfMissing(List<string> lines, ref SmartScriptOutputTarget target, out bool appendOutput)
    {
        appendOutput = false;
        var limit = Math.Min(target.SetOutputLineIndex, lines.Count);
        for (var i = 0; i < limit; i++)
        {
            var m = AssignmentRegex().Match(lines[i]);
            if (m.Success && m.Groups["var"].Value == target.VariableName)
            {
                return false;
            }
        }

        var before = lines.Count;
        if (lines.Count == 1 && string.IsNullOrWhiteSpace(lines[0])) { lines.Clear(); before = 0; }
        EnsureVapourSynthRuntime(lines, needsCore: true, needsVs: true, out var vsAlias);
        var insertAt = FindAfterLastImportIndex(lines);
        while (insertAt < lines.Count && Regex.IsMatch(lines[insertAt], @"^[ \t]*core\s*=")) insertAt++;
        if (insertAt > 0 && (insertAt >= lines.Count || !string.IsNullOrWhiteSpace(lines[insertAt - 1])))
        {
            lines.Insert(insertAt++, string.Empty);
        }
        lines.Insert(insertAt, $"{target.VariableName} = core.std.BlankClip(width=1920, height=1080, format={vsAlias}.YUV420P8)");
        var delta = lines.Count - before;
        target = target with { SetOutputLineIndex = target.FoundSetOutput ? target.SetOutputLineIndex + delta : insertAt + 1 };
        appendOutput = !target.FoundSetOutput;
        return true;
    }

    private static int InsertBeforeLine(List<string> lines, int lineIndex, IReadOnlyList<string> statements)
    {
        var idx = Math.Clamp(lineIndex, 0, lines.Count);
        lines.InsertRange(idx, statements);
        return idx;
    }

    private static void FinalizeOutputLine(
        List<string> lines,
        SmartScriptOutputTarget target,
        int insertedAt,
        int insertedCount,
        string oldVar,
        string newVar,
        bool appendOutput)
    {
        if (target.FoundSetOutput)
        {
            var outIdx = target.SetOutputLineIndex + insertedCount;
            if (outIdx >= 0 && outIdx < lines.Count && oldVar != newVar)
            {
                if (target.IsHelperCall)
                {
                    lines[outIdx] = ReplaceFirstHelperOutputVar(lines[outIdx], oldVar, newVar);
                }
                else
                {
                    lines[outIdx] = Regex.Replace(
                        lines[outIdx],
                        $@"^([ \t]*){Regex.Escape(oldVar)}(\.set_output\s*\()",
                        $"$1{newVar}$2");
                }
            }
        }
        else if (appendOutput)
        {
            var outCall = target.OutputIndex == 0 ? $"{newVar}.set_output()" : $"{newVar}.set_output({target.OutputIndex})";
            lines.Insert(Math.Min(insertedAt + insertedCount, lines.Count), outCall);
        }
    }

    private static string ReplaceFirstHelperOutputVar(string line, string oldVar, string newVar)
    {
        var openParen = line.IndexOf('(');
        if (openParen < 0) return line;
        var prefix = line[..(openParen + 1)];
        var rest = line[(openParen + 1)..];
        return prefix + Regex.Replace(rest, $@"^([ \t]*){Regex.Escape(oldVar)}\b", $"$1{newVar}");
    }

    private static bool TryExtractHelperSetOutputVar(string argsText, int fallbackIdx, out string varName, out int outputIndex)
    {
        varName = string.Empty;
        outputIndex = fallbackIdx;
        var firstComma = FindTopLevelComma(argsText);
        var firstArg = (firstComma >= 0 ? argsText[..firstComma] : argsText).Trim();
        if (!ValidIdentifierRegex().IsMatch(firstArg)) return false;

        varName = firstArg;
        var rest = firstComma >= 0 ? argsText[(firstComma + 1)..] : string.Empty;
        var explicitMatch = ExplicitIndexRegex().Match(rest);
        if (explicitMatch.Success && int.TryParse(explicitMatch.Groups["idx"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var explicitIdx))
        {
            outputIndex = explicitIdx;
        }
        else if (firstComma >= 0)
        {
            var secondComma = FindTopLevelComma(rest);
            var secondArg = (secondComma >= 0 ? rest[..secondComma] : rest).Trim();
            if (!secondArg.Contains('=', StringComparison.Ordinal)
                && int.TryParse(secondArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var posIdx))
            {
                outputIndex = posIdx;
            }
        }
        return true;
    }

    private static int ParseSetOutputIndex(string argsText, int defaultIdx)
    {
        var trimmed = argsText.Trim();
        if (string.IsNullOrEmpty(trimmed)) return defaultIdx;
        var m = ExplicitIndexRegex().Match(trimmed);
        if (m.Success && int.TryParse(m.Groups["idx"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
        {
            return idx;
        }
        var firstComma = FindTopLevelComma(trimmed);
        var firstArg = (firstComma >= 0 ? trimmed[..firstComma] : trimmed).Trim();
        return int.TryParse(firstArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pos) ? pos : defaultIdx;
    }

    private static string ExtractFirstClipArg(string statement, string fallbackVar)
    {
        var open = statement.IndexOf('(');
        if (open < 0) return fallbackVar;
        var close = statement.LastIndexOf(')');
        var inside = close > open ? statement[(open + 1)..close] : statement[(open + 1)..];
        var args = SplitTopLevelArgs(inside);
        foreach (var rawArg in args)
        {
            var arg = rawArg.Trim();
            var clipKw = Regex.Match(arg, @"^clip\s*=\s*(?<v>.+)$");
            if (clipKw.Success) return clipKw.Groups["v"].Value.Trim();
        }
        if (args.Count > 0)
        {
            var first = args[0].Trim();
            if (!string.IsNullOrEmpty(first) && !first.Contains('=', StringComparison.Ordinal)) return first;
        }
        return fallbackVar;
    }

    private static List<string> SplitTopLevelArgs(string s)
    {
        var list = new List<string>();
        var depth = 0;
        char? quote = null;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (quote.HasValue)
            {
                if (ch == '\\') { i++; continue; }
                if (ch == quote.Value) quote = null;
                continue;
            }
            if (ch is '"' or '\'') quote = ch;
            else if (ch is '(' or '[' or '{') depth++;
            else if (ch is ')' or ']' or '}' && depth > 0) depth--;
            else if (ch == ',' && depth == 0)
            {
                list.Add(s[start..i]);
                start = i + 1;
            }
        }
        list.Add(s[start..]);
        return list;
    }

    private static string StripInlineCommentPreserveStrings(string line)
    {
        char? quote = null;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quote.HasValue)
            {
                if (ch == '\\') { i++; continue; }
                if (ch == quote.Value) quote = null;
                continue;
            }
            if (ch is '"' or '\'') quote = ch;
            else if (ch == '#') return line[..i].TrimEnd();
        }
        return line;
    }

    private static HashSet<string> CollectBoundIdentifiers(List<string> lines, string? extra = null)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(extra)) set.Add(extra);
        foreach (var line in lines)
        {
            var m = AssignmentRegex().Match(line);
            if (m.Success) set.Add(m.Groups["var"].Value);
            foreach (Match id in IdentifierRegex().Matches(StripCommentsAndStrings(line)))
            {
                if (id.Value.EndsWith("_enabled", StringComparison.Ordinal)) set.Add(id.Value);
            }
        }
        return set;
    }

    private static string ResolveUniqueVariableName(string baseName, HashSet<string> existing, string? extraSuffix = null)
    {
        var candidate = baseName;
        for (var i = 2; existing.Contains(candidate) || (extraSuffix is not null && existing.Contains(candidate + extraSuffix)); i++)
        {
            candidate = $"{baseName}{i}";
        }
        return candidate;
    }

    private static int FindAfterLastImportIndex(List<string> lines)
    {
        var last = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartsWith("import ", StringComparison.Ordinal) || lines[i].StartsWith("from ", StringComparison.Ordinal))
            {
                last = FindStatementEndLineIndex(lines, i);
                i = last;
            }
        }
        if (last >= 0) return last + 1;

        // Preserve leading shebang / PEP 263 coding comments when inserting the first import.
        var insertAt = 0;
        while (insertAt < lines.Count && insertAt < 2 && lines[insertAt].TrimStart().StartsWith('#'))
        {
            insertAt++;
        }
        return insertAt;
    }

    private static int FindStatementEndLineIndex(List<string> lines, int startIdx)
    {
        var depth = 0;
        for (var i = startIdx; i < lines.Count; i++)
        {
            var line = lines[i];
            char? quote = null;
            for (var c = 0; c < line.Length; c++)
            {
                var ch = line[c];
                if (quote.HasValue)
                {
                    if (ch == '\\') { c++; continue; }
                    if (ch == quote.Value) quote = null;
                    continue;
                }
                if (ch == '#') break;
                if (ch is '"' or '\'') quote = ch;
                else if (ch is '(' or '[' or '{') depth++;
                else if (ch is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
            }
            if (depth <= 0 && !line.TrimEnd().EndsWith('\\')) return i;
        }
        return lines.Count > 0 ? lines.Count - 1 : startIdx;
    }

    private static int FindTopLevelComma(string s)
    {
        var depth = 0;
        char? quote = null;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (quote.HasValue)
            {
                if (ch == '\\') { i++; continue; }
                if (ch == quote.Value) quote = null;
                continue;
            }
            if (ch is '"' or '\'') quote = ch;
            else if (ch is '(' or '[' or '{') depth++;
            else if (ch is ')' or ']' or '}' && depth > 0) depth--;
            else if (ch == ',' && depth == 0) return i;
        }
        return -1;
    }

    private static string StripCommentsAndStrings(string line)
    {
        var chars = new char[line.Length];
        var len = 0;
        char? quote = null;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quote.HasValue)
            {
                if (ch == '\\') { i++; continue; }
                if (ch == quote.Value) quote = null;
                continue;
            }
            if (ch is '"' or '\'') { quote = ch; chars[len++] = ' '; continue; }
            if (ch == '#') break;
            chars[len++] = ch;
        }
        return new string(chars, 0, len);
    }

    private static List<string> SplitLines(string script, out string newline)
    {
        newline = script.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return [.. script.Replace("\r\n", "\n").Split('\n')];
    }
}
