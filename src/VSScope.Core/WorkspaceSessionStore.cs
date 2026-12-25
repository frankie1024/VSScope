using System.Text.Json;
using System.Text.Json.Serialization;

namespace VSScope.Core;

public sealed record PersistedWorkspaceTab(
    Guid Id,
    string Title,
    string? FilePath,
    string Content,
    string SavedContent,
    bool IsPinned,
    int ActiveOutputIndex,
    uint CurrentFrame,
    int CaretLine = 1,
    int CaretColumn = 1);

public sealed record WorkspaceSessionState(
    IReadOnlyList<PersistedWorkspaceTab> Tabs,
    Guid ActiveTabId,
    bool IsSplitMode,
    Guid? LeftTabId,
    Guid? RightTabId,
    string ActivePane = "left");

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(WorkspaceSessionState))]
internal sealed partial class WorkspaceSessionJsonContext : JsonSerializerContext;

public static class WorkspaceSessionStore
{
    private static readonly Lock Sync = new();

    public static string GetDefaultPath() =>
        Path.Combine(AppSettingsStore.GetConfigDirectory(), "workspace_session.json");

    public static WorkspaceSessionState? Load(string? filePath = null)
    {
        var path = filePath ?? GetDefaultPath();
        lock (Sync)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var json = File.ReadAllText(path);
                var parsed = JsonSerializer.Deserialize(json, WorkspaceSessionJsonContext.Default.WorkspaceSessionState);
                return parsed is { Tabs.Count: > 0 } ? parsed : null;
            }
            catch
            {
                return null;
            }
        }
    }

    public static void Save(WorkspaceSessionState state, string? filePath = null)
    {
        var path = filePath ?? GetDefaultPath();
        var json = JsonSerializer.Serialize(state, WorkspaceSessionJsonContext.Default.WorkspaceSessionState);
        lock (Sync)
        {
            AppSettingsStore.WriteAllTextAtomic(path, json);
        }
    }
}
