using System.Text.RegularExpressions;

namespace VSScope.Core;

public sealed record CompletionCandidate(
    string InsertText,
    string Label,
    string Description,
    bool IsFunction,
    int CaretOffsetFromEnd = 0);

public sealed record CompletionQueryResult(
    int ReplaceStartOffset,
    IReadOnlyList<CompletionCandidate> Items);

public sealed record SignatureHelpInfo(
    string FullName,
    IReadOnlyList<string> Parameters,
    int ActiveParameterIndex,
    string ReturnType);

public static partial class CompletionHelper
{
    [GeneratedRegex(@"(?:^|[^A-Za-z0-9_])([A-Za-z_][A-Za-z0-9_]*|\))\s*\.([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z0-9_]*)$")]
    private static partial Regex TwoDotRegex();

    [GeneratedRegex(@"(?:^|[^A-Za-z0-9_])([A-Za-z_][A-Za-z0-9_]*|\))\s*\.([A-Za-z0-9_]*)$")]
    private static partial Regex OneDotRegex();

    public static CompletionQueryResult Query(
        string scriptText,
        int caretOffset,
        IReadOnlyList<PluginDescriptor> plugins)
    {
        if (string.IsNullOrEmpty(scriptText) || plugins.Count == 0 || caretOffset <= 0)
        {
            return new CompletionQueryResult(Math.Max(0, caretOffset), []);
        }

        var clamped = Math.Clamp(caretOffset, 0, scriptText.Length);
        var lineStart = scriptText.LastIndexOf('\n', Math.Max(0, clamped - 1)) + 1;
        var beforeCaret = scriptText[lineStart..clamped];

        // Case 1: core.<ns>.<prefix> or <clipVar>.<ns>.<prefix> -> functions in namespace <ns>
        // Note: `vs.core.<prefix>` matches TwoDotRegex with ns == "core" and must fall through to Case 2.
        var m2 = TwoDotRegex().Match(beforeCaret);
        if (m2.Success && !m2.Groups[2].Value.Equals("core", StringComparison.Ordinal))
        {
            var ns = m2.Groups[2].Value;
            var prefix = m2.Groups[3].Value;
            var replaceStart = clamped - prefix.Length;
            var plugin = plugins.FirstOrDefault(p => p.Namespace.Equals(ns, StringComparison.Ordinal));
            if (plugin is null)
            {
                return new CompletionQueryResult(replaceStart, []);
            }

            var items = plugin.Functions
                .Where(f => prefix.Length == 0 || f.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Select(f => new CompletionCandidate(
                    InsertText: $"{f.Name}()",
                    Label: f.Name,
                    Description: string.IsNullOrEmpty(f.Arguments)
                        ? $"{plugin.Namespace}.{f.Name}()"
                        : $"{plugin.Namespace}.{f.Name}({f.Arguments})",
                    IsFunction: true,
                    CaretOffsetFromEnd: -1))
                .ToArray();
            return new CompletionQueryResult(replaceStart, items);
        }

        // Case 2: core.<prefix> or <clipVar>.<prefix> -> plugin namespaces (+ set_output for clip vars)
        var m1 = OneDotRegex().Match(beforeCaret);
        if (m1.Success)
        {
            var obj = m1.Groups[1].Value;
            var prefix = m1.Groups[2].Value;
            var replaceStart = clamped - prefix.Length;
            var isCore = obj.Equals("core", StringComparison.Ordinal);
            var isClipVar = !isCore && (obj == ")" || ScriptPipeline.ExtractNodes(scriptText)
                .Any(n => n.Name.Equals(obj, StringComparison.Ordinal)));

            if (!isCore && !isClipVar)
            {
                return new CompletionQueryResult(replaceStart, []);
            }

            var list = new List<CompletionCandidate>(plugins.Count + 1);
            if (isClipVar && (prefix.Length == 0 || "set_output".StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(new CompletionCandidate("set_output(0)", "set_output", "Expose clip as VapourSynth output", true));
            }
            foreach (var p in plugins.OrderBy(p => p.Namespace, StringComparer.OrdinalIgnoreCase))
            {
                if (prefix.Length == 0 || p.Namespace.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(new CompletionCandidate(
                        p.Namespace,
                        p.Namespace,
                        $"{p.Name} ({p.Functions.Count} funcs)",
                        IsFunction: false));
                }
            }
            return new CompletionQueryResult(replaceStart, list);
        }

        return new CompletionQueryResult(clamped, []);
    }

    [GeneratedRegex(@"([A-Za-z_][A-Za-z0-9_]*|\))\s*\.([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\s*$")]
    private static partial Regex CallTargetRegex();

    [GeneratedRegex(@"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=")]
    private static partial Regex KeywordArgRegex();

    public static SignatureHelpInfo? QuerySignatureHelp(
        string scriptText,
        int caretOffset,
        IReadOnlyList<PluginDescriptor> plugins)
    {
        if (string.IsNullOrEmpty(scriptText) || plugins.Count == 0 || caretOffset <= 0)
        {
            return null;
        }

        var clamped = Math.Clamp(caretOffset, 0, scriptText.Length);
        var scanStart = Math.Max(0, clamped - 512);
        // Strip `#` comments forward line-by-line (replacing with spaces to keep offsets identical)
        // so parentheses, commas, or quotes inside comments cannot corrupt backward paren scanning.
        var sanitized = MaskCommentsPreservingLength(scriptText, scanStart, clamped);

        // Walk backward to find the enclosing unmatched '(' of a function call.
        var depth = 0;
        var openParen = -1;
        var commasAtTop = 0;
        var lastTopComma = -1;
        var inSingle = false;
        var inDouble = false;

        for (var i = sanitized.Length - 1; i >= 0; i--)
        {
            var ch = sanitized[i];
            if (ch == '\'' && !inDouble && !IsEscaped(sanitized, i)) { inSingle = !inSingle; continue; }
            if (ch == '"' && !inSingle && !IsEscaped(sanitized, i)) { inDouble = !inDouble; continue; }
            if (inSingle || inDouble) continue;

            if (ch is ')' or ']' or '}')
            {
                depth++;
            }
            else if (ch is '(' or '[' or '{')
            {
                if (depth == 0)
                {
                    if (ch == '(')
                    {
                        openParen = scanStart + i;
                        break;
                    }
                    return null;
                }
                depth--;
            }
            else if (ch == ',' && depth == 0)
            {
                commasAtTop++;
                if (lastTopComma < 0) lastTopComma = scanStart + i;
            }
        }

        if (openParen <= 0) return null;

        var prefixStart = Math.Max(0, openParen - 128);
        var beforeParen = scriptText[prefixStart..openParen];
        var m = CallTargetRegex().Match(beforeParen);
        if (!m.Success) return null;

        var obj = m.Groups[1].Value;
        var ns = m.Groups[2].Value;
        var funcName = m.Groups[3].Value;

        var plugin = plugins.FirstOrDefault(p => p.Namespace.Equals(ns, StringComparison.Ordinal));
        var func = plugin?.Functions.FirstOrDefault(f => f.Name.Equals(funcName, StringComparison.Ordinal));
        if (plugin is null || func is null) return null;

        var rawParams = func.Arguments
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // When invoked on a clip variable (clip.std.Crop(...)), the implicit first clip parameter is already bound.
        var isCore = obj.Equals("core", StringComparison.Ordinal);
        var implicitClipOffset = (!isCore && rawParams.Length > 0 && rawParams[0].Contains(":vnode", StringComparison.OrdinalIgnoreCase)) ? 1 : 0;

        var argSliceStart = lastTopComma >= 0 ? lastTopComma + 1 : openParen + 1;
        var currentArgText = argSliceStart >= scanStart && argSliceStart <= clamped
            ? sanitized[(argSliceStart - scanStart)..]
            : scriptText[argSliceStart..clamped];
        var kwMatch = KeywordArgRegex().Match(currentArgText);

        var activeIdx = commasAtTop + implicitClipOffset;
        if (kwMatch.Success)
        {
            var kwName = kwMatch.Groups[1].Value;
            var foundIdx = Array.FindIndex(rawParams, p =>
                p.StartsWith(kwName + ":", StringComparison.OrdinalIgnoreCase) || p.Equals(kwName, StringComparison.OrdinalIgnoreCase));
            if (foundIdx >= 0) activeIdx = foundIdx;
        }
        if (rawParams.Length == 0) activeIdx = -1;
        else activeIdx = Math.Clamp(activeIdx, 0, rawParams.Length - 1);

        return new SignatureHelpInfo($"{plugin.Namespace}.{func.Name}", rawParams, activeIdx, func.ReturnType);
    }

    private static string MaskCommentsPreservingLength(string text, int start, int end)
    {
        var lineStart = start > 0 ? text.LastIndexOf('\n', start - 1) + 1 : 0;
        var buf = new char[end - start];
        var inSingle = false;
        var inDouble = false;
        var inComment = false;

        for (var i = lineStart; i < end; i++)
        {
            var ch = text[i];
            if (ch == '\n')
            {
                inSingle = false;
                inDouble = false;
                inComment = false;
            }
            else if (!inComment)
            {
                if (ch == '\'' && !inDouble && !IsEscaped(text, i)) inSingle = !inSingle;
                else if (ch == '"' && !inSingle && !IsEscaped(text, i)) inDouble = !inDouble;
                else if (ch == '#' && !inSingle && !inDouble) inComment = true;
            }

            if (i >= start)
            {
                buf[i - start] = inComment ? ' ' : ch;
            }
        }
        return new string(buf);
    }

    [GeneratedRegex(@"(?:^|[^A-Za-z0-9_])([A-Za-z_][A-Za-z0-9_]*)\s*\.([A-Za-z_][A-Za-z0-9_]*)$")]
    private static partial Regex HoverNsFuncRegex();

    public static PythonHoverInfo? QueryVsApiHover(
        string scriptText,
        int caretOffset,
        IReadOnlyList<PluginDescriptor> plugins)
    {
        if (string.IsNullOrEmpty(scriptText) || plugins.Count == 0 || caretOffset < 0) return null;
        var clamped = Math.Clamp(caretOffset, 0, scriptText.Length);
        var lineStart = scriptText.LastIndexOf('\n', Math.Max(0, clamped - 1)) + 1;
        var lineEnd = scriptText.IndexOf('\n', clamped);
        if (lineEnd < 0) lineEnd = scriptText.Length;
        var line = scriptText[lineStart..lineEnd];
        var col = clamped - lineStart;
        if (col < 0 || col > line.Length) return null;

        // Expand identifier under cursor
        var end = col;
        while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] == '_')) end++;
        if (end == 0) return null;

        var slice = line[..end];
        var m = HoverNsFuncRegex().Match(slice);
        if (m.Success)
        {
            var ns = m.Groups[1].Value;
            var fnName = m.Groups[2].Value;
            var plugin = plugins.FirstOrDefault(p => p.Namespace.Equals(ns, StringComparison.Ordinal));
            var fn = plugin?.Functions.FirstOrDefault(f => f.Name.Equals(fnName, StringComparison.Ordinal));
            if (plugin is not null && fn is not null)
            {
                var sig = $"{plugin.Namespace}.{fn.Name}({fn.Arguments}) -> {(string.IsNullOrWhiteSpace(fn.ReturnType) ? "clip:vnode" : fn.ReturnType)}";
                return new PythonHoverInfo($"{plugin.Namespace}.{fn.Name}", sig, $"{plugin.Name} ({plugin.Identifier})");
            }
        }
        return null;
    }

    public static PythonDefinitionLocation? FindLocalDefinition(string scriptText, int caretOffset)
    {
        if (string.IsNullOrEmpty(scriptText) || caretOffset < 0) return null;
        var clamped = Math.Clamp(caretOffset, 0, scriptText.Length);
        var lineStart = scriptText.LastIndexOf('\n', Math.Max(0, clamped - 1)) + 1;
        var lineEnd = scriptText.IndexOf('\n', clamped);
        if (lineEnd < 0) lineEnd = scriptText.Length;
        var line = scriptText[lineStart..lineEnd];
        var col = clamped - lineStart;

        var start = col;
        while (start > 0 && (char.IsLetterOrDigit(line[start - 1]) || line[start - 1] == '_')) start--;
        var end = col;
        while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] == '_')) end++;
        if (end <= start) return null;

        // Do not match member after '.' as a local top-level variable
        if (start > 0 && line[start - 1] == '.') return null;

        var ident = line[start..end];
        var currentLine = PythonIntellisenseService.OffsetToLineCol(scriptText, clamped).Line;
        var lines = scriptText.Replace("\r\n", "\n").Split('\n');
        var escaped = Regex.Escape(ident);
        var defRegex = new Regex($@"^(?:[ \t]*def\s+{escaped}\s*\(|[ \t]*class\s+{escaped}\b|{escaped}\s*=(?!=))");
        for (var i = 0; i < lines.Length; i++)
        {
            if (i + 1 == currentLine) continue;
            if (defRegex.IsMatch(lines[i]))
            {
                return new PythonDefinitionLocation(null, i + 1, 0, ident, IsCurrentBuffer: true);
            }
        }
        return null;
    }

    private static bool IsEscaped(string text, int index)
    {
        var backslashes = 0;
        for (var i = index - 1; i >= 0 && text[i] == '\\'; i--)
        {
            backslashes++;
        }
        return (backslashes & 1) == 1;
    }
}
