using System.Buffers.Binary;
using System.Text;

namespace VSScope.Core;

public sealed record BluraySeamEntry(
    int PlayItemIndex,
    uint FrameNumber,
    string ClipName,
    double TimeSeconds);

public sealed record BlurayPlaylistReport(
    int PlayItemCount,
    double TotalSeconds,
    IReadOnlyList<BluraySeamEntry> Seams);

/// <summary>
/// Parses Blu-ray MPLS binary playlist files (45 kHz PTS clock) to locate multi-M2TS PlayItem seam frames.
/// </summary>
public static class BlurayPlaylistParser
{
    private const int MaxPlaylistBytes = 1024 * 1024;
    private const double ClockTicksPerSecond = 45000.0;

    public static BlurayPlaylistReport ParseSeamsFromFile(string path, double fps, uint? clipNumFrames = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException("MPLS playlist file not found.", path);
        }

        var info = new FileInfo(path);
        if (info.Length > MaxPlaylistBytes)
        {
            throw new InvalidDataException("MPLS playlist file exceeds 1 MB safety limit.");
        }

        var data = File.ReadAllBytes(path);
        return ParseSeams(data, fps, clipNumFrames);
    }

    public static BlurayPlaylistReport ParseSeams(ReadOnlySpan<byte> data, double fps, uint? clipNumFrames = null)
    {
        if (fps <= 0 || !double.IsFinite(fps))
        {
            fps = 24000.0 / 1001.0;
        }

        if (data.Length < 20 || data.Length > MaxPlaylistBytes || !data[..4].SequenceEqual("MPLS"u8))
        {
            throw new InvalidDataException("Not a valid Blu-ray MPLS header.");
        }

        var sectionOffset = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4)));
        if (sectionOffset < 0 || sectionOffset + 10 > data.Length)
        {
            throw new InvalidDataException("Invalid MPLS PlayList section offset.");
        }

        var sectionSize = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(sectionOffset, 4));
        var playItemCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(sectionOffset + 6, 2));
        var sectionEnd = (long)sectionOffset + 4 + sectionSize;
        if (sectionEnd > data.Length)
        {
            throw new InvalidDataException("Truncated MPLS PlayList section.");
        }

        var pos = sectionOffset + 10;
        long elapsedTicks = 0;
        var seams = new List<BluraySeamEntry>();

        for (var i = 0; i < playItemCount; i++)
        {
            if (pos + 2 > sectionEnd)
            {
                throw new InvalidDataException("Truncated PlayItem length.");
            }
            var itemLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2;
            if (itemLen < 20 || pos + itemLen > sectionEnd)
            {
                throw new InvalidDataException("Invalid PlayItem payload length.");
            }

            var codecId = data.Slice(pos + 5, 4);
            if (!codecId.SequenceEqual("M2TS"u8))
            {
                throw new InvalidDataException("Unexpected PlayItem codec identifier (expected M2TS).");
            }

            var clipName = Encoding.ASCII.GetString(data.Slice(pos, 5)).Trim('\0', ' ');
            var inTime = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 12, 4));
            var outTime = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 16, 4));
            if (outTime <= inTime)
            {
                throw new InvalidDataException($"Invalid PlayItem timestamps ({inTime}..{outTime}).");
            }

            if (elapsedTicks > 0)
            {
                var secs = elapsedTicks / ClockTicksPerSecond;
                var frame = (uint)Math.Max(0, Math.Round(secs * fps));
                if (clipNumFrames is null || (frame > 0 && frame < clipNumFrames.Value))
                {
                    seams.Add(new BluraySeamEntry(i, frame, $"{clipName}.m2ts", secs));
                }
            }

            elapsedTicks += (long)outTime - inTime;
            pos += itemLen;
        }

        var deduped = seams
            .GroupBy(static s => s.FrameNumber)
            .OrderBy(static g => g.Key)
            .Select(static g => g.First())
            .ToArray();

        return new BlurayPlaylistReport(playItemCount, elapsedTicks / ClockTicksPerSecond, deduped);
    }
}

public static class SnapshotPathHelper
{
    public const string DefaultTemplate = "{scriptName}_{output}_f{frame}.{ext}";

    public static string BuildSuggestedFileName(
        string? template,
        string? scriptPath,
        string documentTitle,
        string outputName,
        int outputIndex,
        uint frameNumber,
        string timecode,
        string ext = "png")
    {
        var rawTemplate = string.IsNullOrWhiteSpace(template) ? DefaultTemplate : template.Trim();
        var scriptBase = !string.IsNullOrWhiteSpace(scriptPath)
            ? Path.GetFileNameWithoutExtension(scriptPath)
            : Path.GetFileNameWithoutExtension(documentTitle);
        var safeScript = SanitizeToken(string.IsNullOrWhiteSpace(scriptBase) ? "script" : scriptBase);
        var safeOut = SanitizeToken(string.IsNullOrWhiteSpace(outputName) ? $"out{outputIndex}" : outputName);
        var safeTime = SanitizeToken(timecode.Replace(':', '-'));
        var safeExt = SanitizeToken(string.IsNullOrWhiteSpace(ext) ? "png" : ext).TrimStart('.');

        var rendered = rawTemplate
            .Replace("{scriptName}", safeScript, StringComparison.OrdinalIgnoreCase)
            .Replace("{output}", safeOut, StringComparison.OrdinalIgnoreCase)
            .Replace("{frame}", frameNumber.ToString("000000"), StringComparison.OrdinalIgnoreCase)
            .Replace("{time}", safeTime, StringComparison.OrdinalIgnoreCase)
            .Replace("{ext}", safeExt, StringComparison.OrdinalIgnoreCase);

        if (Path.IsPathRooted(rendered))
        {
            var dir = Path.GetDirectoryName(rendered);
            var fileName = SanitizeToken(Path.GetFileName(rendered));
            if (!fileName.EndsWith($".{safeExt}", StringComparison.OrdinalIgnoreCase))
            {
                fileName += $".{safeExt}";
            }
            return string.IsNullOrWhiteSpace(dir) ? fileName : Path.Combine(dir, fileName);
        }

        var parts = rendered.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = SanitizeToken(parts[i]);
        }
        var rel = parts.Length > 0 ? Path.Combine(parts) : $"{safeScript}_{safeOut}_f{frameNumber:000000}.{safeExt}";
        if (!rel.EndsWith($".{safeExt}", StringComparison.OrdinalIgnoreCase))
        {
            rel += $".{safeExt}";
        }
        return rel;
    }

    public static string ResolveSilentSavePath(
        string? template,
        string? scriptPath,
        string documentTitle,
        string outputName,
        int outputIndex,
        uint frameNumber,
        string timecode)
    {
        var built = BuildSuggestedFileName(template, scriptPath, documentTitle, outputName, outputIndex, frameNumber, timecode);
        if (Path.IsPathRooted(built))
        {
            var dir = Path.GetDirectoryName(built);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            return built;
        }

        var baseDir = !string.IsNullOrWhiteSpace(scriptPath) && Path.GetDirectoryName(scriptPath) is { Length: > 0 } sd && Directory.Exists(sd)
            ? sd
            : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }
        var full = Path.Combine(baseDir, built);
        var targetDir = Path.GetDirectoryName(full);
        if (!string.IsNullOrWhiteSpace(targetDir)) Directory.CreateDirectory(targetDir);
        return full;
    }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly char[] CrossPlatformUnsafeChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static string SanitizeToken(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            var isUnsafe = ch < 32 || invalid.Contains(ch) || CrossPlatformUnsafeChars.Contains(ch);
            sb.Append(isUnsafe ? '_' : ch);
        }
        var cleaned = sb.ToString().Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return "frame";
        }
        var stem = Path.GetFileNameWithoutExtension(cleaned);
        if (ReservedDeviceNames.Contains(stem))
        {
            cleaned = $"_{cleaned}";
        }
        return cleaned;
    }
}
