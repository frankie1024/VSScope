namespace VSScope.Core;

public static class FramePropsHelper
{
    public static IReadOnlyList<string> BuildDisplayLines(
        IReadOnlyList<FramePropertyEntry> propsB,
        IReadOnlyList<FramePropertyEntry>? propsA,
        bool onlyDiffs,
        string? searchQuery)
    {
        var lines = new List<string>();
        if (onlyDiffs && propsA is { Count: > 0 })
        {
            var mapA = propsA.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
            var mapB = propsB.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
            var allKeys = mapA.Keys.Union(mapB.Keys, StringComparer.Ordinal).OrderBy(static k => k, StringComparer.Ordinal);
            foreach (var key in allKeys)
            {
                var hasA = mapA.TryGetValue(key, out var valA);
                var hasB = mapB.TryGetValue(key, out var valB);
                if (hasA && hasB && string.Equals(valA, valB, StringComparison.Ordinal)) continue;
                lines.Add($"{key}: {(hasA ? valA : "<missing>")}  →  {(hasB ? valB : "<missing>")}");
            }
        }
        else
        {
            foreach (var p in propsB)
            {
                lines.Add($"{p.Key} = {p.Value}");
            }
        }

        if (string.IsNullOrWhiteSpace(searchQuery)) return lines;
        var q = searchQuery.Trim();
        return lines.Where(l => l.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
    }
}
