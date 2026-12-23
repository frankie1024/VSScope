using System.Text.Json;
using System.Text.Json.Serialization;

namespace VSScope.Core;

public sealed record UserSnippet(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("output_variable")] string? OutputVariable = null,
    [property: JsonPropertyName("import_line")] string? ImportLine = null,
    [property: JsonPropertyName("is_pinned")] bool IsPinned = false);

public sealed record UserScriptTemplate(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("is_pinned")] bool IsPinned = false);

public sealed record UserLibraryDocument(
    [property: JsonPropertyName("snippets")] IReadOnlyList<UserSnippet> Snippets,
    [property: JsonPropertyName("script_templates")] IReadOnlyList<UserScriptTemplate> ScriptTemplates)
{
    public static UserLibraryDocument Empty { get; } = new([], []);
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(UserLibraryDocument))]
internal sealed partial class UserLibraryJsonContext : JsonSerializerContext;

public static class UserLibraryStore
{
    public static IReadOnlyList<UserSnippet> BuiltInSnippets { get; } =
    [
        new("builtin-crop", "Crop (std.CropRel)", "{target} = core.std.CropRel({var}, left=0, right=0, top=0, bottom=0)", "cropped"),
        new("builtin-resize-1080", "Resize 1080p (Spline36)", "{target} = core.resize.Spline36({var}, width=1920, height=1080)", "resized"),
        new("builtin-resize-720", "Resize 720p (Spline36)", "{target} = core.resize.Spline36({var}, width=1280, height=720)", "resized"),
        new("builtin-props-709", "Tag BT.709 SDR Props", "{target} = core.std.SetFrameProps({var}, _Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0)", "tagged"),
        new("builtin-props-hdr10", "Tag BT.2020 HDR10 PQ Props", "{target} = core.std.SetFrameProps({var}, _Matrix=9, _Transfer=16, _Primaries=9, _Range=0, _ChromaLocation=2)", "hdr"),
        new("builtin-deband", "Deband (neo_f3kdb)", "{target} = core.neo_f3kdb.Deband({var}, range=15, y=48, cb=32, cr=32, grainy=24, grainc=0, keep_tv_range=True)", "deband"),
        new("builtin-boxblur", "Light Blur (std.BoxBlur)", "{target} = core.std.BoxBlur({var}, hradius=1, vradius=1, hpasses=1, vpasses=1)", "blurred"),
        new("builtin-select-every", "SelectRangeEvery (Sampling)", "{target} = core.std.SelectRangeEvery({var}, cycle=500, length=25)", "sampled"),
        new("builtin-masked-merge", "MaskedMerge (Clip + Mask)", "{target} = core.std.MaskedMerge({var}, flt, mask)", "merged")
    ];

    public static string GetDefaultPath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }
        return Path.Combine(baseDir, "VSScope", "user_library.json");
    }

    public static UserLibraryDocument Load(string? filePath = null)
    {
        var path = filePath ?? GetDefaultPath();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return UserLibraryDocument.Empty;
        }

        try
        {
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize(json, UserLibraryJsonContext.Default.UserLibraryDocument);
            if (parsed is null) return UserLibraryDocument.Empty;

            var snippets = SortSnippets((parsed.Snippets ?? [])
                .Where(static s => !string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.Code))
                .Select(static s => s with
                {
                    Id = string.IsNullOrWhiteSpace(s.Id) ? Guid.NewGuid().ToString("N") : s.Id.Trim(),
                    Name = s.Name.Trim(),
                    Code = s.Code.ReplaceLineEndings("\n").Trim('\n'),
                    OutputVariable = SmartScriptEditor.IsValidIdentifier(s.OutputVariable) ? s.OutputVariable!.Trim() : null,
                    ImportLine = string.IsNullOrWhiteSpace(s.ImportLine) ? null : s.ImportLine.Trim()
                }));

            var templates = SortTemplates((parsed.ScriptTemplates ?? [])
                .Where(static t => !string.IsNullOrWhiteSpace(t.Name) && !string.IsNullOrWhiteSpace(t.Content))
                .Select(static t => t with
                {
                    Id = string.IsNullOrWhiteSpace(t.Id) ? Guid.NewGuid().ToString("N") : t.Id.Trim(),
                    Name = t.Name.Trim(),
                    Content = t.Content.ReplaceLineEndings("\n")
                }));

            return new UserLibraryDocument(snippets, templates);
        }
        catch
        {
            return UserLibraryDocument.Empty;
        }
    }

    public static void Save(UserLibraryDocument document, string? filePath = null)
    {
        var path = filePath ?? GetDefaultPath();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        var normalized = new UserLibraryDocument(SortSnippets(document.Snippets), SortTemplates(document.ScriptTemplates));
        var json = JsonSerializer.Serialize(normalized, UserLibraryJsonContext.Default.UserLibraryDocument);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    public static UserLibraryDocument AddOrUpdateSnippet(
        string name,
        string code,
        string? outputVariable = null,
        string? importLine = null,
        string? existingId = null,
        string? filePath = null)
    {
        var current = Load(filePath);
        var trimmedName = name.Trim();
        var list = current.Snippets.ToList();
        var idx = !string.IsNullOrWhiteSpace(existingId)
            ? list.FindIndex(s => string.Equals(s.Id, existingId, StringComparison.Ordinal))
            : -1;
        if (idx < 0)
        {
            idx = list.FindIndex(s => string.Equals(s.Name, trimmedName, StringComparison.OrdinalIgnoreCase));
        }

        var entry = new UserSnippet(
            idx >= 0 ? list[idx].Id : Guid.NewGuid().ToString("N"),
            trimmedName,
            code.ReplaceLineEndings("\n").Trim('\n'),
            SmartScriptEditor.IsValidIdentifier(outputVariable) ? outputVariable!.Trim() : null,
            string.IsNullOrWhiteSpace(importLine) ? null : importLine.Trim(),
            idx >= 0 && list[idx].IsPinned);

        if (idx >= 0) list[idx] = entry;
        else list.Add(entry);

        var updated = current with { Snippets = SortSnippets(list) };
        Save(updated, filePath);
        return updated;
    }

    public static UserLibraryDocument ToggleSnippetPin(string id, string? filePath = null)
    {
        var current = Load(filePath);
        var updated = current with
        {
            Snippets = SortSnippets(current.Snippets.Select(s => s.Id == id ? s with { IsPinned = !s.IsPinned } : s))
        };
        Save(updated, filePath);
        return updated;
    }

    public static UserLibraryDocument RemoveSnippet(string id, string? filePath = null)
    {
        var current = Load(filePath);
        var updated = current with
        {
            Snippets = SortSnippets(current.Snippets.Where(s => s.Id != id))
        };
        Save(updated, filePath);
        return updated;
    }

    public static UserLibraryDocument AddOrUpdateTemplate(
        string name,
        string content,
        string? existingId = null,
        string? filePath = null)
    {
        var current = Load(filePath);
        var trimmedName = name.Trim();
        var list = current.ScriptTemplates.ToList();
        var idx = !string.IsNullOrWhiteSpace(existingId)
            ? list.FindIndex(t => string.Equals(t.Id, existingId, StringComparison.Ordinal))
            : -1;
        if (idx < 0)
        {
            idx = list.FindIndex(t => string.Equals(t.Name, trimmedName, StringComparison.OrdinalIgnoreCase));
        }

        var entry = new UserScriptTemplate(
            idx >= 0 ? list[idx].Id : Guid.NewGuid().ToString("N"),
            trimmedName,
            content.ReplaceLineEndings("\n"),
            idx >= 0 && list[idx].IsPinned);

        if (idx >= 0) list[idx] = entry;
        else list.Add(entry);

        var updated = current with { ScriptTemplates = SortTemplates(list) };
        Save(updated, filePath);
        return updated;
    }

    public static UserLibraryDocument ToggleTemplatePin(string id, string? filePath = null)
    {
        var current = Load(filePath);
        var updated = current with
        {
            ScriptTemplates = SortTemplates(current.ScriptTemplates.Select(t => t.Id == id ? t with { IsPinned = !t.IsPinned } : t))
        };
        Save(updated, filePath);
        return updated;
    }

    public static UserLibraryDocument RemoveTemplate(string id, string? filePath = null)
    {
        var current = Load(filePath);
        var updated = current with
        {
            ScriptTemplates = SortTemplates(current.ScriptTemplates.Where(t => t.Id != id))
        };
        Save(updated, filePath);
        return updated;
    }

    public static SmartScriptEditResult ApplySnippet(string script, UserSnippet snippet, int? insertAtLineNumber = null) =>
        SmartScriptEditor.ApplyFilterTemplate(
            script,
            outputIndex: 0,
            templateCode: snippet.Code,
            importLine: snippet.ImportLine,
            derivedVar: snippet.OutputVariable,
            insertAtLineNumber: insertAtLineNumber);

    private static IReadOnlyList<UserSnippet> SortSnippets(IEnumerable<UserSnippet> items) =>
        [.. items.OrderByDescending(static s => s.IsPinned).ThenBy(static s => s.Name, StringComparer.OrdinalIgnoreCase)];

    private static IReadOnlyList<UserScriptTemplate> SortTemplates(IEnumerable<UserScriptTemplate> items) =>
        [.. items.OrderByDescending(static t => t.IsPinned).ThenBy(static t => t.Name, StringComparer.OrdinalIgnoreCase)];
}
