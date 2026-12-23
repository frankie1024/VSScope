namespace VSScope.Core;

public sealed record SceneRange(uint StartFrame, uint EndFrame)
{
    public string Label
    {
        get
        {
            var lo = Math.Min(StartFrame, EndFrame);
            var hi = Math.Max(StartFrame, EndFrame);
            var count = (ulong)hi - lo + 1UL;
            return $"{lo}..{hi} ({count}f)";
        }
    }
}

public static class SceneRangeHelper
{
    public static SceneRange Normalize(uint a, uint b) => a <= b ? new SceneRange(a, b) : new SceneRange(b, a);

    public static string BuildReplaceRangesSnippet(
        IReadOnlyList<SceneRange> ranges,
        string baseClip = "clip",
        string filteredClip = "flt")
    {
        if (ranges.Count == 0) return string.Empty;
        var ordered = ranges.Select(static r => Normalize(r.StartFrame, r.EndFrame)).OrderBy(static r => r.StartFrame);
        var tuples = string.Join(", ", ordered.Select(r => $"({r.StartFrame}, {r.EndFrame})"));
        return $"{baseClip} = replace_ranges({baseClip}, {filteredClip}, [{tuples}])";
    }

    public static string BuildEncoderZones(IReadOnlyList<SceneRange> ranges, string zoneParams = "b=1.0")
    {
        if (ranges.Count == 0) return string.Empty;
        var ordered = ranges.Select(static r => Normalize(r.StartFrame, r.EndFrame)).OrderBy(static r => r.StartFrame);
        return string.Join("/", ordered.Select(r => $"{r.StartFrame},{r.EndFrame},{zoneParams}"));
    }

    public static string BuildAv1anZones(IReadOnlyList<SceneRange> ranges, string encoder = "svt-av1", string extraParams = "--crf 18")
    {
        if (ranges.Count == 0) return string.Empty;
        // Av1an zones use exclusive end frame.
        var ordered = ranges.Select(static r => Normalize(r.StartFrame, r.EndFrame)).OrderBy(static r => r.StartFrame);
        return string.Join(Environment.NewLine, ordered.Select(r => $"{r.StartFrame} {(ulong)r.EndFrame + 1UL} {encoder} {extraParams}"));
    }
}
