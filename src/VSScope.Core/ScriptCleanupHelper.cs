using System.Text;
using System.Text.RegularExpressions;

namespace VSScope.Core;

public static partial class ScriptCleanupHelper
{
    [GeneratedRegex(@"^\s*(?:from\s+(?:vsview|vspreview)(?:\.[\w.]+)?\b.*|import\s+(?:vsview|vspreview)(?:\.[\w.]+)?\b.*)$")]
    private static partial Regex PreviewImportRegex();

    [GeneratedRegex(@"^\s*if\s+(?:(?:vsview|vspreview)(?:\.api)?\.)?is_preview\s*\(\s*\)\s*:")]
    private static partial Regex IfIsPreviewRegex();

    [GeneratedRegex(@"^\s*else\s*:")]
    private static partial Regex ElseHeaderRegex();

    [GeneratedRegex(@"^\s*elif\b(.+):")]
    private static partial Regex ElifHeaderRegex();

    [GeneratedRegex(@"^(\s*)(?:(?:vsview|vspreview)(?:\.api)?\.)?set_output\s*\(")]
    private static partial Regex HelperSetOutputPrefixRegex();

    [GeneratedRegex(@"\b(?:FrameInfo|text\.FrameNum|text\.FrameProps|text\.ClipInfo|text\.CoreInfo)\s*\(")]
    private static partial Regex PreviewOverlayRegex();

    [GeneratedRegex(@"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+)$")]
    private static partial Regex OverlayAssignRegex();

    public static string CleanForEncode(string script)
    {
        if (string.IsNullOrWhiteSpace(script)) return string.Empty;

        var eol = script.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = script.Replace("\r\n", "\n").Split('\n');
        var kept = new List<string>(lines.Length);
        var skipBlockIndent = -1;
        var dedentElseBaseIndent = -1;
        var dedentElseAmount = -1;
        var emittedPrimaryOutput = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            var trimmed = rawLine.Trim();
            var indent = CountLeadingSpaces(rawLine);

            if (skipBlockIndent >= 0)
            {
                if (trimmed.Length == 0 || indent > skipBlockIndent)
                {
                    continue;
                }
                if (indent == skipBlockIndent && ElseHeaderRegex().IsMatch(rawLine))
                {
                    dedentElseBaseIndent = skipBlockIndent;
                    dedentElseAmount = -1;
                    skipBlockIndent = -1;
                    continue;
                }
                if (indent == skipBlockIndent && ElifHeaderRegex().Match(rawLine) is { Success: true } elifMatch)
                {
                    skipBlockIndent = -1;
                    var lead = rawLine[..(rawLine.Length - rawLine.TrimStart().Length)];
                    kept.Add($"{lead}if{elifMatch.Groups[1].Value}:");
                    continue;
                }
                skipBlockIndent = -1;
            }

            var effectiveLine = rawLine;
            if (dedentElseBaseIndent >= 0)
            {
                if (trimmed.Length == 0)
                {
                    kept.Add(string.Empty);
                    continue;
                }
                if (indent > dedentElseBaseIndent)
                {
                    if (dedentElseAmount < 0) dedentElseAmount = indent - dedentElseBaseIndent;
                    effectiveLine = TrimLeadingSpaces(rawLine, dedentElseAmount);
                }
                else
                {
                    dedentElseBaseIndent = -1;
                    dedentElseAmount = -1;
                }
            }

            if (IfIsPreviewRegex().IsMatch(effectiveLine))
            {
                skipBlockIndent = CountLeadingSpaces(effectiveLine);
                continue;
            }

            if (PreviewImportRegex().IsMatch(effectiveLine))
            {
                EmitPassIfRequired(kept, effectiveLine);
                continue;
            }

            if (PreviewOverlayRegex().IsMatch(effectiveLine) && !effectiveLine.TrimStart().StartsWith('#'))
            {
                // If an overlay was assigned to a variable (e.g. `dbg = src.text.FrameProps()` or
                // `dbg = core.text.FrameProps(src)`), keep the binding pointing to the base clip
                // instead of `core` or leaving downstream references broken.
                var assignMatch = OverlayAssignRegex().Match(effectiveLine);
                if (assignMatch.Success)
                {
                    var lhs = assignMatch.Groups[1].Value;
                    var rhs = assignMatch.Groups[2].Value.Trim();
                    var baseExpr = TryExtractOverlayBaseClip(rhs);
                    if (!string.IsNullOrWhiteSpace(baseExpr))
                    {
                        var leading = effectiveLine[..(effectiveLine.Length - effectiveLine.TrimStart().Length)];
                        kept.Add($"{leading}{lhs} = {baseExpr}");
                        continue;
                    }
                }
                EmitPassIfRequired(kept, effectiveLine);
                continue;
            }

            if (HelperSetOutputPrefixRegex().IsMatch(effectiveLine))
            {
                var combined = effectiveLine;
                var stmtEnd = i;
                var m = HelperSetOutputPrefixRegex().Match(combined);
                var openParen = m.Index + m.Length - 1;
                while (FindMatchingCloseParen(combined, openParen) < 0 && stmtEnd + 1 < lines.Length)
                {
                    stmtEnd++;
                    var nextLine = lines[stmtEnd];
                    if (dedentElseBaseIndent >= 0 && dedentElseAmount > 0)
                    {
                        nextLine = TrimLeadingSpaces(nextLine, dedentElseAmount);
                    }
                    combined += " " + nextLine.Trim();
                }

                if (TryParseHelperSetOutput(combined, out var outIndent, out var expr, out var explicitIndex))
                {
                    i = stmtEnd;
                    var idx = explicitIndex ?? (emittedPrimaryOutput ? 1 : 0);
                    if (idx == 0 && !emittedPrimaryOutput)
                    {
                        kept.Add($"{outIndent}{expr}.set_output(0)");
                        emittedPrimaryOutput = true;
                    }
                    else
                    {
                        EmitPassIfRequired(kept, effectiveLine);
                    }
                    continue;
                }
            }

            kept.Add(effectiveLine);
        }

        var sb = new StringBuilder(script.Length);
        var blankRun = 0;
        var first = true;
        foreach (var line in kept)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                blankRun++;
                if (blankRun > 1) continue;
            }
            else
            {
                blankRun = 0;
            }
            if (!first) sb.Append(eol);
            first = false;
            sb.Append(line);
        }

        return sb.ToString().Trim();
    }

    private static void EmitPassIfRequired(List<string> kept, string removedLine)
    {
        var indent = CountLeadingSpaces(removedLine);
        if (indent > 0 && kept.Count > 0 && kept[^1].TrimEnd().EndsWith(':') && CountLeadingSpaces(kept[^1]) < indent)
        {
            var leading = removedLine[..(removedLine.Length - removedLine.TrimStart().Length)];
            kept.Add($"{leading}pass");
        }
    }

    private static bool TryParseHelperSetOutput(string line, out string indent, out string expr, out int? explicitIndex)
    {
        indent = string.Empty;
        expr = string.Empty;
        explicitIndex = null;

        var m = HelperSetOutputPrefixRegex().Match(line);
        if (!m.Success) return false;

        var openParen = m.Index + m.Length - 1;
        var closeParen = FindMatchingCloseParen(line, openParen);
        if (closeParen < 0) return false;

        var trailing = line[(closeParen + 1)..].Trim();
        if (trailing.Length > 0 && !trailing.StartsWith('#'))
        {
            return false;
        }

        var inside = line[(openParen + 1)..closeParen];
        var args = SplitTopLevelArgs(inside);
        if (args.Count == 0) return false;

        expr = args[0].Trim();
        if (expr.Length == 0) return false;

        // Parse both keyword `index=N` and positional integer index (e.g. `set_output(clip, 1)`).
        for (var k = 1; k < args.Count; k++)
        {
            var arg = args[k].Trim();
            if (arg.Length == 0) continue;
            var eq = FindTopLevelEquals(arg);
            if (eq > 0)
            {
                var key = arg[..eq].Trim();
                var val = arg[(eq + 1)..].Trim();
                if (string.Equals(key, "index", StringComparison.Ordinal) && int.TryParse(val, out var kwIdx))
                {
                    explicitIndex = kwIdx;
                    break;
                }
            }
            else if (int.TryParse(arg, out var posIdx))
            {
                explicitIndex ??= posIdx;
            }
        }

        indent = m.Groups[1].Value;
        return true;
    }

    private static List<string> SplitTopLevelArgs(string s)
    {
        var result = new List<string>();
        var depth = 0;
        var inSingle = false;
        var inDouble = false;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch == '\\' && (inSingle || inDouble)) { i++; continue; }
            if (ch == '\'' && !inDouble) inSingle = !inSingle;
            else if (ch == '"' && !inSingle) inDouble = !inDouble;
            else if (!inSingle && !inDouble)
            {
                if (ch is '(' or '[' or '{') depth++;
                else if (ch is ')' or ']' or '}' && depth > 0) depth--;
                else if (ch == ',' && depth == 0)
                {
                    result.Add(s[start..i]);
                    start = i + 1;
                }
            }
        }
        result.Add(s[start..]);
        return result;
    }

    private static int FindTopLevelEquals(string s)
    {
        var depth = 0;
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch == '\\' && (inSingle || inDouble)) { i++; continue; }
            if (ch == '\'' && !inDouble) inSingle = !inSingle;
            else if (ch == '"' && !inSingle) inDouble = !inDouble;
            else if (!inSingle && !inDouble)
            {
                if (ch is '(' or '[' or '{') depth++;
                else if (ch is ')' or ']' or '}' && depth > 0) depth--;
                else if (ch == '=' && depth == 0 && (i + 1 >= s.Length || s[i + 1] != '=')) return i;
            }
        }
        return -1;
    }

    private static string? TryExtractOverlayBaseClip(string rhs)
    {
        var dotIdx = rhs.IndexOf(".text.", StringComparison.Ordinal);
        if (dotIdx <= 0) return null;

        var receiver = rhs[..dotIdx].Trim();
        if (!string.Equals(receiver, "core", StringComparison.Ordinal)
            && !string.Equals(receiver, "vs.core", StringComparison.Ordinal))
        {
            return receiver;
        }

        // Functional form: core.text.FrameProps(clip, ...) or core.text.FrameProps(clip=src, ...)
        var openParen = rhs.IndexOf('(', dotIdx + 6);
        if (openParen < 0) return null;
        var closeParen = FindMatchingCloseParen(rhs, openParen);
        if (closeParen < 0) return null;
        var args = SplitTopLevelArgs(rhs[(openParen + 1)..closeParen]);
        foreach (var raw in args)
        {
            var arg = raw.Trim();
            if (arg.StartsWith("clip=", StringComparison.Ordinal))
            {
                var val = arg["clip=".Length..].Trim();
                return string.IsNullOrEmpty(val) ? null : val;
            }
        }
        if (args.Count > 0)
        {
            var first = args[0].Trim();
            if (!first.Contains('=') && !string.IsNullOrEmpty(first))
            {
                return first;
            }
        }
        return null;
    }

    private static int FindMatchingCloseParen(string s, int openIdx)
    {
        var depth = 0;
        var inSingle = false;
        var inDouble = false;
        for (var i = openIdx; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch == '\\' && (inSingle || inDouble)) { i++; continue; }
            if (ch == '\'' && !inDouble) inSingle = !inSingle;
            else if (ch == '"' && !inSingle) inDouble = !inDouble;
            else if (!inSingle && !inDouble)
            {
                if (ch is '(' or '[' or '{') depth++;
                else if (ch is ')' or ']' or '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
        }
        return -1;
    }

    private static int CountLeadingSpaces(string line)
    {
        var count = 0;
        foreach (var ch in line)
        {
            if (ch == ' ') count++;
            else if (ch == '\t') count += 4;
            else break;
        }
        return count;
    }

    private static string TrimLeadingSpaces(string line, int maxSpaces)
    {
        var removed = 0;
        var idx = 0;
        while (idx < line.Length && removed < maxSpaces)
        {
            if (line[idx] == ' ') { removed++; idx++; }
            else if (line[idx] == '\t') { removed += 4; idx++; }
            else break;
        }
        return line[idx..];
    }
}
