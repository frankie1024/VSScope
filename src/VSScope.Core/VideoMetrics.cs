using System.Globalization;

namespace VSScope.Core;

public static class VideoMetrics
{
    public static string FormatTimecode(uint frame, long fpsNum, long fpsDen)
    {
        if (fpsNum <= 0 || fpsDen <= 0) return "00:00:00.000";
        var totalMs = (long)Math.Round((double)frame * 1000.0 * fpsDen / fpsNum, MidpointRounding.AwayFromZero);
        var ms = totalMs % 1000;
        var totalSec = totalMs / 1000;
        var sec = totalSec % 60;
        var totalMin = totalSec / 60;
        var min = totalMin % 60;
        var hours = totalMin / 60;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{min:00}:{sec:00}.{ms:000}");
    }

    public static string FormatFps(long fpsNum, long fpsDen)
    {
        if (fpsNum <= 0 || fpsDen <= 0) return "VFR";
        var fps = (double)fpsNum / fpsDen;
        return string.Create(CultureInfo.InvariantCulture, $"{fps:0.###} fps ({fpsNum}/{fpsDen})");
    }

    public static double ComputeSarRatio(long? sarNum, long? sarDen)
    {
        if (sarNum is > 0 && sarDen is > 0)
        {
            var ratio = (double)sarNum.Value / sarDen.Value;
            if (ratio is > 0.25 and < 4.0) return ratio;
        }
        return 1.0;
    }

    public static string FormatColorSummary(FrameColorProps color, uint width, uint height, bool isRgb)
    {
        var isHdr = color.Transfer is 16 or 18;
        var matrix = isRgb
            ? "RGB"
            : color.Matrix switch
            {
                0 => "RGB",
                1 => "BT.709",
                4 => "FCC",
                5 => "BT.470BG",
                6 => "BT.601",
                7 => "SMPTE 240M",
                8 => "YCgCo",
                9 => "BT.2020 NCL",
                10 => "BT.2020 CL",
                14 => "ICtCp",
                _ => width > 1920 || height > 1080 || isHdr ? "BT.2020*" : (width >= 1280 || height >= 720 ? "BT.709*" : "BT.601*")
            };

        var range = color.ColorRange switch
        {
            1 => "Full",
            0 => "Limited",
            _ => isRgb ? "Full*" : "Limited*"
        };

        var transfer = color.Transfer switch
        {
            16 => "PQ",
            18 => "HLG",
            13 => "sRGB",
            1 => "BT.709",
            _ => null
        };

        var chroma = isRgb
            ? null
            : color.ChromaLocation switch
            {
                0 => "Left",
                1 => "Center",
                2 => "Top-Left",
                3 => "Top",
                4 => "Bottom-Left",
                5 => "Bottom",
                _ => null
            };

        var parts = new List<string>(6) { matrix, range };
        if (transfer is not null) parts.Add(transfer);
        if (chroma is not null) parts.Add(chroma);
        if (color.MaxCll is > 0) parts.Add($"MaxCLL {color.MaxCll:0}");
        if (color.HasDolbyVisionRpu) parts.Add("DV RPU");
        return string.Join(" · ", parts);
    }

    public static bool IsDolbyVisionProfile5Likely(FrameColorProps color) =>
        color.Matrix == 14 || (color.HasDolbyVisionRpu && color.Transfer != 16 && color.Transfer != 18);
}
