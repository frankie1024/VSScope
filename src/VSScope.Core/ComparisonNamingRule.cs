using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VSScope.Core;

public sealed record ComparisonNamingOptions(
    string Template = "",
    string Pattern = "",
    string Parameters = "");

public sealed partial class ComparisonNamingRule
{
    public const string DefaultTemplate = "f{frame:000000}_{output:00}_{role}_{document}.png";
    public const string SlowPicsHelperTemplate = "{timecode}__n{output:00}_{file}_{pictType}_f{frame:000000}.png";

    private const int MaximumNameLength = 255;
    private const string Extension = ".png";

    public bool UsesPictType { get; }

    [GeneratedRegex(@"\{\{|\}\}|\{([\p{L}_]\w*)(?::(0{1,12}|[dD](?:[1-9]|1[0-2])))?\}|[{}]", RegexOptions.CultureInvariant)]
    private static partial Regex TemplateFieldsRegex();

    [GeneratedRegex(@"^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[1-9¹²³])(?: *\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedWindowsNameRegex();

    private readonly string _template;
    private readonly Dictionary<string, string> _textFields = new(StringComparer.Ordinal);
    private readonly HashSet<string> _usedNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _nextSuffix = new(StringComparer.OrdinalIgnoreCase);

    public ComparisonNamingRule(
        ComparisonNamingOptions options,
        string? documentName = null,
        string? sourceName = null,
        string? encodeName = null)
    {
        _template = string.IsNullOrWhiteSpace(options.Template) ? DefaultTemplate : options.Template.Trim();
        _textFields["document"] = StripExtension(documentName);
        _textFields["source"] = StripExtension(sourceName);
        _textFields["encode"] = StripExtension(encodeName);

        var capturedParams = string.Empty;
        if (!string.IsNullOrWhiteSpace(options.Pattern))
        {
            var regex = new Regex(options.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            var matchTarget = !string.IsNullOrEmpty(_textFields["encode"]) ? _textFields["encode"] : _textFields["document"];
            var match = regex.Match(matchTarget);
            if (match.Success)
            {
                capturedParams = match.Groups["params"].Value;
                foreach (var group in regex.GetGroupNames())
                {
                    if (group.Length > 0 && !char.IsAsciiDigit(group[0]) && group != "params")
                    {
                        _textFields.TryAdd(group, match.Groups[group].Value);
                    }
                }
            }
            else
            {
                foreach (var group in regex.GetGroupNames())
                {
                    if (group.Length > 0 && !char.IsAsciiDigit(group[0]) && group != "params")
                    {
                        _textFields.TryAdd(group, string.Empty);
                    }
                }
            }
        }

        _textFields["params"] = !string.IsNullOrWhiteSpace(options.Parameters)
            ? options.Parameters.Trim()
            : capturedParams;

        var usesPictType = false;
        foreach (Match field in TemplateFieldsRegex().Matches(_template))
        {
            if (field.Value is "{{" or "}}" || IsNumberField(field.Groups[1].Value)) continue;
            var name = field.Groups[1].Value;
            if (name == "pictType")
            {
                usesPictType = true;
            }
            if (field.Groups[2].Success || (name is not ("role" or "file" or "timecode" or "pictType") && !_textFields.ContainsKey(name)))
            {
                throw new FormatException($"Invalid or unknown template placeholder: {field.Value}");
            }
        }
        UsesPictType = usesPictType;
    }

    public static bool TryValidate(
        ComparisonNamingOptions options,
        string? documentName,
        string? sourceName,
        string? encodeName,
        out string? samplePreview,
        out string? error)
    {
        try
        {
            var rule = new ComparisonNamingRule(options, documentName, sourceName, encodeName);
            samplePreview = rule.BuildFileName(1200, 0, 1200, "Source", sourceName ?? "Clip 0", "00:00:50.050", "B");
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            samplePreview = null;
            error = ex.Message;
            return false;
        }
    }

    public static IReadOnlyList<string> ResolveRoles(IReadOnlyList<OutputDescriptor> outputs)
    {
        if (outputs.Count == 0) return [];
        if (outputs.Count == 1) return [ClassifyRole(outputs[0].Name) ?? "Source"];
        if (outputs.Count == 2)
        {
            var r0 = ClassifyRole(outputs[0].Name);
            var r1 = ClassifyRole(outputs[1].Name);
            if (r0 is not null && r1 is not null && r0 != r1) return [r0, r1];
            if (r0 == "Encode" && r1 is null) return ["Encode", "Source"];
            if (r1 == "Source" && r0 is null) return ["Encode", "Source"];
            if (r0 == "Filtered" && r1 is null) return ["Filtered", "Encode"];
            if (r1 == "Filtered" && r0 is null) return ["Source", "Filtered"];
            return ["Source", "Encode"];
        }

        var roles = new string[outputs.Count];
        for (var i = 0; i < outputs.Count; i++)
        {
            roles[i] = ClassifyRole(outputs[i].Name) ?? i switch
            {
                0 => "Source",
                1 => "Filtered",
                2 => "Encode",
                _ => $"Output{outputs[i].Index}"
            };
        }
        return roles;
    }

    public static string? ClassifyRole(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var lower = name.ToLowerInvariant();
        if (lower.Contains("encode") || lower.Contains("enc") || lower.Contains("x264") || lower.Contains("x265") || lower.Contains("svt"))
            return "Encode";
        if (lower.Contains("filter") || lower.Contains("flt") || lower.Contains("after") || lower.Contains("deband"))
            return "Filtered";
        if (lower.Contains("source") || lower.Contains("src") || lower.Contains("before") || lower.Contains("bdmv") || lower.Contains("remux"))
            return "Source";
        return null;
    }

    public string BuildFileName(
        uint frame,
        int outputIndex,
        uint targetFrame,
        string role,
        string displayName,
        string? timecode = null,
        string? pictType = null)
    {
        var safeTimecode = FormatSafeTimecode(timecode);
        var safePictType = NormalizePictType(pictType);
        var expanded = TemplateFieldsRegex().Replace(_template, field =>
        {
            var format = field.Groups[2].Success ? field.Groups[2].Value : null;
            return field.Groups[1].Value switch
            {
                "frame" => frame.ToString(format, CultureInfo.InvariantCulture),
                "output" => outputIndex.ToString(format, CultureInfo.InvariantCulture),
                "targetFrame" => targetFrame.ToString(format, CultureInfo.InvariantCulture),
                "role" => role,
                "file" => StripRolePrefix(displayName),
                "timecode" => safeTimecode,
                "pictType" => safePictType,
                "" => field.Value[..1],
                var key => _textFields[key]
            };
        });

        var stem = SanitizeSegment(expanded, string.Empty).TrimEnd(' ', '.');
        if (stem.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            stem = SanitizeSegment(stem[..^Extension.Length], string.Empty).TrimEnd(' ', '.');
        }
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = $"f{frame:000000}_{outputIndex:00}";
        }
        if (ReservedWindowsNameRegex().IsMatch(stem))
        {
            stem = "_" + stem;
        }

        var fileName = WithSuffix(stem, string.Empty);
        if (_usedNames.Add(fileName)) return fileName;

        var key = fileName;
        var num = _nextSuffix.GetValueOrDefault(key, 2);
        do
        {
            fileName = WithSuffix(stem, $"_{num.ToString(CultureInfo.InvariantCulture)}");
            num++;
        }
        while (!_usedNames.Add(fileName));

        _nextSuffix[key] = num;
        return fileName;
    }

    private static readonly HashSet<char> CrossPlatformInvalidChars =
        new(Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0']));

    public static string SanitizeSegment(string? raw, string fallback)
    {
        var src = string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
        var sb = new StringBuilder(src.Length);
        foreach (var ch in src)
        {
            sb.Append(CrossPlatformInvalidChars.Contains(ch) || char.IsControl(ch) ? '_' : ch);
        }
        var cleaned = sb.ToString().Trim().Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    private static string StripExtension(string? name) =>
        string.IsNullOrWhiteSpace(name) ? string.Empty : Path.GetFileNameWithoutExtension(name.Trim());

    private static string StripRolePrefix(string displayName)
    {
        var trimmed = (displayName ?? string.Empty).Trim();
        if (trimmed.Length >= 3 && char.IsAsciiLetterUpper(trimmed[0]) && trimmed[1] == ':' && trimmed[2] == ' ')
        {
            return trimmed[3..].Trim();
        }
        return trimmed;
    }

    private static string FormatSafeTimecode(string? timecode)
    {
        if (string.IsNullOrWhiteSpace(timecode)) return "00-00-00.000";
        return timecode.Trim().Replace(':', '-');
    }

    private static string NormalizePictType(string? pictType)
    {
        if (string.IsNullOrWhiteSpace(pictType)) return "U";
        var upper = pictType.Trim().ToUpperInvariant();
        return upper is "I" or "P" or "B" ? upper : "U";
    }

    private static bool IsNumberField(string field) => field is "frame" or "targetFrame" or "output";

    private static string WithSuffix(string stem, string suffix)
    {
        var maxBytes = Math.Max(1, MaximumNameLength - Encoding.UTF8.GetByteCount(Extension) - Encoding.UTF8.GetByteCount(suffix));
        if (Encoding.UTF8.GetByteCount(stem) > maxBytes)
        {
            var sb = new StringBuilder(stem.Length);
            var used = 0;
            for (var i = 0; i < stem.Length; i++)
            {
                var step = char.IsHighSurrogate(stem[i]) && i + 1 < stem.Length ? 2 : 1;
                var segBytes = Encoding.UTF8.GetByteCount(stem.AsSpan(i, step));
                if (used + segBytes > maxBytes) break;
                sb.Append(stem, i, step);
                used += segBytes;
                if (step == 2) i++;
            }
            stem = sb.ToString().TrimEnd(' ', '.');
        }
        if (string.IsNullOrEmpty(stem))
        {
            stem = "_";
        }
        if (ReservedWindowsNameRegex().IsMatch(stem))
        {
            stem = "_" + stem;
            if (Encoding.UTF8.GetByteCount(stem) > maxBytes && stem.Length > 1)
            {
                stem = stem[..^1];
            }
        }
        return stem + suffix + Extension;
    }
}
