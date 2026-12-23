using System.Text.Json;
using System.Text.Json.Serialization;

namespace VSScope.Core;

public sealed record PersistedBasketItem(
    [property: JsonPropertyName("frame")] uint FrameNumber,
    [property: JsonPropertyName("timecode")] string Timecode,
    [property: JsonPropertyName("tag")] string? Tag = null);

public sealed record PersistedSceneRange(
    [property: JsonPropertyName("start")] uint StartFrame,
    [property: JsonPropertyName("end")] uint EndFrame);

public sealed record PersistedChapter(
    [property: JsonPropertyName("frame")] uint FrameNumber,
    [property: JsonPropertyName("name")] string Name);

public sealed record ScriptSessionState(
    [property: JsonPropertyName("script_path")] string ScriptPath,
    [property: JsonPropertyName("last_frame")] uint LastFrame = 0,
    [property: JsonPropertyName("active_output")] int ActiveOutputIndex = 0,
    [property: JsonPropertyName("crop")] CropRect? Crop = null,
    [property: JsonPropertyName("bookmarks")] IReadOnlyList<PersistedBasketItem>? Bookmarks = null,
    [property: JsonPropertyName("scenes")] IReadOnlyList<PersistedSceneRange>? Scenes = null,
    [property: JsonPropertyName("chapters")] IReadOnlyList<PersistedChapter>? Chapters = null,
    [property: JsonPropertyName("updated_utc")] long UpdatedUtcTicks = 0);

public sealed record ScriptSessionsDocument(
    [property: JsonPropertyName("entries")] IReadOnlyList<ScriptSessionState> Entries);

[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ScriptSessionsDocument))]
internal sealed partial class ScriptSessionsJsonContext : JsonSerializerContext;

public static class ScriptSessionStore
{
    private const int MaxEntries = 100;

    public static string GetDefaultPath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }
        return Path.Combine(baseDir, "VSScope", "sessions.json");
    }

    public static string NormalizeKey(string scriptPath)
    {
        try
        {
            return Path.GetFullPath(scriptPath.Trim());
        }
        catch
        {
            return scriptPath.Trim();
        }
    }

    public static ScriptSessionState? Load(string scriptPath, string? storePath = null)
    {
        if (string.IsNullOrWhiteSpace(scriptPath)) return null;
        var key = NormalizeKey(scriptPath);
        var entries = ReadAll(storePath ?? GetDefaultPath());
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return entries.FirstOrDefault(e => string.Equals(e.ScriptPath, key, cmp));
    }

    public static void Save(ScriptSessionState state, string? storePath = null)
    {
        if (string.IsNullOrWhiteSpace(state.ScriptPath)) return;
        var path = storePath ?? GetDefaultPath();
        var key = NormalizeKey(state.ScriptPath);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var entries = ReadAll(path)
            .Where(e => !string.Equals(e.ScriptPath, key, cmp))
            .ToList();

        var normalized = state with
        {
            ScriptPath = key,
            Crop = state.Crop is { IsEmpty: false } c ? c : null,
            Bookmarks = state.Bookmarks is { Count: > 0 } b ? b : null,
            Scenes = state.Scenes is { Count: > 0 } s ? s : null,
            Chapters = state.Chapters is { Count: > 0 } ch ? ch : null,
            UpdatedUtcTicks = DateTime.UtcNow.Ticks
        };

        entries.Insert(0, normalized);
        if (entries.Count > MaxEntries)
        {
            entries.RemoveRange(MaxEntries, entries.Count - MaxEntries);
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(new ScriptSessionsDocument(entries), ScriptSessionsJsonContext.Default.ScriptSessionsDocument);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    private static List<ScriptSessionState> ReadAll(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            var json = File.ReadAllText(path);
            var doc = JsonSerializer.Deserialize(json, ScriptSessionsJsonContext.Default.ScriptSessionsDocument);
            return doc?.Entries?.Where(static e => !string.IsNullOrWhiteSpace(e.ScriptPath)).ToList() ?? [];
        }
        catch
        {
            return [];
        }
    }
}
