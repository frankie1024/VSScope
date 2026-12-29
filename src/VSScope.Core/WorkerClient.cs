using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace VSScope.Core;

public sealed class WorkerClient : IAsyncDisposable
{
    private Process? _process;
    private Task? _stderrPump;
    private Task<string?>? _pendingDrain;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _nextRequestId;
    private int _disposed;

    public bool IsRunning
    {
        get
        {
            var proc = Volatile.Read(ref _process);
            if (proc is null) return false;
            try { return !proc.HasExited; }
            catch (ObjectDisposedException) { return false; }
            catch (InvalidOperationException) { return false; }
        }
    }

    public int? ProcessId
    {
        get
        {
            var proc = Volatile.Read(ref _process);
            if (proc is null) return null;
            try { return proc.HasExited ? null : proc.Id; }
            catch (ObjectDisposedException) { return null; }
            catch (InvalidOperationException) { return null; }
        }
    }

    public event Action<string>? StderrReceived;

    public async Task<WorkerReadyInfo> StartAsync(
        string workerExecutablePath,
        byte[]? preferredLuid = null,
        uint? uiPid = null,
        int cacheBudgetMb = 1024,
        string? vsScriptLibPath = null,
        string? pythonExecutablePath = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await StopCoreAsync().ConfigureAwait(false);

            var psi = new ProcessStartInfo(workerExecutablePath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            if (!string.IsNullOrWhiteSpace(vsScriptLibPath))
            {
                psi.Environment["VSSCOPE_VSSCRIPT_LIB"] = vsScriptLibPath.Trim();
            }
            if (!string.IsNullOrWhiteSpace(pythonExecutablePath))
            {
                psi.Environment["VSSCOPE_PYTHON"] = pythonExecutablePath.Trim();
            }

            var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start vsscope-worker.");
            proc.StandardInput.AutoFlush = true;
            _process = proc;
            _stderrPump = Task.Run(() => PumpStderrAsync(proc.StandardError));

            try
            {
                var luidArray = preferredLuid is { Length: 8 }
                    ? Array.ConvertAll(preferredLuid, static b => (int)b)
                    : null;
                var safeBudget = (uint)Math.Clamp(cacheBudgetMb, 64, 16384);
                var initCmd = JsonSerializer.Serialize(
                    new WorkerInitRequest("init", luidArray, uiPid, safeBudget),
                    WorkerJsonContext.Default.WorkerInitRequest);
                await proc.StandardInput.WriteLineAsync(initCmd.AsMemory(), ct).ConfigureAwait(false);
                var line = await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false)
                           ?? throw new EndOfStreamException("vsscope-worker exited before sending ready event.");

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!string.Equals(root.GetProperty("event").GetString(), "ready", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Unexpected worker init reply: {line}");
                }

                byte[]? gpuLuid = null;
                if (root.TryGetProperty("gpu_luid", out var luidEl) && luidEl.ValueKind == JsonValueKind.Array)
                {
                    gpuLuid = new byte[luidEl.GetArrayLength()];
                    for (var i = 0; i < gpuLuid.Length; i++)
                    {
                        gpuLuid[i] = luidEl[i].GetByte();
                    }
                }

                return new WorkerReadyInfo(
                    root.GetProperty("vs_version").GetString() ?? "VapourSynth",
                    root.GetProperty("vs_api_version").GetInt32(),
                    root.GetProperty("vsscript_api_version").GetInt32(),
                    root.TryGetProperty("gpu_name", out var g) ? g.GetString() : null,
                    gpuLuid,
                    root.TryGetProperty("external_memory_supported", out var e) && e.GetBoolean(),
                    root.TryGetProperty("vs_library_path", out var vp) ? vp.GetString() : null);
            }
            catch
            {
                await StopCoreAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ScriptEvalResult> EvalScriptAsync(
        string content,
        string? scriptPath = null,
        string? workingDir = null,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerEvalScriptRequest("eval_script", reqId, content, scriptPath, workingDir),
            WorkerJsonContext.Default.WorkerEvalScriptRequest);

        using var doc = await SendJsonLineAsync(json, ct).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "script_evaluated", reqId);
        var outputs = root.GetProperty("outputs").Deserialize(WorkerJsonContext.Default.OutputDescriptorArray) ?? [];
        return new ScriptEvalResult(root.GetProperty("eval_ms").GetDouble(), outputs);
    }

    public async Task<FrameRenderResult> RenderFrameAsync(
        int outputIndex,
        uint frameNumber,
        RenderViewParams view,
        bool useExternalSurface = false,
        SharedFrameBuffer? shm = null,
        bool includeAllProps = false,
        bool resetExternalSurface = false,
        bool includeHistogram = false,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var shmSnap = shm?.GetSnapshot();
        var json = JsonSerializer.Serialize(
            new WorkerRenderFrameRequest(
                "render_frame",
                reqId,
                outputIndex,
                frameNumber,
                view,
                useExternalSurface,
                resetExternalSurface,
                shmSnap?.Name,
                shmSnap?.Capacity,
                includeAllProps,
                includeHistogram),
            WorkerJsonContext.Default.WorkerRenderFrameRequest);

        using var doc = await SendJsonLineAsync(json, ct).ConfigureAwait(false);
        return ParseFrameRendered(EnsureOkEvent(doc.RootElement, "frame_rendered", reqId));
    }

    public async Task<SnapshotPinnedResult> PinSnapshotAsync(
        int outputIndex,
        uint frameNumber,
        RenderViewParams view,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerPinSnapshotRequest("pin_snapshot", reqId, outputIndex, frameNumber, view),
            WorkerJsonContext.Default.WorkerPinSnapshotRequest);

        using var doc = await SendJsonLineAsync(json, ct).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "snapshot_pinned", reqId);
        return new SnapshotPinnedResult(
            root.GetProperty("width").GetUInt32(),
            root.GetProperty("height").GetUInt32());
    }

    public async Task<FrameRenderResult> RenderCompareAsync(
        bool slotAPinned,
        int outputA,
        uint frameA,
        RenderViewParams viewA,
        int outputB,
        uint frameB,
        RenderViewParams viewB,
        CompareParams compare,
        bool useExternalSurface = false,
        SharedFrameBuffer? shm = null,
        bool includeAllProps = false,
        bool resetExternalSurface = false,
        bool includeHistogram = false,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var shmSnap = shm?.GetSnapshot();
        var json = JsonSerializer.Serialize(
            new WorkerRenderCompareRequest(
                "render_compare",
                reqId,
                slotAPinned,
                outputA,
                frameA,
                viewA,
                outputB,
                frameB,
                viewB,
                compare,
                useExternalSurface,
                resetExternalSurface,
                shmSnap?.Name,
                shmSnap?.Capacity,
                includeAllProps,
                includeHistogram),
            WorkerJsonContext.Default.WorkerRenderCompareRequest);

        using var doc = await SendJsonLineAsync(json, ct).ConfigureAwait(false);
        return ParseFrameRendered(EnsureOkEvent(doc.RootElement, "frame_rendered", reqId));
    }

    private static FrameRenderResult ParseFrameRendered(JsonElement root)
    {
        var color = root.GetProperty("color").Deserialize(WorkerJsonContext.Default.FrameColorProps)
                    ?? new FrameColorProps(null, null, null, null, null, null, null, null, null, null, null, null, null, false);
        FrameColorProps? colorA = root.TryGetProperty("color_a", out var ca) && ca.ValueKind == JsonValueKind.Object
            ? ca.Deserialize(WorkerJsonContext.Default.FrameColorProps)
            : null;
        var props = root.GetProperty("properties").Deserialize(WorkerJsonContext.Default.FramePropertyEntryArray) ?? [];
        var propsA = root.TryGetProperty("properties_a", out var pa) && pa.ValueKind == JsonValueKind.Array
            ? pa.Deserialize(WorkerJsonContext.Default.FramePropertyEntryArray) ?? []
            : [];
        SharedSurfaceInfo? extSurface = root.TryGetProperty("external_surface", out var es) && es.ValueKind == JsonValueKind.Object
            ? es.Deserialize(WorkerJsonContext.Default.SharedSurfaceInfo)
            : null;
        int? shmWritten = root.TryGetProperty("shm_bytes_written", out var sw) && sw.ValueKind == JsonValueKind.Number
            ? sw.GetInt32()
            : null;
        FrameHistogramData? histogram = root.TryGetProperty("histogram", out var hg) && hg.ValueKind == JsonValueKind.Object
            ? hg.Deserialize(WorkerJsonContext.Default.FrameHistogramData)
            : null;

        return new FrameRenderResult(
            root.GetProperty("output_index").GetInt32(),
            root.GetProperty("frame_number").GetUInt32(),
            root.GetProperty("width").GetUInt32(),
            root.GetProperty("height").GetUInt32(),
            root.GetProperty("cache_hit").GetBoolean(),
            root.GetProperty("vs_decode_ms").GetDouble(),
            root.GetProperty("gpu_render_ms").GetDouble(),
            root.GetProperty("total_ms").GetDouble(),
            extSurface,
            shmWritten,
            color,
            props,
            propsA,
            colorA,
            histogram);
    }

    public async Task<PixelSample> SamplePixelAsync(
        int outputIndex,
        uint frameNumber,
        uint x,
        uint y,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerSamplePixelRequest("sample_pixel", reqId, outputIndex, frameNumber, x, y),
            WorkerJsonContext.Default.WorkerSamplePixelRequest);

        using var doc = await SendJsonLineAsync(json, ct).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "pixel_sampled", reqId);
        return root.GetProperty("sample").Deserialize(WorkerJsonContext.Default.PixelSample)
               ?? throw new InvalidOperationException("Worker returned null pixel sample.");
    }

    public async Task<PatchSampleResult> SamplePatchAsync(
        uint cx,
        uint cy,
        uint radius = 7,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerSamplePatchRequest("sample_patch", reqId, cx, cy, radius),
            WorkerJsonContext.Default.WorkerSamplePatchRequest);

        using var doc = await SendJsonLineAsync(json, ct).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "patch_sampled", reqId);
        var b64 = root.GetProperty("rgba_base64").GetString() ?? string.Empty;
        return new PatchSampleResult(
            root.GetProperty("width").GetUInt32(),
            root.GetProperty("height").GetUInt32(),
            Convert.FromBase64String(b64));
    }

    public async Task<ComparePatchesResult> SampleComparePatchesAsync(
        uint cx,
        uint cy,
        uint radius = 7,
        string mode = "wipe",
        string sizeAlign = "uniform_fit",
        bool slotAPinned = false,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerSampleComparePatchesRequest("sample_compare_patches", reqId, cx, cy, radius, mode, sizeAlign, slotAPinned),
            WorkerJsonContext.Default.WorkerSampleComparePatchesRequest);

        using var doc = await SendJsonLineAsync(json, ct).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "compare_patches_sampled", reqId);
        var b64A = root.GetProperty("rgba_a_base64").GetString() ?? string.Empty;
        var b64B = root.GetProperty("rgba_b_base64").GetString() ?? string.Empty;
        static byte[] ReadRgb(JsonElement el) =>
            el.ValueKind == JsonValueKind.Array && el.GetArrayLength() >= 3
                ? [el[0].GetByte(), el[1].GetByte(), el[2].GetByte()]
                : [0, 0, 0];
        return new ComparePatchesResult(
            root.GetProperty("width").GetUInt32(),
            root.GetProperty("height").GetUInt32(),
            Convert.FromBase64String(b64A),
            Convert.FromBase64String(b64B),
            ReadRgb(root.GetProperty("center_a")),
            ReadRgb(root.GetProperty("center_b")));
    }

    public async Task<PngExportResult> ExportPngAsync(
        int outputIndex,
        uint frameNumber,
        string path,
        CropRect? crop = null,
        RenderViewParams? view = null,
        bool burnFrameInfo = false,
        string? frameInfoLabel = null,
        CancellationToken ct = default,
        string bitDepth = "auto",
        string chromaKernel = "bicubic",
        bool errorDiffusionDither = true)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerExportPngRequest(
                "export_png",
                reqId,
                outputIndex,
                frameNumber,
                path,
                crop,
                view,
                burnFrameInfo,
                frameInfoLabel,
                bitDepth,
                chromaKernel,
                errorDiffusionDither),
            WorkerJsonContext.Default.WorkerExportPngRequest);

        using var doc = await SendJsonLineAsync(json, ct).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "png_exported", reqId);
        var pictType = root.TryGetProperty("pict_type", out var ptEl) && ptEl.ValueKind == JsonValueKind.String
            ? ptEl.GetString()
            : null;
        var outBits = root.TryGetProperty("bit_depth", out var bdEl) && bdEl.TryGetByte(out var b) && b > 0
            ? b
            : (byte)8;
        var colorWarning = root.TryGetProperty("color_warning", out var cwEl) && cwEl.ValueKind == JsonValueKind.String
            ? cwEl.GetString()
            : null;
        return new PngExportResult(
            root.GetProperty("path").GetString() ?? path,
            root.GetProperty("width").GetUInt32(),
            root.GetProperty("height").GetUInt32(),
            root.GetProperty("elapsed_ms").GetDouble(),
            pictType,
            outBits,
            colorWarning);
    }

    public async Task<PngExportResult> ExportCompositePngAsync(
        string path,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerExportCompositePngRequest("export_composite_png", reqId, path),
            WorkerJsonContext.Default.WorkerExportCompositePngRequest);

        using var doc = await SendJsonLineAsync(json, ct).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "png_exported", reqId);
        return new PngExportResult(
            root.GetProperty("path").GetString() ?? path,
            root.GetProperty("width").GetUInt32(),
            root.GetProperty("height").GetUInt32(),
            root.GetProperty("elapsed_ms").GetDouble());
    }

    public async Task<AutoCropResult> AutoCropAsync(
        int outputIndex,
        uint sampleCount = 12,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerAutoCropRequest("auto_crop", reqId, outputIndex, sampleCount),
            WorkerJsonContext.Default.WorkerAutoCropRequest);

        using var doc = await SendJsonLineAsync(json, ct, reqId).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "auto_crop_detected", reqId);
        var crop = root.GetProperty("crop").Deserialize(WorkerJsonContext.Default.CropRect) ?? new CropRect(0, 0, 0, 0);
        return new AutoCropResult(
            crop,
            root.GetProperty("sampled_frames").GetUInt32(),
            root.GetProperty("elapsed_ms").GetDouble());
    }

    public async Task<WorstFramesResult> ScanWorstFramesAsync(
        int outputA,
        int outputB,
        int offsetB = 0,
        uint sampleCount = 60,
        uint topK = 10,
        float skipIntroPct = 0.0f,
        float skipOutroPct = 0.0f,
        string metric = "psnr",
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerScanWorstFramesRequest("scan_worst_frames", reqId, outputA, outputB, offsetB, sampleCount, topK, skipIntroPct, skipOutroPct, metric),
            WorkerJsonContext.Default.WorkerScanWorstFramesRequest);

        using var doc = await SendJsonLineAsync(json, ct, reqId).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "worst_frames_scanned", reqId);
        var worst = root.GetProperty("worst").Deserialize(WorkerJsonContext.Default.WorstFrameEntryArray) ?? [];
        var avgSsim = root.TryGetProperty("avg_ssim", out var ssimEl) && ssimEl.ValueKind == JsonValueKind.Number
            ? ssimEl.GetDouble()
            : 1.0;
        return new WorstFramesResult(
            root.GetProperty("sampled_frames").GetUInt32(),
            root.GetProperty("avg_psnr_db").GetDouble(),
            root.GetProperty("elapsed_ms").GetDouble(),
            worst,
            avgSsim);
    }

    public async Task<AlignClipsResult> AlignClipsAsync(
        int outputA,
        int outputB,
        uint frameA,
        int maxTemporalOffset = 120,
        int maxSpatialShift = 8,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerAlignClipsRequest("align_clips", reqId, outputA, outputB, frameA, maxTemporalOffset, maxSpatialShift),
            WorkerJsonContext.Default.WorkerAlignClipsRequest);

        using var doc = await SendJsonLineAsync(json, ct, reqId).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "clips_aligned", reqId);
        var drift = root.TryGetProperty("drift_frames_per_1000", out var dEl) && dEl.ValueKind == JsonValueKind.Number
            ? dEl.GetDouble()
            : 0.0;
        return new AlignClipsResult(
            root.GetProperty("frame_offset_b").GetInt32(),
            (float)root.GetProperty("shift_x").GetDouble(),
            (float)root.GetProperty("shift_y").GetDouble(),
            root.GetProperty("mae_before").GetDouble(),
            root.GetProperty("mae_after").GetDouble(),
            root.GetProperty("elapsed_ms").GetDouble(),
            drift);
    }

    public async Task<ComparisonFramesSampledResult> SampleComparisonFramesAsync(
        int primaryOutput,
        IReadOnlyList<SampleTarget> targets,
        uint startFrame,
        uint endFrame,
        uint normalCount = 6,
        uint darkCount = 2,
        uint lightCount = 2,
        IReadOnlyList<string>? pictureTypes = null,
        bool requireSamePictType = true,
        bool skipCombed = false,
        ulong? seed = null,
        uint minSpacing = 0,
        IReadOnlyList<uint>? excludeFrames = null,
        bool timeSync = false,
        CancellationToken ct = default,
        string pictTypeScope = "primary",
        uint motionCount = 0,
        byte? maxIFramePct = null)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerSampleComparisonFramesRequest(
                "sample_comparison_frames",
                reqId,
                primaryOutput,
                [.. targets],
                startFrame,
                endFrame,
                normalCount,
                darkCount,
                lightCount,
                pictureTypes is null ? [] : [.. pictureTypes],
                requireSamePictType,
                skipCombed,
                seed,
                minSpacing,
                excludeFrames is { Count: > 0 } ? [.. excludeFrames] : null,
                timeSync,
                pictTypeScope,
                motionCount,
                maxIFramePct),
            WorkerJsonContext.Default.WorkerSampleComparisonFramesRequest);

        using var doc = await SendJsonLineAsync(json, ct, reqId).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "comparison_frames_sampled", reqId);
        var frames = root.GetProperty("frames").Deserialize(WorkerJsonContext.Default.SampledComparisonFrameArray) ?? [];
        return new ComparisonFramesSampledResult(
            root.GetProperty("probed_count").GetUInt32(),
            root.GetProperty("elapsed_ms").GetDouble(),
            frames);
    }

    public async Task<DirtyEdgesScannedResult> ScanDirtyEdgesAsync(
        int outputIndex,
        uint sampleCount = 12,
        uint maxEdgeLines = 4,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerScanDirtyEdgesRequest("scan_dirty_edges", reqId, outputIndex, sampleCount, maxEdgeLines),
            WorkerJsonContext.Default.WorkerScanDirtyEdgesRequest);

        using var doc = await SendJsonLineAsync(json, ct, reqId).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "dirty_edges_scanned", reqId);
        var report = root.GetProperty("report").Deserialize(WorkerJsonContext.Default.DirtyEdgeReport)
                     ?? throw new InvalidOperationException("Worker returned null dirty-edge report.");
        return new DirtyEdgesScannedResult(root.GetProperty("elapsed_ms").GetDouble(), report);
    }

    public async Task<MarkerFoundResult> FindNextMarkerAsync(
        int outputIndex,
        uint startFrame,
        int direction,
        string mode,
        uint maxScan = 600,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerFindNextMarkerRequest("find_next_marker", reqId, outputIndex, startFrame, direction, mode, maxScan),
            WorkerJsonContext.Default.WorkerFindNextMarkerRequest);

        using var doc = await SendJsonLineAsync(json, ct, reqId).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "marker_found", reqId);
        uint? frame = root.TryGetProperty("frame_number", out var fn) && fn.ValueKind == JsonValueKind.Number
            ? fn.GetUInt32()
            : null;
        string? label = root.TryGetProperty("label", out var lb) && lb.ValueKind == JsonValueKind.String
            ? lb.GetString()
            : null;
        return new MarkerFoundResult(
            frame,
            label,
            root.GetProperty("scanned_frames").GetUInt32(),
            root.GetProperty("elapsed_ms").GetDouble());
    }

    public async Task<PluginsIntrospectedResult> IntrospectPluginsAsync(CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerIntrospectPluginsRequest("introspect_plugins", reqId),
            WorkerJsonContext.Default.WorkerIntrospectPluginsRequest);

        using var doc = await SendJsonLineAsync(json, ct).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "plugins_introspected", reqId);
        var plugins = root.GetProperty("plugins").Deserialize(WorkerJsonContext.Default.PluginDescriptorArray) ?? [];
        return new PluginsIntrospectedResult(
            root.GetProperty("plugin_count").GetInt32(),
            root.GetProperty("elapsed_ms").GetDouble(),
            plugins);
    }

    public async Task<ScriptDiagnosticsResult> DiagnoseScriptAsync(
        string content,
        string? filename = null,
        CancellationToken ct = default)
    {
        var reqId = Interlocked.Increment(ref _nextRequestId);
        var json = JsonSerializer.Serialize(
            new WorkerDiagnoseScriptRequest("diagnose_script", reqId, content, filename),
            WorkerJsonContext.Default.WorkerDiagnoseScriptRequest);

        using var doc = await SendJsonLineAsync(json, ct).ConfigureAwait(false);
        var root = EnsureOkEvent(doc.RootElement, "script_diagnosed", reqId);
        var diags = root.GetProperty("diagnostics").Deserialize(WorkerJsonContext.Default.ScriptDiagnosticArray) ?? [];
        return new ScriptDiagnosticsResult(
            root.GetProperty("elapsed_ms").GetDouble(),
            diags);
    }

    private static JsonElement EnsureOkEvent(JsonElement root, string expectedEvent, long expectedRequestId)
    {
        var ev = root.GetProperty("event").GetString();
        if (string.Equals(ev, expectedEvent, StringComparison.Ordinal))
        {
            if (root.TryGetProperty("request_id", out var rid)
                && rid.ValueKind == JsonValueKind.Number
                && rid.TryGetInt64(out var actualId)
                && actualId != 0
                && actualId != expectedRequestId)
            {
                throw new InvalidOperationException(
                    $"Worker IPC out of sync (expected request_id {expectedRequestId}, got {actualId}).");
            }
            return root;
        }
        var message = root.TryGetProperty("message", out var msg) ? msg.GetString() : $"Unexpected worker event: {ev}";
        throw new InvalidOperationException(message);
    }

    private async Task<JsonDocument> SendJsonLineAsync(string json, CancellationToken ct, long requestId = 0)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_pendingDrain is not null)
            {
                try { await _pendingDrain.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { }
                _pendingDrain = null;
            }

            ct.ThrowIfCancellationRequested();
            var proc = Volatile.Read(ref _process);
            bool alive;
            try { alive = proc is not null && !proc.HasExited; }
            catch (ObjectDisposedException) { alive = false; }
            catch (InvalidOperationException) { alive = false; }
            if (!alive || proc is null)
            {
                throw new InvalidOperationException("vsscope-worker is not running.");
            }

            await proc.StandardInput.WriteLineAsync(json.AsMemory(), CancellationToken.None).ConfigureAwait(false);
            var readTask = proc.StandardOutput.ReadLineAsync();
            string? line;
            if (ct.CanBeCanceled)
            {
                try
                {
                    line = await readTask.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Notify the worker's dedicated stdin reader thread to abort this exact request immediately.
                    try
                    {
                        proc.StandardInput.WriteLine($"{{\"cmd\":\"cancel_op\",\"request_id\":{requestId}}}");
                        proc.StandardInput.Flush();
                    }
                    catch { }
                    _pendingDrain = readTask;
                    throw;
                }
            }
            else
            {
                line = await readTask.ConfigureAwait(false);
            }

            if (line is null)
            {
                throw new EndOfStreamException("vsscope-worker crashed or closed stdout.");
            }
            return JsonDocument.Parse(line);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PumpStderrAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                try { StderrReceived?.Invoke(line); } catch { }
            }
        }
        catch
        {
        }
    }

    public void ForceKill()
    {
        var drain = Interlocked.Exchange(ref _pendingDrain, null);
        if (drain is not null)
        {
            _ = drain.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        var proc = Interlocked.Exchange(ref _process, null);
        if (proc is null) return;
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch { }
        finally
        {
            try { proc.Dispose(); } catch { }
        }
    }

    private async Task StopCoreAsync()
    {
        var drain = Interlocked.Exchange(ref _pendingDrain, null);
        if (drain is not null)
        {
            _ = drain.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        var proc = Interlocked.Exchange(ref _process, null);
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                using var shutdownCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
                try
                {
                    await proc.StandardInput.WriteLineAsync("""{"cmd":"shutdown"}""".AsMemory(), shutdownCts.Token).ConfigureAwait(false);
                    await proc.WaitForExitAsync(shutdownCts.Token).ConfigureAwait(false);
                }
                catch { }
            }
        }
        finally
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
            try { proc.Dispose(); } catch { }
        }

        if (_stderrPump is not null)
        {
            try { await _stderrPump.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
            _stderrPump = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var acquired = false;
        try
        {
            acquired = await _gate.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            if (acquired)
            {
                await StopCoreAsync().ConfigureAwait(false);
            }
            else
            {
                // A hung request holds _gate; force-kill worker so teardown never deadlocks.
                ForceKill();
            }
        }
        catch
        {
            ForceKill();
        }
        finally
        {
            if (acquired)
            {
                _gate.Release();
                _gate.Dispose();
            }
        }
    }
}
