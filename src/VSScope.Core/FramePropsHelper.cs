using System.Globalization;

namespace VSScope.Core;

public enum FramePropCategory
{
    ColorHdr = 0,
    FrameTiming = 1,
    InterlacingScene = 2,
    QualityMetrics = 3,
    Other = 4
}

public sealed record FramePropDisplayItem(
    bool IsHeader,
    FramePropCategory Category,
    string Text,
    string CopyText,
    bool IsAlert = false);

public static class FramePropsHelper
{
    /// <summary>
    /// Formats a raw VapourSynth frame property value with human-readable semantic annotations
    /// (following ITU-T H.273 and VapourSynth API 4 conventions).
    /// </summary>
    public static string FormatValue(string key, string rawValue, bool isChinese = false)
    {
        if (string.IsNullOrWhiteSpace(rawValue)) return rawValue;
        var trimmed = rawValue.Trim();

        switch (key)
        {
            case "_Matrix":
                if (TryParseInt(trimmed, out var m) && MatrixName(m, isChinese) is { } mn) return $"{trimmed} ({mn})";
                break;
            case "_Transfer":
                if (TryParseInt(trimmed, out var t) && TransferName(t, isChinese) is { } tn) return $"{trimmed} ({tn})";
                break;
            case "_Primaries":
                if (TryParseInt(trimmed, out var p) && PrimariesName(p, isChinese) is { } pn) return $"{trimmed} ({pn})";
                break;
            case "_Range":
                if (TryParseInt(trimmed, out var r))
                {
                    return r switch
                    {
                        0 => isChinese ? $"{trimmed} (有限范围 / TV)" : $"{trimmed} (Limited / TV)",
                        1 => isChinese ? $"{trimmed} (全范围 / PC)" : $"{trimmed} (Full / PC)",
                        _ => trimmed
                    };
                }
                break;
            case "_ColorRange":
                // Legacy VapourSynth _ColorRange uses inverted values (0 = Full, 1 = Limited).
                if (TryParseInt(trimmed, out var cr))
                {
                    return cr switch
                    {
                        0 => isChinese ? $"{trimmed} (全范围 / PC, Legacy)" : $"{trimmed} (Full / PC, legacy)",
                        1 => isChinese ? $"{trimmed} (有限范围 / TV, Legacy)" : $"{trimmed} (Limited / TV, legacy)",
                        _ => trimmed
                    };
                }
                break;
            case "_ChromaLocation":
                if (TryParseInt(trimmed, out var cl) && ChromaLocationName(cl) is { } cln) return $"{trimmed} ({cln})";
                break;
            case "_FieldBased":
                if (TryParseInt(trimmed, out var fb))
                {
                    return fb switch
                    {
                        0 => isChinese ? $"{trimmed} (逐行)" : $"{trimmed} (Progressive)",
                        1 => isChinese ? $"{trimmed} (底场优先 / BFF)" : $"{trimmed} (Bottom Field First / BFF)",
                        2 => isChinese ? $"{trimmed} (顶场优先 / TFF)" : $"{trimmed} (Top Field First / TFF)",
                        _ => trimmed
                    };
                }
                break;
            case "_Field":
                if (TryParseInt(trimmed, out var f))
                {
                    return f switch
                    {
                        0 => isChinese ? $"{trimmed} (底场)" : $"{trimmed} (Bottom)",
                        1 => isChinese ? $"{trimmed} (顶场)" : $"{trimmed} (Top)",
                        _ => trimmed
                    };
                }
                break;
            case "_PictType":
                return trimmed.ToUpperInvariant() switch
                {
                    "I" => "I (Intra)",
                    "P" => "P (Predicted)",
                    "B" => "B (Bidirectional)",
                    "S" => "S (GMC)",
                    "SI" => "SI (Switching Intra)",
                    "SP" => "SP (Switching Predicted)",
                    _ => trimmed
                };
            case "_Combed":
                if (TryParseInt(trimmed, out var combed))
                {
                    return combed != 0
                        ? (isChinese ? $"{trimmed} (存在拉丝)" : $"{trimmed} (Combed)")
                        : (isChinese ? $"{trimmed} (否)" : $"{trimmed} (No)");
                }
                break;
            case "_SceneChangePrev":
            case "_SceneChangeNext":
                if (TryParseInt(trimmed, out var sc))
                {
                    return sc != 0
                        ? (isChinese ? $"{trimmed} (场景切换)" : $"{trimmed} (Scene Cut)")
                        : (isChinese ? $"{trimmed} (否)" : $"{trimmed} (No)");
                }
                break;
            case "ContentLightLevelMax":
            case "ContentLightLevelAverage":
            case "MasteringDisplayMaxLuminance":
            case "MasteringDisplayMinLuminance":
                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var nits) && double.IsFinite(nits))
                {
                    return $"{trimmed} nits";
                }
                break;
            case "_AbsoluteTime":
                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var sec)
                    && double.IsFinite(sec)
                    && sec >= 0
                    && sec <= 360_000_000.0)
                {
                    var ts = TimeSpan.FromSeconds(sec);
                    return $"{trimmed} ({(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000})";
                }
                break;
        }

        return trimmed;
    }

    public static FramePropCategory Categorize(string key)
    {
        if (key is "_Matrix" or "_Transfer" or "_Primaries" or "_ColorRange" or "_Range"
            or "_ChromaLocation" or "_Alpha" or "_HDR"
            || key.StartsWith("MasteringDisplay", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("ContentLightLevel", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("DolbyVision", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("_HDR", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("HDR", StringComparison.OrdinalIgnoreCase))
        {
            return FramePropCategory.ColorHdr;
        }

        if (key is "_PictType" or "_DurationNum" or "_DurationDen" or "_AbsoluteTime"
            or "_SARNum" or "_SARDen" or "_FrameNumber" or "_OriginalFrameNumber"
            or "_GOPPosition" or "_GOPClosed"
            || key.StartsWith("_Duration", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("_SAR", StringComparison.OrdinalIgnoreCase))
        {
            return FramePropCategory.FrameTiming;
        }

        if (key is "_FieldBased" or "_Field" or "_Combed" or "_SceneChangePrev" or "_SceneChangeNext" or "_TFF"
            || key.StartsWith("VFM", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("VDecimate", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("TIVTC", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Wobbly", StringComparison.OrdinalIgnoreCase)
            || key.Contains("SceneChange", StringComparison.OrdinalIgnoreCase))
        {
            return FramePropCategory.InterlacingScene;
        }

        if (key.StartsWith("PlaneStats", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("PSNR", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("SSIM", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("VMAF", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("CAMBI", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("XPSNR", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Butteraugli", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("MS_SSIM", StringComparison.OrdinalIgnoreCase))
        {
            return FramePropCategory.QualityMetrics;
        }

        return FramePropCategory.Other;
    }

    public static string GetCategoryTitle(FramePropCategory category, bool isChinese) => category switch
    {
        FramePropCategory.ColorHdr => isChinese ? "色彩与 HDR" : "Color & HDR",
        FramePropCategory.FrameTiming => isChinese ? "帧信息与时间" : "Frame & Timing",
        FramePropCategory.InterlacingScene => isChinese ? "交错与场景切换" : "Interlacing & Scene",
        FramePropCategory.QualityMetrics => isChinese ? "画质与统计" : "Quality & Stats",
        _ => isChinese ? "其他属性" : "Other"
    };

    public static bool IsAlertProperty(string key, string rawValue)
    {
        if (key is "_Combed" or "_SceneChangePrev" or "_SceneChangeNext")
        {
            return TryParseInt(rawValue.Trim(), out var v) && v != 0;
        }
        return false;
    }

    /// <summary>
    /// Flat semantic lines (preserved for clipboard export and unit-test compatibility).
    /// </summary>
    public static IReadOnlyList<string> BuildDisplayLines(
        IReadOnlyList<FramePropertyEntry> propsB,
        IReadOnlyList<FramePropertyEntry>? propsA,
        bool onlyDiffs,
        string? searchQuery,
        bool isChinese = false)
    {
        var items = BuildGroupedItems(propsB, propsA, onlyDiffs, searchQuery, isChinese: isChinese, includeHeaders: false);
        return items.Select(static i => i.CopyText).ToArray();
    }

    /// <summary>
    /// Grouped semantic display items with optional section headers and alert tagging for UI rendering.
    /// </summary>
    public static IReadOnlyList<FramePropDisplayItem> BuildGroupedItems(
        IReadOnlyList<FramePropertyEntry> propsB,
        IReadOnlyList<FramePropertyEntry>? propsA,
        bool onlyDiffs,
        string? searchQuery,
        bool isChinese = false,
        bool includeHeaders = true)
    {
        var rawEntries = new List<(string Key, FramePropCategory Cat, string Line, bool Alert)>();

        if (onlyDiffs && propsA is not null)
        {
            var mapA = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in propsA) mapA[p.Key] = p.Value;
            var mapB = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in propsB) mapB[p.Key] = p.Value;
            var allKeys = mapA.Keys.Union(mapB.Keys, StringComparer.Ordinal).OrderBy(static k => k, StringComparer.Ordinal);
            foreach (var key in allKeys)
            {
                var hasA = mapA.TryGetValue(key, out var valA);
                var hasB = mapB.TryGetValue(key, out var valB);
                if (hasA && hasB && string.Equals(valA, valB, StringComparison.Ordinal)) continue;
                var missingTag = isChinese ? "<缺失>" : "<missing>";
                var dispA = hasA ? FormatValue(key, valA!, isChinese) : missingTag;
                var dispB = hasB ? FormatValue(key, valB!, isChinese) : missingTag;
                var line = $"{key}: {dispA}  →  {dispB}";
                var alert = (hasA && IsAlertProperty(key, valA!)) || (hasB && IsAlertProperty(key, valB!));
                rawEntries.Add((key, Categorize(key), line, alert));
            }
        }
        else
        {
            foreach (var p in propsB)
            {
                var formatted = FormatValue(p.Key, p.Value, isChinese);
                var line = $"{p.Key} = {formatted}";
                rawEntries.Add((p.Key, Categorize(p.Key), line, IsAlertProperty(p.Key, p.Value)));
            }
        }

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var q = searchQuery.Trim();
            rawEntries = rawEntries
                .Where(e => e.Line.Contains(q, StringComparison.OrdinalIgnoreCase)
                         || GetCategoryTitle(e.Cat, isChinese).Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (rawEntries.Count == 0) return [];

        if (!includeHeaders)
        {
            return rawEntries
                .Select(static e => new FramePropDisplayItem(false, e.Cat, e.Line, e.Line, e.Alert))
                .ToArray();
        }

        var result = new List<FramePropDisplayItem>(rawEntries.Count + 5);
        foreach (var group in rawEntries.GroupBy(static e => e.Cat).OrderBy(static g => (int)g.Key))
        {
            var title = GetCategoryTitle(group.Key, isChinese);
            result.Add(new FramePropDisplayItem(
                IsHeader: true,
                Category: group.Key,
                Text: $"── {title} ({group.Count()}) ──",
                CopyText: $"[{title}]"));
            foreach (var entry in group.OrderBy(static e => e.Key, StringComparer.Ordinal))
            {
                result.Add(new FramePropDisplayItem(
                    IsHeader: false,
                    Category: group.Key,
                    Text: entry.Line,
                    CopyText: entry.Line,
                    IsAlert: entry.Alert));
            }
        }

        return result;
    }

    private static bool TryParseInt(string s, out int value) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static string? MatrixName(int m, bool isChinese) => m switch
    {
        0 => "RGB",
        1 => "BT.709",
        2 => isChinese ? "未指定" : "Unspecified",
        4 => "FCC",
        5 => "BT.470BG",
        6 => "SMPTE 170M / BT.601",
        7 => "SMPTE 240M",
        8 => "YCgCo",
        9 => "BT.2020 NCL",
        10 => "BT.2020 CL",
        11 => "SMPTE 2085",
        12 => "Chroma-derived NCL",
        13 => "Chroma-derived CL",
        14 => "ICtCp",
        _ => null
    };

    private static string? TransferName(int t, bool isChinese) => t switch
    {
        1 => "BT.709",
        2 => isChinese ? "未指定" : "Unspecified",
        4 => "BT.470M",
        5 => "BT.470BG",
        6 => "SMPTE 170M",
        7 => "SMPTE 240M",
        8 => isChinese ? "线性 (Linear)" : "Linear",
        9 => "Log100",
        10 => "Log316",
        11 => "IEC 61966-2-4",
        13 => "sRGB",
        14 => "BT.2020 10-bit",
        15 => "BT.2020 12-bit",
        16 => "PQ / ST 2084",
        17 => "SMPTE ST 428",
        18 => "HLG / ARIB STD-B67",
        _ => null
    };

    private static string? PrimariesName(int p, bool isChinese) => p switch
    {
        1 => "BT.709",
        2 => isChinese ? "未指定" : "Unspecified",
        4 => "BT.470M",
        5 => "BT.470BG",
        6 => "SMPTE 170M",
        7 => "SMPTE 240M",
        8 => isChinese ? "胶片 (Film)" : "Film",
        9 => "BT.2020",
        10 => "SMPTE ST 428 / XYZ",
        11 => "DCI-P3",
        12 => "Display P3",
        22 => "EBU Tech 3213",
        _ => null
    };

    private static string? ChromaLocationName(int loc) => loc switch
    {
        0 => "Left",
        1 => "Center",
        2 => "Top-Left",
        3 => "Top",
        4 => "Bottom-Left",
        5 => "Bottom",
        _ => null
    };
}
