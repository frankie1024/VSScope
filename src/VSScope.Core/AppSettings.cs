using System.Text.Json;
using System.Text.Json.Serialization;

namespace VSScope.Core;

public sealed record AppSettings
{
    [JsonPropertyName("theme")]
    public string Theme { get; init; } = "system";

    [JsonPropertyName("editor_font_size")]
    public double EditorFontSize { get; init; } = 13.0;

    [JsonPropertyName("show_line_numbers")]
    public bool ShowLineNumbers { get; init; } = true;

    [JsonPropertyName("auto_diagnostics")]
    public bool AutoDiagnostics { get; init; } = true;

    [JsonPropertyName("auto_reload_preview_on_save")]
    public bool AutoReloadPreviewOnSave { get; init; } = true;

    [JsonPropertyName("chroma_kernel")]
    public string ChromaKernel { get; init; } = "bicubic";

    [JsonPropertyName("dither_mode")]
    public string DitherMode { get; init; } = "ordered";

    [JsonPropertyName("default_target_peak_nits")]
    public float DefaultTargetPeakNits { get; init; } = 203.0f;

    [JsonPropertyName("cache_budget_mb")]
    public int CacheBudgetMb { get; init; } = 1024;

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
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

public static class AppSettingsStore
{
    public static string GetDefaultPath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }
        return Path.Combine(baseDir, "VSScope", "settings.json");
    }

    public static AppSettings Load(string? path = null)
    {
        var file = path ?? GetDefaultPath();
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

    public static void Save(AppSettings settings, string? path = null)
    {
        var file = path ?? GetDefaultPath();
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(Normalize(settings), SettingsJsonContext.Default.AppSettings);
        File.WriteAllText(file, json);
    }

    public static AppSettings Normalize(AppSettings s) => s with
    {
        Theme = s.Theme is "dark" or "light" or "system" ? s.Theme : "system",
        EditorFontSize = Math.Clamp(s.EditorFontSize, 10.0, 24.0),
        ChromaKernel = s.ChromaKernel is "point" or "bilinear" or "bicubic" or "spline36" ? s.ChromaKernel : "bicubic",
        DitherMode = s.DitherMode is "ordered" or "none" ? s.DitherMode : "ordered",
        DefaultTargetPeakNits = Math.Clamp(s.DefaultTargetPeakNits, 50.0f, 1000.0f),
        CacheBudgetMb = Math.Clamp(s.CacheBudgetMb, 128, 8192),
        FePipeName = string.IsNullOrWhiteSpace(s.FePipeName) ? FeBridgeClient.DefaultPipeName : s.FePipeName.Trim(),
        ComparisonNameTemplate = string.IsNullOrWhiteSpace(s.ComparisonNameTemplate) ? ComparisonNamingRule.DefaultTemplate : s.ComparisonNameTemplate.Trim()
    };
}
