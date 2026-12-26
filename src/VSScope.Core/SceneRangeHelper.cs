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
        if (OgmChapterHeaderRegex().IsMatch(text))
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
        if (text.Contains("replace_ranges", StringComparison.OrdinalIgnoreCase) || BracketedTupleListRegex().IsMatch(text))
        {
            var tupleMatches = TupleRangeRegex().Matches(text);
            if (tupleMatches.Count > 0)
            {
                var isExclusive = ExclusiveTrueRegex().IsMatch(text);
                var tuples = new List<SceneRange>(tupleMatches.Count);
                foreach (Match m in tupleMatches)
                {
                    if (uint.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
                        && uint.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var e))
                    {
                        if (isExclusive && e > s) e -= 1;
                        if (TryClampRange(Normalize(s, e), maxFrame, out var clamped))
                        {
                            tuples.Add(clamped);
                        }
                    }
                }
                if (tuples.Count > 0) return DeduplicateAndSort(tuples);
            }
        }

        // 3. Line-by-line parsing: slash-separated zones, Av1an zones, explicit range lines, and keyframe/qpfile lines
        var explicitRanges = new List<SceneRange>();
        var keyframes = new List<(uint Frame, string? Name)>();

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;

            // Slash-separated x264/x265 zones on a line (e.g. 100,200,b=0.8/500,600,q=16)
            if (line.Contains('/'))
            {
                var zoneParts = line.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (zoneParts.Length >= 2 && zoneParts.All(p => ZonePartRegex().IsMatch(p)))
                {
                    foreach (var part in zoneParts)
                    {
                        var m = ZonePartRegex().Match(part);
                        if (m.Success
                            && uint.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var zs)
                            && uint.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ze))
                        {
                            var label = m.Groups[3].Success ? m.Groups[3].Value.Trim() : null;
                            if (TryClampRange(Normalize(zs, ze, label), maxFrame, out var clamped))
                            {
                                explicitRanges.Add(clamped);
                            }
                        }
                    }
                    continue;
                }
            }

            // Av1an zone line: "<start> <end_excl|-1> <encoder> ..."
            var av1an = Av1anLineRegex().Match(line);
            if (av1an.Success
                && uint.TryParse(av1an.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var as1))
            {
                var endToken = av1an.Groups[2].Value;
                uint ae;
                if (endToken == "-1")
                {
                    ae = maxFrame ?? as1;
                }
                else if (uint.TryParse(endToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aeExcl))
                {
                    ae = aeExcl > as1 ? aeExcl - 1 : as1;
                }
                else
                {
                    continue;
                }
                var label = av1an.Groups[3].Value.Trim();
                if (TryClampRange(Normalize(as1, ae, string.IsNullOrWhiteSpace(label) ? null : label), maxFrame, out var clamped))
                {
                    explicitRanges.Add(clamped);
                }
                continue;
            }

            // Explicit range line: "100..250 label", "100-250 label", "100 250 label", "100, 250, label"
            var rangeMatch = ExplicitRangeLineRegex().Match(line);
            if (rangeMatch.Success
                && uint.TryParse(rangeMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
                && uint.TryParse(rangeMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var e))
            {
                var rawLabel = rangeMatch.Groups[3].Success ? rangeMatch.Groups[3].Value.Trim().TrimStart('#', ',', ':', '-').Trim() : null;
                if (TryClampRange(Normalize(s, e, string.IsNullOrWhiteSpace(rawLabel) ? null : rawLabel), maxFrame, out var clamped))
                {
                    explicitRanges.Add(clamped);
                }
                continue;
            }

            // qpfile or keyframe line: "1200 I -1 [# label]", "1200 K [label]", "1200 # label", or bare "1200"
            var qpMatch = QpfileLineRegex().Match(line);
            if (qpMatch.Success
                && uint.TryParse(qpMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kf))
            {
                var rawLabel = qpMatch.Groups[2].Success
                    ? qpMatch.Groups[2].Value.Trim()
                    : (qpMatch.Groups[3].Success ? qpMatch.Groups[3].Value.Trim() : null);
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
            .Where(k => maxFrame is not { } mf || k.Frame <= mf)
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
            if (TryClampRange(Normalize(start, end, name), maxFrame, out var clamped))
            {
                result.Add(clamped);
            }
        }
        return DeduplicateAndSort(result);
    }

    private static bool TryClampRange(SceneRange r, uint? maxFrame, out SceneRange clamped)
    {
        if (maxFrame is not { } mf)
        {
            clamped = r;
            return true;
        }
        if (r.StartFrame > mf)
        {
            clamped = default!;
            return false;
        }
        clamped = Normalize(r.StartFrame, Math.Min(r.EndFrame, mf), r.Name);
        return true;
    }

    private static IReadOnlyList<SceneRange> DeduplicateAndSort(List<SceneRange> ranges) =>
        ranges
            .OrderBy(static r => r.StartFrame)
            .ThenBy(static r => r.EndFrame)
            .GroupBy(static r => (r.StartFrame, r.EndFrame))
            .Select(static g => g.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Name)) ?? g.First())
            .ToArray();

    [GeneratedRegex(@"^CHAPTER\d+=", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex OgmChapterHeaderRegex();

    [GeneratedRegex(@"\[\s*\(\s*\d+\s*,\s*\d+\s*\)")]
    private static partial Regex BracketedTupleListRegex();

    [GeneratedRegex(@"\bexclusive\s*=\s*True\b")]
    private static partial Regex ExclusiveTrueRegex();

    [GeneratedRegex(@"\(\s*(\d+)\s*,\s*(\d+)\s*\)")]
    private static partial Regex TupleRangeRegex();

    [GeneratedRegex(@"^(\d+)\s*,\s*(\d+)(?:\s*,\s*(.+))?$")]
    private static partial Regex ZonePartRegex();

    [GeneratedRegex(@"^(\d+)\s+(-1|\d+)\s+(svt-av1|aom|rav1e|x264|x265|vpx|vvc|reset)\b(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Av1anLineRegex();

    [GeneratedRegex(@"^(\d+)\s*(?:\.\.|-|,|\s+)\s*(\d+)(?:\s*(?:,|\s|#|:)\s*(.+))?$")]
    private static partial Regex ExplicitRangeLineRegex();

    [GeneratedRegex(@"^(\d+)(?:\s+[IKPBikpb](?:\s+-?\d+)?(?:\s+(?:#\s*)?(.+))?|\s+#\s*(.+))?$")]
    private static partial Regex QpfileLineRegex();
}
