using System.Globalization;
using System.Text.RegularExpressions;

namespace VSScope.Core;

public sealed record SceneRange(uint StartFrame, uint EndFrame, string? Name = null)
{
    public string Label
    {
        get
        {
            var lo = Math.Min(StartFrame, EndFrame);
            var hi = Math.Max(StartFrame, EndFrame);
            var count = (ulong)hi - lo + 1UL;
            return string.IsNullOrWhiteSpace(Name)
                ? $"{lo}..{hi} ({count}f)"
                : $"{Name.Trim()}  {lo}..{hi} ({count}f)";
        }
    }
}

public static partial class SceneRangeHelper
{
    public static SceneRange Normalize(uint a, uint b, string? name = null)
    {
        var cleanName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        return a <= b ? new SceneRange(a, b, cleanName) : new SceneRange(b, a, cleanName);
    }

    public static string BuildReplaceRangesSnippet(
        IReadOnlyList<SceneRange> ranges,
        string baseClip = "clip",
        string filteredClip = "flt")
    {
        if (ranges.Count == 0) return string.Empty;
        var ordered = ranges.Select(static r => Normalize(r.StartFrame, r.EndFrame, r.Name)).OrderBy(static r => r.StartFrame);
        var tuples = string.Join(", ", ordered.Select(r => $"({r.StartFrame}, {r.EndFrame})"));
        return $"{baseClip} = replace_ranges({baseClip}, {filteredClip}, [{tuples}])";
    }

    public static string BuildEncoderZones(IReadOnlyList<SceneRange> ranges, string zoneParams = "b=1.0")
    {
        if (ranges.Count == 0) return string.Empty;
        var ordered = ranges.Select(static r => Normalize(r.StartFrame, r.EndFrame, r.Name)).OrderBy(static r => r.StartFrame);
        return string.Join("/", ordered.Select(r => $"{r.StartFrame},{r.EndFrame},{zoneParams}"));
    }

    public static string BuildAv1anZones(IReadOnlyList<SceneRange> ranges, string encoder = "svt-av1", string extraParams = "--crf 18")
    {
        if (ranges.Count == 0) return string.Empty;
        // Av1an zones use exclusive end frame.
        var ordered = ranges.Select(static r => Normalize(r.StartFrame, r.EndFrame, r.Name)).OrderBy(static r => r.StartFrame);
        return string.Join(Environment.NewLine, ordered.Select(r => $"{r.StartFrame} {(ulong)r.EndFrame + 1UL} {encoder} {extraParams}"));
    }

    /// <summary>
    /// Generates an x264 / x265 compatible qpfile forcing IDR keyframes at each scene boundary.
    /// Format: "&lt;frame&gt; I -1" (universal across x264 &amp; x265).
    /// </summary>
    public static string BuildQpfile(IReadOnlyList<SceneRange> ranges, bool includeEndBoundary = false, uint? maxFrame = null)
    {
        if (ranges.Count == 0) return string.Empty;
        var keyframes = new SortedSet<uint>();
        foreach (var raw in ranges)
        {
            var r = Normalize(raw.StartFrame, raw.EndFrame, raw.Name);
            keyframes.Add(r.StartFrame);
            if (includeEndBoundary)
            {
                var next = (ulong)r.EndFrame + 1UL;
                if (maxFrame is null || next <= maxFrame.Value)
                {
                    keyframes.Add((uint)Math.Min(next, uint.MaxValue));
                }
            }
        }
        return string.Join(Environment.NewLine, keyframes.Select(static f => $"{f} I -1"));
    }

    /// <summary>
    /// Exports a human-readable named scene list ("start end label") that round-trips cleanly via <see cref="ParseSceneText"/>.
    /// </summary>
    public static string BuildNamedSceneList(IReadOnlyList<SceneRange> ranges)
    {
        if (ranges.Count == 0) return string.Empty;
        var ordered = ranges.Select(static r => Normalize(r.StartFrame, r.EndFrame, r.Name)).OrderBy(static r => r.StartFrame);
        return string.Join(Environment.NewLine, ordered.Select(static r =>
            string.IsNullOrWhiteSpace(r.Name)
                ? $"{r.StartFrame} {r.EndFrame}"
                : $"{r.StartFrame} {r.EndFrame} {r.Name}"));
    }

    /// <summary>
    /// Parses scene ranges from common community formats:
    /// - x264/x265 qpfile ("1200 I -1", "1200 K") &amp; Aegisub keyframes ("# keyframe format v1" + frame ints)
    /// - Named or unnamed ranges ("100 250 OP", "100..250 OP", "100-250 # OP", "100,250,OP")
    /// - Python replace_ranges tuples ("[(100, 200), (500, 600)]")
    /// - x264/x265 zones ("100,200,b=0.8/500,600,q=16")
    /// - Av1an zones ("100 201 svt-av1 --crf 18")
    /// - OGM chapter files (when fps is provided)
    /// </summary>
    public static IReadOnlyList<SceneRange> ParseSceneText(
        string text,
        uint? maxFrame = null,
        long fpsNum = 24000,
        long fpsDen = 1001)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        // 1. OGM chapters check
        if (text.Contains("CHAPTER01=", StringComparison.OrdinalIgnoreCase))
        {
            var chapters = ChapterHelper.ParseOgmChapters(text, fpsNum, fpsDen, maxFrame ?? uint.MaxValue);
            if (chapters.Count > 0)
            {
                return BuildRangesFromKeyframes(
                    chapters.Select(static c => (c.FrameNumber, (string?)c.Name)).ToList(),
                    maxFrame);
            }
        }

        // 2. Python tuple list / replace_ranges snippet (e.g. [(100, 200), (500, 600)])
        var tupleMatches = TupleRangeRegex().Matches(text);
        if (tupleMatches.Count > 0 && (text.Contains('[') || text.Contains("replace_ranges", StringComparison.OrdinalIgnoreCase)))
        {
            var tuples = new List<SceneRange>(tupleMatches.Count);
            foreach (Match m in tupleMatches)
            {
                if (uint.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
                    && uint.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var e))
                {
                    tuples.Add(ClampRange(Normalize(s, e), maxFrame));
                }
            }
            if (tuples.Count > 0) return DeduplicateAndSort(tuples);
        }

        // 3. Slash-separated x264/x265 zones on a single line (e.g. 100,200,b=0.8/500,600,q=16)
        var trimmed = text.Trim();
        if (!trimmed.Contains('\n') && trimmed.Contains('/'))
        {
            var zoneParts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var zoneRanges = new List<SceneRange>();
            foreach (var part in zoneParts)
            {
                var m = ZonePartRegex().Match(part);
                if (m.Success
                    && uint.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
                    && uint.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var e))
                {
                    var label = m.Groups[3].Success ? m.Groups[3].Value.Trim() : null;
                    zoneRanges.Add(ClampRange(Normalize(s, e, label), maxFrame));
                }
            }
            if (zoneRanges.Count > 0) return DeduplicateAndSort(zoneRanges);
        }

        // 4. Line-by-line parsing: distinguish explicit range lines vs keyframe/qpfile lines
        var explicitRanges = new List<SceneRange>();
        var keyframes = new List<(uint Frame, string? Name)>();

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;

            // Av1an zone line: "<start> <end_excl> <encoder> ..."
            var av1an = Av1anLineRegex().Match(line);
            if (av1an.Success
                && uint.TryParse(av1an.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var as1)
                && uint.TryParse(av1an.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aeExcl))
            {
                var ae = aeExcl > as1 ? aeExcl - 1 : as1;
                var label = av1an.Groups[3].Value.Trim();
                explicitRanges.Add(ClampRange(Normalize(as1, ae, string.IsNullOrWhiteSpace(label) ? null : label), maxFrame));
                continue;
            }

            // Explicit range line: "100..250 label", "100-250 label", "100 250 label", "100, 250, label"
            var rangeMatch = ExplicitRangeLineRegex().Match(line);
            if (rangeMatch.Success
                && uint.TryParse(rangeMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
                && uint.TryParse(rangeMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var e))
            {
                var rawLabel = rangeMatch.Groups[3].Success ? rangeMatch.Groups[3].Value.Trim().TrimStart('#', ',', ':', '-') .Trim() : null;
                explicitRanges.Add(ClampRange(Normalize(s, e, string.IsNullOrWhiteSpace(rawLabel) ? null : rawLabel), maxFrame));
                continue;
            }

            // qpfile or keyframe line: "1200 I -1 [# label]", "1200 K [label]", or bare "1200"
            var qpMatch = QpfileLineRegex().Match(line);
            if (qpMatch.Success
                && uint.TryParse(qpMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kf))
            {
                var rawLabel = qpMatch.Groups[2].Success ? qpMatch.Groups[2].Value.Trim().TrimStart('#').Trim() : null;
                keyframes.Add((kf, string.IsNullOrWhiteSpace(rawLabel) ? null : rawLabel));
            }
        }

        if (explicitRanges.Count > 0)
        {
            return DeduplicateAndSort(explicitRanges);
        }

        if (keyframes.Count > 0)
        {
            return BuildRangesFromKeyframes(keyframes, maxFrame);
        }

        return [];
    }

    private static IReadOnlyList<SceneRange> BuildRangesFromKeyframes(
        List<(uint Frame, string? Name)> keyframes,
        uint? maxFrame)
    {
        var ordered = keyframes
            .GroupBy(static k => k.Frame)
            .Select(static g => (Frame: g.Key, Name: g.Select(x => x.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))))
            .OrderBy(static k => k.Frame)
            .ToList();

        if (ordered.Count == 0) return [];
        var result = new List<SceneRange>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var start = ordered[i].Frame;
            uint end;
            if (i + 1 < ordered.Count)
            {
                end = ordered[i + 1].Frame > start ? ordered[i + 1].Frame - 1 : start;
            }
            else if (maxFrame is { } mf && mf >= start)
            {
                end = mf;
            }
            else
            {
                end = start;
            }
            var name = ordered[i].Name;
            result.Add(ClampRange(Normalize(start, end, name), maxFrame));
        }
        return DeduplicateAndSort(result);
    }

    private static SceneRange ClampRange(SceneRange r, uint? maxFrame)
    {
        if (maxFrame is not { } mf) return r;
        var s = Math.Min(r.StartFrame, mf);
        var e = Math.Min(r.EndFrame, mf);
        return Normalize(s, e, r.Name);
    }

    private static IReadOnlyList<SceneRange> DeduplicateAndSort(List<SceneRange> ranges) =>
        ranges
            .OrderBy(static r => r.StartFrame)
            .ThenBy(static r => r.EndFrame)
            .GroupBy(static r => (r.StartFrame, r.EndFrame))
            .Select(static g => g.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Name)) ?? g.First())
            .ToArray();

    [GeneratedRegex(@"\(\s*(\d+)\s*,\s*(\d+)\s*\)")]
    private static partial Regex TupleRangeRegex();

    [GeneratedRegex(@"^(\d+)\s*,\s*(\d+)(?:\s*,\s*(.+))?$")]
    private static partial Regex ZonePartRegex();

    [GeneratedRegex(@"^(\d+)\s+(\d+)\s+(svt-av1|aom|rav1e|x264|x265|vpx|vvc|reset)\b(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Av1anLineRegex();

    [GeneratedRegex(@"^(\d+)\s*(?:\.\.|-|,|\s+)\s*(\d+)(?:\s*(?:,|\s|#|:)\s*(.+))?$")]
    private static partial Regex ExplicitRangeLineRegex();

    [GeneratedRegex(@"^(\d+)(?:\s+[IKPBikpb](?:\s+-?\d+)?)?(?:\s*(?:#\s*(.+)))?$")]
    private static partial Regex QpfileLineRegex();
}
