using System.Globalization;
using System.Text;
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
    public bool HasAutoFixableIssues => HasActiveSampling || HasActiveAbCompare || HasActiveManagedFrameInfo || HasUnguardedVsviewImport;
    public bool HasAdvisoryWarnings => HasManualDebugOverlay || HasMultipleOutputs;
    public bool HasAnyIssue => HasAutoFixableIssues || HasAdvisoryWarnings;

    public string FormatSummary(bool isChinese = false)
    {
        var items = new List<string>();
        if (HasActiveSampling) items.Add(isChinese ? "分段抽样预览已开启" : "Interval sampling active");
        if (HasActiveAbCompare) items.Add(isChinese ? "滤镜前后 A/B 对比已开启" : "Before/After Compare active");
        if (HasActiveManagedFrameInfo) items.Add(isChinese ? "帧信息叠加 (FrameInfo) 已开启" : "Managed FrameInfo active");
        if (HasManualDebugOverlay) items.Add(isChinese ? "检测到手动调试叠加" : "Manual debug overlay detected");
        if (HasMultipleOutputs) items.Add(isChinese ? $"存在 {OutputCount} 路输出" : $"{OutputCount} outputs declared");
        if (HasUnguardedVsviewImport) items.Add(isChinese ? "包含未捕获异常的 vsview/vspreview 导入" : "Unguarded vsview/vspreview import");
        return items.Count == 0
            ? (isChinese ? "脚本已就绪，可直接压制" : "Clean for encoding")
            : string.Join(isChinese ? "；" : "; ", items);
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

    [GeneratedRegex(@"^import\s+(?<mod>[A-Za-z_][A-Za-z0-9_\.]*)(?:\s+as\s+(?<alias>[A-Za-z_][A-Za-z0-9_]*))?\s*(?:#.*)?$")]
    private static partial Regex ImportModuleRegex();

    [GeneratedRegex(@"^from\s+(?<mod>[A-Za-z_][A-Za-z0-9_\.]*)\s+import\s+(?<names>.+?)\s*(?:#.*)?$")]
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

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?<var>[A-Za-z_][A-Za-z0-9_]*)\s*=(?!=)\s*(?:(?:core\.)?(?:bs\.VideoSource|lsmas\.LWLibavSource|lsmas\.LibavSMASHSource|ffms2\.Source|d2v\.Source|dgdecodenv\.DGSource|imwri\.Read)|(?:BestSource|FFMS2|LSMAS|DGIndex|D2V|DGIndexNV)\.source)\s*\(")]
    private static partial Regex SourceLoaderAssignmentRegex();

    [GeneratedRegex(@"(?:(?:core\.)?(?:bs\.VideoSource|lsmas\.LWLibavSource|lsmas\.LibavSMASHSource|ffms2\.Source|d2v\.Source|dgdecodenv\.DGSource|imwri\.Read)|(?:BestSource|FFMS2|LSMAS|DGIndex|D2V|DGIndexNV)\.source)\s*\(")]
    private static partial Regex SourceLoaderCallRegex();

    public static bool IsSourceLoaderTemplate(string? templateCode) =>
        !string.IsNullOrWhiteSpace(templateCode)
        && !templateCode.Contains("{var}", StringComparison.Ordinal)
        && !templateCode.Contains("{clip}", StringComparison.Ordinal)
        && SourceLoaderCallRegex().IsMatch(templateCode);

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
        uint clipHeight = 0,
        bool accumulateExisting = true)
    {
        var lines = SplitLines(script ?? string.Empty, out var newline);
        var addedImport = EnsureVapourSynthRuntime(lines, needsCore: true, needsVs: false, out _);
        var target = ResolveOutputTarget(string.Join(newline, lines), outputIndex);
        var varName = target.VariableName;

        string BuildStmt(string lhs, string inputClip, CropRect effectiveCrop)
        {
            if (isAbsolute && clipWidth > (ulong)effectiveCrop.Left + effectiveCrop.Right && clipHeight > (ulong)effectiveCrop.Top + effectiveCrop.Bottom)
            {
                var w = clipWidth - effectiveCrop.Left - effectiveCrop.Right;
                var h = clipHeight - effectiveCrop.Top - effectiveCrop.Bottom;
                return $"{lhs} = core.std.CropAbs({inputClip}, width={w}, height={h}, left={effectiveCrop.Left}, top={effectiveCrop.Top})";
            }
            return CropHelper.BuildStdCropStatement(lhs, inputClip, effectiveCrop);
        }

        // Trace backward along the active output's data-flow chain across dimension-preserving filters
        // (e.g. FillBorders / awf.zresize edgefix / depth / Deband) to find an existing Crop call.
        var match = FindUpstreamCropInChain(lines, target.SetOutputLineIndex, varName);
        if (match is { } existing)
        {
            var canFitNewAbs = clipWidth > (ulong)crop.Left + crop.Right && clipHeight > (ulong)crop.Top + crop.Bottom;
            var canFitExistingAbs = existing.AbsWidth is > 0 and var existingW
                && existing.AbsHeight is > 0 and var existingH
                && existingW > (ulong)crop.Left + crop.Right
                && existingH > (ulong)crop.Top + crop.Bottom;

            var canUpdateInPlace = isAbsolute
                ? existing.IsDirectOutputVar && (!accumulateExisting || canFitNewAbs)
                : existing.Kind == ExistingCropKind.Relative || !accumulateExisting || canFitExistingAbs;

            if (canUpdateInPlace)
            {
                string updatedStmt;
                if (isAbsolute && accumulateExisting && canFitNewAbs)
                {
                    var newW = clipWidth - crop.Left - crop.Right;
                    var newH = clipHeight - crop.Top - crop.Bottom;
                    var newL = existing.Crop.Left + crop.Left;
                    var newT = existing.Crop.Top + crop.Top;
                    updatedStmt = $"{existing.TargetVar} = core.std.CropAbs({existing.InputClip}, width={newW}, height={newH}, left={newL}, top={newT})";
                }
                else if (!isAbsolute && existing.Kind == ExistingCropKind.Absolute && accumulateExisting && canFitExistingAbs)
                {
                    var newW = existing.AbsWidth!.Value - crop.Left - crop.Right;
                    var newH = existing.AbsHeight!.Value - crop.Top - crop.Bottom;
                    var newL = existing.Crop.Left + crop.Left;
                    var newT = existing.Crop.Top + crop.Top;
                    updatedStmt = $"{existing.TargetVar} = core.std.CropAbs({existing.InputClip}, width={newW}, height={newH}, left={newL}, top={newT})";
                }
                else if (!isAbsolute && existing.Kind == ExistingCropKind.Relative)
                {
                    var merged = accumulateExisting
                        ? new CropRect(
                            existing.Crop.Left + crop.Left,
                            existing.Crop.Right + crop.Right,
                            existing.Crop.Top + crop.Top,
                            existing.Crop.Bottom + crop.Bottom)
                        : crop;
                    updatedStmt = CropHelper.BuildStdCropStatement(existing.TargetVar, existing.InputClip, merged);
                }
                else
                {
                    updatedStmt = BuildStmt(existing.TargetVar, existing.InputClip, crop);
                }

                lines[existing.StartLine] = existing.Indent + updatedStmt;
                if (existing.EndLine > existing.StartLine)
                {
                    lines.RemoveRange(existing.StartLine + 1, existing.EndLine - existing.StartLine);
                }
                return new SmartScriptEditResult(string.Join(newline, lines), existing.StartLine + 1, existing.TargetVar, true, addedImport);
            }
        }

        addedImport |= EnsureBaseClipIfMissing(lines, ref target, out var appendOutput);
        var oldVar = target.VariableName;
        var targetVar = ResolveUniqueVariableName("cropped", CollectBoundIdentifiers(lines, oldVar));
        var outputIndent = target.FoundSetOutput ? GetLineIndent(lines, target.SetOutputLineIndex) : string.Empty;
        var stmt = outputIndent + BuildStmt(targetVar, oldVar, crop);
        var insertAt = InsertBeforeLine(lines, target.SetOutputLineIndex, [stmt]);
        FinalizeOutputLine(lines, target, insertAt, 1, oldVar, targetVar, appendOutput);

        return new SmartScriptEditResult(string.Join(newline, lines), insertAt + 1, targetVar, false, addedImport);
    }

    public static bool HasMergeableUpstreamCrop(string script, int outputIndex)
    {
        var lines = SplitLines(script ?? string.Empty, out _);
        var target = ResolveOutputTarget(script ?? string.Empty, outputIndex);
        return FindUpstreamCropInChain(lines, target.SetOutputLineIndex, target.VariableName) is not null;
    }

    private enum ExistingCropKind { Relative, Absolute }

    private sealed record UpstreamCropMatch(
        int StartLine,
        int EndLine,
        string Indent,
        string TargetVar,
        string InputClip,
        ExistingCropKind Kind,
        CropRect Crop,
        uint? AbsWidth,
        uint? AbsHeight,
        bool IsDirectOutputVar);

    private static UpstreamCropMatch? FindUpstreamCropInChain(List<string> lines, int setOutputLineIndex, string outputVar)
    {
        var currentVar = outputVar;
        var isDirect = true;
        var limit = Math.Min(setOutputLineIndex, lines.Count);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var consumerStart = setOutputLineIndex;
        var consumerEnd = setOutputLineIndex < lines.Count
            ? FindStatementEndLineIndex(lines, setOutputLineIndex)
            : setOutputLineIndex;

        static string CleanContinuation(string s)
        {
            var stripped = StripInlineCommentPreserveStrings(s).TrimEnd();
            if (stripped.EndsWith('\\')) stripped = stripped[..^1].TrimEnd();
            return stripped;
        }

        for (var i = limit - 1; i >= 0; i--)
        {
            var line = lines[i];
            var assign = AssignmentRegex().Match(line);
            if (!assign.Success || assign.Groups["indent"].Length > 0) continue;
            var lhs = assign.Groups["var"].Value;
            if (!string.Equals(lhs, currentVar, StringComparison.Ordinal)) continue;

            var endIdx = FindStatementEndLineIndex(lines, i);
            var fullStmt = string.Join(" ", lines.Skip(i).Take(endIdx - i + 1).Select(CleanContinuation)).Trim();
            var eqIdx = fullStmt.IndexOf('=');
            if (eqIdx < 0) break;
            var rhs = fullStmt[(eqIdx + 1)..].Trim();

            var cropMatch = GenericCropCallRegex().Match(rhs);
            if (cropMatch.Success)
            {
                var openIdx = rhs.IndexOf('(');
                var closeIdx = openIdx >= 0 ? FindMatchingParenIndex(rhs, openIdx) : -1;
                if (closeIdx == rhs.Length - 1)
                {
                    var isMethodStyle = cropMatch.Groups["recv"].Success;
                    var funcSuffix = cropMatch.Groups["suffix"].Value;
                    var kind = string.Equals(funcSuffix, "Abs", StringComparison.OrdinalIgnoreCase)
                        ? ExistingCropKind.Absolute
                        : ExistingCropKind.Relative;
                    var inputClip = isMethodStyle
                        ? cropMatch.Groups["recv"].Value
                        : ExtractFirstClipArg(rhs, lhs);
                    if (!TryParseCropArguments(rhs, isMethodStyle, kind, out var parsedCrop, out var absW, out var absH))
                    {
                        break;
                    }
                    if (HasExternalConsumers(lines, endIdx + 1, lhs, consumerStart, consumerEnd))
                    {
                        break;
                    }
                    return new UpstreamCropMatch(
                        i, endIdx, assign.Groups["indent"].Value, lhs, inputClip, kind, parsedCrop, absW, absH, isDirect);
                }
            }

            // Do not merge an earlier crop across a dimension-changing operation, multi-clip combinator, or clip splice.
            if (IsDimensionChangingRhs(rhs) || MultiClipCombinatorRegex().IsMatch(rhs) || HasTopLevelPlus(rhs))
            {
                break;
            }

            // Do not walk upward if the intermediate variable is also consumed by another output or branch.
            if (HasExternalConsumers(lines, endIdx + 1, lhs, consumerStart, consumerEnd))
            {
                break;
            }

            // Trace upstream clip variable through non-rescaling filters (FillBorders, depth, awf.zresize edgefix, Deband, etc.)
            var upstreamVar = ExtractUpstreamClipVariable(rhs);
            if (string.IsNullOrWhiteSpace(upstreamVar))
            {
                break;
            }
            consumerStart = i;
            consumerEnd = endIdx;
            if (!string.Equals(upstreamVar, currentVar, StringComparison.Ordinal))
            {
                if (!visited.Add(currentVar)) break;
                currentVar = upstreamVar;
                isDirect = false;
            }
            else
            {
                // Same variable reassigned by a same-res filter (e.g. `clip = clip.std.BoxBlur()`) — keep walking up!
                isDirect = false;
            }
        }

        return null;
    }

    private static bool HasExternalConsumers(
        List<string> lines,
        int scanStartLine,
        string varName,
        int allowedStart,
        int allowedEnd)
    {
        var identPattern = new Regex($@"(?<!\.)\b{Regex.Escape(varName)}\b(?!\s*=[^=])", RegexOptions.CultureInvariant);
        for (var j = scanStartLine; j < lines.Count; j++)
        {
            var raw = lines[j];
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var assign = AssignmentRegex().Match(raw);
            var isSameVarReassign = assign.Success
                && assign.Groups["indent"].Length == 0
                && string.Equals(assign.Groups["var"].Value, varName, StringComparison.Ordinal);

            if (j >= allowedStart && j <= allowedEnd)
            {
                if (isSameVarReassign) break;
                continue;
            }

            var code = StripStringsAndComments(raw);
            if (isSameVarReassign)
            {
                var eq = code.IndexOf('=');
                if (eq >= 0 && identPattern.IsMatch(code[(eq + 1)..]))
                {
                    return true;
                }
                break;
            }

            if (identPattern.IsMatch(code))
            {
                return true;
            }
        }
        return false;
    }

    private static string StripStringsAndComments(string line)
    {
        var sb = new StringBuilder(line.Length);
        var quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quote != '\0')
            {
                if (ch == '\\' && i + 1 < line.Length) { i++; continue; }
                if (ch == quote) quote = '\0';
                continue;
            }
            if (ch == '#') break;
            if (ch is '\'' or '"') { quote = ch; sb.Append(' '); continue; }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static bool HasTopLevelPlus(string expr)
    {
        var depth = 0;
        var quote = '\0';
        for (var i = 0; i < expr.Length; i++)
        {
            var ch = expr[i];
            if (quote != '\0')
            {
                if (ch == '\\' && i + 1 < expr.Length) { i++; continue; }
                if (ch == quote) quote = '\0';
                continue;
            }
            if (ch is '\'' or '"') { quote = ch; continue; }
            if (ch is '(' or '[' or '{') depth++;
            else if (ch is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
            else if (ch == '+' && depth == 0) return true;
        }
        return false;
    }

    private static bool IsModuleNamespace(string ident) =>
        ident is "core" or "vs" or "awf" or "haf" or "mvsf" or "vstools" or "fmtc" or "resize" or "descale" or "vsscale";

    private static bool IsDimensionChangingRhs(string rhs)
    {
        if (DimensionChangingNameRegex().IsMatch(rhs)) return true;

        // Check resize / scale / resample / zresize calls: dimension-changing when explicit size/preset kwargs or non-None positional dims exist.
        foreach (Match callMatch in ResizeLikeCallRegex().Matches(rhs))
        {
            var openIdx = rhs.IndexOf('(', callMatch.Index);
            var closeIdx = openIdx >= 0 ? FindMatchingParenIndex(rhs, openIdx) : -1;
            if (openIdx >= 0 && closeIdx > openIdx)
            {
                var inner = rhs[(openIdx + 1)..closeIdx];
                var args = SplitTopLevelArgs(inner);
                var recv = callMatch.Groups["recv"].Success ? callMatch.Groups["recv"].Value : string.Empty;
                var isScaleMethod = callMatch.Value.Contains(".scale", StringComparison.Ordinal);
                var isMethodStyle = !isScaleMethod && recv.Length > 0 && !IsModuleNamespace(recv);
                var positionalIdx = 0;
                foreach (var rawArg in args)
                {
                    var arg = rawArg.Trim();
                    if (arg.Length == 0) continue;
                    var eq = FindTopLevelEquals(arg);
                    if (eq > 0)
                    {
                        var key = arg[..eq].Trim();
                        if (key is "width" or "height" or "w" or "h" or "preset" or "scale" or "scaleh" or "scalev" or "sw" or "sh")
                        {
                            return true;
                        }
                    }
                    else
                    {
                        // Function style: arg 0 is clip, arg 1/2 are width/height. Method style: arg 0/1 are width/height.
                        var isDimSlot = isMethodStyle ? positionalIdx is 0 or 1 : positionalIdx is 1 or 2;
                        if (isDimSlot && !string.Equals(arg, "None", StringComparison.Ordinal))
                        {
                            return true;
                        }
                        positionalIdx++;
                    }
                }
            }
        }

        return false;
    }

    private static string? ExtractUpstreamClipVariable(string rhs)
    {
        // Method call on a variable: `filtered.fb.FillBorders(...)` or `src.std.BoxBlur(...)`
        var methodRecv = MethodReceiverRegex().Match(rhs);
        if (methodRecv.Success)
        {
            var recv = methodRecv.Groups["recv"].Value;
            if (!IsModuleNamespace(recv))
            {
                return recv;
            }
        }

        // Function call with first positional or `clip=` identifier argument: `depth(resized, 10)` or `awf.zresize(filtered, top=1)`
        var openIdx = rhs.IndexOf('(');
        if (openIdx <= 0) return null;
        var closeIdx = FindMatchingParenIndex(rhs, openIdx);
        if (closeIdx <= openIdx) return null;
        var args = SplitTopLevelArgs(rhs[(openIdx + 1)..closeIdx]);
        foreach (var rawArg in args)
        {
            var arg = rawArg.Trim();
            if (arg.Length == 0) continue;
            var eq = FindTopLevelEquals(arg);
            if (eq > 0)
            {
                var key = arg[..eq].Trim();
                var val = arg[(eq + 1)..].Trim();
                if (key is "clip" or "src" && IsValidIdentifier(val)) return val;
            }
            else if (IsValidIdentifier(arg) && !IsPythonLiteralOrKeyword(arg))
            {
                return arg;
            }
            else
            {
                break;
            }
        }
        return null;
    }

    private static bool TryParseCropArguments(
        string callExpr,
        bool isMethodStyle,
        ExistingCropKind kind,
        out CropRect crop,
        out uint? absW,
        out uint? absH)
    {
        crop = new CropRect(0, 0, 0, 0);
        absW = null;
        absH = null;
        uint left = 0, right = 0, top = 0, bottom = 0;

        var openIdx = callExpr.IndexOf('(');
        var closeIdx = openIdx >= 0 ? FindMatchingParenIndex(callExpr, openIdx) : -1;
        if (openIdx < 0 || closeIdx <= openIdx) return false;

        var args = SplitTopLevelArgs(callExpr[(openIdx + 1)..closeIdx]);
        var posIdx = 0;
        foreach (var rawArg in args)
        {
            var arg = rawArg.Trim();
            if (arg.Length == 0) continue;
            if (arg.StartsWith('*')) return false;
            var eq = FindTopLevelEquals(arg);
            if (eq > 0)
            {
                var key = arg[..eq].Trim();
                var valStr = arg[(eq + 1)..].Trim();
                if (key == "clip") continue;
                if (!uint.TryParse(valStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
                {
                    return false;
                }
                switch (key)
                {
                    case "left": left = val; break;
                    case "right": right = val; break;
                    case "top": top = val; break;
                    case "bottom": bottom = val; break;
                    case "width": absW = val; break;
                    case "height": absH = val; break;
                    case "x" when kind == ExistingCropKind.Absolute: left = val; break;
                    case "y" when kind == ExistingCropKind.Absolute: top = val; break;
                    default: return false;
                }
            }
            else
            {
                var effectivePos = isMethodStyle ? posIdx : posIdx - 1; // skip arg 0 (clip) for function style
                if (effectivePos >= 0)
                {
                    if (!uint.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
                    {
                        return false;
                    }
                    if (kind == ExistingCropKind.Relative)
                    {
                        switch (effectivePos)
                        {
                            case 0: left = val; break;
                            case 1: right = val; break;
                            case 2: top = val; break;
                            case 3: bottom = val; break;
                            default: return false;
                        }
                    }
                    else
                    {
                        switch (effectivePos)
                        {
                            case 0: absW = val; break;
                            case 1: absH = val; break;
                            case 2: left = val; break;
                            case 3: top = val; break;
                            default: return false;
                        }
                    }
                }
                posIdx++;
            }
        }

        crop = new CropRect(left, right, top, bottom);
        return true;
    }

    private static int FindMatchingParenIndex(string text, int openIndex)
    {
        var depth = 0;
        var quote = '\0';
        for (var i = openIndex; i < text.Length; i++)
        {
            var ch = text[i];
            if (quote != '\0')
            {
                if (ch == '\\' && i + 1 < text.Length) { i++; continue; }
                if (ch == quote) quote = '\0';
                continue;
            }
            if (ch is '\'' or '"') { quote = ch; continue; }
            if (ch == '(') depth++;
            else if (ch == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static int FindTopLevelEquals(string arg)
    {
        var depth = 0;
        var quote = '\0';
        for (var i = 0; i < arg.Length; i++)
        {
            var ch = arg[i];
            if (quote != '\0')
            {
                if (ch == '\\' && i + 1 < arg.Length) { i++; continue; }
                if (ch == quote) quote = '\0';
                continue;
            }
            if (ch is '\'' or '"') { quote = ch; continue; }
            if (ch is '(' or '[' or '{') depth++;
            else if (ch is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
            else if (ch == '=' && depth == 0)
            {
                if (i + 1 < arg.Length && arg[i + 1] == '=') { i++; continue; }
                if (i > 0 && arg[i - 1] is '!' or '<' or '>') continue;
                return i;
            }
        }
        return -1;
    }

    private static bool IsPythonLiteralOrKeyword(string ident) =>
        ident is "True" or "False" or "None" or "core" or "vs" or "file";

    [GeneratedRegex(@"^(?:(?:vs\.)?core\.std\.Crop(?<suffix>Rel|Abs)?|(?<recv>[A-Za-z_][A-Za-z0-9_]*)\.std\.Crop(?<suffix>Rel|Abs)?)\s*\(")]
    private static partial Regex GenericCropCallRegex();

    [GeneratedRegex(@"\b(?:AddBorders|StackHorizontal|StackVertical|Transpose|Descale|Descaler|descale|nnedi3_rpow2|SeparateFields|DoubleWeave|Weave)\b")]
    private static partial Regex DimensionChangingNameRegex();

    [GeneratedRegex(@"\b(?:replace_ranges|MaskedMerge|Merge|MergeDiff|MakeDiff|LimitFilter|Splice|Interleave|Expr|Lut2)\b")]
    private static partial Regex MultiClipCombinatorRegex();

    [GeneratedRegex(@"(?:(?<recv>[A-Za-z_][A-Za-z0-9_]*)\.)?(?:resize\.\w+|zresize|fmtc\.resample|Spline36|Spline16|Lanczos|Bicubic|Bilinear|Point|scale)\s*\(")]
    private static partial Regex ResizeLikeCallRegex();

    [GeneratedRegex(@"^(?<recv>[A-Za-z_][A-Za-z0-9_]*)\.[A-Za-z_][A-Za-z0-9_.]*\s*\(")]
    private static partial Regex MethodReceiverRegex();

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
                $"{targetVar} = {current}.resize.Bicubic(src_left={shiftX:0.###}, src_top={shiftY:0.###})"));
        }

        var outputIndent = target.FoundSetOutput ? GetLineIndent(lines, target.SetOutputLineIndex) : string.Empty;
        if (outputIndent.Length > 0)
        {
            for (var sIdx = 0; sIdx < statements.Count; sIdx++)
            {
                statements[sIdx] = outputIndent + statements[sIdx];
            }
        }

        var insertAt = InsertBeforeLine(lines, target.SetOutputLineIndex, statements);
        FinalizeOutputLine(lines, target, insertAt, statements.Count, oldVar, targetVar, appendOutput);

        return new SmartScriptEditResult(string.Join(newline, lines), insertAt + 1, targetVar, false, addedImport);
    }

    /// <summary>
    /// Inserts a high-quality EwaLanczosSharp upscale step on the lower-resolution output branch
    /// so cross-resolution comparisons align cleanly to the higher resolution without downscaling detail.
    /// </summary>
    public static SmartScriptEditResult ApplyUpscaleAlign(
        string script,
        int outputIndex,
        uint targetWidth,
        uint targetHeight)
    {
        if (targetWidth == 0 || targetHeight == 0)
        {
            var noop = ResolveOutputTarget(script ?? string.Empty, outputIndex);
            return new SmartScriptEditResult(script ?? string.Empty, Math.Max(1, noop.SetOutputLineIndex), noop.VariableName, false, false);
        }

        var template = string.Create(
            CultureInfo.InvariantCulture,
            $"{{target}} = EwaLanczosSharp().scale({{var}}, {targetWidth}, {targetHeight}, antiring=0.6, sigmoid=True)");
        return ApplyFilterTemplate(
            script ?? string.Empty,
            outputIndex,
            template,
            importLine: "from vskernels import EwaLanczosSharp",
            derivedVar: "upscaled");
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

        var safeScript = script ?? string.Empty;
        var target = ResolveOutputTarget(safeScript, outputIndex);
        var bound = CollectBoundIdentifiers(SplitLines(safeScript, out _));
        var safeFilteredVar = IsValidIdentifier(filteredVar) ? filteredVar.Trim() : "flt";
        if (string.Equals(safeFilteredVar, target.VariableName, StringComparison.Ordinal))
        {
            safeFilteredVar = ResolveUniqueVariableName("flt", bound);
        }

        var formatted = string.Join(", ", ranges.Select(r => $"({r.StartFrame}, {r.EndFrame})"));
        var template = bound.Contains(safeFilteredVar) && !string.Equals(safeFilteredVar, target.VariableName, StringComparison.Ordinal)
            ? $"{{target}} = replace_ranges({{var}}, {safeFilteredVar}, [{formatted}])"
            : $"{safeFilteredVar} = {{var}}  # TODO: filtered clip\n{{target}} = replace_ranges({{var}}, {safeFilteredVar}, [{formatted}])";
        return ApplyFilterTemplate(
            safeScript,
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

        var lineCountBefore = lines.Count;
        var needsCore = rawLines.Any(static l => l.Contains("core.", StringComparison.Ordinal));
        var needsVs = rawLines.Any(static l => Regex.IsMatch(l, @"\bvs\.[A-Za-z_]\w*"));
        var addedImport = EnsureVapourSynthRuntime(lines, needsCore, needsVs, out _);

        string resolvedAlias = string.Empty;
        var hasModuleAlias = false;
        if (!string.IsNullOrWhiteSpace(importLine))
        {
            foreach (var rawImp in importLine.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                addedImport |= EnsureImportLine(lines, rawImp, out var alias, out var isModuleAlias);
                if (!string.IsNullOrEmpty(alias))
                {
                    if (isModuleAlias && !hasModuleAlias)
                    {
                        resolvedAlias = alias;
                        hasModuleAlias = true;
                    }
                    else if (string.IsNullOrEmpty(resolvedAlias))
                    {
                        resolvedAlias = alias;
                    }
                }
            }
        }

        var currentScript = string.Join(newline, lines);
        var target = ResolveOutputTarget(currentScript, outputIndex);
        var usesInputVar = rawLines.Any(static l => l.Contains("{var}", StringComparison.Ordinal));
        var appendOutput = false;
        if (!target.FoundSetOutput)
        {
            while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            {
                lines.RemoveAt(lines.Count - 1);
            }
            target = target with { SetOutputLineIndex = lines.Count };
            appendOutput = true;
        }
        var addedHeaderLines = lines.Count - lineCountBefore;

        // Resolve cursor-aware mid-pipeline anchor when cursor sits inside the filter chain before set_output.
        var oldVar = target.VariableName;
        var insertLineIdx = target.SetOutputLineIndex;
        var isMidPipeline = false;

        if (insertAtLineNumber is > 0)
        {
            var adjustedCursorLine = insertAtLineNumber.Value + Math.Max(0, addedHeaderLines);
            var activeNodes = ScriptPipeline.ExtractNodes(string.Join(newline, lines))
                .Where(static n => !n.IsBypassed)
                .ToList();
            var anchor = activeNodes.LastOrDefault(n => n.LineNumber <= adjustedCursorLine);
            if (anchor is not null)
            {
                var anchorStart = Math.Clamp(anchor.LineNumber - 1, 0, Math.Max(0, lines.Count - 1));
                var anchorEnd = ExtendNodeEndForManagedGuard(lines, FindStatementEndLineIndex(lines, anchorStart), anchor.Name);
                if (anchorEnd + 1 < target.SetOutputLineIndex)
                {
                    oldVar = anchor.Name;
                    insertLineIdx = anchorEnd + 1;
                    isMidPipeline = true;
                }
            }
        }

        var cleanDerived = IsValidIdentifier(derivedVar) ? derivedVar!.Trim() : null;
        var boundNames = CollectBoundIdentifiers(lines, oldVar);
        var targetVar = cleanDerived is not null ? ResolveUniqueVariableName(cleanDerived, boundNames) : oldVar;

        if (!usesInputVar && cleanDerived is null && !rawLines.Any(static l => l.Contains("{target}", StringComparison.Ordinal)))
        {
            var lastAssignIdx = rawLines.FindLastIndex(static l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith('#'));
            if (lastAssignIdx >= 0)
            {
                var assign = AssignmentRegex().Match(rawLines[lastAssignIdx]);
                if (assign.Success)
                {
                    targetVar = assign.Groups["var"].Value;
                }
            }
        }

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

        var outputIndent = !isMidPipeline && target.FoundSetOutput ? GetLineIndent(lines, target.SetOutputLineIndex) : string.Empty;
        var rendered = rawLines.Select(line =>
        {
            var replaced = line
                .Replace("{var}", oldVar, StringComparison.Ordinal)
                .Replace("{target}", targetVar, StringComparison.Ordinal)
                .Replace("{alias}", resolvedAlias, StringComparison.Ordinal);
            return outputIndent.Length > 0 && !string.IsNullOrWhiteSpace(replaced)
                ? outputIndent + replaced
                : replaced;
        }).ToList();

        var insertAt = InsertBeforeLine(lines, insertLineIdx, rendered);
        if (isMidPipeline)
        {
            if (!string.Equals(oldVar, targetVar, StringComparison.Ordinal))
            {
                RewriteDownstreamReferences(lines, insertAt + rendered.Count, oldVar, targetVar, target.OutputIndex);
            }
        }
        else
        {
            FinalizeOutputLine(lines, target, insertAt, rendered.Count, oldVar, targetVar, appendOutput);
        }

        return new SmartScriptEditResult(string.Join(newline, lines), insertAt + 1, targetVar, false, addedImport);
    }

    private sealed record SourceLoaderStatement(
        int StartLine,
        int EndLine,
        string Indent,
        string VarName,
        string? FirstArg);

    /// <summary>
    /// Context-aware source loader insertion:
    /// - If the cursor sits on an existing source loader (or its preceding comment), OR the script has
    ///   exactly one source loader, replaces that source loader in-place while preserving its variable name,
    ///   source path expression, downstream filter chain, and set_output() calls.
    /// - If the script has no source loader yet, inserts cleanly without creating a dummy BlankClip.
    /// - If the script already has 2+ source loaders and cursor is elsewhere, appends a new source variable
    ///   without hijacking existing set_output() calls.
    /// </summary>
    public static SmartScriptEditResult ApplySourceTemplate(
        string script,
        string templateCode,
        string? importLine = null,
        string? derivedVar = null,
        int? insertAtLineNumber = null)
    {
        var lines = SplitLines(script ?? string.Empty, out var newline);
        var normalizedTemplate = (templateCode ?? string.Empty).ReplaceLineEndings("\n").Trim('\n');
        var rawLines = normalizedTemplate.Split('\n').ToList();
        if (rawLines.Count == 0 || rawLines.All(string.IsNullOrWhiteSpace))
        {
            var noop = ResolveOutputTarget(script ?? string.Empty, 0);
            return new SmartScriptEditResult(script ?? string.Empty, Math.Max(1, noop.SetOutputLineIndex), noop.VariableName, false, false);
        }

        // Normalize custom source snippets written with a literal LHS (e.g. `vid = core.bs.VideoSource(...)`)
        // to `{target} = ...` so in-place replacement preserves the existing variable name cleanly.
        if (!rawLines.Any(static l => l.Contains("{target}", StringComparison.Ordinal)))
        {
            var lastCodeIdx = rawLines.FindLastIndex(static l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith('#'));
            if (lastCodeIdx >= 0)
            {
                var assign = AssignmentRegex().Match(rawLines[lastCodeIdx]);
                if (assign.Success)
                {
                    if (!IsValidIdentifier(derivedVar)) derivedVar = assign.Groups["var"].Value;
                    rawLines[lastCodeIdx] = $"{assign.Groups["indent"].Value}{{target}} = {assign.Groups["rhs"].Value}";
                }
                else if (rawLines[lastCodeIdx].Length == rawLines[lastCodeIdx].TrimStart().Length)
                {
                    rawLines[lastCodeIdx] = "{target} = " + rawLines[lastCodeIdx];
                }
            }
        }

        var lineCountBefore = lines.Count;
        var needsCore = rawLines.Any(static l => l.Contains("core.", StringComparison.Ordinal));
        var needsVs = rawLines.Any(static l => Regex.IsMatch(l, @"\bvs\.[A-Za-z_]\w*"));
        var addedImport = EnsureVapourSynthRuntime(lines, needsCore, needsVs, out _);

        string resolvedAlias = string.Empty;
        var hasModuleAlias = false;
        if (!string.IsNullOrWhiteSpace(importLine))
        {
            foreach (var rawImp in importLine.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                addedImport |= EnsureImportLine(lines, rawImp, out var alias, out var isModuleAlias);
                if (!string.IsNullOrEmpty(alias))
                {
                    if (isModuleAlias && !hasModuleAlias)
                    {
                        resolvedAlias = alias;
                        hasModuleAlias = true;
                    }
                    else if (string.IsNullOrEmpty(resolvedAlias))
                    {
                        resolvedAlias = alias;
                    }
                }
            }
        }

        var addedHeaderLines = lines.Count - lineCountBefore;
        var sources = FindSourceLoaderStatements(lines);
        var adjustedCursorIdx = insertAtLineNumber is > 0
            ? Math.Clamp(insertAtLineNumber.Value + Math.Max(0, addedHeaderLines) - 1, 0, Math.Max(0, lines.Count - 1))
            : -1;

        SourceLoaderStatement? replaceTarget = null;
        if (adjustedCursorIdx >= 0)
        {
            replaceTarget = sources.FirstOrDefault(s => adjustedCursorIdx >= s.StartLine && adjustedCursorIdx <= s.EndLine)
                ?? sources.FirstOrDefault(s => s.StartLine > 0 && adjustedCursorIdx == s.StartLine - 1 && lines[adjustedCursorIdx].TrimStart().StartsWith('#'));
        }
        if (replaceTarget is null && sources.Count == 1)
        {
            replaceTarget = sources[0];
        }

        if (replaceTarget is { } existing)
        {
            var rendered = RenderSourceTemplateLines(rawLines, existing.VarName, resolvedAlias, existing.FirstArg, existing.Indent);
            lines.RemoveRange(existing.StartLine, existing.EndLine - existing.StartLine + 1);
            lines.InsertRange(existing.StartLine, rendered);
            return new SmartScriptEditResult(string.Join(newline, lines), existing.StartLine + 1, existing.VarName, UpdatedInPlace: true, addedImport);
        }

        var cleanDerived = IsValidIdentifier(derivedVar) ? derivedVar!.Trim() : "src";
        var targetVar = ResolveUniqueVariableName(cleanDerived, CollectBoundIdentifiers(lines));
        var newLines = RenderSourceTemplateLines(rawLines, targetVar, resolvedAlias, existingFirstArg: null, indent: string.Empty);

        var explicitOut = ResolveExplicitSetOutput(string.Join(newline, lines), 0);
        if (sources.Count == 0 && explicitOut is null)
        {
            // Blank or header-only script: place cleanly after header and append set_output() without dummy BlankClip.
            while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            {
                lines.RemoveAt(lines.Count - 1);
            }
            var insertAt = lines.Count;
            lines.AddRange(newLines);
            lines.Add($"{targetVar}.set_output()");
            return new SmartScriptEditResult(string.Join(newline, lines), insertAt + 1, targetVar, UpdatedInPlace: false, addedImport);
        }

        // Multi-source script (2+ existing sources) or script with existing set_output(): append without hijacking outputs.
        var minAppendIdx = FindHeaderEndLineIndex(lines);
        var appendIdx = explicitOut is not null ? Math.Max(minAppendIdx, explicitOut.SetOutputLineIndex) : lines.Count;
        if (adjustedCursorIdx >= minAppendIdx && adjustedCursorIdx < lines.Count)
        {
            var stmtEnd = FindStatementEndLineIndex(lines, adjustedCursorIdx);
            if (explicitOut is null || stmtEnd < explicitOut.SetOutputLineIndex)
            {
                appendIdx = Math.Max(minAppendIdx, stmtEnd + 1);
            }
        }
        var insertedAt = InsertBeforeLine(lines, appendIdx, newLines);
        return new SmartScriptEditResult(string.Join(newline, lines), insertedAt + 1, targetVar, UpdatedInPlace: false, addedImport);
    }

    private static int FindHeaderEndLineIndex(List<string> lines)
    {
        var end = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;
            if (trimmed.StartsWith("import ", StringComparison.Ordinal)
                || trimmed.StartsWith("from ", StringComparison.Ordinal)
                || Regex.IsMatch(trimmed, @"^core\s*=\s*vs\.core\b"))
            {
                end = i + 1;
                continue;
            }
            break;
        }
        return end;
    }

    private static List<SourceLoaderStatement> FindSourceLoaderStatements(List<string> lines)
    {
        var list = new List<SourceLoaderStatement>();
        for (var i = 0; i < lines.Count; i++)
        {
            var m = SourceLoaderAssignmentRegex().Match(lines[i]);
            if (!m.Success) continue;
            var end = FindStatementEndLineIndex(lines, i);
            var joined = string.Join("\n", lines.GetRange(i, end - i + 1));
            var openParen = joined.IndexOf('(', m.Index);
            var firstArg = openParen >= 0 ? ExtractFirstCallArgument(joined, openParen) : null;
            list.Add(new SourceLoaderStatement(i, end, m.Groups["indent"].Value, m.Groups["var"].Value, firstArg));
            i = end;
        }
        return list;
    }

    private static string? ExtractFirstCallArgument(string stmt, int openParenIndex)
    {
        var i = openParenIndex + 1;
        while (i < stmt.Length && char.IsWhiteSpace(stmt[i])) i++;
        if (i >= stmt.Length || stmt[i] == ')') return null;

        var start = i;
        var depth = 0;
        char? quote = null;
        for (; i < stmt.Length; i++)
        {
            var ch = stmt[i];
            if (quote.HasValue)
            {
                if (ch == '\\') { i++; continue; }
                if (ch == quote.Value) quote = null;
                continue;
            }
            if (ch is '"' or '\'') quote = ch;
            else if (ch is '(' or '[' or '{') depth++;
            else if (ch is ')' or ']' or '}')
            {
                if (depth == 0) break;
                depth--;
            }
            else if (ch == ',' && depth == 0)
            {
                break;
            }
        }

        var rawArg = stmt[start..i].Trim();
        if (string.IsNullOrEmpty(rawArg)) return null;
        // Strip leading source=/path= keyword prefix when present so it substitutes cleanly as positional arg 0.
        var kwMatch = Regex.Match(rawArg, @"^(?:source|path)\s*=\s*(?<val>.+)$", RegexOptions.Singleline);
        if (kwMatch.Success)
        {
            rawArg = kwMatch.Groups["val"].Value.Trim();
        }
        return string.IsNullOrEmpty(rawArg) ? null : rawArg;
    }

    private static List<string> RenderSourceTemplateLines(
        List<string> rawLines,
        string targetVar,
        string resolvedAlias,
        string? existingFirstArg,
        string indent)
    {
        var result = new List<string>(rawLines.Count);
        foreach (var raw in rawLines)
        {
            var line = raw
                .Replace("{target}", targetVar, StringComparison.Ordinal)
                .Replace("{alias}", resolvedAlias, StringComparison.Ordinal);

            if (!string.IsNullOrWhiteSpace(existingFirstArg) && !line.TrimStart().StartsWith('#'))
            {
                line = ReplaceFirstCallArgumentPlaceholder(line, existingFirstArg);
            }

            result.Add(indent.Length > 0 && !string.IsNullOrWhiteSpace(line) ? indent + line : line);
        }
        return result;
    }

    private static string ReplaceFirstCallArgumentPlaceholder(string line, string replacementArg)
    {
        var openParen = line.IndexOf('(');
        if (openParen < 0) return line;
        var i = openParen + 1;
        while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
        if (i >= line.Length || line[i] == ')') return line;

        var start = i;
        var depth = 0;
        char? quote = null;
        for (; i < line.Length; i++)
        {
            var ch = line[i];
            if (quote.HasValue)
            {
                if (ch == '\\') { i++; continue; }
                if (ch == quote.Value) quote = null;
                continue;
            }
            if (ch is '"' or '\'') quote = ch;
            else if (ch is '(' or '[' or '{') depth++;
            else if (ch is ')' or ']' or '}')
            {
                if (depth == 0) break;
                depth--;
            }
            else if (ch == ',' && depth == 0)
            {
                break;
            }
        }
        return string.Concat(line.AsSpan(0, start), replacementArg, line.AsSpan(i));
    }

    private static void RewriteDownstreamReferences(
        List<string> lines,
        int startLineIndex,
        string oldVar,
        string newVar,
        int targetOutputIndex)
    {
        var inTripleSingle = false;
        var inTripleDouble = false;
        var inDefOrClass = false;

        // Track implicit helper set_output ordinal across lines prior to startLineIndex.
        var helperOrdinal = 0;
        for (var p = 0; p < startLineIndex && p < lines.Count; p++)
        {
            if (HelperSetOutputRegex().IsMatch(lines[p]))
            {
                var endP = FindStatementEndLineIndex(lines, p);
                helperOrdinal++;
                p = endP;
            }
        }

        for (var i = startLineIndex; i < lines.Count; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;

            var trimmed = line.TrimStart();
            if (!inTripleSingle && !inTripleDouble && trimmed.StartsWith('#')) continue;

            if (!inTripleSingle && !inTripleDouble)
            {
                if (!char.IsWhiteSpace(line[0]))
                {
                    if (line.StartsWith("def ", StringComparison.Ordinal) || line.StartsWith("class ", StringComparison.Ordinal))
                    {
                        inDefOrClass = true;
                        continue;
                    }
                    inDefOrClass = false;
                }
                else if (inDefOrClass)
                {
                    continue;
                }
            }

            if (!inTripleSingle && !inTripleDouble && IsDifferentOutputSetOutputLine(lines, i, targetOutputIndex, ref helperOrdinal, out var setOutEnd))
            {
                i = setOutEnd;
                continue;
            }

            var lhsAssign = !inTripleSingle && !inTripleDouble
                ? AssignmentRegex().Match(line)
                : Match.Empty;
            var rebindsOldVar = lhsAssign.Success && string.Equals(lhsAssign.Groups["var"].Value, oldVar, StringComparison.Ordinal);

            if (rebindsOldVar)
            {
                var stmtEnd = FindStatementEndLineIndex(lines, i);
                var eqIdx = line.IndexOf('=');
                if (eqIdx >= 0)
                {
                    var lhs = line[..(eqIdx + 1)];
                    var rhs = RewriteLineTokens(line[(eqIdx + 1)..], oldVar, newVar, ref inTripleSingle, ref inTripleDouble);
                    lines[i] = lhs + rhs;
                }
                for (var c = i + 1; c <= stmtEnd && c < lines.Count; c++)
                {
                    lines[c] = RewriteLineTokens(lines[c], oldVar, newVar, ref inTripleSingle, ref inTripleDouble);
                }
                i = stmtEnd;
                // Only stop rewriting on unconditional top-level rebinding; indented conditional branches may not execute.
                if (lhsAssign.Groups["indent"].Length == 0)
                {
                    break;
                }
                continue;
            }

            lines[i] = RewriteLineTokens(line, oldVar, newVar, ref inTripleSingle, ref inTripleDouble);
        }
    }

    private static bool IsDifferentOutputSetOutputLine(
        List<string> lines,
        int lineIndex,
        int targetOutputIndex,
        ref int helperOrdinal,
        out int endIndex)
    {
        endIndex = lineIndex;
        var line = lines[lineIndex];
        if (!MethodSetOutputRegex().IsMatch(line) && !HelperSetOutputRegex().IsMatch(line))
        {
            return false;
        }
        endIndex = FindStatementEndLineIndex(lines, lineIndex);
        var combined = string.Join(" ", lines.Skip(lineIndex).Take(endIndex - lineIndex + 1).Select(static l => l.Trim()));
        var mm = MethodSetOutputRegex().Match(combined);
        if (mm.Success)
        {
            return ParseSetOutputIndex(mm.Groups["args"].Value, 0) != targetOutputIndex;
        }
        var hm = HelperSetOutputRegex().Match(combined);
        if (hm.Success && TryExtractHelperSetOutputVar(hm.Groups["args"].Value, helperOrdinal, out _, out var hIdx))
        {
            helperOrdinal++;
            return hIdx != targetOutputIndex;
        }
        return false;
    }

    private static string RewriteLineTokens(string line, string oldVar, string newVar, ref bool inTripleSingle, ref bool inTripleDouble)
    {
        var sb = new StringBuilder(line.Length + 16);
        var inSingle = false;
        var inDouble = false;
        var i = 0;
        while (i < line.Length)
        {
            if (inTripleSingle)
            {
                if (i + 2 < line.Length && line[i] == '\'' && line[i + 1] == '\'' && line[i + 2] == '\'')
                {
                    sb.Append("'''");
                    inTripleSingle = false;
                    i += 3;
                    continue;
                }
                sb.Append(line[i++]);
                continue;
            }
            if (inTripleDouble)
            {
                if (i + 2 < line.Length && line[i] == '"' && line[i + 1] == '"' && line[i + 2] == '"')
                {
                    sb.Append("\"\"\"");
                    inTripleDouble = false;
                    i += 3;
                    continue;
                }
                sb.Append(line[i++]);
                continue;
            }
            if (inSingle || inDouble)
            {
                var ch = line[i];
                sb.Append(ch);
                if (ch == '\\' && i + 1 < line.Length)
                {
                    sb.Append(line[i + 1]);
                    i += 2;
                    continue;
                }
                if (ch == '\'' && inSingle) inSingle = false;
                else if (ch == '"' && inDouble) inDouble = false;
                i++;
                continue;
            }

            if (line[i] == '#')
            {
                sb.Append(line, i, line.Length - i);
                break;
            }
            if (i + 2 < line.Length && line[i] == '\'' && line[i + 1] == '\'' && line[i + 2] == '\'')
            {
                sb.Append("'''");
                inTripleSingle = true;
                i += 3;
                continue;
            }
            if (i + 2 < line.Length && line[i] == '"' && line[i + 1] == '"' && line[i + 2] == '"')
            {
                sb.Append("\"\"\"");
                inTripleDouble = true;
                i += 3;
                continue;
            }
            if (line[i] == '\'') { inSingle = true; sb.Append(line[i++]); continue; }
            if (line[i] == '"') { inDouble = true; sb.Append(line[i++]); continue; }

            if (char.IsLetter(line[i]) || line[i] == '_')
            {
                var start = i;
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_')) i++;
                var ident = line[start..i];

                // Check previous non-whitespace char (skip member access `obj.oldVar`)
                var prevIdx = start - 1;
                while (prevIdx >= 0 && line[prevIdx] is ' ' or '\t') prevIdx--;
                var afterDot = prevIdx >= 0 && line[prevIdx] == '.';

                // Check next non-whitespace char (skip keyword argument `oldVar=`, walrus `oldVar:=`, augmented `oldVar+=`, or annotated `oldVar: T =`)
                var nextIdx = i;
                while (nextIdx < line.Length && line[nextIdx] is ' ' or '\t') nextIdx++;
                var isKwargOrTarget = nextIdx < line.Length
                    && ((line[nextIdx] == '=' && (nextIdx + 1 >= line.Length || line[nextIdx + 1] != '='))
                        || (line[nextIdx] is '+' or '-' or '*' or '/' or '%' or '|' or '&' or '^' && nextIdx + 1 < line.Length && line[nextIdx + 1] == '=')
                        || (line[nextIdx] == ':' && nextIdx + 1 < line.Length && line[nextIdx + 1] == '=')
                        || (line[nextIdx] == ':' && prevIdx < 0));

                if (!afterDot && !isKwargOrTarget && string.Equals(ident, oldVar, StringComparison.Ordinal))
                {
                    sb.Append(newVar);
                }
                else
                {
                    sb.Append(ident);
                }
                continue;
            }

            sb.Append(line[i++]);
        }
        return sb.ToString();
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

        var lines = SplitLines(script, out _);
        var names = CollectBoundIdentifiers(lines);
        var fiVar = ResolveUniqueVariableName("frameinfo", names, extraSuffix: "_enabled");

        var hasDirectFrameInfoImport = lines.Any(static l =>
        {
            var m = FromImportRegex().Match(l);
            return m.Success
                && string.Equals(m.Groups["mod"].Value, "awsmfunc", StringComparison.Ordinal)
                && m.Groups["names"].Value.Split(',', StringSplitOptions.TrimEntries).Contains("FrameInfo", StringComparer.Ordinal);
        });

        if (hasDirectFrameInfoImport)
        {
            var directTemplate = string.Join('\n',
                $"{fiVar}_enabled = True  {FrameInfoMarker}",
                "{target} = {var}",
                $"if {fiVar}_enabled:",
                "    {target} = FrameInfo({var}, title=\"{var}\")");
            return ApplyFilterTemplate(script, 0, directTemplate, derivedVar: fiVar);
        }

        var alias = "awf";
        for (var suffix = 2; names.Contains(alias); suffix++)
        {
            alias = $"awf{suffix}";
        }
        var template = string.Join('\n',
            $"{fiVar}_enabled = True  {FrameInfoMarker}",
            "{target} = {var}",
            $"if {fiVar}_enabled:",
            "    {target} = {alias}.FrameInfo({var}, title=\"{var}\")");
        return ApplyFilterTemplate(script, 0, template, importLine: $"import awsmfunc as {alias}", derivedVar: fiVar);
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

        var nodes = ScriptPipeline.ExtractNodes(script).Where(static n => !n.IsBypassed).ToList();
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
        var stmtEndIdx = ExtendNodeEndForManagedGuard(lines, FindStatementEndLineIndex(lines, startIdx), targetNode.Name);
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
        var adjustedLine = node.LineNumber;
        var cleanScript = script;
        if (IsBeforeAfterCompareEnabled(script))
        {
            adjustedLine = AdjustLineAfterStrippingAbCompare(script, node.LineNumber);
            cleanScript = ToggleBeforeAfterCompare(script, node.LineNumber).UpdatedScript;
        }

        var lines = SplitLines(cleanScript, out var newline);
        var nodes = ScriptPipeline.ExtractNodes(cleanScript).Where(static n => !n.IsBypassed).ToList();
        if (nodes.Count < 2) return null;

        var nodeIdx = -1;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Name == node.Name && nodes[i].LineNumber == adjustedLine)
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

    public static NodeCompareResult? BuildTwoNodesCompareScript(string script, PipelineNode nodeA, PipelineNode nodeB)
    {
        if (string.IsNullOrWhiteSpace(script) || nodeA.IsBypassed || nodeB.IsBypassed) return null;
        var lineA = nodeA.LineNumber;
        var lineB = nodeB.LineNumber;
        var cleanScript = script;
        if (IsBeforeAfterCompareEnabled(script))
        {
            lineA = AdjustLineAfterStrippingAbCompare(script, nodeA.LineNumber);
            lineB = AdjustLineAfterStrippingAbCompare(script, nodeB.LineNumber);
            cleanScript = ToggleBeforeAfterCompare(script, nodeB.LineNumber).UpdatedScript;
        }

        var lines = SplitLines(cleanScript, out var newline);
        if (lines.Count == 0) return null;

        var startA = Math.Clamp(lineA - 1, 0, lines.Count - 1);
        var endA = ExtendNodeEndForManagedGuard(lines, FindStatementEndLineIndex(lines, startA), nodeA.Name);
        var startB = Math.Clamp(lineB - 1, 0, lines.Count - 1);
        var endB = ExtendNodeEndForManagedGuard(lines, FindStatementEndLineIndex(lines, startB), nodeB.Name);
        var maxEnd = Math.Max(endA, endB);

        var kept = new List<string>(maxEnd + 10);
        for (var i = 0; i <= maxEnd && i < lines.Count; i++)
        {
            kept.Add(CommentOutSetOutput(lines[i]));
            if (i == endA) kept.Add($"__vsscope_node_a = {nodeA.Name}");
            if (i == endB) kept.Add($"__vsscope_node_b = {nodeB.Name}");
        }
        kept.Add("import vapoursynth as __vsscope_cmp_vs");
        kept.Add("__vsscope_cmp_vs.clear_outputs()");
        kept.Add("from vsview import set_output as __vsscope_cmp_out");
        var sameName = string.Equals(nodeA.Name, nodeB.Name, StringComparison.Ordinal);
        var labelA = sameName ? $"{nodeA.Name} @ L{lineA}" : nodeA.Name;
        var labelB = sameName ? $"{nodeB.Name} @ L{lineB}" : nodeB.Name;
        kept.Add($"__vsscope_cmp_out(__vsscope_node_a, \"{labelA}\", index=0)");
        kept.Add($"__vsscope_cmp_out(__vsscope_node_b, \"{labelB}\", index=1)");

        return new NodeCompareResult(string.Join(newline, kept), nodeA.Name, nodeB.Name, lineB);
    }

    private static int AdjustLineAfterStrippingAbCompare(string script, int originalLineNumber)
    {
        var origLines = SplitLines(script, out _);
        var removedBefore = 0;
        var limit = Math.Min(Math.Max(0, originalLineNumber - 1), origLines.Count);
        for (var i = 0; i < limit; i++)
        {
            if (AbCompareMarkerRegex().IsMatch(origLines[i]))
            {
                removedBefore++;
            }
        }
        return Math.Max(1, originalLineNumber - removedBefore);
    }

    public static SmartScriptEditResult SetNodeAsPrimaryOutput(string script, PipelineNode node)
    {
        script ??= string.Empty;
        var lines = SplitLines(script, out var newline);
        var nodeStart = Math.Clamp(node.LineNumber - 1, 0, Math.Max(0, lines.Count - 1));
        var nodeEnd = lines.Count > 0
            ? ExtendNodeEndForManagedGuard(lines, FindStatementEndLineIndex(lines, nodeStart), node.Name)
            : 0;
        if (nodeEnd + 1 < lines.Count && lines[nodeEnd + 1].Contains(ScriptPipeline.BypassAliasMarker, StringComparison.Ordinal))
        {
            nodeEnd++;
        }

        var existing = ResolveExplicitSetOutput(script, 0);
        if (existing is { FoundSetOutput: true } target && target.SetOutputLineIndex > nodeEnd && target.SetOutputLineIndex < lines.Count)
        {
            var outIdx = target.SetOutputLineIndex;
            if (target.IsHelperCall)
            {
                lines[outIdx] = ReplaceFirstHelperOutputVar(lines[outIdx], target.VariableName, node.Name);
            }
            else
            {
                lines[outIdx] = Regex.Replace(
                    lines[outIdx],
                    $@"^([ \t]*){Regex.Escape(target.VariableName)}(\.set_output\s*\()",
                    $"$1{node.Name}$2");
            }
            return new SmartScriptEditResult(string.Join(newline, lines), outIdx + 1, node.Name, true, false);
        }

        if (existing is { FoundSetOutput: true } earlier && earlier.SetOutputLineIndex < lines.Count)
        {
            lines[earlier.SetOutputLineIndex] = CommentOutSetOutput(lines[earlier.SetOutputLineIndex]);
        }

        var insertAt = Math.Min(nodeEnd + 1, lines.Count);
        lines.Insert(insertAt, $"{node.Name}.set_output(0)");
        return new SmartScriptEditResult(string.Join(newline, lines), insertAt + 1, node.Name, false, false);
    }

    public static SmartScriptEditResult ToggleBypassNode(string script, PipelineNode node)
    {
        script ??= string.Empty;
        var lines = SplitLines(script, out var newline);
        if (lines.Count == 0)
        {
            return new SmartScriptEditResult(script, 1, node.Name, false, false);
        }

        var startIdx = Math.Clamp(node.LineNumber - 1, 0, lines.Count - 1);
        if (node.IsBypassed || lines[startIdx].StartsWith(ScriptPipeline.BypassPrefix, StringComparison.Ordinal))
        {
            // Uncomment only the single bypassed statement (plus its managed guard, if any) starting at startIdx.
            var strippedSpan = new List<string>();
            var scan = startIdx;
            while (scan < lines.Count && lines[scan].StartsWith(ScriptPipeline.BypassPrefix, StringComparison.Ordinal))
            {
                strippedSpan.Add(lines[scan][ScriptPipeline.BypassPrefix.Length..]);
                scan++;
            }
            var localEnd = strippedSpan.Count > 0
                ? ExtendNodeEndForManagedGuard(strippedSpan, FindStatementEndLineIndex(strippedSpan, 0), node.Name)
                : 0;
            var endRestore = Math.Min(startIdx + localEnd, lines.Count - 1);
            for (var k = startIdx; k <= endRestore; k++)
            {
                if (lines[k].StartsWith(ScriptPipeline.BypassPrefix, StringComparison.Ordinal))
                {
                    lines[k] = lines[k][ScriptPipeline.BypassPrefix.Length..];
                }
            }
            var aliasIdx = endRestore + 1;
            if (aliasIdx < lines.Count && lines[aliasIdx].Contains(ScriptPipeline.BypassAliasMarker, StringComparison.Ordinal))
            {
                lines.RemoveAt(aliasIdx);
            }
            return new SmartScriptEditResult(string.Join(newline, lines), startIdx + 1, node.Name, true, false);
        }

        var endIdx = ExtendNodeEndForManagedGuard(lines, FindStatementEndLineIndex(lines, startIdx), node.Name);
        var activeNodes = ScriptPipeline.ExtractNodes(script).Where(static n => !n.IsBypassed).ToList();
        var nodeIdx = activeNodes.FindIndex(n => n.Name == node.Name && n.LineNumber == node.LineNumber);
        if (nodeIdx <= 0)
        {
            return new SmartScriptEditResult(script, startIdx + 1, node.Name, false, false);
        }

        var hasEarlierSameVar = activeNodes.Take(nodeIdx).Any(n => string.Equals(n.Name, node.Name, StringComparison.Ordinal));
        var beforeVar = ResolveBeforeVariable(lines, activeNodes, nodeIdx, startIdx, endIdx);

        for (var i = startIdx; i <= endIdx && i < lines.Count; i++)
        {
            lines[i] = ScriptPipeline.BypassPrefix + lines[i];
        }
        if (!hasEarlierSameVar && !string.IsNullOrWhiteSpace(beforeVar))
        {
            lines.Insert(Math.Min(endIdx + 1, lines.Count), $"{node.Name} = {beforeVar}  {ScriptPipeline.BypassAliasMarker}");
        }

        return new SmartScriptEditResult(string.Join(newline, lines), startIdx + 1, node.Name, true, false);
    }

    public static EncodePreflightReport AnalyzeEncodePreflight(string script)
    {
        script ??= string.Empty;
        var lines = SplitLines(script, out _);
        var hasSampling = IsSmartSamplingEnabled(script);
        var hasAbCompare = IsBeforeAfterCompareEnabled(script);
        var hasManagedFrameInfo = IsFrameInfoEnabled(script);

        var fiVars = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match fm in FrameInfoSwitchRegex().Matches(script))
        {
            if (fm.Success) fiVars.Add(fm.Groups["var"].Value);
        }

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
            if (fiVars.Count > 0 && fiVars.Any(v => Regex.IsMatch(trimmedStart, $@"^if[ \t]+{Regex.Escape(v)}_enabled[ \t]*:")))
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

        var hasCore = lines.Any(static l =>
            Regex.IsMatch(l, @"^core\s*=")
            || (FromImportRegex().Match(l) is { Success: true } fm
                && fm.Groups["names"].Value
                    .Trim('(', ')', ' ', '\t')
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Any(static item =>
                    {
                        var cleaned = item.Trim('(', ')', ' ', '\t');
                        var asIdx = cleaned.IndexOf(" as ", StringComparison.Ordinal);
                        var bound = asIdx >= 0 ? cleaned[(asIdx + 4)..].Trim() : cleaned;
                        return string.Equals(bound, "core", StringComparison.Ordinal);
                    })));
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

    private static bool EnsureImportLine(List<string> lines, string importLine, out string resolvedAlias) =>
        EnsureImportLine(lines, importLine, out resolvedAlias, out _);

    private static bool EnsureImportLine(List<string> lines, string importLine, out string resolvedAlias, out bool isModuleAlias)
    {
        resolvedAlias = string.Empty;
        isModuleAlias = false;
        var modMatch = ImportModuleRegex().Match(importLine);
        if (modMatch.Success)
        {
            isModuleAlias = true;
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
            var requested = fromMatch.Groups["names"].Value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (requested.Length > 0)
            {
                var firstItem = requested[0];
                var asIdx = firstItem.IndexOf(" as ", StringComparison.Ordinal);
                resolvedAlias = asIdx >= 0 ? firstItem[(asIdx + 4)..].Trim() : firstItem;
            }
            else
            {
                resolvedAlias = fromMatch.Groups["names"].Value.Trim();
            }

            var alreadyImported = new HashSet<string>(StringComparer.Ordinal);
            var mergeLineIdx = -1;
            for (var i = 0; i < lines.Count; i++)
            {
                var existing = FromImportRegex().Match(lines[i]);
                if (!existing.Success || existing.Groups["mod"].Value != mod) continue;

                var endIdx = FindStatementEndLineIndex(lines, i);
                var rawBlock = string.Join(" ", lines.Skip(i).Take(endIdx - i + 1).Select(StripInlineCommentPreserveStrings));
                var importPos = rawBlock.IndexOf(" import ", StringComparison.Ordinal);
                var rawNames = importPos >= 0 ? rawBlock[(importPos + 8)..] : existing.Groups["names"].Value;
                rawNames = rawNames.Replace("(", string.Empty, StringComparison.Ordinal)
                    .Replace(")", string.Empty, StringComparison.Ordinal)
                    .Replace("\\", string.Empty, StringComparison.Ordinal);

                foreach (var p in rawNames.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    alreadyImported.Add(p);
                }

                if (mergeLineIdx < 0
                    && endIdx == i
                    && !lines[i].Contains('#')
                    && !lines[i].Contains('(')
                    && !lines[i].Contains('\\')
                    && !lines[i].Contains('*')
                    && !lines[i].Contains(';'))
                {
                    mergeLineIdx = i;
                }
                i = endIdx;
            }

            var missing = requested.Where(s => !alreadyImported.Contains(s)).ToList();
            if (missing.Count == 0) return false;

            if (mergeLineIdx >= 0)
            {
                lines[mergeLineIdx] = $"{lines[mergeLineIdx].TrimEnd()}, {string.Join(", ", missing)}";
            }
            else
            {
                lines.Insert(FindAfterLastImportIndex(lines), $"from {mod} import {string.Join(", ", missing)}");
            }
            return true;
        }

        if (lines.Any(l => string.Equals(l.Trim(), importLine, StringComparison.Ordinal)))
        {
            return false;
        }
        lines.Insert(FindAfterLastImportIndex(lines), importLine);
        return true;
    }

    private static string GetLineIndent(List<string> lines, int lineIndex)
    {
        if (lineIndex < 0 || lineIndex >= lines.Count) return string.Empty;
        var line = lines[lineIndex];
        var len = 0;
        while (len < line.Length && line[len] is ' ' or '\t') len++;
        return len > 0 ? line[..len] : string.Empty;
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
        var close = FindMatchingParenIndex(statement, open);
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
            var raw = lines[i];
            var trimmed = raw.TrimStart();
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#')) continue;

            if (raw.StartsWith("import ", StringComparison.Ordinal) || raw.StartsWith("from ", StringComparison.Ordinal))
            {
                last = FindStatementEndLineIndex(lines, i);
                i = last;
            }
            else
            {
                // Cap insertion strictly to the contiguous top-level import preamble so late imports
                // cannot push newly injected imports below code that references them.
                break;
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
        char? tripleQuote = null;
        for (var i = startIdx; i < lines.Count; i++)
        {
            var line = lines[i];
            char? quote = null;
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
                if (quote.HasValue)
                {
                    if (ch == '\\') { c++; continue; }
                    if (ch == quote.Value) quote = null;
                    continue;
                }
                if (ch == '#') break;
                if (ch is '"' or '\'')
                {
                    if (c + 2 < line.Length && line[c + 1] == ch && line[c + 2] == ch)
                    {
                        tripleQuote = ch;
                        c += 2;
                    }
                    else
                    {
                        quote = ch;
                    }
                }
                else if (ch is '(' or '[' or '{') depth++;
                else if (ch is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
            }
            if (!tripleQuote.HasValue && depth <= 0 && !line.TrimEnd().EndsWith('\\')) return i;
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
