using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VSScope.Core;

public enum InstallChannel
{
    DesktopPortable,
    PyPiWheel
}

public sealed record UpdateCheckResult(
    string CurrentVersion,
    string LatestVersion,
    bool HasUpdate,
    string ReleaseUrl,
    string? DownloadUrl,
    string? AssetName,
    long? AssetSizeBytes,
    string? ReleaseNotes,
    DateTimeOffset? PublishedAt,
    string Source);

internal sealed class GitHubReleaseAssetDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string? BrowserDownloadUrl { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

internal sealed class GitHubReleaseDto
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubReleaseAssetDto>? Assets { get; set; }
}

internal sealed class PyPiInfoDto
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("project_url")]
    public string? ProjectUrl { get; set; }
}

internal sealed class PyPiPackageDto
{
    [JsonPropertyName("info")]
    public PyPiInfoDto? Info { get; set; }
}

[JsonSerializable(typeof(GitHubReleaseDto))]
[JsonSerializable(typeof(PyPiPackageDto))]
internal sealed partial class UpdateCheckJsonContext : JsonSerializerContext;

public sealed class UpdateChecker
{
    public const string RepoUrl = "https://github.com/frankie1024/VSScope";
    public const string ReleasesUrl = "https://github.com/frankie1024/VSScope/releases";
    public const string IssuesUrl = "https://github.com/frankie1024/VSScope/issues";
    public const string PyPiProjectUrl = "https://pypi.org/project/vsscope/";
    public const string GitHubLatestApiUrl = "https://api.github.com/repos/frankie1024/VSScope/releases/latest";
    public const string PyPiJsonApiUrl = "https://pypi.org/pypi/vsscope/json";

    private readonly Func<HttpMessageHandler> _handlerFactory;

    public UpdateChecker()
        : this(static () => new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        })
    {
    }

    public UpdateChecker(Func<HttpMessageHandler> handlerFactory)
    {
        _handlerFactory = handlerFactory;
    }

    public static string GetCurrentVersion(Assembly? assembly = null)
    {
        var asm = assembly ?? Assembly.GetEntryAssembly() ?? typeof(UpdateChecker).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return (plus > 0 ? info[..plus] : info).Trim();
        }
        return asm.GetName().Version?.ToString(3) ?? "0.1.5";
    }

    public static InstallChannel DetectInstallChannel(string? baseDirectory = null)
    {
        var dir = (baseDirectory ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(dir)) return InstallChannel.DesktopPortable;

        var leaf = Path.GetFileName(dir);
        var parent = Path.GetDirectoryName(dir);
        if (string.Equals(leaf, "bin", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(parent))
        {
            if (File.Exists(Path.Combine(parent, "__init__.py")))
            {
                return InstallChannel.PyPiWheel;
            }
            var parentName = Path.GetFileName(parent);
            if (string.Equals(parentName, "vsscope", StringComparison.OrdinalIgnoreCase)
                && dir.Contains("site-packages", StringComparison.OrdinalIgnoreCase))
            {
                return InstallChannel.PyPiWheel;
            }
        }
        return InstallChannel.DesktopPortable;
    }

    public static string GetPlatformRid() =>
        OperatingSystem.IsWindows() ? "win-x64"
        : OperatingSystem.IsLinux() ? "linux-x64"
        : OperatingSystem.IsMacOS() ? "osx-arm64"
        : RuntimeInformation.RuntimeIdentifier;

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(
        string? currentVersion = null,
        string? platformRid = null,
        CancellationToken ct = default)
    {
        var current = NormalizeVersionString(currentVersion ?? GetCurrentVersion());
        var rid = string.IsNullOrWhiteSpace(platformRid) ? GetPlatformRid() : platformRid.Trim();

        using var handler = _handlerFactory();
        using var client = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"VSScope/{current}");

        Exception? githubError = null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, GitHubLatestApiUrl);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var dto = JsonSerializer.Deserialize(json, UpdateCheckJsonContext.Default.GitHubReleaseDto);
                if (dto is not null && !string.IsNullOrWhiteSpace(dto.TagName))
                {
                    var latest = NormalizeVersionString(dto.TagName);
                    var asset = MatchPlatformAsset(dto.Assets, rid);
                    var notes = TrimReleaseNotes(dto.Body);
                    return new UpdateCheckResult(
                        current,
                        latest,
                        CompareVersions(latest, current) > 0,
                        string.IsNullOrWhiteSpace(dto.HtmlUrl) ? ReleasesUrl : dto.HtmlUrl.Trim(),
                        asset?.BrowserDownloadUrl,
                        asset?.Name,
                        asset is not null && asset.Size > 0 ? asset.Size : null,
                        notes,
                        dto.PublishedAt,
                        "GitHub Releases");
                }
            }
            githubError = new HttpRequestException($"GitHub API returned {(int)resp.StatusCode} {resp.ReasonPhrase}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            githubError = ex;
        }

        // Fallback to PyPI JSON API (useful when GitHub API is rate-limited or blocked)
        try
        {
            using var resp = await client.GetAsync(PyPiJsonApiUrl, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var dto = JsonSerializer.Deserialize(json, UpdateCheckJsonContext.Default.PyPiPackageDto);
            if (dto?.Info is not null && !string.IsNullOrWhiteSpace(dto.Info.Version))
            {
                var latest = NormalizeVersionString(dto.Info.Version);
                return new UpdateCheckResult(
                    current,
                    latest,
                    CompareVersions(latest, current) > 0,
                    $"{ReleasesUrl}/tag/v{latest}",
                    null,
                    null,
                    null,
                    null,
                    null,
                    "PyPI");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception pypiEx)
        {
            throw new InvalidOperationException(
                githubError is not null
                    ? $"GitHub: {githubError.Message}; PyPI: {pypiEx.Message}"
                    : pypiEx.Message,
                pypiEx);
        }

        throw new InvalidOperationException(githubError?.Message ?? "Failed to parse update metadata.");
    }

    public static string NormalizeVersionString(string raw)
    {
        var s = (raw ?? string.Empty).Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+');
        if (plus > 0) s = s[..plus];
        return s.Trim();
    }

    /// <summary>
    /// Compares two semantic version strings (e.g. "0.1.6" vs "0.1.5", "0.2.0" vs "0.2.0-beta.1").
    /// Returns &gt;0 if left &gt; right, &lt;0 if left &lt; right, 0 if equal.
    /// </summary>
    public static int CompareVersions(string left, string right)
    {
        var (lCore, lPre) = SplitSemVer(NormalizeVersionString(left));
        var (rCore, rPre) = SplitSemVer(NormalizeVersionString(right));

        var maxLen = Math.Max(lCore.Length, rCore.Length);
        for (var i = 0; i < maxLen; i++)
        {
            var lv = i < lCore.Length ? lCore[i] : 0;
            var rv = i < rCore.Length ? rCore[i] : 0;
            if (lv != rv) return lv.CompareTo(rv);
        }

        // Release version > prerelease version (e.g. 0.2.0 > 0.2.0-rc.1)
        if (string.IsNullOrEmpty(lPre) && string.IsNullOrEmpty(rPre)) return 0;
        if (string.IsNullOrEmpty(lPre)) return 1;
        if (string.IsNullOrEmpty(rPre)) return -1;

        var lp = lPre.Split('.');
        var rp = rPre.Split('.');
        var preMax = Math.Max(lp.Length, rp.Length);
        for (var i = 0; i < preMax; i++)
        {
            if (i >= lp.Length) return -1;
            if (i >= rp.Length) return 1;
            var lIsNum = int.TryParse(lp[i], out var ln);
            var rIsNum = int.TryParse(rp[i], out var rn);
            if (lIsNum && rIsNum)
            {
                if (ln != rn) return ln.CompareTo(rn);
            }
            else if (lIsNum != rIsNum)
            {
                return lIsNum ? -1 : 1;
            }
            else
            {
                var cmp = StringComparer.OrdinalIgnoreCase.Compare(lp[i], rp[i]);
                if (cmp != 0) return cmp;
            }
        }
        return 0;
    }

    private static (int[] Core, string PreRelease) SplitSemVer(string version)
    {
        var dash = version.IndexOf('-');
        var coreStr = dash >= 0 ? version[..dash] : version;
        var preStr = dash >= 0 ? version[(dash + 1)..] : string.Empty;
        var parts = coreStr.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var nums = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            nums[i] = int.TryParse(parts[i], out var n) ? n : 0;
        }
        return (nums, preStr);
    }

    private static GitHubReleaseAssetDto? MatchPlatformAsset(IReadOnlyList<GitHubReleaseAssetDto>? assets, string rid)
    {
        if (assets is null || assets.Count == 0) return null;
        var preferredExt = rid.StartsWith("win", StringComparison.OrdinalIgnoreCase) ? ".zip" : ".tar.gz";

        foreach (var a in assets)
        {
            var name = a.Name ?? string.Empty;
            if (name.Contains(rid, StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(preferredExt, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(a.BrowserDownloadUrl))
            {
                return a;
            }
        }
        foreach (var a in assets)
        {
            var name = a.Name ?? string.Empty;
            if (name.Contains(rid, StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".whl", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(a.BrowserDownloadUrl))
            {
                return a;
            }
        }
        return null;
    }

    private static string? TrimReleaseNotes(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        var trimmed = body.ReplaceLineEndings("\n").Trim();
        return trimmed.Length > 1600 ? trimmed[..1600].TrimEnd() + "\n..." : trimmed;
    }
}
