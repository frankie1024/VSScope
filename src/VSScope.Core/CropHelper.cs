using System.Text.Json.Serialization;

namespace VSScope.Core;

public sealed record CropRect(
    [property: JsonPropertyName("left")] uint Left,
    [property: JsonPropertyName("right")] uint Right,
    [property: JsonPropertyName("top")] uint Top,
    [property: JsonPropertyName("bottom")] uint Bottom)
{
    public bool IsEmpty => Left == 0 && Right == 0 && Top == 0 && Bottom == 0;
}

public sealed record CropValidationResult(
    bool IsValid,
    bool ParityAligned,
    uint ModX,
    uint ModY,
    uint ResultWidth,
    uint ResultHeight,
    string? Warning)
{
    public string? FormatWarning(bool isChinese)
    {
        if (!IsValid) return isChinese ? "裁切范围超出画面尺寸。" : "Crop exceeds frame bounds.";
        if (!ParityAligned)
        {
            return isChinese
                ? $"当前色度采样要求水平 mod{ModX}、垂直 mod{ModY} 对齐。"
                : $"Requires mod{ModX} horizontal / mod{ModY} vertical for current chroma subsampling.";
        }
        return null;
    }
}

public static class CropHelper
{
    public static CropValidationResult Validate(
        CropRect crop,
        uint frameWidth,
        uint frameHeight,
        uint subsamplingW,
        uint subsamplingH)
    {
        var modX = 1u << (int)Math.Min(subsamplingW, 3);
        var modY = 1u << (int)Math.Min(subsamplingH, 3);

        if (frameWidth == 0 || frameHeight == 0)
        {
            return crop.IsEmpty
                ? new CropValidationResult(true, true, modX, modY, 0, 0, null)
                : new CropValidationResult(false, false, modX, modY, 0, 0, "Crop exceeds frame bounds.");
        }

        if ((ulong)crop.Left + crop.Right >= frameWidth || (ulong)crop.Top + crop.Bottom >= frameHeight)
        {
            return new CropValidationResult(false, false, modX, modY, 0, 0, "Crop exceeds frame bounds.");
        }

        var resW = frameWidth - crop.Left - crop.Right;
        var resH = frameHeight - crop.Top - crop.Bottom;
        var parityOk = (crop.Left % modX == 0)
                       && (crop.Right % modX == 0)
                       && (crop.Top % modY == 0)
                       && (crop.Bottom % modY == 0);

        var warning = parityOk
            ? null
            : $"Requires mod{modX} horizontal / mod{modY} vertical for current chroma subsampling.";

        return new CropValidationResult(true, parityOk, modX, modY, resW, resH, warning);
    }

    public static CropRect AlignToSubsampling(
        CropRect crop,
        uint frameWidth,
        uint frameHeight,
        uint subsamplingW,
        uint subsamplingH)
    {
        var modX = 1u << (int)Math.Min(subsamplingW, 3);
        var modY = 1u << (int)Math.Min(subsamplingH, 3);

        var left = (crop.Left / modX) * modX;
        var right = (crop.Right / modX) * modX;
        var top = (crop.Top / modY) * modY;
        var bottom = (crop.Bottom / modY) * modY;

        if (frameWidth == 0 || left >= frameWidth) left = 0;
        if (frameWidth == 0 || (ulong)left + right >= frameWidth) right = 0;
        if (frameHeight == 0 || top >= frameHeight) top = 0;
        if (frameHeight == 0 || (ulong)top + bottom >= frameHeight) bottom = 0;
        return new CropRect(left, right, top, bottom);
    }

    public static string BuildStdCropSnippet(string clipVar, CropRect crop)
    {
        if (crop.IsEmpty) return string.Empty;
        return BuildStdCropStatement(clipVar, clipVar, crop);
    }

    public static string BuildStdCropStatement(string lhs, string inputClip, CropRect crop)
    {
        var args = new List<string>(4);
        if (crop.Left > 0) args.Add($"left={crop.Left}");
        if (crop.Right > 0) args.Add($"right={crop.Right}");
        if (crop.Top > 0) args.Add($"top={crop.Top}");
        if (crop.Bottom > 0) args.Add($"bottom={crop.Bottom}");
        if (args.Count == 0) return $"{lhs} = core.std.Crop({inputClip})";
        return $"{lhs} = core.std.Crop({inputClip}, {string.Join(", ", args)})";
    }
}
