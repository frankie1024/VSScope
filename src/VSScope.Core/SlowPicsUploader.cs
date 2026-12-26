using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VSScope.Core;

public sealed record SlowPicsImageItem(
    string FilePath,
    uint FrameNumber,
    string Timecode,
    string? GroupLabel = null,
    string? PictureType = null);

public sealed record SlowPicsSourceGroup(
    string Name,
    IReadOnlyList<SlowPicsImageItem> Images);

public sealed record SlowPicsUploadRequest(
    string CollectionName,
    IReadOnlyList<SlowPicsSourceGroup> Sources,
    bool IsPublic = false,
    bool IsNsfw = false,
    int RemoveAfterDays = 0,
    string? Username = null,
    string? Password = null,
    string? TmdbId = null,
    IReadOnlyList<string>? Tags = null);

public enum SlowPicsUploadStage
{
    Preparing,
    SigningIn,
    Hashing,
    Creating,
    Uploading,
    Completed
}

public sealed record SlowPicsUploadProgress(
    string Stage,
    int Completed,
    int Total,
    string? CollectionUrl = null,
    SlowPicsUploadStage StageKind = SlowPicsUploadStage.Preparing);

public sealed record SlowPicsUploadResult(
    string CollectionUrl,
    string CollectionKey,
    int UploadedCount,
    int SkippedCount,
    bool SignedIn);

internal sealed class SlowPicsCreateResponseDto
{
    [JsonPropertyName("collectionUuid")]
    public string? CollectionUuid { get; set; }

    [JsonPropertyName("key")]
    public string? Key { get; set; }

    [JsonPropertyName("images")]
    public List<List<string>>? Images { get; set; }

    [JsonPropertyName("completeImageUuids")]
    public List<string>? CompleteImageUuids { get; set; }
}

[JsonSerializable(typeof(SlowPicsCreateResponseDto))]
internal sealed partial class SlowPicsJsonContext : JsonSerializerContext;

public sealed partial class SlowPicsUploader
{
    public const string BaseUrl = "https://slow.pics";
    private const int MaxConcurrentUploads = 4;
    private static readonly Uri BaseUri = new(BaseUrl);

    private readonly Func<CookieContainer, HttpMessageHandler> _handlerFactory;

    [GeneratedRegex(@"<input[^>]*\bname=[""']_csrf[""'][^>]*\bvalue=[""'](?<token>[^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex CsrfNameFirstRegex();

    [GeneratedRegex(@"<input[^>]*\bvalue=[""'](?<token>[^""']+)[""'][^>]*\bname=[""']_csrf[""']", RegexOptions.IgnoreCase)]
    private static partial Regex CsrfValueFirstRegex();

    public SlowPicsUploader()
        : this(static cookies => new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        })
    {
    }

    public SlowPicsUploader(Func<CookieContainer, HttpMessageHandler> handlerFactory)
    {
        _handlerFactory = handlerFactory;
    }

    public async Task<SlowPicsUploadResult> UploadAsync(
        SlowPicsUploadRequest request,
        IProgress<SlowPicsUploadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ValidateRequest(request);
        var totalImages = request.Sources.Sum(static s => s.Images.Count);
        var browserId = Guid.NewGuid().ToString();
        var cookies = new CookieContainer();

        using var handler = _handlerFactory(cookies);
        using var client = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = BaseUri,
            Timeout = TimeSpan.FromMinutes(5)
        };
        var appVer = typeof(SlowPicsUploader).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"VSScope/{appVer}");

        progress?.Report(new SlowPicsUploadProgress("Preparing session...", 0, totalImages, StageKind: SlowPicsUploadStage.Preparing));
        using (var initResp = await client.GetAsync("/comparison", ct).ConfigureAwait(false))
        {
            initResp.EnsureSuccessStatusCode();
        }

        var existingBrowserId = GetCookie(cookies, "BROWSER-ID");
        if (!string.IsNullOrWhiteSpace(existingBrowserId)) browserId = existingBrowserId;
        else cookies.Add(BaseUri, new Cookie("BROWSER-ID", browserId, "/"));
        ApplyXsrf(client, cookies);

        var signedIn = false;
        if (!string.IsNullOrWhiteSpace(request.Username) && !string.IsNullOrEmpty(request.Password))
        {
            progress?.Report(new SlowPicsUploadProgress("Signing in...", 0, totalImages, StageKind: SlowPicsUploadStage.SigningIn));
            signedIn = await SignInAsync(client, cookies, request.Username.Trim(), request.Password, ct).ConfigureAwait(false);
            if (!signedIn)
            {
                throw new InvalidOperationException("slow.pics sign-in failed. Verify username and password.");
            }
            var postLoginBrowserId = GetCookie(cookies, "BROWSER-ID");
            if (!string.IsNullOrWhiteSpace(postLoginBrowserId))
            {
                browserId = postLoginBrowserId;
            }
        }

        progress?.Report(new SlowPicsUploadProgress("Hashing PNGs...", 0, totalImages, StageKind: SlowPicsUploadStage.Hashing));
        var hashes = await ComputeHashesAsync(request, ct).ConfigureAwait(false);

        progress?.Report(new SlowPicsUploadProgress("Creating comparison...", 0, totalImages, StageKind: SlowPicsUploadStage.Creating));
        var isComparison = request.Sources.Count > 1;
        var createFields = BuildCreatePayload(request, browserId, hashes);
        using var createForm = new FormUrlEncodedContent(createFields);
        using var createResp = await client.PostAsync(isComparison ? "/upload/comparison" : "/upload/collection", createForm, ct).ConfigureAwait(false);
        if (!createResp.IsSuccessStatusCode)
        {
            var errMsg = createResp.Headers.TryGetValues("X-Error-Message", out var vals) ? vals.FirstOrDefault() : null;
            var body = await createResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"slow.pics rejected upload ({(int)createResp.StatusCode}): {errMsg ?? body}");
        }

        var createJson = await createResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var created = JsonSerializer.Deserialize(createJson, SlowPicsJsonContext.Default.SlowPicsCreateResponseDto);
        if (created is null || string.IsNullOrWhiteSpace(created.CollectionUuid) || string.IsNullOrWhiteSpace(created.Key) || created.Images is null)
        {
            throw new InvalidOperationException("slow.pics returned an incomplete comparison response.");
        }

        var url = $"{BaseUrl}/c/{created.Key}";
        var complete = new HashSet<string>(created.CompleteImageUuids ?? [], StringComparer.Ordinal);
        var pending = new List<(string Uuid, string FilePath)>();
        var skipped = 0;

        for (var s = 0; s < request.Sources.Count; s++)
        {
            var imgs = request.Sources[s].Images;
            for (var f = 0; f < imgs.Count; f++)
            {
                string uuid;
                if (isComparison)
                {
                    if (f >= created.Images.Count || s >= created.Images[f].Count)
                        throw new InvalidOperationException("slow.pics response image matrix did not match requested frames.");
                    uuid = created.Images[f][s];
                }
                else
                {
                    if (created.Images.Count == 0 || f >= created.Images[0].Count)
                        throw new InvalidOperationException("slow.pics response image list did not match requested frames.");
                    uuid = created.Images[0][f];
                }
                if (complete.Contains(uuid)) skipped++;
                else pending.Add((uuid, imgs[f].FilePath));
            }
        }

        var done = skipped;
        progress?.Report(new SlowPicsUploadProgress("Uploading images...", done, totalImages, url, SlowPicsUploadStage.Uploading));

        if (pending.Count > 0)
        {
            using var sem = new SemaphoreSlim(MaxConcurrentUploads, MaxConcurrentUploads);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tasks = pending.Select(async item =>
            {
                await sem.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                try
                {
                    await UploadImageAsync(client, created.CollectionUuid, item.Uuid, item.FilePath, browserId, linkedCts.Token).ConfigureAwait(false);
                    var now = Interlocked.Increment(ref done);
                    progress?.Report(new SlowPicsUploadProgress("Uploading images...", now, totalImages, url, SlowPicsUploadStage.Uploading));
                }
                catch
                {
                    linkedCts.Cancel();
                    throw;
                }
                finally
                {
                    sem.Release();
                }
            });
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        progress?.Report(new SlowPicsUploadProgress("Completed", totalImages, totalImages, url, SlowPicsUploadStage.Completed));
        return new SlowPicsUploadResult(url, created.Key, pending.Count, skipped, signedIn);
    }

    public static Dictionary<string, string> BuildCreatePayload(
        SlowPicsUploadRequest request,
        string browserId,
        IReadOnlyDictionary<string, string> hashes)
    {
        var isComparison = request.Sources.Count > 1;
        var payload = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["collectionName"] = string.IsNullOrWhiteSpace(request.CollectionName) ? "VSScope Comparison" : request.CollectionName.Trim(),
            ["optimizeImages"] = "true",
            ["desiredFileType"] = "image/png",
            ["hentai"] = request.IsNsfw ? "true" : "false",
            ["public"] = request.IsPublic ? "true" : "false",
            ["visibility"] = request.IsPublic ? "PUBLIC" : "LINK_ONLY",
            ["removeAfter"] = request.RemoveAfterDays >= 1 ? request.RemoveAfterDays.ToString(CultureInfo.InvariantCulture) : string.Empty,
            ["browserId"] = browserId
        };

        if (!string.IsNullOrWhiteSpace(request.TmdbId))
        {
            payload["tmdbId"] = request.TmdbId.Trim();
        }
        if (request.Tags is { Count: > 0 })
        {
            var tagIdx = 0;
            foreach (var rawTag in request.Tags)
            {
                var t = rawTag?.Trim();
                if (!string.IsNullOrWhiteSpace(t))
                {
                    payload[$"tags[{tagIdx++}]"] = t;
                }
            }
        }

        if (isComparison)
        {
            payload["canvasMode"] = "none";
            payload["imageFit"] = "none";
            var count = request.Sources[0].Images.Count;
            for (var j = 0; j < count; j++)
            {
                var r = request.Sources[0].Images[j];
                payload[$"comparisons[{j}].name"] = !string.IsNullOrWhiteSpace(r.GroupLabel) ? r.GroupLabel.Trim() : $"{r.Timecode} / {r.FrameNumber}";
                payload[$"comparisons[{j}].hentai"] = request.IsNsfw ? "true" : "false";
                for (var i = 0; i < request.Sources.Count; i++)
                {
                    var src = request.Sources[i];
                    var img = src.Images[j];
                    var label = string.IsNullOrWhiteSpace(img.PictureType) ? src.Name : $"{src.Name} ({img.PictureType})";
                    payload[$"comparisons[{j}].images[{i}].name"] = label;
                }
            }
        }
        else
        {
            var src = request.Sources[0];
            for (var j = 0; j < src.Images.Count; j++)
            {
                var img = src.Images[j];
                payload[$"images[{j}].name"] = $"{img.Timecode} / {img.FrameNumber} - {src.Name}";
            }
        }

        foreach (var (k, v) in hashes) payload[k] = v;
        return payload;
    }

    private static async Task<bool> SignInAsync(HttpClient client, CookieContainer cookies, string user, string pass, CancellationToken ct)
    {
        using var page = await client.GetAsync("/login", ct).ConfigureAwait(false);
        page.EnsureSuccessStatusCode();
        var html = await page.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var csrf = CsrfNameFirstRegex().Match(html) is { Success: true } m1
            ? m1.Groups["token"].Value
            : CsrfValueFirstRegex().Match(html) is { Success: true } m2
                ? m2.Groups["token"].Value
                : null;
        if (string.IsNullOrWhiteSpace(csrf)) return false;

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["username"] = user,
            ["password"] = pass,
            ["_csrf"] = csrf,
            ["remember-me"] = "on"
        });
        using var resp = await client.PostAsync("/login", form, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return false;
        var postHtml = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        ApplyXsrf(client, cookies);
        var finalPath = resp.RequestMessage?.RequestUri?.AbsolutePath ?? string.Empty;
        return postHtml.Contains("id=\"logoutBtn\"", StringComparison.Ordinal)
            || postHtml.Contains("logout", StringComparison.OrdinalIgnoreCase) && !finalPath.StartsWith("/login", StringComparison.OrdinalIgnoreCase) && !finalPath.StartsWith("/error", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<Dictionary<string, string>> ComputeHashesAsync(SlowPicsUploadRequest request, CancellationToken ct)
    {
        var isComparison = request.Sources.Count > 1;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var count = request.Sources[0].Images.Count;
        for (var j = 0; j < count; j++)
        {
            for (var i = 0; i < request.Sources.Count; i++)
            {
                var path = request.Sources[i].Images[j].FilePath;
                await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                var digest = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
                var key = isComparison ? $"comparisons[{j}].images[{i}].hashSum" : $"images[{j}].hashSum";
                result[key] = Convert.ToHexString(digest).ToLowerInvariant();
            }
        }
        return result;
    }

    private static async Task UploadImageAsync(HttpClient client, string collectionUuid, string imageUuid, string filePath, string browserId, CancellationToken ct)
    {
        const int maxAttempts = 3;
        var escapedUuid = Uri.EscapeDataString(imageUuid);
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var mp = new MultipartFormDataContent();
            mp.Add(new StringContent(collectionUuid), "collectionUuid");
            mp.Add(new StringContent(imageUuid), "imageUuid");
            mp.Add(new StringContent(browserId), "browserId");

            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var content = new StreamContent(fs, 65536);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            mp.Add(content, "file", Path.GetFileName(filePath));

            using var resp = await client.PostAsync($"/upload/image/{escapedUuid}", mp, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.BadRequest
                && resp.Headers.TryGetValues("X-Error-Message", out var vals)
                && vals.FirstOrDefault() == "IMAGE_IS_COMPLETE")
            {
                return;
            }
            if (resp.IsSuccessStatusCode)
            {
                return;
            }

            var transient = resp.StatusCode is HttpStatusCode.TooManyRequests
                or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout;
            if (transient && attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct).ConfigureAwait(false);
                continue;
            }

            var errMsg = resp.Headers.TryGetValues("X-Error-Message", out var ev) ? ev.FirstOrDefault() : null;
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"slow.pics image upload failed ({(int)resp.StatusCode}): {errMsg ?? body}");
        }
    }

    private static void ValidateRequest(SlowPicsUploadRequest request)
    {
        if (request.Sources.Count == 0) throw new ArgumentException("At least one source output is required.");
        var expected = request.Sources[0].Images.Count;
        if (expected == 0) throw new ArgumentException("At least one frame image is required.");
        if (request.Sources.Any(s => s.Images.Count != expected))
        {
            throw new ArgumentException("All sources must contain the same number of frames.");
        }
    }

    private static string? GetCookie(CookieContainer cookies, string name)
    {
        foreach (Cookie c in cookies.GetCookies(BaseUri))
        {
            if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return c.Value;
        }
        return null;
    }

    private static void ApplyXsrf(HttpClient client, CookieContainer cookies)
    {
        var token = GetCookie(cookies, "XSRF-TOKEN");
        if (!string.IsNullOrWhiteSpace(token))
        {
            client.DefaultRequestHeaders.Remove("X-XSRF-TOKEN");
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-XSRF-TOKEN", token);
        }
    }
}
