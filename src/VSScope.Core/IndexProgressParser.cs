using System.Text.RegularExpressions;

namespace VSScope.Core;

/// <summary>
/// Parses transient source-indexer progress lines emitted on worker stderr
/// (BestSource VapourSynth log hook, L-SMASH lwi indexer, FFMS2 indexer) so the UI
/// can display a live 0–100% progress bar without spamming the log drawer.
/// </summary>
public static partial class IndexProgressParser
{
    public const string MarkerPrefix = "__VSSCOPE_PROGRESS__|";

    [GeneratedRegex(@"(?i)(?:creating\s+lwi\s+index\s+file|index\s+progress|indexing[^\r\n%]{0,48}?)\s*[:.]?\s*(\d{1,3})\s*%", RegexOptions.CultureInvariant)]
    private static partial Regex IndexPercentRegex();

    public static bool TryParse(string? line, out int percent, out string? detail)
    {
        percent = 0;
        detail = null;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var trimmed = line.Trim();
        if (trimmed.StartsWith(MarkerPrefix, StringComparison.Ordinal))
        {
            var rest = trimmed[MarkerPrefix.Length..];
            var sep = rest.IndexOf('|');
            var pctStr = sep >= 0 ? rest[..sep] : rest;
            if (int.TryParse(pctStr, out var p))
            {
                percent = Math.Clamp(p, 0, 100);
                detail = sep >= 0 && sep + 1 < rest.Length ? rest[(sep + 1)..].Trim() : null;
                return true;
            }
            return false;
        }

        var match = IndexPercentRegex().Match(trimmed);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var pct))
        {
            percent = Math.Clamp(pct, 0, 100);
            detail = trimmed;
            return true;
        }

        return false;
    }
}
