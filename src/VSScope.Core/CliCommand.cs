using System.Globalization;
using System.Text.Json.Serialization;

namespace VSScope.Core;

public sealed record CliRequest(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("path")] string? Path = null,
    [property: JsonPropertyName("path_b")] string? PathB = null,
    [property: JsonPropertyName("frame")] uint? Frame = null,
    [property: JsonPropertyName("theme")] string? Theme = null,
    [property: JsonPropertyName("fe_pipe")] string? FePipeName = null,
    [property: JsonPropertyName("paths")] IReadOnlyList<string>? Paths = null);

public sealed record FeBridgeMessage(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("script_path")] string? ScriptPath = null,
    [property: JsonPropertyName("cleaned_script")] string? CleanedScript = null,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("message")] string? Message = null);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CliRequest))]
[JsonSerializable(typeof(FeBridgeMessage))]
internal sealed partial class BridgeJsonContext : JsonSerializerContext;

public static class CliParser
{
    public static CliRequest Parse(string[] args)
    {
        if (args.Length == 0)
        {
            return new CliRequest("open");
        }

        var positional = new List<string>(args.Length);
        uint? frame = null;
        string? theme = null;
        string? fePipe = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if ((arg.Equals("-f", StringComparison.OrdinalIgnoreCase) || arg.Equals("--frame", StringComparison.OrdinalIgnoreCase))
                && i + 1 < args.Length)
            {
                if (uint.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedFrame))
                {
                    frame = parsedFrame;
                }
            }
            else if ((arg.Equals("-t", StringComparison.OrdinalIgnoreCase) || arg.Equals("--theme", StringComparison.OrdinalIgnoreCase))
                && i + 1 < args.Length)
            {
                theme = args[++i].Trim().ToLowerInvariant();
            }
            else if (arg.Equals("--fe-pipe", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                fePipe = args[++i].Trim();
            }
            else if (!arg.StartsWith('-'))
            {
                positional.Add(arg);
            }
        }

        if (positional.Count == 0)
        {
            return new CliRequest(frame is not null ? "goto" : "focus", Frame: frame, Theme: theme, FePipeName: fePipe);
        }

        var cmd = positional[0].ToLowerInvariant();
        if (cmd == "goto" && positional.Count >= 2 && uint.TryParse(positional[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var directFrame))
        {
            return new CliRequest("goto", Frame: directFrame, Theme: theme, FePipeName: fePipe);
        }
        if (cmd == "focus" && positional.Count == 1)
        {
            return new CliRequest("focus", Frame: frame, Theme: theme, FePipeName: fePipe);
        }
        if (cmd == "preview" && positional.Count >= 2)
        {
            return new CliRequest("preview", Path: SafeFullPath(positional[1]), Frame: frame, Theme: theme, FePipeName: fePipe);
        }
        if (cmd == "compare" && positional.Count >= 3)
        {
            var cmpPaths = positional.Skip(1).Select(SafeFullPath).ToArray();
            return new CliRequest("compare", Path: cmpPaths[0], PathB: cmpPaths[1], Frame: frame, Theme: theme, FePipeName: fePipe, Paths: cmpPaths);
        }
        if (cmd == "ctl" && positional.Count >= 3 && positional[1].Equals("goto", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(positional[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ctlFrame))
        {
            return new CliRequest("goto", Frame: ctlFrame, Theme: theme, FePipeName: fePipe);
        }
        if (cmd == "ctl" && positional.Count >= 2 && positional[1].Equals("focus", StringComparison.OrdinalIgnoreCase))
        {
            return new CliRequest("focus", Frame: frame, Theme: theme, FePipeName: fePipe);
        }

        // Direct 2+ positional paths (e.g. `vsscope a.mkv b.mkv` or `vsscope a.png b.png`) -> instant compare
        if (positional.Count >= 2)
        {
            var allPaths = positional.Select(SafeFullPath).ToArray();
            return new CliRequest("compare", Path: allPaths[0], PathB: allPaths[1], Frame: frame, Theme: theme, FePipeName: fePipe, Paths: allPaths);
        }

        return new CliRequest("open", Path: SafeFullPath(positional[0]), Frame: frame, Theme: theme, FePipeName: fePipe);
    }

    private static string SafeFullPath(string raw)
    {
        try { return Path.GetFullPath(raw); }
        catch { return raw; }
    }
}
