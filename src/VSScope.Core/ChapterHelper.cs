using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VSScope.Core;

public sealed record ChapterEntry(uint FrameNumber, string Name);

public static partial class ChapterHelper
{
    [GeneratedRegex(@"^CHAPTER(\d+)(NAME)?=(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex OgmLineRegex();

    [GeneratedRegex(@"^(\d{1,3}):(\d{2}):(\d{2})(?:\.(\d{1,9}))?$")]
    private static partial Regex TimecodeRegex();

    public static IReadOnlyList<ChapterEntry> ParseOgmChapters(
        string text,
        long fpsNum,
        long fpsDen,
        uint maxFrame = uint.MaxValue)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        var times = new Dictionary<string, double>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);

        using var reader = new StringReader(text.TrimStart('\uFEFF'));
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;

            var m = OgmLineRegex().Match(line);
            if (!m.Success) continue;

            var id = m.Groups[1].Value;
            var isName = m.Groups[2].Success;
            var val = m.Groups[3].Value.Trim();
            if (isName)
            {
                names[id] = val;
            }
            else if (TryParseTimecodeSeconds(val, out var seconds))
            {
                times[id] = seconds;
            }
        }

        var fps = fpsNum > 0 && fpsDen > 0 ? (double)fpsNum / fpsDen : 24.0;
        var results = new List<ChapterEntry>(times.Count);
        foreach (var (id, seconds) in times)
        {
            var rawFrame = Math.Round(Math.Max(0.0, seconds) * fps, MidpointRounding.AwayFromZero);
            var frame = double.IsFinite(rawFrame)
                ? (uint)Math.Clamp(rawFrame, 0.0, (double)maxFrame)
                : maxFrame;
            var name = names.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n)
                ? n
                : $"Chapter {id}";
            results.Add(new ChapterEntry(frame, name));
        }

        results.Sort((a, b) => a.FrameNumber.CompareTo(b.FrameNumber));
        return results;
    }

    public static string ExportOgmChapters(IReadOnlyList<ChapterEntry> chapters, long fpsNum, long fpsDen)
    {
        if (chapters.Count == 0) return string.Empty;
        var sorted = chapters.OrderBy(c => c.FrameNumber).ToArray();
        var sb = new StringBuilder(sorted.Length * 64);
        for (var i = 0; i < sorted.Length; i++)
        {
            var num = (i + 1).ToString("00", CultureInfo.InvariantCulture);
            var tc = VideoMetrics.FormatTimecode(sorted[i].FrameNumber, fpsNum, fpsDen);
            var rawName = sorted[i].Name?.Replace('\r', ' ').Replace('\n', ' ').Trim();
            var name = string.IsNullOrWhiteSpace(rawName) ? $"Chapter {num}" : rawName;
            sb.Append("CHAPTER").Append(num).Append('=').AppendLine(tc);
            sb.Append("CHAPTER").Append(num).Append("NAME=").AppendLine(name);
        }
        return sb.ToString();
    }

    public static void Upsert(List<ChapterEntry> chapters, uint frameNumber, string? name = null)
    {
        var idx = chapters.FindIndex(c => c.FrameNumber == frameNumber);
        if (idx >= 0)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                var cleanName = name.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (!string.IsNullOrWhiteSpace(cleanName))
                {
                    chapters[idx] = new ChapterEntry(frameNumber, cleanName);
                }
            }
            return;
        }
        var resolvedName = !string.IsNullOrWhiteSpace(name)
            ? name.Replace('\r', ' ').Replace('\n', ' ').Trim()
            : NextUniqueChapterName(chapters);
        chapters.Add(new ChapterEntry(frameNumber, resolvedName));
        chapters.Sort((a, b) => a.FrameNumber.CompareTo(b.FrameNumber));
    }

    private static string NextUniqueChapterName(List<ChapterEntry> chapters)
    {
        var used = new HashSet<string>(chapters.Select(static c => c.Name), StringComparer.OrdinalIgnoreCase);
        for (var n = chapters.Count + 1; ; n++)
        {
            var candidate = $"Chapter {n:00}";
            if (!used.Contains(candidate)) return candidate;
        }
    }

    public static ChapterEntry? FindPrevious(IReadOnlyList<ChapterEntry> chapters, uint currentFrame)
    {
        ChapterEntry? best = null;
        foreach (var ch in chapters)
        {
            if (ch.FrameNumber < currentFrame && (best is null || ch.FrameNumber > best.FrameNumber))
            {
                best = ch;
            }
        }
        return best;
    }

    public static ChapterEntry? FindNext(IReadOnlyList<ChapterEntry> chapters, uint currentFrame)
    {
        ChapterEntry? best = null;
        foreach (var ch in chapters)
        {
            if (ch.FrameNumber > currentFrame && (best is null || ch.FrameNumber < best.FrameNumber))
            {
                best = ch;
            }
        }
        return best;
    }

    private static bool TryParseTimecodeSeconds(string value, out double seconds)
    {
        seconds = 0;
        var m = TimecodeRegex().Match(value);
        if (!m.Success) return false;
        var h = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var min = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        var sec = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        var frac = 0.0;
        if (m.Groups[4].Success)
        {
            var raw = m.Groups[4].Value;
            frac = double.Parse(raw, CultureInfo.InvariantCulture) / Math.Pow(10, raw.Length);
        }
        seconds = h * 3600.0 + min * 60.0 + sec + frac;
        return true;
    }

    public static bool IsChapterMediaContainer(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return Path.GetExtension(path).ToLowerInvariant() is ".mkv" or ".mp4" or ".m4v" or ".mov" or ".m2ts" or ".ts" or ".webm";
    }

    public static IReadOnlyList<ChapterEntry> ParseFfprobeChaptersJson(
        string json,
        long fpsNum,
        long fpsDen,
        uint maxFrame = uint.MaxValue)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("chapters", out var chaptersEl)
                || chaptersEl.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var fps = fpsNum > 0 && fpsDen > 0 ? (double)fpsNum / fpsDen : 24.0;
            var results = new List<ChapterEntry>();
            var seenFrames = new HashSet<uint>();
            var idx = 0;

            foreach (var item in chaptersEl.EnumerateArray())
            {
                idx++;
                double seconds = 0.0;
                var hasTime = false;
                if (item.TryGetProperty("start_time", out var stEl))
                {
                    if (stEl.ValueKind == JsonValueKind.String
                        && double.TryParse(stEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSec)
                        && double.IsFinite(parsedSec))
                    {
                        seconds = parsedSec;
                        hasTime = true;
                    }
                    else if (stEl.ValueKind == JsonValueKind.Number && stEl.TryGetDouble(out var numSec) && double.IsFinite(numSec))
                    {
                        seconds = numSec;
                        hasTime = true;
                    }
                }
                if (!hasTime) continue;

                var rawFrame = Math.Round(Math.Max(0.0, seconds) * fps, MidpointRounding.AwayFromZero);
                var frame = double.IsFinite(rawFrame)
                    ? (uint)Math.Clamp(rawFrame, 0.0, (double)maxFrame)
                    : maxFrame;
                if (!seenFrames.Add(frame)) continue;

                string? title = null;
                if (item.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Object)
                {
                    if (tagsEl.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                    {
                        title = tEl.GetString();
                    }
                    else if (tagsEl.TryGetProperty("TITLE", out var tUpper) && tUpper.ValueKind == JsonValueKind.String)
                    {
                        title = tUpper.GetString();
                    }
                }

                var cleanName = title?.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (string.IsNullOrWhiteSpace(cleanName))
                {
                    cleanName = $"Chapter {idx:00}";
                }
                results.Add(new ChapterEntry(frame, cleanName));
            }

            results.Sort((a, b) => a.FrameNumber.CompareTo(b.FrameNumber));
            return results;
        }
        catch
        {
            return [];
        }
    }

    public static string? ResolveFfprobePath()
    {
        var exeName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var local = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(local)) return local;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var candidate = Path.Combine(rawDir.Trim('"'), exeName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                var feFfprobe = Path.Combine(localAppData, "FlowEncode", "tools", "ffmpeg", "ffprobe.exe");
                if (File.Exists(feFfprobe)) return feFfprobe;
            }
        }
        return null;
    }

    public static async Task<IReadOnlyList<ChapterEntry>> TryExtractEmbeddedChaptersAsync(
        string mediaFilePath,
        long fpsNum,
        long fpsDen,
        uint maxFrame = uint.MaxValue,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mediaFilePath) || !File.Exists(mediaFilePath) || !IsChapterMediaContainer(mediaFilePath))
        {
            return [];
        }
        var ffprobe = ResolveFfprobePath();
        if (string.IsNullOrWhiteSpace(ffprobe)) return [];

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffprobe,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                }
            };
            proc.StartInfo.ArgumentList.Add("-v");
            proc.StartInfo.ArgumentList.Add("error");
            proc.StartInfo.ArgumentList.Add("-show_chapters");
            proc.StartInfo.ArgumentList.Add("-of");
            proc.StartInfo.ArgumentList.Add("json");
            proc.StartInfo.ArgumentList.Add("-i");
            proc.StartInfo.ArgumentList.Add(mediaFilePath);

            if (!proc.Start()) return [];

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return [];
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return [];

            return ParseFfprobeChaptersJson(stdout, fpsNum, fpsDen, maxFrame);
        }
        catch
        {
            return [];
        }
    }
}
