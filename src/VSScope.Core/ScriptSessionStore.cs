using System.Text.Json;
using System.Text.Json.Serialization;

namespace VSScope.Core;

public sealed record PersistedBasketItem(
    [property: JsonPropertyName("frame")] uint FrameNumber,
    [property: JsonPropertyName("timecode")] string Timecode,
    [property: JsonPropertyName("tag")] string? Tag = null);

public sealed record PersistedSceneRange(
    [property: JsonPropertyName("start")] uint StartFrame,
    [property: JsonPropertyName("end")] uint EndFrame,
    [property: JsonPropertyName("name")] string? Name = null);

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
    private const int MaxEntries = 300;
    private static readonly Lock SaveSync = new();

    public static string GetDefaultPath() => Path.Combine(AppSettingsStore.GetConfigDirectory(), "sessions.json");

    public static string NormalizeKey(string scriptPath)
    {
        var trimmed = scriptPath.Trim();
        if (trimmed.StartsWith("tab:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }
        if (trimmed.StartsWith("media:", StringComparison.OrdinalIgnoreCase))
        {
            var inner = trimmed["media:".Length..].Trim();
            try { return "media:" + Path.GetFullPath(inner); }
            catch { return "media:" + inner; }
        }
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }

    /// <summary>
    /// Migrates saved bookmarks, crop, scenes, and chapters when an unsaved draft tab is saved to a disk `.vpy` path.
    /// </summary>
    public static void MigrateKey(string oldKey, string newKey, string? storePath = null)
    {
        if (string.IsNullOrWhiteSpace(oldKey) || string.IsNullOrWhiteSpace(newKey)) return;
        var normOld = NormalizeKey(oldKey);
        var normNew = NormalizeKey(newKey);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(normOld, normNew, cmp)) return;

        var path = storePath ?? GetDefaultPath();
        lock (SaveSync)
        {
            var entries = ReadAll(path);
            var oldIdx = entries.FindIndex(e => string.Equals(e.ScriptPath, normOld, cmp));
            if (oldIdx < 0) return;

            var oldEntry = entries[oldIdx];
            entries.RemoveAt(oldIdx);

            var existingNewIdx = entries.FindIndex(e => string.Equals(e.ScriptPath, normNew, cmp));
            var migrated = oldEntry with { ScriptPath = normNew, UpdatedUtcTicks = DateTime.UtcNow.Ticks };
            if (existingNewIdx >= 0)
            {
                var existing = entries[existingNewIdx];
                entries.RemoveAt(existingNewIdx);
                // Merge bookmarks so neither existing nor newly collected frames are lost
                var mergedBookmarks = (existing.Bookmarks ?? [])
                    .Concat(oldEntry.Bookmarks ?? [])
                    .GroupBy(static b => b.FrameNumber)
                    .Select(static g => g.Last())
                    .OrderBy(static b => b.FrameNumber)
                    .ToArray();
                migrated = migrated with
                {
                    Bookmarks = mergedBookmarks.Length > 0 ? mergedBookmarks : null,
                    Crop = migrated.Crop ?? existing.Crop,
                    Scenes = migrated.Scenes is { Count: > 0 } ? migrated.Scenes : existing.Scenes,
                    Chapters = migrated.Chapters is { Count: > 0 } ? migrated.Chapters : existing.Chapters
                };
            }

            entries.Insert(0, migrated);
            if (entries.Count > MaxEntries) entries.RemoveRange(MaxEntries, entries.Count - MaxEntries);
            var json = JsonSerializer.Serialize(new ScriptSessionsDocument(entries), ScriptSessionsJsonContext.Default.ScriptSessionsDocument);
            AppSettingsStore.WriteAllTextAtomic(path, json);
        }
    }

    public static ScriptSessionState? Load(string scriptPath, string? storePath = null)
    {
        if (string.IsNullOrWhiteSpace(scriptPath)) return null;
        var key = NormalizeKey(scriptPath);
        var path = storePath ?? GetDefaultPath();
        List<ScriptSessionState> entries;
        lock (SaveSync)
        {
            entries = ReadAll(path);
        }
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return entries.FirstOrDefault(e => string.Equals(e.ScriptPath, key, cmp));
    }

    public static void RemoveKey(string scriptPath, string? storePath = null)
    {
        if (string.IsNullOrWhiteSpace(scriptPath)) return;
        var key = NormalizeKey(scriptPath);
        var path = storePath ?? GetDefaultPath();
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        lock (SaveSync)
        {
            var entries = ReadAll(path);
            var removed = entries.RemoveAll(e => string.Equals(e.ScriptPath, key, cmp));
            if (removed > 0)
            {
                var json = JsonSerializer.Serialize(new ScriptSessionsDocument(entries), ScriptSessionsJsonContext.Default.ScriptSessionsDocument);
                AppSettingsStore.WriteAllTextAtomic(path, json);
            }
        }
    }

    public static void Save(ScriptSessionState state, string? storePath = null)
    {
        if (string.IsNullOrWhiteSpace(state.ScriptPath)) return;
        var path = storePath ?? GetDefaultPath();
        var key = NormalizeKey(state.ScriptPath);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var normalized = state with
        {
            ScriptPath = key,
            Crop = state.Crop is { IsEmpty: false } c ? c : null,
            Bookmarks = state.Bookmarks is { Count: > 0 } b ? b : null,
            Scenes = state.Scenes is { Count: > 0 } s ? s : null,
            Chapters = state.Chapters is { Count: > 0 } ch ? ch : null,
            UpdatedUtcTicks = DateTime.UtcNow.Ticks
        };

        lock (SaveSync)
        {
            var entries = ReadAll(path)
                .Where(e => !string.Equals(e.ScriptPath, key, cmp))
                .ToList();

            entries.Insert(0, normalized);
            if (entries.Count > MaxEntries)
            {
                entries.RemoveRange(MaxEntries, entries.Count - MaxEntries);
            }

            var json = JsonSerializer.Serialize(new ScriptSessionsDocument(entries), ScriptSessionsJsonContext.Default.ScriptSessionsDocument);
            AppSettingsStore.WriteAllTextAtomic(path, json);
        }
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
