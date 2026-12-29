using System.Diagnostics;
using System.Runtime.InteropServices;
using VSScope.Core;
using Xunit;

namespace VSScope.Tests;

[Trait("Category", "Integration")]
public sealed partial class WorkerIpcTests
{
    private static string LocateWorker()
    {
        var exe = OperatingSystem.IsWindows() ? "vsscope-worker.exe" : "vsscope-worker";
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var release = Path.Combine(dir.FullName, "target", "release", exe);
            if (File.Exists(release)) return release;
            var debug = Path.Combine(dir.FullName, "target", "debug", exe);
            if (File.Exists(debug)) return debug;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate {exe}. Build Rust workspace first.");
    }

    [Fact]
    public async Task EndToEnd_ZeroCopyExternalSurface_ShmFallback_Pipette_And_CrashRecovery()
    {
        var workerPath = LocateWorker();
        await using var client = new WorkerClient();
        using var shm = new SharedFrameBuffer();

        var ready = await client.StartAsync(workerPath, uiPid: (uint)Environment.ProcessId);
        Assert.False(string.IsNullOrWhiteSpace(ready.VsVersion));
        Assert.True(client.IsRunning);

        // Verify non-null 8-byte GPU LUID round-trip serialization (must serialize as JSON integer array, not Base64)
        if (ready.GpuLuid is { Length: 8 } realLuid)
        {
            var readyWithLuid = await client.StartAsync(workerPath, preferredLuid: realLuid, uiPid: (uint)Environment.ProcessId);
            Assert.Equal(realLuid, readyWithLuid.GpuLuid);
        }

        const string script = """
            import vapoursynth as vs
            from vsview import set_output

            core = vs.core
            clip = core.std.BlankClip(width=320, height=180, format=vs.YUV420P10, length=10, color=[580, 490, 560])
            clip = clip.std.SetFrameProps(_Matrix=9, _Transfer=16, _Primaries=9, _Range=0, _ChromaLocation=2)
            set_output(clip, "UHD HDR10 Sample")
            """;

        var eval = await client.EvalScriptAsync(script, "test.vpy");
        Assert.Single(eval.Outputs);
        Assert.Equal("UHD HDR10 Sample", eval.Outputs[0].Name);

        // 1. Verify zero-copy external GPU surface export on Windows
        if (OperatingSystem.IsWindows() && ready.ExternalMemorySupported)
        {
            var extRendered = await client.RenderFrameAsync(
                0,
                0,
                new RenderViewParams(ToneMapMode: "bt2390", TargetPeakNits: 203.0f),
                useExternalSurface: true,
                includeAllProps: true);
            Assert.NotNull(extRendered.ExternalSurface);
            Assert.Null(extRendered.ShmBytesWritten);
            Assert.NotEqual(0UL, extRendered.ExternalSurface!.Handle);
            Assert.True(extRendered.ExternalSurface.KeyedMutex);
            Assert.Equal(320u, extRendered.ExternalSurface.Width);
            Assert.Equal(180u, extRendered.ExternalSurface.Height);
            CloseHandle((IntPtr)extRendered.ExternalSurface.Handle);
        }

        // 2. Verify SHM fallback RGBA8 path
        var frameBytes = 320 * 180 * 4;
        shm.EnsureCapacity(frameBytes);

        var rendered = await client.RenderFrameAsync(
            0,
            0,
            new RenderViewParams(ToneMapMode: "bt2390", TargetPeakNits: 203.0f),
            useExternalSurface: false,
            shm: shm,
            includeAllProps: true);
        Assert.Equal(frameBytes, rendered.ShmBytesWritten);
        Assert.Equal(16, rendered.Color.Transfer);
        Assert.Contains(rendered.Properties, p => p.Key == "_ChromaLocation" && p.Value == "2");

        var rgba = shm.ReadBytes(frameBytes);
        Assert.Equal(255, rgba[3]);
        Assert.True(rgba[0] > 0 || rgba[1] > 0 || rgba[2] > 0);

        // 3. Verify bit-exact 10-bit pipette
        var sample = await client.SamplePixelAsync(0, 0, 160, 90);
        Assert.Equal("YUV", sample.ColorFamily);
        Assert.Equal(10u, sample.BitsPerSample);
        Assert.Equal(580.0, sample.Planes[0].Raw);
        Assert.Equal(490.0, sample.Planes[1].Raw);
        Assert.Equal(560.0, sample.Planes[2].Raw);

        // 4. Crash isolation gate: forcibly kill worker, confirm clean error and full recovery.
        var pid = client.ProcessId!.Value;
        Process.GetProcessById(pid).Kill(entireProcessTree: true);
        await Assert.ThrowsAnyAsync<Exception>(() => client.SamplePixelAsync(0, 0, 0, 0));

        var recovered = await client.StartAsync(workerPath, uiPid: (uint)Environment.ProcessId);
        Assert.True(client.IsRunning);
        Assert.NotEqual(pid, client.ProcessId);
        Assert.False(string.IsNullOrWhiteSpace(recovered.VsVersion));

        var evalAfter = await client.EvalScriptAsync(script, "recovered.vpy");
        Assert.Single(evalAfter.Outputs);
    }

    [Fact]
    public async Task Compare_MixedResolution_Wipe_Diff_SideBySide_And_PinSnapshot_IPC()
    {
        var workerPath = LocateWorker();
        await using var client = new WorkerClient();
        using var shm = new SharedFrameBuffer();

        var ready = await client.StartAsync(workerPath, uiPid: (uint)Environment.ProcessId);
        const string script = """
            import vapoursynth as vs
            from vsview import set_output
            core = vs.core
            a = core.std.BlankClip(width=160, height=90, format=vs.RGB24, length=4, color=[30, 60, 90])
            b = core.std.BlankClip(width=320, height=180, format=vs.RGB24, length=4, color=[210, 120, 40])
            set_output(a, "LowRes A", index=0)
            set_output(b, "HighRes B", index=1)
            """;

        var eval = await client.EvalScriptAsync(script, "compare.vpy");
        Assert.Equal(2, eval.Outputs.Count);

        var view = new RenderViewParams();
        shm.EnsureCapacity(640 * 180 * 4);

        // 1. Mixed-resolution Wipe via SHM
        var wipe = await client.RenderCompareAsync(
            slotAPinned: false,
            outputA: 0, frameA: 0, viewA: view,
            outputB: 1, frameB: 0, viewB: view,
            compare: new CompareParams("wipe", 0.5f, "absolute", 1.0f, false),
            useExternalSurface: false,
            shm: shm);
        Assert.Equal(320u, wipe.Width);
        Assert.Equal(180u, wipe.Height);
        var px = shm.ReadBytes(320 * 180 * 4);
        Assert.Equal(30, px[10 * 4]);
        Assert.Equal(210, px[300 * 4]);

        // 2. Pin Slot A in VRAM and compare via Zero-Copy External Surface on Windows
        var pinned = await client.PinSnapshotAsync(0, 0, view);
        Assert.Equal(160u, pinned.Width);
        Assert.Equal(90u, pinned.Height);

        if (OperatingSystem.IsWindows() && ready.ExternalMemorySupported)
        {
            var extCmp = await client.RenderCompareAsync(
                slotAPinned: true,
                outputA: 0, frameA: 0, viewA: view,
                outputB: 1, frameB: 0, viewB: view,
                compare: new CompareParams("difference", 0.5f, "heatmap", 4.0f, false),
                useExternalSurface: true);
            Assert.NotNull(extCmp.ExternalSurface);
            Assert.Equal(320u, extCmp.ExternalSurface!.Width);
            Assert.Equal(180u, extCmp.ExternalSurface.Height);
            CloseHandle((IntPtr)extCmp.ExternalSurface.Handle);
        }

        // 3. Deterministic zimg PNG export with crop + GPU Loupe patch readback via IPC
        var tmpPng = Path.Combine(Path.GetTempPath(), $"vsscope_ipc_{Guid.NewGuid():N}.png");
        try
        {
            var exported = await client.ExportPngAsync(1, 0, tmpPng, new CropRect(10, 10, 5, 5));
            Assert.Equal(300u, exported.Width);
            Assert.Equal(170u, exported.Height);
            Assert.True(File.Exists(tmpPng));
            var header = (await File.ReadAllBytesAsync(tmpPng))[..8];
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, header);
        }
        finally
        {
            if (File.Exists(tmpPng)) File.Delete(tmpPng);
        }

        var patch = await client.SamplePatchAsync(160, 90, radius: 7);
        Assert.Equal(15u, patch.Width);
        Assert.Equal(15u, patch.Height);
        Assert.Equal(15 * 15 * 4, patch.Rgba.Length);

        // 4. SizeAlign (center_1to1) + Boost diff (-1) + Dual A|B ComparePatches + Composite PNG IPC
        var centered = await client.RenderCompareAsync(
            slotAPinned: false,
            outputA: 0, frameA: 0, viewA: view,
            outputB: 1, frameB: 0, viewB: view,
            compare: new CompareParams("wipe", 1.0f, "absolute", 1.0f, false, "center_1to1"),
            useExternalSurface: false,
            shm: shm);
        Assert.Equal(320u, centered.Width);
        Assert.Equal(180u, centered.Height);
        var centeredPx = shm.ReadBytes(320 * 180 * 4);
        // Outside centered 160x90 (x in [80..240), y in [45..135)) must be black pad
        Assert.Equal(0, centeredPx[(90 * 320 + 10) * 4]);
        Assert.Equal(30, centeredPx[(90 * 320 + 160) * 4]);

        var dualPatches = await client.SampleComparePatchesAsync(
            cx: 160, cy: 90, radius: 4, mode: "wipe", sizeAlign: "center_1to1", slotAPinned: false);
        Assert.Equal(9u, dualPatches.Width);
        Assert.Equal(9u, dualPatches.Height);
        Assert.Equal(new byte[] { 30, 60, 90 }, dualPatches.CenterA);
        Assert.Equal(new byte[] { 210, 120, 40 }, dualPatches.CenterB);

        var tmpComposite = Path.Combine(Path.GetTempPath(), $"vsscope_composite_{Guid.NewGuid():N}.png");
        try
        {
            var comp = await client.ExportCompositePngAsync(tmpComposite);
            Assert.Equal(320u, comp.Width);
            Assert.Equal(180u, comp.Height);
            Assert.True(File.Exists(tmpComposite));
            var header = (await File.ReadAllBytesAsync(tmpComposite))[..8];
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, header);
        }
        finally
        {
            if (File.Exists(tmpComposite)) File.Delete(tmpComposite);
        }
    }

    [Fact]
    public async Task AutoCrop_And_PluginIntrospection_IPC()
    {
        var workerPath = LocateWorker();
        await using var client = new WorkerClient();
        await client.StartAsync(workerPath, uiPid: (uint)Environment.ProcessId);

        var plugins = await client.IntrospectPluginsAsync();
        Assert.True(plugins.PluginCount >= 2);
        Assert.Contains(plugins.Plugins, p => p.Namespace == "std" && p.Functions.Any(f => f.Name == "Crop"));
        Assert.Contains(plugins.Plugins, p => p.Namespace == "resize" && p.Functions.Any(f => f.Name == "Bicubic"));

        const string letterbox = """
            import vapoursynth as vs
            core = vs.core
            inner = core.std.BlankClip(width=280, height=140, format=vs.YUV420P8, length=24, color=[180, 128, 128])
            clip = inner.std.AddBorders(left=20, right=20, top=16, bottom=24, color=[16, 128, 128])
            clip.set_output(0)
            """;

        await client.EvalScriptAsync(letterbox, "letterbox.vpy");
        var detected = await client.AutoCropAsync(0, sampleCount: 6);
        Assert.Equal(new CropRect(20, 20, 16, 24), detected.Crop);
        Assert.True(detected.SampledFrames >= 1);

        const string analysisScript = """
            import vapoursynth as vs
            core = vs.core
            a = core.std.BlankClip(width=160, height=90, format=vs.YUV420P8, length=10, color=[100, 128, 128])
            bad = core.std.BlankClip(width=160, height=90, format=vs.YUV420P8, length=1, color=[220, 128, 128])
            b = a[:5] + bad + a[6:]
            a.set_output(0)
            b.set_output(1)
            """;
        await client.EvalScriptAsync(analysisScript, "worst.vpy");
        var worst = await client.ScanWorstFramesAsync(0, 1, offsetB: 0, sampleCount: 10, topK: 3);
        Assert.Equal(10u, worst.SampledFrames);
        Assert.Equal(5u, worst.Worst[0].FrameA);
        Assert.True(worst.Worst[0].Mae > 100.0);

        var align = await client.AlignClipsAsync(0, 1, frameA: 2, maxTemporalOffset: 2, maxSpatialShift: 2);
        Assert.Equal(0, align.FrameOffsetB);

        var sampled = await client.SampleComparisonFramesAsync(
            primaryOutput: 0,
            targets: [new SampleTarget(0, 0), new SampleTarget(1, 0)],
            startFrame: 0,
            endFrame: 9,
            normalCount: 2,
            darkCount: 1,
            lightCount: 0,
            pictureTypes: [],
            requireSamePictType: false,
            skipCombed: false);
        Assert.Equal(3, sampled.Frames.Count);
        Assert.True(sampled.ProbedCount >= 3);

        var dirtyScan = await client.ScanDirtyEdgesAsync(0, sampleCount: 6, maxEdgeLines: 4);
        Assert.True(dirtyScan.Report.SampledFrames >= 4);
        Assert.Equal(0u, dirtyScan.Report.DirtyLeft);

        var diagBad = await client.DiagnoseScriptAsync("import vapoursynth as vs\ncore = vs.core\nc = core.std.NoSuchFunc()\nc.set_output(0)\n", "diag.vpy");
        Assert.Contains(diagBad.Diagnostics, d => d.Severity == "warning" && d.Message.Contains("NoSuchFunc"));

        var diagKw = await client.DiagnoseScriptAsync("import vapoursynth as vs\ncore = vs.core\nc = core.std.BlankClip()\nc = core.std.CropRel(c, lef=2, right=3)\nc.set_output(0)\n", "kw.vpy");
        Assert.Contains(diagKw.Diagnostics, d => d.Message.Contains("Unknown argument 'lef'") && d.QuickFixReplacement == "left");
        Assert.Contains(diagKw.Diagnostics, d => d.Message.Contains("Odd crop value 'right=3'") && d.QuickFixReplacement == "4");

        // SSIM worst scan + seeded sampling with exclude & burn-in GPU export
        var worstSsim = await client.ScanWorstFramesAsync(0, 1, offsetB: 0, sampleCount: 10, topK: 3, skipIntroPct: 10f, skipOutroPct: 10f, metric: "ssim");
        Assert.True(worstSsim.AvgSsim <= 1.0 && worstSsim.AvgSsim > 0.0);
        Assert.Equal(5u, worstSsim.Worst[0].FrameA);

        var seeded = await client.SampleComparisonFramesAsync(
            primaryOutput: 0,
            targets: [new SampleTarget(0, 0), new SampleTarget(1, 0)],
            startFrame: 0,
            endFrame: 9,
            normalCount: 2,
            darkCount: 0,
            lightCount: 0,
            seed: 99,
            minSpacing: 2,
            excludeFrames: [0, 5],
            timeSync: true);
        Assert.DoesNotContain(seeded.Frames, f => f.FrameNumber is 0 or 5);

        var burnPng = Path.Combine(Path.GetTempPath(), $"vsscope_burn_{Guid.NewGuid():N}.png");
        try
        {
            var expBurn = await client.ExportPngAsync(
                0,
                0,
                burnPng,
                crop: null,
                view: new RenderViewParams(ToneMapMode: "bt2390", TargetPeakNits: 203.0f),
                burnFrameInfo: true,
                frameInfoLabel: "TEST | #0");
            Assert.Equal(160u, expBurn.Width);
            Assert.Equal(90u, expBurn.Height);
            Assert.True(File.Exists(burnPng));
        }
        finally
        {
            if (File.Exists(burnPng)) File.Delete(burnPng);
        }

        var diagSyn = await client.DiagnoseScriptAsync("def broken(\n", "syn.vpy");
        Assert.Contains(diagSyn.Diagnostics, d => d.Severity == "error");
    }

    [Fact]
    public async Task Worker_SurvivesStdoutPrint_Gray8PngExport_And_ResetExternalSurface()
    {
        var workerPath = LocateWorker();
        await using var client = new WorkerClient();
        using var shm = new SharedFrameBuffer();

        var ready = await client.StartAsync(workerPath, uiPid: (uint)Environment.ProcessId);

        const string script = """
            import vapoursynth as vs
            print("STDOUT NOISE FROM USER SCRIPT — MUST NOT CORRUPT IPC!")
            core = vs.core
            clip = core.std.BlankClip(width=160, height=90, format=vs.GRAY8, length=4, color=[128])
            clip.set_output(0)
            """;

        var eval = await client.EvalScriptAsync(script, "gray_stdout.vpy");
        Assert.Single(eval.Outputs);
        Assert.Equal("Gray8", eval.Outputs[0].FormatName);

        // 1. SHM render works even after script printed to stdout
        shm.EnsureCapacity(160 * 90 * 4);
        var rendered = await client.RenderFrameAsync(0, 0, new RenderViewParams(), useExternalSurface: false, shm: shm);
        Assert.Equal(160 * 90 * 4, rendered.ShmBytesWritten);

        // 2. GRAY8 PNG export succeeds (no matrix_in/chromaloc_in error in zimg)
        var tmpPng = Path.Combine(Path.GetTempPath(), $"vsscope_gray_{Guid.NewGuid():N}.png");
        try
        {
            var exported = await client.ExportPngAsync(0, 0, tmpPng);
            Assert.Equal(160u, exported.Width);
            Assert.Equal(90u, exported.Height);
            Assert.True(File.Exists(tmpPng));
        }
        finally
        {
            if (File.Exists(tmpPng)) File.Delete(tmpPng);
        }

        // 3. Zero-copy reopen via reset_external_surface allocates a fresh surface_id & valid handle
        if (OperatingSystem.IsWindows() && ready.ExternalMemorySupported)
        {
            var ext1 = await client.RenderFrameAsync(0, 0, new RenderViewParams(), useExternalSurface: true, resetExternalSurface: false);
            Assert.NotNull(ext1.ExternalSurface);
            var id1 = ext1.ExternalSurface!.SurfaceId;
            CloseHandle((IntPtr)ext1.ExternalSurface.Handle);

            var ext2 = await client.RenderFrameAsync(0, 1, new RenderViewParams(), useExternalSurface: true, resetExternalSurface: true);
            Assert.NotNull(ext2.ExternalSurface);
            Assert.NotEqual(id1, ext2.ExternalSurface!.SurfaceId);
            Assert.NotEqual(0UL, ext2.ExternalSurface.Handle);
            CloseHandle((IntPtr)ext2.ExternalSurface.Handle);
        }
    }

    [Fact]
    public async Task ExportPng_ReturnsPictTypeAndHdr16Bit_And_SampleSupportsSecondaryScope()
    {
        var workerPath = LocateWorker();

        await using var client = new WorkerClient();
        await client.StartAsync(workerPath);

        const string script = """
import vapoursynth as vs
core = vs.core
hdr = core.std.BlankClip(width=64, height=40, format=vs.YUV420P10, length=20, color=[512, 512, 512]).std.SetFrameProps(
    _Matrix=9, _Transfer=16, _Primaries=9, _Range=0, _ChromaLocation=2, _PictType="I"
)
enc = (
    core.std.BlankClip(width=64, height=40, format=vs.YUV420P8, length=10, color=[128, 128, 128]).std.SetFrameProps(
        _Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0, _PictType="B"
    )
    + core.std.BlankClip(width=64, height=40, format=vs.YUV420P8, length=10, color=[128, 128, 128]).std.SetFrameProps(
        _Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0, _PictType="P"
    )
)
hdr.set_output(0)
enc.set_output(1)
""";
        var eval = await client.EvalScriptAsync(script, "hdr_ipc_test.vpy");
        Assert.Equal(2, eval.Outputs.Count);

        var tmpHdr = Path.Combine(Path.GetTempPath(), $"vsscope_ipc_hdr_{Guid.NewGuid():N}.png");
        var tmpSdr = Path.Combine(Path.GetTempPath(), $"vsscope_ipc_sdr_{Guid.NewGuid():N}.png");
        try
        {
            var hdrRes = await client.ExportPngAsync(0, 0, tmpHdr, bitDepth: "auto", chromaKernel: "lanczos", errorDiffusionDither: true);
            Assert.Equal("I", hdrRes.PictType);
            Assert.Equal((byte)16, hdrRes.BitDepth);
            Assert.Null(hdrRes.ColorWarning);

            var sdrRes = await client.ExportPngAsync(1, 0, tmpSdr, bitDepth: "auto", chromaKernel: "bicubic", errorDiffusionDither: true);
            Assert.Equal("B", sdrRes.PictType);
            Assert.Equal((byte)8, sdrRes.BitDepth);
            Assert.Null(sdrRes.ColorWarning);
        }
        finally
        {
            if (File.Exists(tmpHdr)) File.Delete(tmpHdr);
            if (File.Exists(tmpSdr)) File.Delete(tmpSdr);
        }

        var targets = new[] { new SampleTarget(0, 0), new SampleTarget(1, 0) };
        var sampled = await client.SampleComparisonFramesAsync(
            primaryOutput: 0,
            targets: targets,
            startFrame: 0,
            endFrame: 19,
            normalCount: 4,
            darkCount: 0,
            lightCount: 0,
            pictureTypes: ["B"],
            requireSamePictType: false,
            skipCombed: false,
            seed: 42,
            pictTypeScope: "secondary_only");
        Assert.Equal(4, sampled.Frames.Count);
        Assert.All(sampled.Frames, f => Assert.True(f.FrameNumber < 10));
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
