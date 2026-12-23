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
        if (onlyDiffs && propsA is not null)
        {
            var mapA = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in propsA) mapA[p.Key] = p.Value;
            var mapB = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in propsB) mapB[p.Key] = p.Value;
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
