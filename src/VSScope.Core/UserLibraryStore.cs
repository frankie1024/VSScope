using System.Text.Json;
using System.Text.Json.Serialization;

namespace VSScope.Core;

public sealed record UserSnippet(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("output_variable")] string? OutputVariable = null,
    [property: JsonPropertyName("import_line")] string? ImportLine = null,
    [property: JsonPropertyName("is_pinned")] bool IsPinned = false,
    [property: JsonPropertyName("category")] string? Category = null,
    [property: JsonPropertyName("name_zh")] string? NameZh = null,
    [property: JsonPropertyName("required_plugins")] string[]? RequiredPlugins = null);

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

internal sealed record FlowEncodeLegacySnippet(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("outputVariable")] string? OutputVariable = null,
    [property: JsonPropertyName("importLine")] string? ImportLine = null,
    [property: JsonPropertyName("isPinned")] bool IsPinned = false);

internal sealed record FlowEncodeLegacyTemplate(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("isPinned")] bool IsPinned = false);

internal sealed record FlowEncodeLegacyLibraryDocument(
    [property: JsonPropertyName("snippets")] IReadOnlyList<FlowEncodeLegacySnippet>? Snippets,
    [property: JsonPropertyName("scriptTemplates")] IReadOnlyList<FlowEncodeLegacyTemplate>? ScriptTemplates);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(UserLibraryDocument))]
[JsonSerializable(typeof(FlowEncodeLegacyLibraryDocument))]
internal sealed partial class UserLibraryJsonContext : JsonSerializerContext;

public static class UserLibraryStore
{
    public static IReadOnlyList<UserSnippet> BuiltInSnippets { get; } =
    [
        // Source Loaders
        new("builtin-src-lsmas", "L-SMASH (lsmas.LWLibavSource)", "{target} = core.lsmas.LWLibavSource(r\"video.mkv\")", "src", null, false, "Source", "L-SMASH 视频源 (lsmas.LWLibavSource)", ["lsmas"]),
        new("builtin-src-bs", "BestSource (bs.VideoSource)", "{target} = core.bs.VideoSource(r\"video.mkv\")", "src", null, false, "Source", "BestSource 视频源 (bs.VideoSource)", ["bs"]),
        new("builtin-src-ffms2", "FFMS2 (ffms2.Source)", "{target} = core.ffms2.Source(r\"video.mkv\")", "src", null, false, "Source", "FFMS2 视频源 (ffms2.Source)", ["ffms2"]),

        // Bit-Depth, Crop & Resize
        new("builtin-crop", "Crop (std.CropRel)", "{target} = core.std.CropRel({var}, left=0, right=0, top=0, bottom=0)", "cropped", null, false, "Geometry", "相对裁切 (std.CropRel)", ["std"]),
        new("builtin-edgefix", "EdgeFixer (edgefixer.Continuity)", "{target} = core.edgefixer.Continuity({var}, left=2, top=2, right=2, bottom=2)", "fixed", null, false, "Geometry", "脏边修复 (edgefixer.Continuity)", ["edgefixer"]),
        new("builtin-resize-1080", "Resize 1080p (Spline36)", "{target} = core.resize.Spline36({var}, width=1920, height=1080)", "resized", null, false, "Geometry", "缩放到 1080p (Spline36)", ["resize"]),
        new("builtin-resize-720", "Resize 720p (Spline36)", "{target} = core.resize.Spline36({var}, width=1280, height=720)", "resized", null, false, "Geometry", "缩放到 720p (Spline36)", ["resize"]),
        new("builtin-depth-16", "Promote to 16-bit (YUV420P16)", "{target} = core.resize.Point({var}, format=vs.YUV420P16)", "clip16", null, false, "Geometry", "升位深至 16-bit (YUV420P16)", ["resize"]),
        new("builtin-dither-10", "Dither to 10-bit (Error Diffusion)", "{target} = core.resize.Point({var}, format=vs.YUV420P10, dither_type=\"error_diffusion\")", "out10", null, false, "Geometry", "抖动输出 10-bit (Error Diffusion)", ["resize"]),

        // Denoise & Deband (JET / Modern Encoding)
        new("builtin-deband", "Deband (neo_f3kdb)", "{target} = core.neo_f3kdb.Deband({var}, range=15, y=48, cb=32, cr=32, grainy=24, grainc=0, keep_tv_range=True)", "deband", null, false, "Denoise & Deband", "去色带 (neo_f3kdb)", ["neo_f3kdb"]),
        new("builtin-deband-placebo", "Deband (placebo.Deband)", "{target} = core.placebo.Deband({var}, iterations=2, threshold=4.0, radius=16.0, grain=6.0)", "deband", null, false, "Denoise & Deband", "去色带 (placebo.Deband)", ["placebo"]),
        new("builtin-denoise-bm3d", "Denoise (vsdenoise BM3D)", "{target} = BM3D.denoise({var}, sigma=1.2, tr=2)", "denoised", "from vsdenoise import BM3D", false, "Denoise & Deband", "降噪 (vsdenoise BM3D)", null),
        new("builtin-denoise-dft", "Denoise (DFTTest)", "{target} = core.dfttest.DFTTest({var}, sigma=2.0, tbsize=3)", "denoised", null, false, "Denoise & Deband", "频域降噪 (dfttest.DFTTest)", ["dfttest"]),
        new("builtin-denoise-mv", "Denoise (vsdenoise MVTools)", "{target} = MVTools.denoise({var}, thSAD=120, tr=2)", "denoised", "from vsdenoise import MVTools", false, "Denoise & Deband", "运动补偿降噪 (vsdenoise MVTools)", ["mv"]),

        // AA, Mask, Deinterlace & IVTC
        new("builtin-aa-eedi3", "Anti-Aliasing (vsaa Eedi3)", "{target} = Eedi3().aa({var})", "aa", "from vsaa import Eedi3", false, "AA / IVTC / Mask", "反锯齿 (vsaa Eedi3)", null),
        new("builtin-aa-nnedi3", "Anti-Aliasing (vsaa Nnedi3)", "{target} = Nnedi3().aa({var})", "aa", "from vsaa import Nnedi3", false, "AA / IVTC / Mask", "反锯齿 (vsaa Nnedi3)", null),
        new("builtin-mask-prewitt", "Edge Mask (Prewitt + MaskedMerge)", "mask = core.std.Prewitt({var})\n{target} = core.std.MaskedMerge({var}, flt, mask)", "merged", null, false, "AA / IVTC / Mask", "边缘蒙版融合 (Prewitt + MaskedMerge)", ["std"]),
        new("builtin-deint-bwdif", "Deinterlace (bwdif.Bwdif)", "{target} = core.bwdif.Bwdif({var}, field=1)", "deint", null, false, "AA / IVTC / Mask", "反交错 (bwdif.Bwdif)", ["bwdif"]),
        new("builtin-deint-qtgmc", "Deinterlace (havsfunc QTGMC)", "{target} = {alias}.QTGMC({var}, Preset=\"Slow\", TFF=True, FPSDivisor=2)", "deint", "import havsfunc as haf", false, "AA / IVTC / Mask", "高质量反交错 (havsfunc QTGMC)", null),
        new("builtin-ivtc-vivtc", "IVTC (VFM + VDecimate)", "{target} = core.vivtc.VFM({var}, order=1)\n{target} = core.vivtc.VDecimate({target})", "ivtc", null, false, "AA / IVTC / Mask", "反胶片过带 IVTC (vivtc)", ["vivtc"]),

        // Color Props & Utilities
        new("builtin-props-709", "Tag BT.709 SDR Props", "{target} = core.std.SetFrameProps({var}, _Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0)", "tagged", null, false, "Color & Utility", "标记 BT.709 SDR 色彩属性", ["std"]),
        new("builtin-props-hdr10", "Tag BT.2020 HDR10 PQ Props", "{target} = core.std.SetFrameProps({var}, _Matrix=9, _Transfer=16, _Primaries=9, _Range=0, _ChromaLocation=2)", "hdr", null, false, "Color & Utility", "标记 BT.2020 HDR10 PQ 属性", ["std"]),
        new("builtin-scdetect", "Tag Scene Changes (misc.SCDetect)", "{target} = core.misc.SCDetect({var}, threshold=0.1)", "sc", null, false, "Color & Utility", "场景切换标记 (misc.SCDetect)", ["misc"]),
        new("builtin-boxblur", "Light Blur (std.BoxBlur)", "{target} = core.std.BoxBlur({var}, hradius=1, vradius=1, hpasses=1, vpasses=1)", "blurred", null, false, "Color & Utility", "轻度模糊 (std.BoxBlur)", ["std"]),
        new("builtin-select-every", "SelectRangeEvery (Sampling)", "{target} = core.std.SelectRangeEvery({var}, cycle=500, length=25)", "sampled", null, false, "Color & Utility", "周期抽帧 (std.SelectRangeEvery)", ["std"]),
        new("builtin-masked-merge", "MaskedMerge (Clip + Mask)", "{target} = core.std.MaskedMerge({var}, flt, mask)", "merged", null, false, "Color & Utility", "蒙版混合 (std.MaskedMerge)", ["std"])
    ];

    public static IReadOnlyList<string> GetMissingPlugins(UserSnippet snippet, IReadOnlySet<string> loadedNamespaces)
    {
        if (snippet.RequiredPlugins is null || snippet.RequiredPlugins.Length == 0 || loadedNamespaces.Count == 0)
        {
            return [];
        }
        return snippet.RequiredPlugins.Where(ns => !loadedNamespaces.Contains(ns)).ToArray();
    }

    private static readonly Lock SaveSync = new();

    public static string GetDefaultPath() => Path.Combine(AppSettingsStore.GetConfigDirectory(), "user_library.json");

    public static string? GetFlowEncodeLegacyPath()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData)) return null;
        return Path.Combine(localAppData, "FlowEncode", "data", "vapoursynth-user-library.json");
    }

    public static UserLibraryDocument Load(string? filePath = null)
    {
        lock (SaveSync)
        {
            return LoadCore(filePath);
        }
    }

    /// <summary>
    /// Imports snippets and script templates from a FlowEncode camelCase `vapoursynth-user-library.json` file
    /// into VSScope's snake_case `user_library.json` (merging without overwriting existing VSScope items).
    /// </summary>
    public static int TryMigrateFromFlowEncode(string feLibraryPath, string? targetFilePath = null)
    {
        lock (SaveSync)
        {
            var imported = LoadFlowEncodeLegacyFile(feLibraryPath);
            if (imported.Snippets.Count == 0 && imported.ScriptTemplates.Count == 0)
            {
                return 0;
            }

            var targetPath = targetFilePath ?? GetDefaultPath();
            var existing = File.Exists(targetPath) ? LoadExistingNativeFile(targetPath) : UserLibraryDocument.Empty;

            var snippets = existing.Snippets.ToList();
            var seenSnippetIds = new HashSet<string>(snippets.Select(static s => s.Id), StringComparer.Ordinal);
            var seenSnippetNames = new HashSet<string>(snippets.Select(static s => s.Name), StringComparer.OrdinalIgnoreCase);
            var added = 0;
            foreach (var s in imported.Snippets)
            {
                if (seenSnippetIds.Contains(s.Id) || seenSnippetNames.Contains(s.Name)) continue;
                snippets.Add(s);
                seenSnippetIds.Add(s.Id);
                seenSnippetNames.Add(s.Name);
                added++;
            }

            var templates = existing.ScriptTemplates.ToList();
            var seenTplIds = new HashSet<string>(templates.Select(static t => t.Id), StringComparer.Ordinal);
            var seenTplNames = new HashSet<string>(templates.Select(static t => t.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var t in imported.ScriptTemplates)
            {
                if (seenTplIds.Contains(t.Id) || seenTplNames.Contains(t.Name)) continue;
                templates.Add(t);
                seenTplIds.Add(t.Id);
                seenTplNames.Add(t.Name);
                added++;
            }

            if (added > 0 || !File.Exists(targetPath))
            {
                SaveCore(new UserLibraryDocument(SortSnippets(snippets), SortTemplates(templates)), targetPath);
            }
            return added;
        }
    }

    private static UserLibraryDocument LoadCore(string? filePath = null)
    {
        var path = filePath ?? GetDefaultPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            return UserLibraryDocument.Empty;
        }

        if (!File.Exists(path))
        {
            if (filePath is null && GetFlowEncodeLegacyPath() is { } fePath && File.Exists(fePath))
            {
                var migrated = LoadFlowEncodeLegacyFile(fePath);
                if (migrated.Snippets.Count > 0 || migrated.ScriptTemplates.Count > 0)
                {
                    try { SaveCore(migrated, path); } catch { }
                    return migrated;
                }
            }
            return UserLibraryDocument.Empty;
        }

        return LoadExistingNativeFile(path);
    }

    private static UserLibraryDocument LoadExistingNativeFile(string path)
    {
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

    private static UserLibraryDocument LoadFlowEncodeLegacyFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return UserLibraryDocument.Empty;
        }
        try
        {
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize(json, UserLibraryJsonContext.Default.FlowEncodeLegacyLibraryDocument);
            if (parsed is null) return UserLibraryDocument.Empty;

            var snippets = SortSnippets((parsed.Snippets ?? [])
                .Where(static s => !string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.Code))
                .Select(static s => new UserSnippet(
                    Id: string.IsNullOrWhiteSpace(s.Id) ? Guid.NewGuid().ToString("N") : s.Id.Trim(),
                    Name: s.Name!.Trim(),
                    Code: s.Code!.ReplaceLineEndings("\n").Trim('\n'),
                    OutputVariable: SmartScriptEditor.IsValidIdentifier(s.OutputVariable) ? s.OutputVariable!.Trim() : null,
                    ImportLine: string.IsNullOrWhiteSpace(s.ImportLine) ? null : s.ImportLine.Trim(),
                    IsPinned: s.IsPinned)));

            var templates = SortTemplates((parsed.ScriptTemplates ?? [])
                .Where(static t => !string.IsNullOrWhiteSpace(t.Name) && !string.IsNullOrWhiteSpace(t.Content))
                .Select(static t => new UserScriptTemplate(
                    Id: string.IsNullOrWhiteSpace(t.Id) ? Guid.NewGuid().ToString("N") : t.Id.Trim(),
                    Name: t.Name!.Trim(),
                    Content: t.Content!.ReplaceLineEndings("\n"),
                    IsPinned: t.IsPinned)));

            return new UserLibraryDocument(snippets, templates);
        }
        catch
        {
            return UserLibraryDocument.Empty;
        }
    }

    public static void Save(UserLibraryDocument document, string? filePath = null)
    {
        lock (SaveSync)
        {
            SaveCore(document, filePath);
        }
    }

    private static void SaveCore(UserLibraryDocument document, string? filePath = null)
    {
        var path = filePath ?? GetDefaultPath();
        var normalized = new UserLibraryDocument(SortSnippets(document.Snippets), SortTemplates(document.ScriptTemplates));
        var json = JsonSerializer.Serialize(normalized, UserLibraryJsonContext.Default.UserLibraryDocument);
        AppSettingsStore.WriteAllTextAtomic(path, json);
    }

    public static UserLibraryDocument AddOrUpdateSnippet(
        string name,
        string code,
        string? outputVariable = null,
        string? importLine = null,
        string? existingId = null,
        string? filePath = null)
    {
        lock (SaveSync)
        {
            var current = LoadCore(filePath);
            var trimmedName = name.Trim();
            var list = current.Snippets.ToList();
            var idx = !string.IsNullOrWhiteSpace(existingId)
                ? list.FindIndex(s => string.Equals(s.Id, existingId, StringComparison.Ordinal))
                : -1;
            if (idx < 0)
            {
                idx = list.FindIndex(s => string.Equals(s.Name, trimmedName, StringComparison.OrdinalIgnoreCase));
            }

            var existing = idx >= 0 ? list[idx] : null;
            var entry = new UserSnippet(
                existing?.Id ?? Guid.NewGuid().ToString("N"),
                trimmedName,
                code.ReplaceLineEndings("\n").Trim('\n'),
                SmartScriptEditor.IsValidIdentifier(outputVariable) ? outputVariable!.Trim() : null,
                string.IsNullOrWhiteSpace(importLine) ? null : importLine.Trim(),
                existing?.IsPinned ?? false,
                existing?.Category,
                existing?.NameZh,
                existing?.RequiredPlugins);

            if (idx >= 0) list[idx] = entry;
            else list.Add(entry);

            var updated = current with { Snippets = SortSnippets(list) };
            SaveCore(updated, filePath);
            return updated;
        }
    }

    public static UserLibraryDocument ToggleSnippetPin(string id, string? filePath = null)
    {
        lock (SaveSync)
        {
            var current = LoadCore(filePath);
            var updated = current with
            {
                Snippets = SortSnippets(current.Snippets.Select(s => s.Id == id ? s with { IsPinned = !s.IsPinned } : s))
            };
            SaveCore(updated, filePath);
            return updated;
        }
    }

    public static UserLibraryDocument RemoveSnippet(string id, string? filePath = null)
    {
        lock (SaveSync)
        {
            var current = LoadCore(filePath);
            var updated = current with
            {
                Snippets = SortSnippets(current.Snippets.Where(s => s.Id != id))
            };
            SaveCore(updated, filePath);
            return updated;
        }
    }

    public static UserLibraryDocument AddOrUpdateTemplate(
        string name,
        string content,
        string? existingId = null,
        string? filePath = null)
    {
        lock (SaveSync)
        {
            var current = LoadCore(filePath);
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
            SaveCore(updated, filePath);
            return updated;
        }
    }

    public static UserLibraryDocument ToggleTemplatePin(string id, string? filePath = null)
    {
        lock (SaveSync)
        {
            var current = LoadCore(filePath);
            var updated = current with
            {
                ScriptTemplates = SortTemplates(current.ScriptTemplates.Select(t => t.Id == id ? t with { IsPinned = !t.IsPinned } : t))
            };
            SaveCore(updated, filePath);
            return updated;
        }
    }

    public static UserLibraryDocument RemoveTemplate(string id, string? filePath = null)
    {
        lock (SaveSync)
        {
            var current = LoadCore(filePath);
            var updated = current with
            {
                ScriptTemplates = SortTemplates(current.ScriptTemplates.Where(t => t.Id != id))
            };
            SaveCore(updated, filePath);
            return updated;
        }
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
