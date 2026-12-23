using System.Text;
using System.Text.RegularExpressions;

namespace VSScope.Core;

public static partial class ScriptCleanupHelper
{
    [GeneratedRegex(@"^\s*(?:from\s+(?:vsview|vspreview)\b.*|import\s+(?:vsview|vspreview)\b.*)$")]
    private static partial Regex PreviewImportRegex();

    [GeneratedRegex(@"^\s*if\s+(?:(?:vsview|vspreview)\.)?is_preview\s*\(\s*\)\s*:")]
    private static partial Regex IfIsPreviewRegex();

    [GeneratedRegex(@"^\s*else\s*:")]
    private static partial Regex ElseHeaderRegex();

    [GeneratedRegex(@"^(\s*)(?:(?:vsview|vspreview)\.)?set_output\s*\(")]
    private static partial Regex HelperSetOutputPrefixRegex();

    [GeneratedRegex(@"\b(?:FrameInfo|text\.FrameNum|text\.FrameProps|text\.ClipInfo|text\.CoreInfo)\s*\(")]
    private static partial Regex PreviewOverlayRegex();

    [GeneratedRegex(@"index\s*=\s*(\d+)")]
    private static partial Regex ExplicitIndexRegex();

    public static string CleanForEncode(string script)
    {
        if (string.IsNullOrWhiteSpace(script)) return string.Empty;

        var lines = script.Replace("\r\n", "\n").Split('\n');
        var kept = new List<string>(lines.Length);
        var skipBlockIndent = -1;
        var dedentElseBaseIndent = -1;
        var dedentElseAmount = -1;
        var emittedPrimaryOutput = false;

        foreach (var rawLine in lines)
        {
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
                continue;
            }

            if (PreviewOverlayRegex().IsMatch(effectiveLine) && !effectiveLine.TrimStart().StartsWith('#'))
            {
                if (indent > 0 && kept.Count > 0 && kept[^1].TrimEnd().EndsWith(':') && CountLeadingSpaces(kept[^1]) < indent)
                {
                    var leading = effectiveLine[..(effectiveLine.Length - effectiveLine.TrimStart().Length)];
                    kept.Add($"{leading}pass");
                }
                continue;
            }

            if (TryParseHelperSetOutput(effectiveLine, out var outIndent, out var expr, out var explicitIndex))
            {
                var idx = explicitIndex ?? (emittedPrimaryOutput ? 1 : 0);
                if (idx == 0 && !emittedPrimaryOutput)
                {
                    kept.Add($"{outIndent}{expr}.set_output(0)");
                    emittedPrimaryOutput = true;
                }
                continue;
            }

            kept.Add(effectiveLine);
        }

        var sb = new StringBuilder(script.Length);
        var blankRun = 0;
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
            sb.AppendLine(line);
        }

        return sb.ToString().Trim();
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
        if (closeParen < 0 || !string.IsNullOrWhiteSpace(line[(closeParen + 1)..]))
        {
            return false;
        }

        var inside = line[(openParen + 1)..closeParen];
        var firstComma = FindTopLevelComma(inside);
        expr = (firstComma >= 0 ? inside[..firstComma] : inside).Trim();
        if (expr.Length == 0) return false;

        var rest = firstComma >= 0 ? inside[(firstComma + 1)..] : string.Empty;
        var idxMatch = ExplicitIndexRegex().Match(rest);
        if (idxMatch.Success && int.TryParse(idxMatch.Groups[1].Value, out var parsed))
        {
            explicitIndex = parsed;
        }

        indent = m.Groups[1].Value;
        return true;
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

    private static int FindTopLevelComma(string s)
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
                else if (ch == ',' && depth == 0) return i;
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
