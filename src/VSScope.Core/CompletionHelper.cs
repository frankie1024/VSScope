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

public static partial class CompletionHelper
{
    [GeneratedRegex(@"(?:^|[^A-Za-z0-9_])([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z0-9_]*)$")]
    private static partial Regex TwoDotRegex();

    [GeneratedRegex(@"(?:^|[^A-Za-z0-9_])([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z0-9_]*)$")]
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
        var m2 = TwoDotRegex().Match(beforeCaret);
        if (m2.Success)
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
            var isClipVar = !isCore && ScriptPipeline.ExtractNodes(scriptText)
                .Any(n => n.Name.Equals(obj, StringComparison.Ordinal));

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
}
