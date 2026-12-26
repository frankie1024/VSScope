using System.Text.Json;
using System.Text.Json.Serialization;

namespace VSScope.Core;

public sealed record AppSettings
{
    [JsonPropertyName("theme")]
    public string Theme { get; init; } = "system";

    [JsonPropertyName("language")]
    public string Language { get; init; } = "system";

    [JsonPropertyName("editor_font_size")]
    public double EditorFontSize { get; init; } = 13.0;

    [JsonPropertyName("show_line_numbers")]
    public bool ShowLineNumbers { get; init; } = true;

    [JsonPropertyName("show_signature_help")]
    public bool ShowSignatureHelp { get; init; }

    [JsonPropertyName("auto_diagnostics")]
    public bool AutoDiagnostics { get; init; } = true;

    [JsonPropertyName("auto_reload_preview_on_save")]
    public bool AutoReloadPreviewOnSave { get; init; } = true;

    [JsonPropertyName("display_scaling_mode")]
    public string DisplayScalingMode { get; init; } = "auto";

    [JsonPropertyName("output_sync_mode")]
    public string OutputSyncMode { get; init; } = "frame";

    [JsonPropertyName("silent_snapshot")]
    public bool SilentSnapshot { get; init; }

    [JsonPropertyName("snapshot_template")]
    public string SnapshotTemplate { get; init; } = SnapshotPathHelper.DefaultTemplate;

    [JsonPropertyName("chroma_kernel")]
    public string ChromaKernel { get; init; } = "bicubic";

    [JsonPropertyName("dither_mode")]
    public string DitherMode { get; init; } = "ordered";

    [JsonPropertyName("default_target_peak_nits")]
    public float DefaultTargetPeakNits { get; init; } = 203.0f;

    [JsonPropertyName("cache_budget_mb")]
    public int CacheBudgetMb { get; init; } = 1024;

    [JsonPropertyName("vs_script_lib_path")]
    public string VsScriptLibPath { get; init; } = string.Empty;

    [JsonPropertyName("python_executable_path")]
    public string PythonExecutablePath { get; init; } = string.Empty;

    [JsonPropertyName("show_send_to_fe")]
    public bool ShowSendToFe { get; init; }

    [JsonPropertyName("fe_pipe_name")]
    public string FePipeName { get; init; } = FeBridgeClient.DefaultPipeName;

    [JsonPropertyName("comparison_name_template")]
    public string ComparisonNameTemplate { get; init; } = ComparisonNamingRule.DefaultTemplate;

    [JsonPropertyName("comparison_name_pattern")]
    public string ComparisonNamePattern { get; init; } = string.Empty;

    [JsonPropertyName("comparison_name_params")]
    public string ComparisonNameParams { get; init; } = string.Empty;

    [JsonPropertyName("recent_files")]
    public IReadOnlyList<string> RecentFiles { get; init; } = [];

    [JsonPropertyName("editor_width")]
    public double? EditorWidth { get; init; }

    [JsonPropertyName("editor_height")]
    public double? EditorHeight { get; init; }

    [JsonPropertyName("editor_x")]
    public int? EditorX { get; init; }

    [JsonPropertyName("editor_y")]
    public int? EditorY { get; init; }

    [JsonPropertyName("preview_width")]
    public double? PreviewWidth { get; init; }

    [JsonPropertyName("preview_height")]
    public double? PreviewHeight { get; init; }

    [JsonPropertyName("preview_x")]
    public int? PreviewX { get; init; }

    [JsonPropertyName("preview_y")]
    public int? PreviewY { get; init; }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

public static class AppSettingsStore
{
    private static readonly Lock SaveSync = new();

    internal static string GetConfigDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }
        return Path.Combine(baseDir, "VSScope");
    }

    public static string GetDefaultPath() => Path.Combine(GetConfigDirectory(), "settings.json");

    internal static void WriteAllTextAtomic(string targetPath, string contents)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tmp = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, contents);
            File.Move(tmp, targetPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    public static AppSettings Load(string? path = null)
    {
        var file = path ?? GetDefaultPath();
        lock (SaveSync)
        {
            try
            {
                if (!File.Exists(file)) return new AppSettings();
                var json = File.ReadAllText(file);
                return Normalize(JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings) ?? new AppSettings());
            }
            catch
            {
                return new AppSettings();
            }
        }
    }

    public static void Save(AppSettings settings, string? path = null)
    {
        var file = path ?? GetDefaultPath();
        var json = JsonSerializer.Serialize(Normalize(settings), SettingsJsonContext.Default.AppSettings);
        lock (SaveSync)
        {
            WriteAllTextAtomic(file, json);
        }
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static AppSettings Normalize(AppSettings s) => s with
    {
        Theme = s.Theme is "dark" or "light" or "system" ? s.Theme : "system",
        Language = s.Language is "zh" or "en" or "system" ? s.Language : "system",
        EditorFontSize = double.IsFinite(s.EditorFontSize) ? Math.Clamp(s.EditorFontSize, 10.0, 24.0) : 13.0,
        DisplayScalingMode = s.DisplayScalingMode is "auto" or "nearest" or "bilinear" ? s.DisplayScalingMode : "auto",
        OutputSyncMode = s.OutputSyncMode is "frame" or "time" or "independent" ? s.OutputSyncMode : "frame",
        SnapshotTemplate = string.IsNullOrWhiteSpace(s.SnapshotTemplate) ? SnapshotPathHelper.DefaultTemplate : s.SnapshotTemplate.Trim(),
        ChromaKernel = s.ChromaKernel is "point" or "bilinear" or "bicubic" or "spline36" ? s.ChromaKernel : "bicubic",
        DitherMode = s.DitherMode is "ordered" or "none" ? s.DitherMode : "ordered",
        DefaultTargetPeakNits = float.IsFinite(s.DefaultTargetPeakNits) ? Math.Clamp(s.DefaultTargetPeakNits, 50.0f, 1000.0f) : 203.0f,
        CacheBudgetMb = Math.Clamp(s.CacheBudgetMb, 128, 8192),
        VsScriptLibPath = s.VsScriptLibPath?.Trim() ?? string.Empty,
        PythonExecutablePath = s.PythonExecutablePath?.Trim() ?? string.Empty,
        FePipeName = string.IsNullOrWhiteSpace(s.FePipeName) ? FeBridgeClient.DefaultPipeName : s.FePipeName.Trim(),
        ComparisonNameTemplate = string.IsNullOrWhiteSpace(s.ComparisonNameTemplate) ? ComparisonNamingRule.DefaultTemplate : s.ComparisonNameTemplate.Trim(),
        RecentFiles = (s.RecentFiles ?? []).Where(static p => !string.IsNullOrWhiteSpace(p)).Distinct(PathComparer).Take(10).ToArray()
    };

    public static AppSettings AddRecentFile(AppSettings s, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return s;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var updated = new List<string>(10) { path };
        foreach (var existing in s.RecentFiles ?? [])
        {
            if (!string.Equals(existing, path, cmp) && updated.Count < 10)
            {
                updated.Add(existing);
            }
        }
        return Normalize(s with { RecentFiles = updated });
    }
}
