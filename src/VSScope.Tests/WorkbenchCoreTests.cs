using VSScope.Core;
using Xunit;

namespace VSScope.Tests;

public sealed class WorkbenchCoreTests
{
    [Fact]
    public async Task LatestWinsScheduler_CoalescesRapidBurstsToLatest()
    {
        var executed = new List<int>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var scheduler = new LatestWinsScheduler<int>(async (item, _) =>
        {
            if (item == 1)
            {
                await gate.Task;
            }
            lock (executed)
            {
                executed.Add(item);
                if (item == 20) done.TrySetResult();
            }
        });

        scheduler.Schedule(1);
        for (var i = 2; i <= 20; i++)
        {
            scheduler.Schedule(i);
        }

        gate.SetResult();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal([1, 20], executed);
    }

    [Fact]
    public void ScriptPipeline_ExtractsNodes_BuildsPreview_AndParsesErrorLine()
    {
        const string script = """
            import vapoursynth as vs
            core = vs.core
            src = core.std.BlankClip(width=640, height=360, format=vs.YUV420P8)
            cropped = src.std.Crop(left=2, right=2)
            denoised = cropped.std.BoxBlur()
            denoised.set_output(0)
            """;

        var nodes = ScriptPipeline.ExtractNodes(script);
        Assert.Equal(3, nodes.Count);
        Assert.Equal("src", nodes[0].Name);
        Assert.Equal(3, nodes[0].LineNumber);
        Assert.False(nodes[0].IsOutputTarget);
        Assert.Equal("cropped", nodes[1].Name);
        Assert.False(nodes[1].IsOutputTarget);
        Assert.Equal("denoised", nodes[2].Name);
        Assert.True(nodes[2].IsOutputTarget);

        // No set_output present -> must not recurse infinitely; last node or none cleanly handled
        const string noOutput = "import vapoursynth as vs\ncore = vs.core\nsrc = core.std.BlankClip()\nflt = src.std.BoxBlur()\n";
        var noOutNodes = ScriptPipeline.ExtractNodes(noOutput);
        Assert.Equal(2, noOutNodes.Count);
        Assert.False(noOutNodes[0].IsOutputTarget);
        Assert.True(noOutNodes[1].IsOutputTarget);

        var atLine4 = ScriptPipeline.FindNodeAtOrBeforeLine(script, 4);
        Assert.NotNull(atLine4);
        Assert.Equal("cropped", atLine4!.Name);

        var preview = ScriptPipeline.BuildNodePreviewScript(script, atLine4);
        Assert.Contains("cropped", preview);
        Assert.DoesNotContain("denoised = cropped.std.BoxBlur()", preview);

        const string multiline = """
            import vapoursynth as vs
            core = vs.core
            src = core.std.BlankClip(
                width=640,
                height=360,
                format=vs.YUV420P8
            )
            after = src.std.BoxBlur()
            """;
        var multiNode = ScriptPipeline.FindNodeAtOrBeforeLine(multiline, 3)!;
        var multiPreview = ScriptPipeline.BuildNodePreviewScript(multiline, multiNode);
        Assert.Contains("format=vs.YUV420P8", multiPreview);
        Assert.DoesNotContain("after = src.std.BoxBlur()", multiPreview);

        Assert.True(ScriptPipeline.TryParseErrorLine("File \"test.vpy\", line 4, in <module>\nNameError: x", out var errLine));
        Assert.Equal(4, errLine);
        Assert.True(ScriptPipeline.TryParseErrorLine("[ERROR] 第 12 行语法错误", out var cnLine));
        Assert.Equal(12, cnLine);
    }

    [Fact]
    public void VideoMetrics_FormatsTimecodeSarAndColorSummary()
    {
        Assert.Equal("00:00:01.001", VideoMetrics.FormatTimecode(24, 24000, 1001));
        Assert.Equal("VFR", VideoMetrics.FormatFps(0, 0));
        Assert.Equal(1.185, VideoMetrics.ComputeSarRatio(32, 27), precision: 3);

        var hdr = new FrameColorProps(9, 0, 16, 9, 2, 0, 1, 1, "B", 1000f, 400f, 1000f, 0.005f, true);
        var summary = VideoMetrics.FormatColorSummary(hdr, 3840, 2160, isRgb: false);
        Assert.Contains("BT.2020 NCL", summary);
        Assert.Contains("PQ", summary);
        Assert.Contains("Top-Left", summary);
        Assert.Contains("DV RPU", summary);
        Assert.False(VideoMetrics.IsDolbyVisionProfile5Likely(hdr));

        var dv5 = hdr with { Transfer = 2 };
        Assert.True(VideoMetrics.IsDolbyVisionProfile5Likely(dv5));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Worker_MultiOutputSwitch_And_NodePreviewScript()
    {
        var exe = OperatingSystem.IsWindows() ? "vsscope-worker.exe" : "vsscope-worker";
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? workerPath = null;
        while (dir is not null)
        {
            var release = Path.Combine(dir.FullName, "target", "release", exe);
            if (File.Exists(release)) { workerPath = release; break; }
            var debug = Path.Combine(dir.FullName, "target", "debug", exe);
            if (File.Exists(debug)) { workerPath = debug; break; }
            dir = dir.Parent;
        }
        Assert.NotNull(workerPath);

        const string script = """
            import vapoursynth as vs
            from vsview import set_output
            core = vs.core
            src = core.std.BlankClip(width=160, height=90, format=vs.YUV420P8, length=5, color=[100, 128, 128])
            bright = core.std.BlankClip(width=160, height=90, format=vs.YUV420P8, length=5, color=[200, 128, 128])
            set_output(src, "Source", index=0)
            set_output(bright, "Bright", index=1)
            """;

        await using var client = new WorkerClient();
        await client.StartAsync(workerPath!, uiPid: (uint)Environment.ProcessId);

        var eval = await client.EvalScriptAsync(script, "multi.vpy");
        Assert.Equal(2, eval.Outputs.Count);
        Assert.Equal("Source", eval.Outputs[0].Name);
        Assert.Equal("Bright", eval.Outputs[1].Name);

        var s0 = await client.SamplePixelAsync(0, 0, 10, 10);
        var s1 = await client.SamplePixelAsync(1, 0, 10, 10);
        Assert.Equal(100.0, s0.Planes[0].Raw);
        Assert.Equal(200.0, s1.Planes[0].Raw);

        var node = ScriptPipeline.FindNodeAtOrBeforeLine(script, 4)!;
        Assert.Equal("src", node.Name);
        var nodeEval = await client.EvalScriptAsync(ScriptPipeline.BuildNodePreviewScript(script, node), "node.vpy");
        Assert.Single(nodeEval.Outputs);
        Assert.Equal("src @ L4", nodeEval.Outputs[0].Name);
    }

    [Fact]
    public void Crop_Scening_And_Basket_Helpers()
    {
        var odd = new CropRect(3, 2, 1, 2);
        var check = CropHelper.Validate(odd, 1920, 1080, subsamplingW: 1, subsamplingH: 1);
        Assert.True(check.IsValid);
        Assert.False(check.ParityAligned);
        Assert.NotNull(check.Warning);

        var aligned = CropHelper.AlignToSubsampling(odd, 1920, 1080, 1, 1);
        Assert.Equal(new CropRect(2, 2, 0, 2), aligned);
        Assert.Equal("clip = core.std.Crop(clip, left=2, right=2, bottom=2)", CropHelper.BuildStdCropSnippet("clip", aligned));

        SceneRange[] ranges = [SceneRangeHelper.Normalize(200, 100), new(500, 550)];
        Assert.Equal("clip = replace_ranges(clip, flt, [(100, 200), (500, 550)])", SceneRangeHelper.BuildReplaceRangesSnippet(ranges));
        Assert.Equal("100,200,b=1.0/500,550,b=1.0", SceneRangeHelper.BuildEncoderZones(ranges));
        Assert.Contains("100 201 svt-av1", SceneRangeHelper.BuildAv1anZones(ranges));

        var basket = new ComparisonBasket();
        Assert.True(basket.Add(120, "00:00:05.000"));
        Assert.False(basket.Add(120, "00:00:05.000"));
        Assert.True(basket.Add(10, "00:00:00.417"));
        Assert.Equal([10u, 120u], basket.Items.Select(i => i.FrameNumber).ToArray());
    }

    [Fact]
    public void ChapterHelper_ParsesExportsAndNavigatesOgmChapters()
    {
        const string ogm = """
            CHAPTER01=00:00:00.000
            CHAPTER01NAME=Intro
            CHAPTER02=00:00:10.010
            CHAPTER02NAME=Opening
            CHAPTER03=00:01:00.060
            CHAPTER03NAME=Part A
            """;

        var parsed = ChapterHelper.ParseOgmChapters(ogm, 24000, 1001, maxFrame: 2000);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(0u, parsed[0].FrameNumber);
        Assert.Equal("Intro", parsed[0].Name);
        Assert.Equal(240u, parsed[1].FrameNumber);
        Assert.Equal("Opening", parsed[1].Name);
        Assert.Equal(1440u, parsed[2].FrameNumber);

        Assert.Equal(240u, ChapterHelper.FindNext(parsed, 100)?.FrameNumber);
        Assert.Equal(240u, ChapterHelper.FindPrevious(parsed, 500)?.FrameNumber);
        Assert.Null(ChapterHelper.FindPrevious(parsed, 0));
        Assert.Null(ChapterHelper.FindNext(parsed, 1440));

        var exported = ChapterHelper.ExportOgmChapters(parsed, 24000, 1001);
        Assert.Contains("CHAPTER01=00:00:00.000", exported);
        Assert.Contains("CHAPTER02NAME=Opening", exported);
        Assert.Contains("CHAPTER03=00:01:00.060", exported);

        var list = parsed.ToList();
        ChapterHelper.Upsert(list, 500, "Mid");
        Assert.Equal([0u, 240u, 500u, 1440u], list.Select(c => c.FrameNumber).ToArray());
    }

    [Fact]
    public void CliParser_And_ScriptCleanupHelper_WorkAsExpected()
    {
        var cmp = CliParser.Parse(["compare", "a.mkv", "b.mkv", "--frame", "420", "--theme", "dark", "--fe-pipe", "FE.Pipe"]);
        Assert.Equal("compare", cmp.Action);
        Assert.EndsWith("a.mkv", cmp.Path);
        Assert.EndsWith("b.mkv", cmp.PathB);
        Assert.Equal(420u, cmp.Frame);
        Assert.Equal("dark", cmp.Theme);
        Assert.Equal("FE.Pipe", cmp.FePipeName);

        var ctl = CliParser.Parse(["ctl", "goto", "999"]);
        Assert.Equal("goto", ctl.Action);
        Assert.Equal(999u, ctl.Frame);

        // Simplified direct CLI forms
        var directCmp = CliParser.Parse(["a.png", "b.png", "-f", "12", "-t", "light"]);
        Assert.Equal("compare", directCmp.Action);
        Assert.EndsWith("a.png", directCmp.Path);
        Assert.EndsWith("b.png", directCmp.PathB);
        Assert.Equal(12u, directCmp.Frame);
        Assert.Equal("light", directCmp.Theme);

        var directGoto = CliParser.Parse(["goto", "321"]);
        Assert.Equal("goto", directGoto.Action);
        Assert.Equal(321u, directGoto.Frame);

        var flagOnlyGoto = CliParser.Parse(["-f", "88"]);
        Assert.Equal("goto", flagOnlyGoto.Action);
        Assert.Equal(88u, flagOnlyGoto.Frame);

        const string previewScript = """
            import vapoursynth as vs
            from vsview import set_output, is_preview

            core = vs.core
            src = core.std.BlankClip(width=1920, height=1080, format=vs.YUV420P10)
            flt = src.std.BoxBlur()
            if is_preview():
                dbg = flt.text.FrameProps()
                vsview.set_output(dbg, "Debug", index=2)
            else:
                flt.std.Crop(2, 2).set_output(0)
            """;

        var cleaned = ScriptCleanupHelper.CleanForEncode(previewScript);
        Assert.DoesNotContain("vsview", cleaned);
        Assert.DoesNotContain("is_preview", cleaned);
        Assert.DoesNotContain("FrameProps", cleaned);
        Assert.DoesNotContain("else:", cleaned);
        Assert.Contains("flt.std.Crop(2, 2).set_output(0)", cleaned);

        const string nestedSetOutput = """
            import vsview
            vsview.set_output(flt.std.Crop(2, 2), "Cropped", index=0)
            vsview.set_output(src, "Source", index=1)
            """;
        var cleanedNested = ScriptCleanupHelper.CleanForEncode(nestedSetOutput);
        Assert.Equal("flt.std.Crop(2, 2).set_output(0)", cleanedNested);

        var compareDraft = ScriptPipeline.BuildCompareDraft(@"C:\vid\a.mkv", @"C:\vid\b.mkv");
        Assert.Contains("set_output(src_a", compareDraft);
        Assert.Contains("set_output(src_b", compareDraft);
    }

    [Fact]
    public async Task InstanceBridge_And_FeBridge_NamedPipeRoundTrip()
    {
        var pipeName = $"VSScope.Test.{Guid.NewGuid():N}";
        var received = new TaskCompletionSource<CliRequest>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new InstanceBridgeServer(pipeName);
        server.RequestReceived += req => received.TrySetResult(req);
        server.Start();

        var sent = await InstanceBridge.TryForwardToExistingInstanceAsync(
            new CliRequest("goto", Frame: 777, Theme: "dark"),
            pipeName,
            timeoutMs: 2000);
        Assert.True(sent);

        var got = await received.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("goto", got.Action);
        Assert.Equal(777u, got.Frame);
        Assert.Equal("dark", got.Theme);

        // Live FeBridgeClient round-trip with a mock FlowEncode pipe server
        var fePipe = $"FlowEncode.Test.{Guid.NewGuid():N}";
        string? receivedFeLine = null;
        var feServerTask = Task.Run(async () =>
        {
            using var feSrv = new System.IO.Pipes.NamedPipeServerStream(fePipe, System.IO.Pipes.PipeDirection.InOut, 1, System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
            await feSrv.WaitForConnectionAsync();
            using var r = new StreamReader(feSrv);
            using var w = new StreamWriter(feSrv) { AutoFlush = true };
            receivedFeLine = await r.ReadLineAsync();
            await w.WriteLineAsync("queued");
        });

        var (feOk, feReply) = await FeBridgeClient.TrySendAsync(
            new FeBridgeMessage("encode_script", "job.vpy", "clip.set_output(0)", "ready"),
            fePipe,
            timeoutMs: 2000);
        await feServerTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(feOk);
        Assert.Equal("queued", feReply);
        Assert.Contains("clip.set_output(0)", receivedFeLine);

        // Clean failure when server is absent
        var (feSent, _) = await FeBridgeClient.TrySendAsync(
            new FeBridgeMessage("encode_script", "test.vpy", "clip.set_output(0)"),
            $"VSScope.Missing.{Guid.NewGuid():N}",
            timeoutMs: 120);
        Assert.False(feSent);
    }

    [Fact]
    public void CompletionHelper_SuggestsNamespacesFunctionsAndClipMethods()
    {
        PluginDescriptor[] plugins =
        [
            new("std", "com.vapoursynth.std", "Standard", [
                new("BlankClip", "clip:vnode:opt;width:int:opt", "clip:vnode"),
                new("Crop", "clip:vnode;left:int:opt;right:int:opt", "clip:vnode")
            ]),
            new("resize", "com.vapoursynth.resize", "Resize", [
                new("Bicubic", "clip:vnode;width:int:opt;height:int:opt", "clip:vnode")
            ])
        ];

        const string s1 = "core.";
        var q1 = CompletionHelper.Query(s1, s1.Length, plugins);
        Assert.Equal(2, q1.Items.Count);
        Assert.Contains(q1.Items, i => i.Label == "std");
        Assert.Contains(q1.Items, i => i.Label == "resize");

        const string s2 = "clip = core.std.Cr";
        var q2 = CompletionHelper.Query(s2, s2.Length, plugins);
        Assert.Single(q2.Items);
        Assert.Equal("Crop", q2.Items[0].Label);
        Assert.Equal("Crop()", q2.Items[0].InsertText);
        Assert.Equal(s2.Length - 2, q2.ReplaceStartOffset);

        const string s3 = "src = core.std.BlankClip()\nsrc.";
        var q3 = CompletionHelper.Query(s3, s3.Length, plugins);
        Assert.Contains(q3.Items, i => i.Label == "set_output");
        Assert.Contains(q3.Items, i => i.Label == "std");
    }

    [Fact]
    public void AppSettingsStore_PersistsAndNormalizesSettings()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"vsscope_settings_{Guid.NewGuid():N}.json");
        try
        {
            var raw = new AppSettings
            {
                Theme = "dark",
                Language = "zh",
                EditorFontSize = 99,
                DisplayScalingMode = "nearest",
                OutputSyncMode = "time",
                SilentSnapshot = true,
                SnapshotTemplate = "{scriptName}_f{frame}.{ext}",
                ChromaKernel = "spline36",
                DitherMode = "none",
                DefaultTargetPeakNits = 400,
                CacheBudgetMb = 2048,
                ShowSendToFe = true,
                FePipeName = "FE.Custom"
            };
            var withRecent = raw;
            for (var i = 1; i <= 12; i++)
            {
                withRecent = AppSettingsStore.AddRecentFile(withRecent, $@"C:\scripts\ep{i:00}.vpy");
            }
            withRecent = AppSettingsStore.AddRecentFile(withRecent, @"C:\scripts\ep05.vpy");

            AppSettingsStore.Save(withRecent, tmp);
            var loaded = AppSettingsStore.Load(tmp);
            Assert.Equal("dark", loaded.Theme);
            Assert.Equal("zh", loaded.Language);
            Assert.Equal(10, loaded.RecentFiles.Count);
            Assert.Equal(@"C:\scripts\ep05.vpy", loaded.RecentFiles[0]);
            Assert.Equal(1, loaded.RecentFiles.Count(p => p.EndsWith("ep05.vpy", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(24.0, loaded.EditorFontSize);
            Assert.Equal("nearest", loaded.DisplayScalingMode);
            Assert.Equal("time", loaded.OutputSyncMode);
            Assert.True(loaded.SilentSnapshot);
            Assert.Equal("{scriptName}_f{frame}.{ext}", loaded.SnapshotTemplate);
            Assert.Equal("spline36", loaded.ChromaKernel);
            Assert.Equal("none", loaded.DitherMode);
            Assert.Equal(400.0f, loaded.DefaultTargetPeakNits);
            Assert.Equal(2048, loaded.CacheBudgetMb);
            Assert.True(loaded.ShowSendToFe);
            Assert.Equal("FE.Custom", loaded.FePipeName);
            Assert.True(loaded.AutoReloadPreviewOnSave);

            var invalidLang = AppSettingsStore.Normalize(loaded with { Language = "fr", DisplayScalingMode = "bogus", OutputSyncMode = "bad" });
            Assert.Equal("system", invalidLang.Language);
            Assert.Equal("auto", invalidLang.DisplayScalingMode);
            Assert.Equal("frame", invalidLang.OutputSyncMode);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void SmartScriptEditor_AppliesCropAlignmentSwitchesNodeCompareAndPreflight()
    {
        const string baseScript = """
            import vapoursynth as vs
            from vsview import set_output

            core = vs.core
            src = core.std.BlankClip(width=1920, height=1080, format=vs.YUV420P10)
            flt = src.std.BoxBlur()
            set_output(flt, "Filtered")
            """;

        var crop1 = SmartScriptEditor.ApplyCrop(baseScript, 0, new CropRect(0, 0, 140, 140));
        Assert.False(crop1.UpdatedInPlace);
        Assert.Equal("cropped", crop1.ResolvedVariableName);
        Assert.Contains("cropped = core.std.Crop(flt, top=140, bottom=140)", crop1.UpdatedScript);
        Assert.Contains("set_output(cropped, \"Filtered\")", crop1.UpdatedScript);

        // Cumulative merge: applying an additional (2, 2, 4, 4) crop on the already-cropped output merges into one std.Crop
        var crop2 = SmartScriptEditor.ApplyCrop(crop1.UpdatedScript, 0, new CropRect(2, 2, 4, 4));
        Assert.True(crop2.UpdatedInPlace);
        Assert.Contains("cropped = core.std.Crop(flt, left=2, right=2, top=144, bottom=144)", crop2.UpdatedScript);
        Assert.DoesNotContain("top=140", crop2.UpdatedScript);

        // Replace mode (accumulateExisting: false): overwrite existing Crop with absolute CropAbs on the uncropped input dimensions
        var cropAbs = SmartScriptEditor.ApplyCrop(crop2.UpdatedScript, 0, new CropRect(4, 4, 140, 140), isAbsolute: true, clipWidth: 1920, clipHeight: 1080, accumulateExisting: false);
        Assert.True(cropAbs.UpdatedInPlace);
        Assert.Contains("cropped = core.std.CropAbs(flt, width=1912, height=800, left=4, top=140)", cropAbs.UpdatedScript);
        Assert.DoesNotContain("std.Crop(", cropAbs.UpdatedScript);

        var aligned = SmartScriptEditor.ApplyAlignment(baseScript, 0, frameOffset: 2, shiftX: -0.5, shiftY: 0.25);
        Assert.Contains("aligned = flt[2:]", aligned.UpdatedScript);
        Assert.Contains("aligned = aligned.resize.Bicubic(src_left=-0.5, src_top=0.25)", aligned.UpdatedScript);
        Assert.Contains("set_output(aligned, \"Filtered\")", aligned.UpdatedScript);

        var sampledOn = SmartScriptEditor.ToggleSmartSampling(baseScript, cycle: 300, length: 15);
        Assert.True(SmartScriptEditor.IsSmartSamplingEnabled(sampledOn.UpdatedScript));
        Assert.Contains("SelectRangeEvery", sampledOn.UpdatedScript);
        var sampledOff = SmartScriptEditor.ToggleSmartSampling(sampledOn.UpdatedScript);
        Assert.False(SmartScriptEditor.IsSmartSamplingEnabled(sampledOff.UpdatedScript));

        var fiOn = SmartScriptEditor.ToggleFrameInfo(baseScript);
        Assert.True(SmartScriptEditor.IsFrameInfoEnabled(fiOn.UpdatedScript));
        var abOn = SmartScriptEditor.ToggleBeforeAfterCompare(fiOn.UpdatedScript, cursorLineNumber: 6);
        Assert.True(SmartScriptEditor.IsBeforeAfterCompareEnabled(abOn.UpdatedScript));

        var report = SmartScriptEditor.AnalyzeEncodePreflight(abOn.UpdatedScript);
        Assert.True(report.HasActiveAbCompare);
        Assert.True(report.HasActiveManagedFrameInfo);
        Assert.True(report.HasUnguardedVsviewImport);
        Assert.True(report.HasAutoFixableIssues);

        var fixedScript = SmartScriptEditor.AutoFixForEncode(abOn.UpdatedScript);
        Assert.False(SmartScriptEditor.IsBeforeAfterCompareEnabled(fixedScript));
        Assert.False(SmartScriptEditor.IsFrameInfoEnabled(fixedScript));
        Assert.DoesNotContain("vsview", fixedScript);
        Assert.Contains(".set_output(0)", fixedScript);
        // Ensure disabled managed FrameInfo block stays syntactically valid Python and preserves clip binding (never `= core`)
        Assert.DoesNotContain("frameinfo = core", fixedScript);
        Assert.Contains("if frameinfo_enabled:\r\n    frameinfo = flt", fixedScript.Replace("\r\n", "\n").Replace("\n", "\r\n"));

        var nodes = ScriptPipeline.ExtractNodes(baseScript);
        var cmp = SmartScriptEditor.BuildNodeCompareScript(baseScript, nodes[1]);
        Assert.NotNull(cmp);
        Assert.Equal("src", cmp!.BeforeVariable);
        Assert.Equal("flt", cmp.AfterVariable);
        Assert.Contains("__vsscope_before = src", cmp.Script);
        Assert.Contains("__vsscope_after = flt", cmp.Script);
    }

    [Fact]
    public void UserLibraryStore_PersistsPinsAndAppliesSnippets()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"vsscope_userlib_{Guid.NewGuid():N}.json");
        try
        {
            var doc = UserLibraryStore.AddOrUpdateSnippet(
                "My Deband",
                "core.neo_f3kdb.Deband({var}, range=15)",
                outputVariable: "deband",
                importLine: "import vapoursynth as vs",
                filePath: tmp);
            Assert.Single(doc.Snippets);
            var id = doc.Snippets[0].Id;

            doc = UserLibraryStore.ToggleSnippetPin(id, tmp);
            Assert.True(doc.Snippets[0].IsPinned);

            doc = UserLibraryStore.AddOrUpdateTemplate("Base 1080p", "import vapoursynth as vs\nclip = vs.core.std.BlankClip()\nclip.set_output()", filePath: tmp);
            Assert.Single(doc.ScriptTemplates);

            var reloaded = UserLibraryStore.Load(tmp);
            Assert.Single(reloaded.Snippets);
            Assert.Single(reloaded.ScriptTemplates);

            const string script = "import vapoursynth as vs\ncore = vs.core\nsrc = core.std.BlankClip()\nsrc.set_output()";
            var applied = UserLibraryStore.ApplySnippet(script, reloaded.Snippets[0]);
            Assert.Contains("deband = core.neo_f3kdb.Deband(src, range=15)", applied.UpdatedScript);
            Assert.Contains("deband.set_output()", applied.UpdatedScript);

            doc = UserLibraryStore.RemoveSnippet(id, tmp);
            Assert.Empty(doc.Snippets);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void ComparisonNamingRule_FormatsExtractsRegexSanitizesAndDeduplicates()
    {
        var opts = new ComparisonNamingOptions(
            Template: "f{frame:000000}_{output:00}_{role}_{params}_{crf}.png",
            Pattern: @"(?<params>x265_(?<crf>crf\d+))",
            Parameters: "");
        var rule = new ComparisonNamingRule(opts, documentName: "ep01.vpy", sourceName: "BDMV.mkv", encodeName: "ep01_x265_crf16.mkv");

        var n1 = rule.BuildFileName(1200, 0, 1200, "Source", "A: BDMV");
        var n2 = rule.BuildFileName(1200, 0, 1200, "Source", "A: BDMV");
        Assert.Equal("f001200_00_Source_x265_crf16_crf16.png", n1);
        Assert.Equal("f001200_00_Source_x265_crf16_crf16_2.png", n2);

        // Windows reserved name protection
        var reservedRule = new ComparisonNamingRule(new ComparisonNamingOptions("{role}.png"));
        Assert.Equal("_CON.png", reservedRule.BuildFileName(0, 0, 0, "CON", "CON"));
    }

    [Fact]
    public async Task OfflineHtmlExporter_WritesEmbeddedAndLinkedHtml()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"vsscope_html_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var pngPath = Path.Combine(tmpDir, "a.png");
            await File.WriteAllBytesAsync(pngPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            ComparisonHtmlGroup[] groups =
            [
                new("#100 00:00:04.170", 100, [new ComparisonHtmlImage("Source", pngPath, "images/a.png")])
            ];

            var embeddedHtml = Path.Combine(tmpDir, "embedded.html");
            await OfflineHtmlExporter.WriteAsync(embeddedHtml, "Test <Title>", groups, embedImages: true);
            var embeddedText = await File.ReadAllTextAsync(embeddedHtml);
            Assert.Contains("data:image/png;base64,iVBORw0KGgo=", embeddedText);
            Assert.Contains("Test &lt;Title&gt;", embeddedText);

            var linkedHtml = Path.Combine(tmpDir, "linked.html");
            await OfflineHtmlExporter.WriteAsync(linkedHtml, "Linked", groups, embedImages: false);
            var linkedText = await File.ReadAllTextAsync(linkedHtml);
            Assert.Contains("images/a.png", linkedText);
            Assert.DoesNotContain("data:image/png;base64,", linkedText);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private sealed class MockSlowPicsHandler(System.Net.CookieContainer cookies) : HttpMessageHandler
    {
        public int UploadedImages { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path == "/comparison")
            {
                cookies.Add(new Uri(SlowPicsUploader.BaseUrl), new System.Net.Cookie("XSRF-TOKEN", "test-xsrf", "/"));
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("<html></html>") });
            }
            if (path == "/upload/comparison")
            {
                const string json = """{"collectionUuid":"col-1","key":"AbCdEf","images":[["img-0","img-1"]],"completeImageUuids":["img-0"]}""";
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) });
            }
            if (path.StartsWith("/upload/image/", StringComparison.Ordinal))
            {
                UploadedImages++;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public async Task SlowPicsUploader_UploadsOnlyPendingImagesAndReturnsUrl()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"vsscope_sp_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var pA = Path.Combine(tmpDir, "a.png");
            var pB = Path.Combine(tmpDir, "b.png");
            await File.WriteAllBytesAsync(pA, [1, 2, 3, 4]);
            await File.WriteAllBytesAsync(pB, [5, 6, 7, 8]);

            MockSlowPicsHandler? captured = null;
            var uploader = new SlowPicsUploader(cookies => captured = new MockSlowPicsHandler(cookies));
            var req = new SlowPicsUploadRequest(
                "Episode 01",
                [
                    new SlowPicsSourceGroup("Source", [new SlowPicsImageItem(pA, 100, "00:00:04.170")]),
                    new SlowPicsSourceGroup("Encode", [new SlowPicsImageItem(pB, 100, "00:00:04.170")])
                ]);

            var res = await uploader.UploadAsync(req);
            Assert.Equal("https://slow.pics/c/AbCdEf", res.CollectionUrl);
            Assert.Equal(1, res.SkippedCount);
            Assert.Equal(1, res.UploadedCount);
            Assert.Equal(1, captured?.UploadedImages);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void RepairScriptBuilder_And_FramePropsHelper_WorkAsExpected()
    {
        const string script = "import vapoursynth as vs\ncore = vs.core\nsrc = core.std.BlankClip()\nsrc.set_output()";
        var report = new DirtyEdgeReport(new CropRect(0, 0, 8, 8), 2, 0, 1, 0, 0.95, 12, "Crop+Dirty");
        Assert.True(RepairScriptBuilder.HasRepairableFindings(report));

        var withFb = RepairScriptBuilder.ApplyRepair(script, 0, report, useFillBorders: true);
        Assert.Contains("core.std.Crop(src, top=8, bottom=8)", withFb.UpdatedScript);
        Assert.Contains("core.fb.FillBorders(repaired, left=2, right=0, top=1, bottom=0, mode=\"fillmargins\")", withFb.UpdatedScript);
        Assert.Contains("repaired.set_output()", withFb.UpdatedScript);

        var withoutFb420 = RepairScriptBuilder.ApplyRepair(script, 0, report, useFillBorders: false, subsamplingW: 1, subsamplingH: 1);
        Assert.Contains("core.std.Crop(src, left=2, top=10, bottom=8)", withoutFb420.UpdatedScript);

        var withoutFb444 = RepairScriptBuilder.ApplyRepair(script, 0, report, useFillBorders: false, subsamplingW: 0, subsamplingH: 0);
        Assert.Contains("core.std.Crop(src, left=2, top=9, bottom=8)", withoutFb444.UpdatedScript);

        FramePropertyEntry[] propsA = [new("_Matrix", "1"), new("_PictType", "I"), new("_Range", "0")];
        FramePropertyEntry[] propsB = [new("_Matrix", "1"), new("_PictType", "B"), new("_Transfer", "1")];
        var diffs = FramePropsHelper.BuildDisplayLines(propsB, propsA, onlyDiffs: true, searchQuery: null);
        Assert.Equal(3, diffs.Count);
        Assert.Contains(diffs, l => l.Contains("_PictType: I") && l.Contains("B"));
        Assert.DoesNotContain(diffs, l => l.Contains("_Matrix"));

        var filtered = FramePropsHelper.BuildDisplayLines(propsB, propsA, onlyDiffs: true, searchQuery: "pict");
        Assert.Single(filtered);
    }

    [Fact]
    public void SignatureHelp_SessionStore_And_MultiImageDraft_WorkAsExpected()
    {
        PluginDescriptor[] plugins =
        [
            new("std", "com.vapoursynth.std", "Standard", [
                new("Crop", "clip:vnode;left:int:opt;right:int:opt;top:int:opt;bottom:int:opt", "clip:vnode")
            ])
        ];

        // Positional arg on core.std.Crop(src, 2, ) -> index 2 = right:int:opt
        const string call1 = "c = core.std.Crop(src, 2, ";
        var sig1 = CompletionHelper.QuerySignatureHelp(call1, call1.Length, plugins);
        Assert.NotNull(sig1);
        Assert.Equal("std.Crop", sig1!.FullName);
        Assert.Equal(2, sig1.ActiveParameterIndex);
        Assert.StartsWith("right:", sig1.Parameters[sig1.ActiveParameterIndex]);

        // Method call on clip variable shifts implicit clip arg, keyword arg jumps directly to top
        const string call2 = "c = src.std.Crop(left=4, top=12";
        var sig2 = CompletionHelper.QuerySignatureHelp(call2, call2.Length, plugins);
        Assert.NotNull(sig2);
        Assert.StartsWith("top:", sig2!.Parameters[sig2.ActiveParameterIndex]);

        // Multi-image draft uses imwri.Read with fallback
        var imgDraft = ScriptPipeline.BuildMultiSourceDraft([@"C:\shots\src.png", @"C:\shots\enc.png"]);
        Assert.Contains("core.imwri.Read", imgDraft);
        Assert.Contains("is_img=True", imgDraft);
        Assert.Contains("set_output(src_a", imgDraft);
        Assert.Contains("set_output(src_b", imgDraft);

        // Categorized built-in snippets
        Assert.True(UserLibraryStore.BuiltInSnippets.Count >= 20);
        Assert.Contains(UserLibraryStore.BuiltInSnippets, s => s.Category == "Denoise & Deband");
        Assert.Contains(UserLibraryStore.BuiltInSnippets, s => s.Category == "AA / IVTC / Mask");

        // Per-script session persistence round-trip
        var tmpStore = Path.Combine(Path.GetTempPath(), $"vsscope_sessions_{Guid.NewGuid():N}.json");
        try
        {
            var scriptPath = Path.Combine(Path.GetTempPath(), "ep01_test.vpy");
            var state = new ScriptSessionState(
                ScriptPath: scriptPath,
                LastFrame: 1234,
                ActiveOutputIndex: 1,
                Crop: new CropRect(0, 0, 140, 140),
                Bookmarks: [new PersistedBasketItem(500, "00:00:20.854", "dark/I")],
                Scenes: [new PersistedSceneRange(100, 250)],
                Chapters: [new PersistedChapter(0, "OP")]);
            ScriptSessionStore.Save(state, tmpStore);

            var loaded = ScriptSessionStore.Load(scriptPath, tmpStore);
            Assert.NotNull(loaded);
            Assert.Equal(1234u, loaded!.LastFrame);
            Assert.Equal(1, loaded.ActiveOutputIndex);
            Assert.Equal(new CropRect(0, 0, 140, 140), loaded.Crop);
            Assert.Single(loaded.Bookmarks!);
            Assert.Single(loaded.Scenes!);
            Assert.Single(loaded.Chapters!);
        }
        finally
        {
            if (File.Exists(tmpStore)) File.Delete(tmpStore);
        }
    }

    [Fact]
    public async Task RegressionFixes_CoreHelpers_EdgeCases()
    {
        // 1. ScriptCleanupHelper: trailing comments, multi-line set_output, positional index, vspreview.api, try/elif, string literal index=1
        const string trickyScript = """
            import vapoursynth as vs
            from vspreview.api import is_preview, set_output
            core = vs.core
            src = core.std.BlankClip()
            try:
                set_output(src, "debug", 1) # preview only
            except Exception:
                pass
            if is_preview():
                set_output(src, "dbg", index=2)
            elif True:
                set_output(
                    src,
                    "title index=1"
                ) # main output
            """;
        var cleaned = ScriptCleanupHelper.CleanForEncode(trickyScript);
        Assert.DoesNotContain("vspreview", cleaned);
        Assert.DoesNotContain("is_preview", cleaned);
        Assert.Contains("try:\n    pass", cleaned.Replace("\r\n", "\n"));
        Assert.Contains("if True:", cleaned);
        Assert.Contains("src.set_output(0)", cleaned);
        Assert.DoesNotContain("set_output(src", cleaned);

        // 2. ScriptPipeline: quotes & backslashes in BuildDraftForMediaFile + de-DE culture independence
        var draft = ScriptPipeline.BuildDraftForMediaFile(@"\\server\share\my ""clip""\ep01.mkv");
        Assert.DoesNotContain(@"r""\\\\server", draft);
        Assert.Contains(@"\\""clip\\""".Replace(@"\\", @"\"), draft);
        Assert.Contains("ep01.mkv", draft);

        var origCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var nodes = ScriptPipeline.ExtractNodes("clip = core.std.BlankClip()\nx = 1.5 # float\ny = clip.std.BoxBlur()\n");
            Assert.Equal(2, nodes.Count);
            Assert.Equal("clip", nodes[0].Name);
            Assert.Equal("y", nodes[1].Name);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = origCulture;
        }

        // 3. CliParser: --, --frame=N, malformed subcommands do not fall through to compare
        var eqFrame = CliParser.Parse(["open", "movie.vpy", "--frame=42", "--theme=dark"]);
        Assert.Equal("open", eqFrame.Action);
        Assert.Equal(42u, eqFrame.Frame);
        Assert.Equal("dark", eqFrame.Theme);

        var badGoto = CliParser.Parse(["goto", "notanumber"]);
        Assert.Equal("focus", badGoto.Action);

        var dashFile = CliParser.Parse(["--", "-weird.vpy"]);
        Assert.Equal("open", dashFile.Action);
        Assert.EndsWith("-weird.vpy", dashFile.Path);

        // 4. FramePropsHelper: duplicate keys & empty propsA in diff mode
        FramePropertyEntry[] dupB = [new("_Matrix", "1"), new("_Matrix", "9"), new("_Range", "0")];
        var diffWithEmptyA = FramePropsHelper.BuildDisplayLines(dupB, [], onlyDiffs: true, searchQuery: null);
        Assert.Equal(2, diffWithEmptyA.Count);
        Assert.Contains(diffWithEmptyA, l => l.Contains("_Matrix") && l.Contains("9"));

        // 5. OfflineHtmlExporter: URL escaping for #/%/spaces and empty group guard
        var tmpDir = Path.Combine(Path.GetTempPath(), $"vsscope_html_reg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var htmlPath = Path.Combine(tmpDir, "index.html");
            ComparisonHtmlGroup[] groups =
            [
                new("Empty", 0, []),
                new("#1", 1, [new ComparisonHtmlImage("A", Path.Combine(tmpDir, "a.png"), "images/frame #1 100%.png")])
            ];
            await OfflineHtmlExporter.WriteAsync(htmlPath, "RegTest", groups, embedImages: false);
            var html = await File.ReadAllTextAsync(htmlPath);
            Assert.Contains("images/frame%20%231%20100%25.png", html);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }

        // 6. SharedFrameBuffer.CopyToStrided & LatestWinsScheduler idempotent Dispose
        using var shm = new SharedFrameBuffer();
        shm.EnsureCapacity(16);
        var dest = new byte[24]; // 2 rows * 12 bytes stride, copying width=2 (8 bytes) per row
        unsafe
        {
            fixed (byte* ptr = dest)
            {
                shm.CopyToStrided((IntPtr)ptr, width: 2, height: 2, destRowBytes: 12);
            }
        }

        var sched = new LatestWinsScheduler<int>((_, _) => Task.CompletedTask);
        sched.Dispose();
        sched.Dispose(); // Must be idempotent

        // 7. Pipeline node actions: BuildTwoNodesCompareScript, SetNodeAsPrimaryOutput, ToggleBypassNode
        const string chainScript = """
            import vapoursynth as vs
            from vsview import set_output
            core = vs.core
            src = core.std.BlankClip(width=320, height=180, format=vs.YUV420P8)
            flt = src.std.BoxBlur()
            fin = flt.std.Crop(2, 2)
            set_output(fin, "Final")
            """;
        var chainNodes = ScriptPipeline.ExtractNodes(chainScript);
        Assert.Equal(3, chainNodes.Count);

        var twoCmp = SmartScriptEditor.BuildTwoNodesCompareScript(chainScript, chainNodes[0], chainNodes[2]);
        Assert.NotNull(twoCmp);
        Assert.Contains("__vsscope_node_a = src", twoCmp!.Script);
        Assert.Contains("__vsscope_node_b = fin", twoCmp.Script);

        var setOut = SmartScriptEditor.SetNodeAsPrimaryOutput(chainScript, chainNodes[1]);
        Assert.Contains("set_output(flt, \"Final\")", setOut.UpdatedScript);

        var bypassed = SmartScriptEditor.ToggleBypassNode(chainScript, chainNodes[1]);
        Assert.Contains("# [vsscope:bypass] flt = src.std.BoxBlur()", bypassed.UpdatedScript);
        Assert.Contains("flt = src  # [vsscope:bypass-alias]", bypassed.UpdatedScript);
        var bypassedNodes = ScriptPipeline.ExtractNodes(bypassed.UpdatedScript);
        Assert.Equal(3, bypassedNodes.Count);
        Assert.True(bypassedNodes[1].IsBypassed);

        var restored = SmartScriptEditor.ToggleBypassNode(bypassed.UpdatedScript, bypassedNodes[1]);
        Assert.DoesNotContain("[vsscope:bypass]", restored.UpdatedScript);
        Assert.DoesNotContain("[vsscope:bypass-alias]", restored.UpdatedScript);
        Assert.Contains("flt = src.std.BoxBlur()", restored.UpdatedScript);

        // 8. Mid-pipeline cursor insertion + token-safe downstream rewiring
        const string midScript = """
            import vapoursynth as vs
            from vsview import set_output
            core = vs.core
            src = core.std.BlankClip(width=640, height=360, format=vs.YUV420P8)
            denoised = src.std.BoxBlur() # src comment must stay
            set_output(denoised, "src label")
            """;
        var midInserted = SmartScriptEditor.ApplyFilterTemplate(
            midScript,
            outputIndex: 0,
            templateCode: "{target} = core.std.CropRel({var}, left=2, right=2)",
            derivedVar: "cropped",
            insertAtLineNumber: 4);
        Assert.Contains("cropped = core.std.CropRel(src, left=2, right=2)", midInserted.UpdatedScript);
        Assert.Contains("denoised = cropped.std.BoxBlur() # src comment must stay", midInserted.UpdatedScript);
        Assert.Contains("set_output(denoised, \"src label\")", midInserted.UpdatedScript);

        // 8b. Mid-pipeline insertion preserves non-primary set_output(src, ..., index=1) & Preflight marks vsview auto-fixable
        const string multiOutScript = """
            import vapoursynth as vs
            from vsview import set_output
            core = vs.core
            src = core.std.BlankClip(width=640, height=360, format=vs.YUV420P8)
            flt = src.std.BoxBlur()
            set_output(flt, "Filtered", index=0)
            set_output(src, "Original", index=1)
            """;
        var preflightVsview = SmartScriptEditor.AnalyzeEncodePreflight(multiOutScript);
        Assert.True(preflightVsview.HasUnguardedVsviewImport);
        Assert.True(preflightVsview.HasAutoFixableIssues);

        var midMulti = SmartScriptEditor.ApplyFilterTemplate(
            multiOutScript,
            outputIndex: 0,
            templateCode: "{target} = core.std.CropRel({var}, left=2, right=2)",
            derivedVar: "cropped",
            insertAtLineNumber: 4);
        Assert.Contains("flt = cropped.std.BoxBlur()", midMulti.UpdatedScript);
        Assert.Contains("set_output(src, \"Original\", index=1)", midMulti.UpdatedScript);

        // 8c. Adjacent same-variable bypassed nodes restore individually (never un-bypassing neighbor)
        const string adjScript = """
            import vapoursynth as vs
            core = vs.core
            clip = core.std.BlankClip()
            clip = clip.std.BoxBlur()
            clip = clip.std.CropRel(left=2)
            clip.set_output(0)
            """;
        var adjNodes = ScriptPipeline.ExtractNodes(adjScript);
        var b1 = SmartScriptEditor.ToggleBypassNode(adjScript, adjNodes[1]).UpdatedScript;
        var adjNodes2 = ScriptPipeline.ExtractNodes(b1);
        var b2 = SmartScriptEditor.ToggleBypassNode(b1, adjNodes2[2]).UpdatedScript;
        var adjNodes3 = ScriptPipeline.ExtractNodes(b2);
        var unb1 = SmartScriptEditor.ToggleBypassNode(b2, adjNodes3[1]).UpdatedScript;
        Assert.Contains("clip = clip.std.BoxBlur()", unb1);
        Assert.DoesNotContain("# [vsscope:bypass] clip = clip.std.BoxBlur()", unb1);
        Assert.Contains("# [vsscope:bypass] clip = clip.std.CropRel(left=2)", unb1);

        // 9. ApplyReplaceRanges scaffolds undefined flt variable
        var ranged = SmartScriptEditor.ApplyReplaceRanges(chainScript.Replace("flt", "blur"), 0, [new SceneRange(10, 20)]);
        Assert.Contains("flt = fin  # TODO: filtered clip", ranged.UpdatedScript);

        // 10. ExtractNodes: alias + managed guard + skip def/_tmp, and BuildNodePreviewScript extends past guard
        const string guardScript = """
            import vapoursynth as vs
            core = vs.core
            def helper(x):
                local = x.std.BoxBlur()
                return local
            src = core.std.BlankClip()
            _tmp = src.std.BoxBlur()
            sample_enabled = True  # [vsscope:smart-sampling]
            sample = src
            if sample_enabled:
                sample = core.std.SelectRangeEvery(src, cycle=500, length=25)
            out = sample
            out.set_output(0)
            """;
        var guardNodes = ScriptPipeline.ExtractNodes(guardScript);
        Assert.Equal(["src", "sample", "out"], guardNodes.Select(n => n.Name).ToArray());
        Assert.Contains("SelectRangeEvery", guardNodes[1].Summary);
        var samplePreview = ScriptPipeline.BuildNodePreviewScript(guardScript, guardNodes[1]);
        Assert.Contains("SelectRangeEvery", samplePreview);

        // 11. WorkspaceSessionStore persistence round-trip
        var wsPath = Path.Combine(Path.GetTempPath(), $"vsscope_ws_{Guid.NewGuid():N}.json");
        try
        {
            var id1 = Guid.NewGuid();
            var id2 = Guid.NewGuid();
            var wsState = new WorkspaceSessionState(
                [
                    new PersistedWorkspaceTab(id1, "a.vpy", null, "a = 1", "a = 1", true, 0, 12, 3, 5),
                    new PersistedWorkspaceTab(id2, "b.vpy", null, "b = 2", "b = 1", false, 1, 34, 7, 2)
                ],
                ActiveTabId: id2,
                IsSplitMode: true,
                LeftTabId: id1,
                RightTabId: id2,
                ActivePane: "right");
            WorkspaceSessionStore.Save(wsState, wsPath);
            var loadedWs = WorkspaceSessionStore.Load(wsPath);
            Assert.NotNull(loadedWs);
            Assert.Equal(2, loadedWs!.Tabs.Count);
            Assert.True(loadedWs.IsSplitMode);
            Assert.Equal(id1, loadedWs.LeftTabId);
            Assert.Equal(id2, loadedWs.RightTabId);
            Assert.Equal("right", loadedWs.ActivePane);
            Assert.True(loadedWs.Tabs[0].IsPinned);
            Assert.Equal("b = 2", loadedWs.Tabs[1].Content);
        }
        finally
        {
            if (File.Exists(wsPath)) File.Delete(wsPath);
        }
    }

    [Fact]
    public void PreviewStepSize_And_QuickCompareWrapper()
    {
        // 1. PreviewStepSize preserves independent Frame vs Seconds values & converts with FPS
        var step = new PreviewStepSize();
        Assert.False(step.IsTimeMode);
        Assert.Equal(1, step.ResolveFrameStep(23.976));

        step.SetActiveValue(24);
        Assert.Equal(24, step.Frames);
        Assert.Equal(24, step.ResolveFrameStep(60.0));

        step.IsTimeMode = true;
        Assert.Equal(5.0, step.ActiveValue);
        Assert.Equal(120, step.ResolveFrameStep(24.0));

        step.SetActiveValue(2.5);
        Assert.Equal(2.5, step.Seconds);
        Assert.Equal(60, step.ResolveFrameStep(23.976));
        // Switching back to frames restores original frame step untouched
        step.IsTimeMode = false;
        Assert.Equal(24, step.ActiveValue);
        Assert.Equal(24, step.ResolveFrameStep(23.976));

        // Clamping and non-finite guards
        step.SetFrames(-5);
        Assert.Equal(PreviewStepSize.MinFrames, step.Frames);
        step.SetSeconds(double.NaN);
        Assert.Equal(5.0, step.Seconds);

        // 2. BuildScriptVsFileCompareScript wraps active output non-destructively
        const string srcScript = "import vapoursynth as vs\nclip = vs.core.std.BlankClip()\nclip.set_output(0)\n";
        var wrappedVideo = ScriptPipeline.BuildScriptVsFileCompareScript(srcScript, outputIndex: 0, mediaPath: @"D:\Media\encode ""test"".mkv");
        Assert.Contains("clip.set_output(0)", wrappedVideo);
        Assert.Contains("__vsscope_qc_outs.get(0)", wrappedVideo);
        Assert.Contains("is_img=False", wrappedVideo);
        Assert.Contains("D:\\\\Media\\\\encode \\\"test\\\".mkv", wrappedVideo);
        Assert.Contains("index=0, alpha=__vsscope_qc_alpha_a", wrappedVideo);
        Assert.Contains("index=1", wrappedVideo);

        var wrappedImg = ScriptPipeline.BuildScriptVsFileCompareScript(srcScript, outputIndex: 2, mediaPath: @"C:\ref\frame.png");
        Assert.Contains("__vsscope_qc_outs.get(2)", wrappedImg);
        Assert.Contains("is_img=True", wrappedImg);
    }

    [Fact]
    public void SlowPicsAuth_Meta_RepairWizard_StubGen_And_Mpls()
    {
        // 1. SlowPicsAuthStore DPAPI round-trip (no plaintext password on disk)
        var authPath = Path.Combine(Path.GetTempPath(), $"vsscope_auth_{Guid.NewGuid():N}.json");
        try
        {
            SlowPicsAuthStore.Save("alice", "s3cr3t!Pass", authPath);
            var rawJson = File.ReadAllText(authPath);
            Assert.Contains("alice", rawJson);
            Assert.DoesNotContain("s3cr3t!Pass", rawJson);
            var loaded = SlowPicsAuthStore.Load(authPath);
            Assert.NotNull(loaded);
            Assert.Equal("alice", loaded!.Username);
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal("s3cr3t!Pass", loaded.Password);
            }
            SlowPicsAuthStore.Clear(authPath);
            Assert.False(File.Exists(authPath));
        }
        finally
        {
            if (File.Exists(authPath)) File.Delete(authPath);
        }

        // 2. SlowPicsUploader payload with TMDB ID, tags & removeAfter
        var req = new SlowPicsUploadRequest(
            "Test Collection",
            [
                new SlowPicsSourceGroup("Source", [new SlowPicsImageItem("a.png", 10, "00:00:00.417")]),
                new SlowPicsSourceGroup("Encode", [new SlowPicsImageItem("b.png", 10, "00:00:00.417")])
            ],
            IsPublic: true,
            IsNsfw: false,
            RemoveAfterDays: 30,
            TmdbId: "MOVIE_12345",
            Tags: ["anime", "1080p"]);
        var payload = SlowPicsUploader.BuildCreatePayload(req, "browser-1", new Dictionary<string, string>());
        Assert.Equal("30", payload["removeAfter"]);
        Assert.Equal("MOVIE_12345", payload["tmdbId"]);
        Assert.Equal("anime", payload["tags[0]"]);
        Assert.Equal("1080p", payload["tags[1]"]);

        // 3. Repair Wizard: edgefixer.Continuity + QTempGaussMC + based_aa(EEDI3) + f3k_deband (multi-line imports must NOT duplicate!)
        const string baseScript = "import vapoursynth as vs\ncore = vs.core\nsrc = core.std.BlankClip()\nsrc.set_output(0)\n";
        var edgeReport = new DirtyEdgeReport(new CropRect(0, 0, 8, 8), 2, 2, 1, 1, 0.95, 24, "dirty");
        var wizOpts = new RepairWizardOptions(
            edgeReport,
            DirtyEdgeRepairMode.EdgeFixerContinuity,
            RepairAaPreset.Eedi3,
            RepairDebandPreset.F3kDeband,
            RepairDeinterlacePreset.Qtgmc);
        var wiz = RepairScriptBuilder.ApplyWizard(baseScript, 0, wizOpts);
        Assert.Contains("from vsdeinterlace import QTempGaussMC", wiz.UpdatedScript);
        Assert.Contains("from vsaa import EEDI3, NNEDI3, based_aa", wiz.UpdatedScript);
        Assert.Contains("from vsdeband import f3k_deband", wiz.UpdatedScript);
        Assert.Contains("QTempGaussMC().deinterlace(src, tff=True)", wiz.UpdatedScript);
        Assert.Contains("core.edgefixer.Continuity(repaired, left=2, top=1, right=2, bottom=1)", wiz.UpdatedScript);
        Assert.Contains("based_aa(repaired, rfactor=2.0, supersampler=NNEDI3(), antialiaser=EEDI3())", wiz.UpdatedScript);
        Assert.Contains("f3k_deband(repaired, radius=16, thr=[144, 96, 96], grain=0)", wiz.UpdatedScript);
        // Re-applying wizard must NOT duplicate import lines
        var wiz2 = RepairScriptBuilder.ApplyWizard(wiz.UpdatedScript, 0, wizOpts);
        Assert.Equal(1, wiz2.UpdatedScript.Split("from vsdeinterlace import QTempGaussMC").Length - 1);
        Assert.Equal(1, wiz2.UpdatedScript.Split("from vsaa import EEDI3, NNEDI3, based_aa").Length - 1);

        // 4. VapourSynthStubGenerator generates typed vapoursynth.pyi for both Core and bound VideoNode
        PluginDescriptor[] fakePlugins =
        [
            new("std", "com.vapoursynth.std", "Standard",
            [
                new("CropRel", "clip:vnode;left:int:opt;right:int:opt;from:int:opt;", "clip:vnode;")
            ])
        ];
        var stub = VapourSynthStubGenerator.Generate(fakePlugins);
        Assert.Contains("class _Plugin_std:", stub);
        Assert.Contains("class _BoundPlugin_std:", stub);
        Assert.Contains("def CropRel(self, clip: VideoNode, left: int | None = ..., right: int | None = ..., from_: int | None = ...) -> VideoNode: ...", stub);
        Assert.Contains("def CropRel(self, left: int | None = ..., right: int | None = ..., from_: int | None = ...) -> VideoNode: ...", stub);
        Assert.Contains("std: _BoundPlugin_std", stub);
        Assert.Contains("std: _Plugin_std", stub);

        // 5. BuiltInSnippets dependency check + localization + parameter guide comments
        var debandSnippet = UserLibraryStore.BuiltInSnippets.First(s => s.Id == "builtin-deband-placebo");
        Assert.False(string.IsNullOrWhiteSpace(debandSnippet.NameZh));
        Assert.False(string.IsNullOrWhiteSpace(debandSnippet.GuideZh));
        Assert.False(string.IsNullOrWhiteSpace(debandSnippet.GuideEn));
        Assert.All(UserLibraryStore.BuiltInSnippets, s =>
        {
            Assert.False(string.IsNullOrWhiteSpace(s.GuideZh));
            Assert.False(string.IsNullOrWhiteSpace(s.GuideEn));
        });
        var withComment = UserLibraryStore.ApplySnippet(baseScript, debandSnippet, isChinese: true);
        Assert.Contains("# libplacebo 去色带：", withComment.UpdatedScript);
        var missing = UserLibraryStore.GetMissingPlugins(debandSnippet, new HashSet<string>(["std", "resize"]));
        Assert.Equal(["placebo"], missing);
        Assert.Empty(UserLibraryStore.GetMissingPlugins(debandSnippet, new HashSet<string>(["std", "placebo"])));

        // 6. Blu-ray MPLS binary playlist parser
        var bdRoot = Path.Combine(Path.GetTempPath(), $"vsscope_bdmv_{Guid.NewGuid():N}");
        try
        {
            var plDir = Path.Combine(bdRoot, "PLAYLIST");
            var stDir = Path.Combine(bdRoot, "STREAM");
            Directory.CreateDirectory(plDir);
            Directory.CreateDirectory(stDir);
            var seg1 = Path.Combine(stDir, "00001.m2ts");
            var seg2 = Path.Combine(stDir, "00002.m2ts");
            File.WriteAllBytes(seg1, [0]);
            File.WriteAllBytes(seg2, [0]);

            // Minimal valid MPLS0200 with 2 PlayItems at offset 40
            var mplsBytes = new List<byte>();
            mplsBytes.AddRange("MPLS0200"u8.ToArray());
            mplsBytes.AddRange([0, 0, 0, 40]); // playListStart = 40
            while (mplsBytes.Count < 40) mplsBytes.Add(0);
            mplsBytes.AddRange([0, 0, 0, 30, 0, 0, 0, 2, 0, 0]); // len, reserved, numPlayItems=2, numSubPaths=0
            // PlayItem 1: length=10, "00001", "M2TS", pad
            mplsBytes.AddRange([0, 10]);
            mplsBytes.AddRange("00001M2TS\0"u8.ToArray());
            // PlayItem 2: length=10, "00002", "M2TS", pad
            mplsBytes.AddRange([0, 10]);
            mplsBytes.AddRange("00002M2TS\0"u8.ToArray());

            var mplsPath = Path.Combine(plDir, "00000.mpls");
            File.WriteAllBytes(mplsPath, mplsBytes.ToArray());

            var extracted = RepairScriptBuilder.TryExtractMplsM2tsFiles(mplsPath);
            Assert.Equal([seg1, seg2], extracted);
            var draft = RepairScriptBuilder.BuildMplsSourceDraft(mplsPath);
            Assert.Contains("core.std.Splice(segments", draft);
            Assert.Contains("00001.m2ts", draft);
            Assert.Contains("00002.m2ts", draft);
        }
        finally
        {
            if (Directory.Exists(bdRoot)) Directory.Delete(bdRoot, recursive: true);
        }
    }

    [Fact]
    public void CoreAndEditors_EdgeCaseRegressions()
    {
        // 1. ScriptCleanupHelper: FrameInfo functional unwrap, multi-line vsview import, comment in if is_preview,
        //    existing method set_output(0), and parenthesization of binary expressions.
        const string messy = """
            import vapoursynth as vs
            from vsview import (
                is_preview,
                set_output,
            )
            core = vs.core
            src = core.std.BlankClip()
            dbg = FrameInfo(src, "SRC")
            if is_preview():
            # top-level comment inside skip block
                set_output(dbg, "Preview", index=1)
            set_output(src + dbg)
            """;
        var clean = ScriptCleanupHelper.CleanForEncode(messy);
        Assert.DoesNotContain("vsview", clean);
        Assert.DoesNotContain("is_preview", clean);
        Assert.DoesNotContain("FrameInfo", clean);
        Assert.Contains("dbg = src", clean);
        Assert.Contains("(src + dbg).set_output(0)", clean);

        const string existingPrimary = """
            import vapoursynth as vs
            from vsview import set_output
            core = vs.core
            a = core.std.BlankClip()
            b = a.std.BoxBlur()
            a.set_output(0)
            set_output(b, "Alt")
            """;
        var cleanPrimary = ScriptCleanupHelper.CleanForEncode(existingPrimary);
        Assert.Contains("a.set_output(0)", cleanPrimary);
        Assert.DoesNotContain("b.set_output(0)", cleanPrimary);

        // 2. SmartScriptEditor: conditional rebinding continues downstream rewrite + ApplyReplaceRanges when target is `flt`
        const string condScript = """
            import vapoursynth as vs
            core = vs.core
            src = core.std.BlankClip()
            if False:
                src = src.std.BoxBlur()
            out = src.std.FlipVertical()
            out.set_output(0)
            """;
        var condMid = SmartScriptEditor.ApplyFilterTemplate(
            condScript,
            outputIndex: 0,
            templateCode: "{target} = core.std.CropRel({var}, left=2)",
            derivedVar: "cropped",
            insertAtLineNumber: 3);
        Assert.Contains("src = cropped.std.BoxBlur()", condMid.UpdatedScript);
        Assert.Contains("out = cropped.std.FlipVertical()", condMid.UpdatedScript);

        const string fltScript = "import vapoursynth as vs\ncore = vs.core\nflt = core.std.BlankClip()\nflt.set_output(0)\n";
        var ranged = SmartScriptEditor.ApplyReplaceRanges(fltScript, 0, [new SceneRange(10, 20)], filteredVar: "flt");
        Assert.DoesNotContain("replace_ranges(flt, flt,", ranged.UpdatedScript);
        Assert.Contains("replace_ranges(flt, flt2,", ranged.UpdatedScript);

        // 3. ApplyCrop does NOT mutate an earlier CropRel across a downstream resize on the same variable
        const string cropResizeScript = """
            import vapoursynth as vs
            core = vs.core
            clip = core.std.BlankClip(width=1920, height=1080)
            clip = core.std.CropRel(clip, left=2, right=2)
            clip = core.resize.Spline36(clip, width=1280, height=720)
            clip.set_output(0)
            """;
        var cropAfterResize = SmartScriptEditor.ApplyCrop(cropResizeScript, 0, new CropRect(4, 4, 0, 0), isAbsolute: true, 1280, 720);
        Assert.False(cropAfterResize.UpdatedInPlace);
        Assert.Contains("clip = core.std.CropRel(clip, left=2, right=2)", cropAfterResize.UpdatedScript);
        Assert.Contains("cropped = core.std.CropAbs(clip, width=1272, height=720, left=4, top=0)", cropAfterResize.UpdatedScript);

        // 4. RepairScriptBuilder respects existing `import awsmfunc as af` alias for AwsmfuncBbmod
        const string afScript = "import vapoursynth as vs\nimport awsmfunc as af\ncore = vs.core\nsrc = core.std.BlankClip()\nsrc.set_output(0)\n";
        var bbRep = new DirtyEdgeReport(new CropRect(0, 0, 0, 0), 0, 0, 2, 2, 0.95, 12, "dirty");
        var bbRes = RepairScriptBuilder.ApplyWizard(
            afScript, 0, new RepairWizardOptions(bbRep, DirtyEdgeRepairMode.AwsmfuncBbmod));
        Assert.Contains("af.bbmod(", bbRes.UpdatedScript);
        Assert.DoesNotContain("awf.bbmod(", bbRes.UpdatedScript);

        // 5. Bypass/unbypass managed FrameInfo guard + BuildNodeCompareScript line shift after A/B compare
        const string baseTwo = "import vapoursynth as vs\ncore = vs.core\nsrc = core.std.BlankClip()\nflt = src.std.BoxBlur()\nflt.set_output(0)\n";
        var withFi = SmartScriptEditor.ToggleFrameInfo(baseTwo).UpdatedScript;
        var fiNodes = ScriptPipeline.ExtractNodes(withFi);
        var fiNode = fiNodes[^1];
        var fiBypassed = SmartScriptEditor.ToggleBypassNode(withFi, fiNode).UpdatedScript;
        Assert.Contains("# [vsscope:bypass] if ", fiBypassed);
        var fiRestored = SmartScriptEditor.ToggleBypassNode(fiBypassed, ScriptPipeline.ExtractNodes(fiBypassed)[^1]).UpdatedScript;
        Assert.DoesNotContain("# [vsscope:bypass]", fiRestored);

        var withAb = SmartScriptEditor.ToggleBeforeAfterCompare(baseTwo, 4).UpdatedScript;
        var abNodes = ScriptPipeline.ExtractNodes(withAb).Where(static n => !n.IsBypassed).ToList();
        var fltAbNode = abNodes.First(static n => n.Name == "flt");
        var nodeCmp = SmartScriptEditor.BuildNodeCompareScript(withAb, fltAbNode);
        Assert.NotNull(nodeCmp);
        Assert.Contains("__vsscope_before = src", nodeCmp!.Script);
        Assert.Contains("__vsscope_after = flt", nodeCmp.Script);

        // 6. CompletionHelper: `vs.core.` returns plugins & QuerySignatureHelp ignores `#` comments
        PluginDescriptor[] plugins =
        [
            new("std", "com.vapoursynth.std", "Standard",
            [
                new("CropRel", "clip:vnode;left:int:opt;right:int:opt;any:int:opt;", "clip:vnode;")
            ])
        ];
        var vsCoreComp = CompletionHelper.Query("import vapoursynth as vs\nclip = vs.core.st", "import vapoursynth as vs\nclip = vs.core.st".Length, plugins);
        Assert.Contains(vsCoreComp.Items, static i => i.Label == "std");

        const string sigWithComment = "clip = core.std.CropRel(\n    src,  # note: (fake, comment)\n    right=";
        var sig = CompletionHelper.QuerySignatureHelp(sigWithComment, sigWithComment.Length, plugins);
        Assert.NotNull(sig);
        Assert.Equal("std.CropRel", sig!.FullName);
        Assert.Equal(2, sig.ActiveParameterIndex);

        // 7. VapourSynthStubGenerator: typed `any:int:opt` must NOT be dropped into `**kwargs`
        var stub = VapourSynthStubGenerator.Generate(plugins);
        Assert.Contains("any: int | None = ...", stub);
        Assert.DoesNotContain("**kwargs: Any", stub);

        // 8. ComparisonNamingRule: post-truncation Windows reserved device name guard
        var namingOpts = new ComparisonNamingOptions("{file}");
        var longCon = "CON" + new string(' ', 220) + "tail";
        var rule = new ComparisonNamingRule(namingOpts, "doc.vpy", longCon, "enc");
        var fileName = rule.BuildFileName(1, 0, 1, "Source", longCon);
        Assert.False(string.Equals(Path.GetFileNameWithoutExtension(fileName), "CON", StringComparison.OrdinalIgnoreCase));

        // 9. PreviewStepSize & ChapterHelper safety
        var step = new PreviewStepSize { IsTimeMode = false };
        step.SetActiveValue(double.PositiveInfinity);
        Assert.Equal(PreviewStepSize.MinFrames, step.Frames);
        step.IsTimeMode = true;
        step.SetSeconds(3600.0);
        Assert.True(step.ResolveFrameStep(1e9) > 0);

        var chapters = new List<ChapterEntry> { new(0, "Intro") };
        ChapterHelper.Upsert(chapters, 0, "Opening\r\nInjected");
        Assert.Equal("Opening  Injected", chapters[0].Name);

        // 10. SharedFrameBuffer.CopyToStrided rejects negative dimensions
        using var shm = new SharedFrameBuffer();
        shm.EnsureCapacity(64);
        var buf = new byte[64];
        unsafe
        {
            fixed (byte* p = buf)
            {
                var ptr = (IntPtr)p;
                Assert.Throws<ArgumentOutOfRangeException>(() => shm.CopyToStrided(ptr, -1, 2, 16));
                Assert.Throws<ArgumentOutOfRangeException>(() => shm.CopyToStrided(ptr, 2, -1, 16));
            }
        }
    }

    [Fact]
    public void SmartScriptEditor_ToggleFrameInfo_UsesAwsmfuncAndReusesExistingImport()
    {
        const string plainScript = "import vapoursynth as vs\ncore = vs.core\nsrc = core.std.BlankClip()\nsrc.set_output()\n";
        var enabled = SmartScriptEditor.ToggleFrameInfo(plainScript);
        Assert.True(SmartScriptEditor.IsFrameInfoEnabled(enabled.UpdatedScript));
        Assert.Contains("import awsmfunc as awf", enabled.UpdatedScript);
        Assert.Contains("frameinfo = awf.FrameInfo(src, title=\"src\")", enabled.UpdatedScript);
        Assert.DoesNotContain("FrameProps", enabled.UpdatedScript);

        var disabled = SmartScriptEditor.ToggleFrameInfo(enabled.UpdatedScript);
        Assert.False(SmartScriptEditor.IsFrameInfoEnabled(disabled.UpdatedScript));
        Assert.Contains("frameinfo_enabled = False", disabled.UpdatedScript);

        var reenabled = SmartScriptEditor.ToggleFrameInfo(disabled.UpdatedScript);
        Assert.True(SmartScriptEditor.IsFrameInfoEnabled(reenabled.UpdatedScript));

        const string existingAwfScript = "import awsmfunc as af\nfrom vstools import core\nsrc10 = core.std.BlankClip()\nsrc10.set_output()\n";
        var reused = SmartScriptEditor.ToggleFrameInfo(existingAwfScript);
        Assert.Equal(1, reused.UpdatedScript.Split("import awsmfunc").Length - 1);
        Assert.Contains("frameinfo = af.FrameInfo(src10, title=\"src10\")", reused.UpdatedScript);

        const string directImportScript = "from awsmfunc import FrameInfo\nfrom vstools import core\nsrc = core.std.BlankClip()\nsrc.set_output()\n";
        var direct = SmartScriptEditor.ToggleFrameInfo(directImportScript);
        Assert.DoesNotContain("import awsmfunc as", direct.UpdatedScript);
        Assert.Contains("frameinfo = FrameInfo(src, title=\"src\")", direct.UpdatedScript);
    }

    [Fact]
    public void BlurayPlaylistParser_And_SnapshotPathHelper_WorkCorrectly()
    {
        // Build a valid minimal MPLS0200 buffer with 3 M2TS PlayItems: 10s, 20s, 15s at 45kHz
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, System.Text.Encoding.ASCII, leaveOpen: true);
        void WriteU32BE(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, v);
            bw.Write(b);
        }
        void WriteU16BE(ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(b, v);
            bw.Write(b);
        }

        bw.Write("MPLS0200"u8);
        WriteU32BE(40); // PlayList section offset
        bw.Write(new byte[28]); // padding to offset 40

        // PlayList section: 4-byte size + 2-byte reserved + 2-byte playItemCount + 2-byte subPathCount + 3*(2+20)
        WriteU32BE(6 + 3 * 22);
        WriteU16BE(0);
        WriteU16BE(3);
        WriteU16BE(0);

        (string Name, uint InTicks, uint OutTicks)[] items =
        [
            ("00001", 45000, 45000 + 10 * 45000),
            ("00002", 45000, 45000 + 20 * 45000),
            ("00003", 45000, 45000 + 15 * 45000),
        ];
        foreach (var (name, tIn, tOut) in items)
        {
            WriteU16BE(20);
            bw.Write(System.Text.Encoding.ASCII.GetBytes(name));
            bw.Write("M2TS"u8);
            bw.Write(new byte[3]); // padding to offset 12
            WriteU32BE(tIn);
            WriteU32BE(tOut);
        }

        var report = BlurayPlaylistParser.ParseSeams(ms.ToArray(), fps: 24.0, clipNumFrames: 1200);
        Assert.Equal(3, report.PlayItemCount);
        Assert.Equal(45.0, report.TotalSeconds, precision: 3);
        Assert.Equal(2, report.Seams.Count);
        Assert.Equal(240u, report.Seams[0].FrameNumber);
        Assert.Equal("00002.m2ts", report.Seams[0].ClipName);
        Assert.Equal(720u, report.Seams[1].FrameNumber);
        Assert.Equal("00003.m2ts", report.Seams[1].ClipName);
        Assert.Throws<InvalidDataException>(() => BlurayPlaylistParser.ParseSeams("NOT_MPLS"u8, 24.0));

        var fileName = SnapshotPathHelper.BuildSuggestedFileName(
            "{scriptName}_{output}_f{frame}_{time}.{ext}",
            Path.Combine(Path.GetTempPath(), "encode", "ep01:test.vpy"),
            "ep01.vpy",
            "Source/A",
            0,
            42,
            "00:00:01.750");
        Assert.Equal("ep01_test_Source_A_f000042_00-00-01.750.png", fileName);

        // Rooted template enforces .png extension and guards Windows reserved device names
        var rooted = SnapshotPathHelper.BuildSuggestedFileName(
            Path.Combine(Path.GetTempPath(), "CON"),
            null,
            "doc.vpy",
            "out0",
            0,
            1,
            "00:00:00.042");
        Assert.EndsWith("_CON.png", rooted);
    }

    [Fact]
    public async Task FlowEncodeMigration_EmbeddedChapters_And_PythonIntellisense_Work()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"vsscope_parity_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 1. FlowEncode camelCase user library auto-migration to VSScope snake_case user_library.json
            var feJson = """
            {
              "snippets": [
                {
                  "id": "fe-snip-1",
                  "name": "My Deband",
                  "code": "{target} = core.neo_f3kdb.Deband({var})",
                  "outputVariable": "debanded",
                  "importLine": "import vapoursynth as vs",
                  "isPinned": true
                }
              ],
              "scriptTemplates": [
                {
                  "id": "fe-tpl-1",
                  "name": "Anime 1080p",
                  "content": "import vapoursynth as vs\ncore = vs.core\n",
                  "isPinned": true
                }
              ]
            }
            """;
            var fePath = Path.Combine(tmpDir, "vapoursynth-user-library.json");
            var vsPath = Path.Combine(tmpDir, "user_library.json");
            await File.WriteAllTextAsync(fePath, feJson);

            var added = UserLibraryStore.TryMigrateFromFlowEncode(fePath, vsPath);
            Assert.Equal(2, added);
            var migrated = UserLibraryStore.Load(vsPath);
            Assert.Single(migrated.Snippets);
            Assert.Equal("debanded", migrated.Snippets[0].OutputVariable);
            Assert.True(migrated.Snippets[0].IsPinned);
            Assert.Single(migrated.ScriptTemplates);
            Assert.Equal("Anime 1080p", migrated.ScriptTemplates[0].Name);
            // Re-running migration does not duplicate
            Assert.Equal(0, UserLibraryStore.TryMigrateFromFlowEncode(fePath, vsPath));

            // 2. ffprobe embedded chapters JSON parsing + source media extraction
            var ffprobeJson = """
            {
              "chapters": [
                { "id": 0, "start_time": "0.000000", "tags": { "title": "Opening" } },
                { "id": 1, "start_time": "90.000000", "tags": { "title": "Part A" } },
                { "id": 2, "start_time": "600.500000" }
              ]
            }
            """;
            var chapters = ChapterHelper.ParseFfprobeChaptersJson(ffprobeJson, 24, 1, maxFrame: 20000);
            Assert.Equal(3, chapters.Count);
            Assert.Equal(0u, chapters[0].FrameNumber);
            Assert.Equal("Opening", chapters[0].Name);
            Assert.Equal(2160u, chapters[1].FrameNumber);
            Assert.Equal("Part A", chapters[1].Name);
            Assert.Equal(14412u, chapters[2].FrameNumber);
            Assert.Equal("Chapter 03", chapters[2].Name);

            var mkvPath = Path.Combine(tmpDir, "sample.mkv");
            await File.WriteAllBytesAsync(mkvPath, [0]);
            var vpyText = $"src = core.lsmas.LWLibavSource(r\"{mkvPath}\")\nsrc.set_output()\n";
            Assert.Equal(mkvPath, ScriptPipeline.ExtractPrimarySourceMediaPath(vpyText, Path.Combine(tmpDir, "ep.vpy")));

            // 3. VSAPI hover & local Go-to-Definition
            PluginDescriptor[] plugins =
            [
                new("std", "com.vapoursynth.std", "Standard", [new("CropRel", "clip:vnode;left:int:opt;", "clip:vnode;")])
            ];
            var hover = CompletionHelper.QueryVsApiHover("clip = core.std.CropRel(src)", 20, plugins);
            Assert.NotNull(hover);
            Assert.Contains("std.CropRel", hover!.Signature);

            const string localScript = "def my_filter(c):\n    return c\nout = my_filter(src)\n";
            var defIdx = localScript.LastIndexOf("my_filter", StringComparison.Ordinal) + 2;
            var localDef = CompletionHelper.FindLocalDefinition(localScript, defIdx);
            Assert.NotNull(localDef);
            Assert.True(localDef!.IsCurrentBuffer);
            Assert.Equal(1, localDef.Line);

            // 4. Python third-party / stdlib package completion & hover via PythonIntellisenseService
            if (PythonIntellisenseService.ResolvePythonExecutable() is not null)
            {
                using var pySvc = new PythonIntellisenseService();
                const string pyCode = "import math as m\nval = m.sq";
                var comp = await pySvc.CompleteAsync(pyCode, pyCode.Length, null);
                Assert.Contains(comp.Items, i => i.Label == "sqrt");

                const string pyHoverCode = "import math as m\nval = m.sqrt(4)\n";
                var pyHover = await pySvc.HoverAsync(pyHoverCode, pyHoverCode.IndexOf("sqrt", StringComparison.Ordinal) + 1, null);
                Assert.NotNull(pyHover);
                Assert.Contains("sqrt", pyHover!.Signature ?? pyHover.Title);
            }

            // 5. FeBridgeClient FlowEncode path normalization (DisplayIcon ",0" suffix + directory resolution)
            var fakeFeDir = Path.Combine(tmpDir, "FlowEncodeApp");
            Directory.CreateDirectory(fakeFeDir);
            var fakeFeExe = Path.Combine(fakeFeDir, "FlowEncode.exe");
            await File.WriteAllBytesAsync(fakeFeExe, [0]);
            Assert.Equal(fakeFeExe, FeBridgeClient.NormalizeFlowEncodeExe($"\"{fakeFeExe}\",0"));
            Assert.Equal(fakeFeExe, FeBridgeClient.NormalizeFlowEncodeExe(fakeFeDir));
            Assert.Null(FeBridgeClient.NormalizeFlowEncodeExe(Path.Combine(tmpDir, "Missing.exe")));

            var savedVpy = Path.Combine(tmpDir, "clean_ep01.vpy");
            await File.WriteAllTextAsync(savedVpy, "src = 1\n");
            // Matching on-disk script returns original path directly
            Assert.Equal(savedVpy, FeBridgeClient.ResolveOrStageScriptPathForLaunch(savedVpy, "src = 1\n", Path.Combine(tmpDir, "handoff")));
            // Modified/unsaved script writes a staged .vpy preserving original working dir
            var staged = FeBridgeClient.ResolveOrStageScriptPathForLaunch(savedVpy, "src = 2\n", Path.Combine(tmpDir, "handoff"));
            Assert.NotNull(staged);
            Assert.EndsWith(".vpy", staged);
            Assert.NotEqual(savedVpy, staged);
            Assert.Contains("src = 2", await File.ReadAllTextAsync(staged!));

            // 6. ScriptSessionStore supports tab:/media: synthetic keys & migrates bookmarks on Save without loss
            var sessPath = Path.Combine(tmpDir, "sessions.json");
            var draftKey = "tab:draft-1234";
            ScriptSessionStore.Save(new ScriptSessionState(
                draftKey,
                LastFrame: 120,
                Bookmarks: [new PersistedBasketItem(42, "00:00:01.750"), new PersistedBasketItem(120, "00:00:05.000")]), sessPath);
            var loadedDraft = ScriptSessionStore.Load(draftKey, sessPath);
            Assert.NotNull(loadedDraft);
            Assert.Equal(2, loadedDraft!.Bookmarks!.Count);

            ScriptSessionStore.MigrateKey(draftKey, savedVpy, sessPath);
            Assert.Null(ScriptSessionStore.Load(draftKey, sessPath));
            var migratedSess = ScriptSessionStore.Load(savedVpy, sessPath);
            Assert.NotNull(migratedSess);
            Assert.Equal([42u, 120u], migratedSess!.Bookmarks!.Select(static b => b.FrameNumber).ToArray());
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void FramePropsSemanticGrouping_And_SceneRangeQpfileImportExport_WorkAsExpected()
    {
        // 1. Semantic formatting & categorized grouping (vsview-frameprops-extended parity)
        FramePropertyEntry[] props =
        [
            new("_Matrix", "1"),
            new("_Transfer", "16"),
            new("_Primaries", "9"),
            new("_Range", "0"),
            new("_ColorRange", "0"),
            new("_ChromaLocation", "2"),
            new("_FieldBased", "0"),
            new("_PictType", "I"),
            new("_Combed", "1"),
            new("ContentLightLevelMax", "1000"),
            new("PlaneStatsAverage", "0.42"),
            new("CustomTag", "abc")
        ];

        var grouped = FramePropsHelper.BuildGroupedItems(props, null, onlyDiffs: false, searchQuery: null, isChinese: false);
        Assert.Contains(grouped, i => i.IsHeader && i.Category == FramePropCategory.ColorHdr);
        Assert.Contains(grouped, i => i.IsHeader && i.Category == FramePropCategory.FrameTiming);
        Assert.Contains(grouped, i => i.IsHeader && i.Category == FramePropCategory.InterlacingScene);
        Assert.Contains(grouped, i => i.IsHeader && i.Category == FramePropCategory.QualityMetrics);
        Assert.Contains(grouped, i => i.IsHeader && i.Category == FramePropCategory.Other);
        Assert.Contains(grouped, i => !i.IsHeader && i.Text.Contains("BT.709"));
        Assert.Contains(grouped, i => !i.IsHeader && i.Text.Contains("PQ / ST 2084"));
        Assert.Contains(grouped, i => !i.IsHeader && i.Text.StartsWith("_Range =", StringComparison.Ordinal) && i.Text.Contains("Limited / TV"));
        Assert.Contains(grouped, i => !i.IsHeader && i.Text.StartsWith("_ColorRange =", StringComparison.Ordinal) && i.Text.Contains("Full / PC, legacy"));
        Assert.Contains(grouped, i => !i.IsHeader && i.Text.Contains("1000 nits"));
        Assert.Contains(grouped, i => !i.IsHeader && i.IsAlert && i.Text.Contains("(Combed)"));

        var groupedZh = FramePropsHelper.BuildGroupedItems(props, null, onlyDiffs: false, searchQuery: null, isChinese: true);
        Assert.Contains(groupedZh, i => i.IsHeader && i.Text.Contains("交错与场景切换"));
        Assert.Contains(groupedZh, i => !i.IsHeader && i.IsAlert && i.Text.Contains("存在拉丝"));
        Assert.Contains(groupedZh, i => !i.IsHeader && i.Text.Contains("有限范围 / TV"));

        // Searching by semantic label finds the underlying property
        var searchPq = FramePropsHelper.BuildGroupedItems(props, null, onlyDiffs: false, searchQuery: "2084");
        Assert.Contains(searchPq, i => !i.IsHeader && i.Text.StartsWith("_Transfer", StringComparison.Ordinal));

        // 2. Named SceneRanges + qpfile export + universal import parser
        SceneRange[] namedRanges =
        [
            SceneRangeHelper.Normalize(0, 2159, "OP"),
            SceneRangeHelper.Normalize(2160, 5000, "Part A"),
            SceneRangeHelper.Normalize(5001, 5200)
        ];
        Assert.StartsWith("OP  0..2159", namedRanges[0].Label);
        Assert.StartsWith("5001..5200", namedRanges[2].Label);

        var qp = SceneRangeHelper.BuildQpfile(namedRanges);
        Assert.Equal($"0 I -1{Environment.NewLine}2160 I -1{Environment.NewLine}5001 I -1", qp);

        // Parse qpfile back into ranges using maxFrame
        var fromQp = SceneRangeHelper.ParseSceneText(qp, maxFrame: 5200);
        Assert.Equal(3, fromQp.Count);
        Assert.Equal((0u, 2159u), (fromQp[0].StartFrame, fromQp[0].EndFrame));
        Assert.Equal((2160u, 5000u), (fromQp[1].StartFrame, fromQp[1].EndFrame));
        Assert.Equal((5001u, 5200u), (fromQp[2].StartFrame, fromQp[2].EndFrame));

        // Round-trip named scene list
        var namedList = SceneRangeHelper.BuildNamedSceneList(namedRanges);
        var fromNamed = SceneRangeHelper.ParseSceneText(namedList);
        Assert.Equal(3, fromNamed.Count);
        Assert.Equal("OP", fromNamed[0].Name);
        Assert.Equal("Part A", fromNamed[1].Name);
        Assert.Null(fromNamed[2].Name);

        // Parse replace_ranges Python snippet
        var fromPy = SceneRangeHelper.ParseSceneText("clip = replace_ranges(clip, flt, [(100, 200), (500, 650)])");
        Assert.Equal(2, fromPy.Count);
        Assert.Equal((100u, 200u), (fromPy[0].StartFrame, fromPy[0].EndFrame));
        Assert.Equal((500u, 650u), (fromPy[1].StartFrame, fromPy[1].EndFrame));

        // Parse x264/x265 zones
        var fromZones = SceneRangeHelper.ParseSceneText("100,200,b=0.8/500,600,q=16");
        Assert.Equal(2, fromZones.Count);
        Assert.Equal("b=0.8", fromZones[0].Name);

        // Parse Av1an zones (exclusive end frame)
        var fromAv1an = SceneRangeHelper.ParseSceneText("100 201 svt-av1 --crf 18\n500 601 svt-av1 --crf 14");
        Assert.Equal(2, fromAv1an.Count);
        Assert.Equal((100u, 200u), (fromAv1an[0].StartFrame, fromAv1an[0].EndFrame));
        Assert.Equal((500u, 600u), (fromAv1an[1].StartFrame, fromAv1an[1].EndFrame));
    }

    [Fact]
    public void SmartScriptEditor_CumulativeCropMergesUpstreamAcrossSameResFilters()
    {
        // Real-world script with upstream std.Crop(20) followed by FillBorders + awf.zresize edgefix + depth
        const string script = """
            import awsmfunc as awf
            from vstools import DitherType, core, depth
            import vapoursynth as vs
            core = vs.core

            file = r"F:\yp\forgotten\00800 PID 4113.avc"
            src = core.lsmas.LWLibavSource(file)
            resized = core.std.Crop(src, top=20, bottom=20)
            filtered = resized.fb.FillBorders(top=1, bottom=1, mode="fillmargins")
            resized = awf.zresize(filtered, top=1, bottom=1)
            src10 = depth(resized, 10, dither_type=DitherType.ERROR_DIFFUSION)
            src10.set_output()
            """;

        // Applying an additional (0, 0, 22, 22) crop merges directly into `resized = core.std.Crop(src, top=42, bottom=42)`
        var merged = SmartScriptEditor.ApplyCrop(script, 0, new CropRect(0, 0, 22, 22));
        Assert.True(merged.UpdatedInPlace);
        Assert.Equal("resized", merged.ResolvedVariableName);
        Assert.Contains("resized = core.std.Crop(src, top=42, bottom=42)", merged.UpdatedScript);
        Assert.DoesNotContain("CropRel", merged.UpdatedScript);
        Assert.Contains("src10.set_output()", merged.UpdatedScript);
        // Must remain exactly ONE crop call in the entire script
        Assert.Single(merged.UpdatedScript.Split('\n'), l => l.Contains("std.Crop"));

        // Legacy CropRel is also cleanly accumulated and normalized to core.std.Crop
        const string legacyScript = """
            import vapoursynth as vs
            core = vs.core
            src = core.lsmas.LWLibavSource(r"a.avc")
            cropped = core.std.CropRel(src, left=0, right=0, top=138, bottom=138)
            cropped.set_output()
            """;
        var mergedLegacy = SmartScriptEditor.ApplyCrop(legacyScript, 0, new CropRect(0, 0, 2, 2));
        Assert.True(mergedLegacy.UpdatedInPlace);
        Assert.Contains("cropped = core.std.Crop(src, top=140, bottom=140)", mergedLegacy.UpdatedScript);
        Assert.DoesNotContain("CropRel", mergedLegacy.UpdatedScript);

        // RepairScriptBuilder also merges detected border delta into existing upstream std.Crop without duplicate Crop
        var rep = new DirtyEdgeReport(new CropRect(0, 0, 4, 4), 0, 0, 1, 1, 0.95, 12, "Crop+Dirty");
        var repaired = RepairScriptBuilder.ApplyRepair(script, 0, rep, DirtyEdgeRepairMode.FillBorders);
        Assert.Contains("resized = core.std.Crop(src, top=24, bottom=24)", repaired.UpdatedScript);
        Assert.Single(repaired.UpdatedScript.Split('\n'), l => l.Contains("std.Crop"));
    }

    [Fact]
    public void RedTeam_RepairWizard_VivtcPlusBbmod_ResolvesAwfAlias()
    {
        const string script = """
            import vapoursynth as vs
            core = vs.core
            src = core.std.BlankClip(width=1920, height=1080, format=vs.YUV420P8)
            src.set_output()
            """;
        var rep = new DirtyEdgeReport(new CropRect(0, 0, 0, 0), 2, 2, 1, 1, 0.9, 10, "Dirty");
        var opts = new RepairWizardOptions(
            rep,
            EdgeMode: DirtyEdgeRepairMode.AwsmfuncBbmod,
            Deinterlace: RepairDeinterlacePreset.VivtcIvtc);
        var res = RepairScriptBuilder.ApplyWizard(script, 0, opts);

        Assert.Contains("import awsmfunc as awf", res.UpdatedScript);
        Assert.Contains("from vsdeinterlace import vdecimate, vfm", res.UpdatedScript);
        Assert.Contains("awf.bbmod(", res.UpdatedScript);
        Assert.DoesNotContain("vdecimate.bbmod(", res.UpdatedScript);
    }

    [Fact]
    public void RedTeam_SmartScriptEditor_CropMergeSafetyAndBoundaries()
    {
        // 1. awf.zresize(preset=720) & vsscale .scale(...) & SeparateFields() must block upstream merge
        const string zresizePreset = """
            import vapoursynth as vs
            import awsmfunc as awf
            core = vs.core
            src = core.std.BlankClip(width=1920, height=1080)
            c = core.std.Crop(src, top=10, bottom=10)
            r = awf.zresize(c, preset=720)
            r.set_output()
            """;
        var r1 = SmartScriptEditor.ApplyCrop(zresizePreset, 0, new CropRect(0, 0, 4, 4));
        Assert.False(r1.UpdatedInPlace);
        Assert.Contains("c = core.std.Crop(src, top=10, bottom=10)", r1.UpdatedScript);

        const string hermiteScale = """
            import vapoursynth as vs
            from vsscale import Hermite
            core = vs.core
            src = core.std.BlankClip(width=1920, height=1080)
            c = core.std.Crop(src, top=10, bottom=10)
            r = Hermite(linear=True).scale(c, 1280, 720)
            r.set_output()
            """;
        var r2 = SmartScriptEditor.ApplyCrop(hermiteScale, 0, new CropRect(0, 0, 4, 4));
        Assert.False(r2.UpdatedInPlace);

        const string sepFields = """
            import vapoursynth as vs
            core = vs.core
            src = core.std.BlankClip(width=1920, height=1080)
            c = core.std.Crop(src, top=10, bottom=10)
            f = c.std.SeparateFields()
            f.set_output()
            """;
        var r3 = SmartScriptEditor.ApplyCrop(sepFields, 0, new CropRect(0, 0, 4, 4));
        Assert.False(r3.UpdatedInPlace);

        // 2. Chained call after Crop(...) must NOT be overwritten
        const string chained = """
            import vapoursynth as vs
            core = vs.core
            src = core.std.BlankClip(width=1920, height=1080)
            c = core.std.Crop(src, top=10).std.BoxBlur()
            c.set_output()
            """;
        var r4 = SmartScriptEditor.ApplyCrop(chained, 0, new CropRect(0, 0, 4, 4));
        Assert.False(r4.UpdatedInPlace);
        Assert.Contains(".std.BoxBlur()", r4.UpdatedScript);

        // 3. Non-literal crop expression (`top=h`) must abort in-place merge
        const string exprCrop = """
            import vapoursynth as vs
            core = vs.core
            h = 20
            src = core.std.BlankClip(width=1920, height=1080)
            c = core.std.Crop(src, top=h, bottom=h)
            c.set_output()
            """;
        var r5 = SmartScriptEditor.ApplyCrop(exprCrop, 0, new CropRect(0, 0, 4, 4));
        Assert.False(r5.UpdatedInPlace);
        Assert.Contains("top=h, bottom=h", r5.UpdatedScript);

        // 4. Multi-clip combinator (`replace_ranges`) and shared upstream variable must block in-place merge
        const string sharedBranch = """
            import vapoursynth as vs
            core = vs.core
            src = core.std.BlankClip(width=1920, height=1080)
            c = core.std.Crop(src, top=10, bottom=10)
            a = c.std.BoxBlur()
            b = c.std.FlipVertical()
            a.set_output(0)
            b.set_output(1)
            """;
        var r6 = SmartScriptEditor.ApplyCrop(sharedBranch, 0, new CropRect(0, 0, 4, 4));
        Assert.False(r6.UpdatedInPlace);
        Assert.Contains("c = core.std.Crop(src, top=10, bottom=10)", r6.UpdatedScript);

        // 5. Absolute crop accumulates left/top offsets cleanly (and parses x=/y= aliases)
        const string absCrop = """
            import vapoursynth as vs
            core = vs.core
            src = core.std.BlankClip(width=1920, height=1080)
            c = core.std.CropAbs(src, width=1880, height=1060, x=20, y=10)
            c.set_output()
            """;
        var r7 = SmartScriptEditor.ApplyCrop(absCrop, 0, new CropRect(10, 10, 4, 4), isAbsolute: true, clipWidth: 1880, clipHeight: 1060);
        Assert.True(r7.UpdatedInPlace);
        Assert.Contains("c = core.std.CropAbs(src, width=1860, height=1052, left=30, top=14)", r7.UpdatedScript);

        // 6. Indented set_output preserves block indentation
        const string indentedOut = """
            import vapoursynth as vs
            core = vs.core
            src = core.std.BlankClip(width=1920, height=1080)
            if True:
                src.set_output()
            """;
        var r8 = SmartScriptEditor.ApplyCrop(indentedOut, 0, new CropRect(0, 0, 10, 10));
        Assert.Contains("    cropped = core.std.Crop(src, top=10, bottom=10)", r8.UpdatedScript);
        Assert.Contains("    cropped.set_output()", r8.UpdatedScript);
    }

    [Fact]
    public void RedTeam_SmartScriptEditor_EnsureImportLine_SafeOnComplexForms()
    {
        // Parenthesized multi-line import already contains depth; must NOT duplicate or corrupt
        const string multiLineImp = """
            import vapoursynth as vs
            from vstools import (
                core,
                depth,
            )
            src = core.std.BlankClip()
            src.set_output()
            """;
        var r1 = SmartScriptEditor.ApplyFilterTemplate(multiLineImp, 0, "{target} = depth({var}, 10)", importLine: "from vstools import depth", derivedVar: "d");
        Assert.Single(r1.UpdatedScript.Split('\n'), l => l.Contains("from vstools import"));

        // Wildcard import must NOT append `, DitherType` onto `import *`
        const string wildcardImp = """
            import vapoursynth as vs
            from vstools import *
            core = vs.core
            src = core.std.BlankClip()
            src.set_output()
            """;
        var r2 = SmartScriptEditor.ApplyFilterTemplate(wildcardImp, 0, "{target} = depth({var}, 10)", importLine: "from vstools import depth", derivedVar: "d");
        Assert.DoesNotContain("import *,", r2.UpdatedScript);
        Assert.Contains("from vstools import depth", r2.UpdatedScript);

        // Backslash continuation must NOT corrupt syntax
        const string backslashImp = """
            import vapoursynth as vs
            from vstools import \
                core
            src = core.std.BlankClip()
            src.set_output()
            """;
        var r3 = SmartScriptEditor.ApplyFilterTemplate(backslashImp, 0, "{target} = depth({var}, 10)", importLine: "from vstools import depth", derivedVar: "d");
        Assert.DoesNotContain("\\,", r3.UpdatedScript);
        Assert.Contains("from vstools import depth", r3.UpdatedScript);
    }

    [Fact]
    public void RedTeam_UserLibraryStore_SnippetsGuidesAndTempVars()
    {
        var aaLight = UserLibraryStore.BuiltInSnippets.First(s => s.Id == "builtin-aa-light");
        Assert.Contains("_aa =", aaLight.Code);
        Assert.DoesNotContain("\naa =", "\n" + aaLight.Code);

        var maskDetail = UserLibraryStore.BuiltInSnippets.First(s => s.Id == "builtin-mask-detail");
        Assert.Contains("_dmask =", maskDetail.Code);

        var bm3d = UserLibraryStore.BuiltInSnippets.First(s => s.Id == "builtin-denoise-bm3d");
        Assert.Null(bm3d.RequiredPlugins);

        // Multi-line guide prefixes every line with '#'
        var multiGuide = new UserSnippet("t1", "Test", "{target} = {var}", "out", null, false, null, null, null, "第一行说明\n第二行说明", "Line 1\nLine 2");
        const string baseScript = "import vapoursynth as vs\ncore = vs.core\nsrc = core.std.BlankClip()\nsrc.set_output()\n";
        var applied = UserLibraryStore.ApplySnippet(baseScript, multiGuide, isChinese: true, includeGuideComment: true);
        Assert.Contains("# 第一行说明\n# 第二行说明\n", applied.UpdatedScript.ReplaceLineEndings("\n"));

        // AddOrUpdateSnippet preserves existing GuideZh/GuideEn
        var tmpPath = Path.Combine(Path.GetTempPath(), $"vsscope_lib_{Guid.NewGuid():N}.json");
        try
        {
            var initial = new UserLibraryDocument([multiGuide], []);
            UserLibraryStore.Save(initial, tmpPath);
            var updated = UserLibraryStore.AddOrUpdateSnippet("Test", "{target} = {var}.std.FlipVertical()", "out", null, existingId: "t1", filePath: tmpPath);
            var saved = updated.Snippets.Single(s => s.Id == "t1");
            Assert.Equal("第一行说明\n第二行说明", saved.GuideZh);
            Assert.Equal("Line 1\nLine 2", saved.GuideEn);
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }
    }

    [Fact]
    public void RedTeam_SceneRangeHelper_And_FramePropsHelper_EdgeCases()
    {
        // Av1an -1 end frame resolves to maxFrame
        var av1an = SceneRangeHelper.ParseSceneText("100 -1 svt-av1 --crf 18", maxFrame: 2499);
        Assert.Single(av1an);
        Assert.Equal((100u, 2499u), (av1an[0].StartFrame, av1an[0].EndFrame));

        // Multi-line/commented x264 zones & slash in label not misparsed
        var zones = SceneRangeHelper.ParseSceneText("# zones\n100,200,b=0.8/500,600,q=16\n");
        Assert.Equal(2, zones.Count);
        var labelSlash = SceneRangeHelper.ParseSceneText("100, 200, OP / Credit");
        Assert.Single(labelSlash);
        Assert.Equal("OP / Credit", labelSlash[0].Name);

        // Label with [OP] and (1, 2) must NOT trigger tuple parser; exclusive=True subtracts 1
        var bracketLabel = SceneRangeHelper.ParseSceneText("100..250 [OP] (1, 2)");
        Assert.Single(bracketLabel);
        Assert.Equal((100u, 250u), (bracketLabel[0].StartFrame, bracketLabel[0].EndFrame));

        var excl = SceneRangeHelper.ParseSceneText("clip = replace_ranges(clip, flt, [(10, 20)], exclusive=True)");
        Assert.Single(excl);
        Assert.Equal((10u, 19u), (excl[0].StartFrame, excl[0].EndFrame));

        // OGM CHAPTER1= without zero padding
        var ogm = SceneRangeHelper.ParseSceneText("CHAPTER1=00:00:00.000\nCHAPTER1NAME=Intro\nCHAPTER2=00:00:10.000\nCHAPTER2NAME=Part A", maxFrame: 1000, fpsNum: 24, fpsDen: 1);
        Assert.Equal(2, ogm.Count);
        Assert.Equal((0u, 239u, "Intro"), (ogm[0].StartFrame, ogm[0].EndFrame, ogm[0].Name));

        // Qpfile unhashed label & out-of-bounds skip
        var qp = SceneRangeHelper.ParseSceneText("100 K OP\n5000 K Beyond", maxFrame: 1000);
        Assert.Single(qp);
        Assert.Equal((100u, 1000u, "OP"), (qp[0].StartFrame, qp[0].EndFrame, qp[0].Name));

        // FramePropsHelper._AbsoluteTime extreme value must not throw OverflowException
        var formatted = FramePropsHelper.FormatValue("_AbsoluteTime", "1e20", isChinese: false);
        Assert.Equal("1e20", formatted);
    }

    [Fact]
    public void ComparisonNamingRule_Supports_Timecode_PictType_And_SlowPicsHelperPreset()
    {
        var opts = new ComparisonNamingOptions(ComparisonNamingRule.SlowPicsHelperTemplate);
        Assert.True(ComparisonNamingRule.TryValidate(opts, "test.vpy", "Source", "Encode", out var preview, out var error));
        Assert.Null(error);
        Assert.Equal("00-00-50.050__n00_Source_B_f001200.png", preview);

        var rule = new ComparisonNamingRule(opts, "test.vpy", "Source", "Encode");
        Assert.True(rule.UsesPictType);
        Assert.Equal(
            "01-02-03.456__n01_Encode_P_f004200.png",
            rule.BuildFileName(4200, 1, 4200, "Encode", "B: Encode", "01:02:03.456", "p"));
        Assert.Equal(
            "00-00-00.000__n00_Source_U_f000010.png",
            rule.BuildFileName(10, 0, 10, "Source", "Source", null, null));

        var defaultRule = new ComparisonNamingRule(new ComparisonNamingOptions());
        Assert.False(defaultRule.UsesPictType);
    }

    [Fact]
    public void UserLibraryStore_Includes_OrderedSources_EwaLanczos_And_MpvDebandSnippets()
    {
        var ids = UserLibraryStore.BuiltInSnippets.Select(static s => s.Id).ToHashSet();
        Assert.DoesNotContain("builtin-src-vssource", ids);
        Assert.Contains("builtin-src-bs", ids);
        Assert.Contains("builtin-src-ffms2", ids);
        Assert.Contains("builtin-src-lsmas", ids);
        Assert.Contains("builtin-upscale-ewalanczos", ids);
        Assert.Contains("builtin-chroma-444", ids);
        Assert.Contains("builtin-props-typed", ids);
        Assert.Contains("builtin-deband-mpv", ids);

        // Source loaders must put BestSource first and every source must have zh/en hover guidance
        var sources = UserLibraryStore.BuiltInSnippets.Where(static s => s.Category == "Source").ToList();
        Assert.Equal("builtin-src-bs", sources[0].Id);
        Assert.Equal("builtin-src-ffms2", sources[1].Id);
        Assert.Equal("builtin-src-lsmas", sources[2].Id);
        Assert.All(sources, static s =>
        {
            Assert.False(string.IsNullOrWhiteSpace(s.GuideZh));
            Assert.False(string.IsNullOrWhiteSpace(s.GuideEn));
        });

        var upscale = UserLibraryStore.BuiltInSnippets.Single(static s => s.Id == "builtin-upscale-ewalanczos");
        Assert.Contains("EwaLanczosSharp().scale", upscale.Code);
        Assert.Contains("sigmoid=True", upscale.Code);

        // No built-in snippet should recommend spline36 anymore
        Assert.DoesNotContain(UserLibraryStore.BuiltInSnippets, static s =>
            (s.GuideZh?.Contains("spline36", StringComparison.OrdinalIgnoreCase) ?? false)
            || (s.GuideEn?.Contains("spline36", StringComparison.OrdinalIgnoreCase) ?? false));

        // AppSettings normalizes persisted PNG export, word wrap, and Chrome-like startup behavior
        var defaults = AppSettingsStore.Normalize(new AppSettings());
        Assert.True(defaults.WordWrap);
        Assert.Equal("new_tab", defaults.StartupBehavior);

        var norm = AppSettingsStore.Normalize(new AppSettings
        {
            WordWrap = false,
            StartupBehavior = "restore_session",
            ExportPngBitDepth = "bit16",
            ExportChromaKernel = "lanczos",
            ExportErrorDiffusionDither = false
        });
        Assert.False(norm.WordWrap);
        Assert.Equal("restore_session", norm.StartupBehavior);
        Assert.Equal("bit16", norm.ExportPngBitDepth);
        Assert.Equal("lanczos", norm.ExportChromaKernel);
        Assert.False(norm.ExportErrorDiffusionDither);

        var fallback = AppSettingsStore.Normalize(new AppSettings
        {
            StartupBehavior = "invalid_mode",
            ExportPngBitDepth = "invalid",
            ExportChromaKernel = "spline36"
        });
        Assert.Equal("new_tab", fallback.StartupBehavior);
        Assert.Equal("auto", fallback.ExportPngBitDepth);
        Assert.Equal("bicubic", fallback.ExportChromaKernel);

        // Deserializing a legacy settings.json lacking newer bool fields must preserve `= true` defaults
        var legacyFile = Path.Combine(Path.GetTempPath(), $"vsscope_legacy_cfg_{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(legacyFile, """{"theme":"dark","editor_font_size":15}""");
            var loadedLegacy = AppSettingsStore.Load(legacyFile);
            Assert.True(loadedLegacy.WordWrap);
            Assert.True(loadedLegacy.ShowLineNumbers);
            Assert.True(loadedLegacy.AutoDiagnostics);
            Assert.True(loadedLegacy.AutoReloadPreviewOnSave);
            Assert.True(loadedLegacy.ExportErrorDiffusionDither);
            Assert.True(loadedLegacy.AutoCheckUpdates);
            Assert.Equal("new_tab", loadedLegacy.StartupBehavior);
            Assert.Equal(15.0, loadedLegacy.EditorFontSize);

            File.WriteAllText(legacyFile, """{"word_wrap":false,"auto_check_updates":false}""");
            var loadedExplicitFalse = AppSettingsStore.Load(legacyFile);
            Assert.False(loadedExplicitFalse.WordWrap);
            Assert.False(loadedExplicitFalse.AutoCheckUpdates);
        }
        finally
        {
            if (File.Exists(legacyFile)) File.Delete(legacyFile);
        }
    }

    [Fact]
    public void SmartScriptEditor_ApplyUpscaleAlign_And_ScriptPipeline_SmartSourceRouting()
    {
        const string script = "import vapoursynth as vs\ncore = vs.core\nsrc = core.std.BlankClip(width=1920, height=1080)\nsrc.set_output(0)\n";
        var upscaled = SmartScriptEditor.ApplyUpscaleAlign(script, 0, 3840, 2160);
        Assert.Contains("from vskernels import EwaLanczosSharp", upscaled.UpdatedScript);
        Assert.Contains("upscaled = EwaLanczosSharp().scale(src, 3840, 2160, antiring=0.6, sigmoid=True)", upscaled.UpdatedScript);
        Assert.Contains("upscaled.set_output(0)", upscaled.UpdatedScript);

        // Single-file encode draft prefers BestSource for containers/TS (.mkv/.m2ts) and L-SMASH for raw/unindexed streams (.avc/.264/.hevc/.265/.ivf/.obu/.y4m)
        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "lsmas", "bs", "ffms2" };
        var encodeDraft = ScriptPipeline.BuildDraftForMediaFile(@"D:\video\movie.mkv", loaded);
        Assert.Contains("core.bs.VideoSource(file, cachemode=3, showprogress=True)", encodeDraft);
        var m2tsDraft = ScriptPipeline.BuildDraftForMediaFile(@"D:\video\00800.m2ts", loaded);
        Assert.Contains("core.bs.VideoSource(file, cachemode=3, showprogress=True)", m2tsDraft);
        foreach (var rawPath in new[]
        {
            @"F:\yp\00800 PID 4113.avc",
            @"F:\yp\movie.264",
            @"F:\yp\movie.h264",
            @"F:\yp\movie.hevc",
            @"F:\yp\movie.265",
            @"F:\yp\movie.ivf",
            @"F:\yp\movie.obu",
            @"F:\yp\movie.y4m"
        })
        {
            Assert.Equal(MediaSourceCategory.RawOrUnindexedStream, MediaFormatCatalog.Classify(rawPath));
            Assert.Contains("core.lsmas.LWLibavSource(file)", ScriptPipeline.BuildDraftForMediaFile(rawPath, loaded));
        }
        Assert.Equal(MediaSourceCategory.TransportOrProgramStream, MediaFormatCatalog.Classify("00800.m2ts"));
        Assert.Equal(MediaSourceCategory.TransportOrProgramStream, MediaFormatCatalog.Classify("VTS_01_1.vob"));
        Assert.Equal(MediaSourceCategory.StandardContainer, MediaFormatCatalog.Classify("movie.mkv"));
        Assert.Equal(MediaSourceCategory.DedicatedIndex, MediaFormatCatalog.Classify("video.dgi"));
        Assert.Equal(MediaSourceCategory.Image, MediaFormatCatalog.Classify("frame.jxl"));
        Assert.Contains("\".ivf\"", MediaFormatCatalog.PythonNonStandardContainerTuple);
        Assert.Contains("\".264\"", MediaFormatCatalog.PythonNonStandardContainerTuple);
        Assert.Contains("\".265\"", MediaFormatCatalog.PythonNonStandardContainerTuple);

        // Context-aware Source snippet replacement:
        // 1. Single-source script replaces existing BS with L-SMASH in-place, preserving var name, path arg, downstream chain & set_output
        var lsmasSnippet = UserLibraryStore.BuiltInSnippets.Single(static s => s.Id == "builtin-src-lsmas");
        var bsSnippet = UserLibraryStore.BuiltInSnippets.Single(static s => s.Id == "builtin-src-bs");
        const string singleSrcScript = """
            import vapoursynth as vs

            core = vs.core
            file = r"F:\yp\00800 PID 4113.avc"
            src = core.bs.VideoSource(file, cachemode=3, showprogress=True)
            cropped = core.std.Crop(src, top=2, bottom=2)
            cropped.set_output()
            """;
        var switched = UserLibraryStore.ApplySnippet(singleSrcScript, lsmasSnippet, insertAtLineNumber: 7);
        Assert.True(switched.UpdatedInPlace);
        Assert.Equal("src", switched.ResolvedVariableName);
        Assert.Contains("src = core.lsmas.LWLibavSource(file)", switched.UpdatedScript);
        Assert.DoesNotContain("bs.VideoSource", switched.UpdatedScript);
        Assert.Contains("cropped = core.std.Crop(src, top=2, bottom=2)", switched.UpdatedScript);
        Assert.Contains("cropped.set_output()", switched.UpdatedScript);

        // 2. Multi-source script: cursor ON second source replaces it in-place; cursor elsewhere appends without hijacking set_output
        const string multiSrcScript = """
            import vapoursynth as vs
            core = vs.core
            a = core.bs.VideoSource(r"a.mkv", cachemode=3)
            b = core.ffms2.Source(r"b, 2.mkv")
            a.set_output(0)
            b.set_output(1)
            """;
        var switchedB = UserLibraryStore.ApplySnippet(multiSrcScript, lsmasSnippet, insertAtLineNumber: 4);
        Assert.True(switchedB.UpdatedInPlace);
        Assert.Equal("b", switchedB.ResolvedVariableName);
        Assert.Contains(@"b = core.lsmas.LWLibavSource(r""b, 2.mkv"")", switchedB.UpdatedScript);
        Assert.Contains(@"a = core.bs.VideoSource(r""a.mkv"", cachemode=3)", switchedB.UpdatedScript);
        Assert.Contains("a.set_output(0)", switchedB.UpdatedScript);
        Assert.Contains("b.set_output(1)", switchedB.UpdatedScript);

        var appended = UserLibraryStore.ApplySnippet(multiSrcScript, bsSnippet, insertAtLineNumber: 6);
        Assert.False(appended.UpdatedInPlace);
        Assert.Contains("src = core.bs.VideoSource(r\"video.mkv\", cachemode=3, showprogress=True)", appended.UpdatedScript);
        Assert.Contains("a.set_output(0)", appended.UpdatedScript);
        Assert.Contains("b.set_output(1)", appended.UpdatedScript);

        // 3. Blank script: inserts source cleanly without dummy BlankClip (both built-in and custom user snippets without {var})
        var onBlank = UserLibraryStore.ApplySnippet(string.Empty, bsSnippet, insertAtLineNumber: 1);
        Assert.False(onBlank.UpdatedInPlace);
        Assert.DoesNotContain("BlankClip", onBlank.UpdatedScript);
        Assert.Contains("src = core.bs.VideoSource(r\"video.mkv\", cachemode=3, showprogress=True)", onBlank.UpdatedScript);
        Assert.Contains("src.set_output()", onBlank.UpdatedScript);

        var customSourceSnippet = new UserSnippet("custom-src", "My BS", "{target} = BestSource.source(r\"video.mkv\", bits=16)", "src", "from vssource import BestSource");
        var customOnBlank = UserLibraryStore.ApplySnippet(string.Empty, customSourceSnippet, insertAtLineNumber: 1);
        Assert.DoesNotContain("BlankClip", customOnBlank.UpdatedScript);
        Assert.Contains("from vssource import BestSource", customOnBlank.UpdatedScript);
        Assert.Contains("src = BestSource.source(r\"video.mkv\", bits=16)", customOnBlank.UpdatedScript);

        var customStandalone = new UserSnippet("custom-gen", "ColorBars", "bars = core.std.BlankClip(width=320, height=180)");
        var standaloneOnBlank = UserLibraryStore.ApplySnippet(string.Empty, customStandalone, insertAtLineNumber: 1);
        Assert.DoesNotContain("width=1920", standaloneOnBlank.UpdatedScript);
        Assert.Contains("bars = core.std.BlankClip(width=320, height=180)", standaloneOnBlank.UpdatedScript);
        Assert.Contains("bars.set_output()", standaloneOnBlank.UpdatedScript);

        // Literal-LHS custom source snippet (without {target}) still preserves existing variable name on in-place switch
        var literalSrcSnippet = new UserSnippet("custom-lit-src", "Raw LSMAS", "vid = core.lsmas.LWLibavSource(r\"video.mkv\")");
        var switchedLit = UserLibraryStore.ApplySnippet(singleSrcScript, literalSrcSnippet, insertAtLineNumber: 5);
        Assert.True(switchedLit.UpdatedInPlace);
        Assert.Equal("src", switchedLit.ResolvedVariableName);
        Assert.Contains("src = core.lsmas.LWLibavSource(file)", switchedLit.UpdatedScript);

        // 4. Cleanliness: inserting filters onto a blank script or a `from vstools import core` JET script
        // must NEVER inject dummy BlankClip or conflicting `import vapoursynth as vs` / `core = vs.core`
        var nlmSnippet = UserLibraryStore.BuiltInSnippets.Single(static s => s.Id == "builtin-denoise-nlm-light");
        var nlmOnBlank = UserLibraryStore.ApplySnippet(string.Empty, nlmSnippet, insertAtLineNumber: 1, includeGuideComment: false);
        Assert.DoesNotContain("BlankClip", nlmOnBlank.UpdatedScript);
        Assert.DoesNotContain("import vapoursynth", nlmOnBlank.UpdatedScript);
        Assert.DoesNotContain("core = vs.core", nlmOnBlank.UpdatedScript);
        Assert.Contains("from vsdenoise import nl_means", nlmOnBlank.UpdatedScript);
        Assert.Contains("nr16 = nl_means(clip, h=0.8, tr=1)", nlmOnBlank.UpdatedScript);

        var cropSnippet = UserLibraryStore.BuiltInSnippets.Single(static s => s.Id == "builtin-crop");
        const string jetCoreScript = "from vstools import core\nfrom vssource import BestSource\n\nsrc = BestSource.source(r\"a.mkv\", bits=16)\nsrc.set_output()\n";
        var cropOnJet = UserLibraryStore.ApplySnippet(jetCoreScript, cropSnippet, insertAtLineNumber: 5, includeGuideComment: false);
        Assert.DoesNotContain("BlankClip", cropOnJet.UpdatedScript);
        Assert.DoesNotContain("import vapoursynth", cropOnJet.UpdatedScript);
        Assert.DoesNotContain("core = vs.core", cropOnJet.UpdatedScript);
        Assert.Contains("cropped = core.std.Crop(src, top=0, bottom=0, left=0, right=0)", cropOnJet.UpdatedScript);
        Assert.Contains("cropped.set_output()", cropOnJet.UpdatedScript);

        // IndexProgressParser handles BestSource, L-SMASH, and FFMS2 progress lines without capturing normal logs
        Assert.True(IndexProgressParser.TryParse("__VSSCOPE_PROGRESS__|42|VideoSource track #0 index progress 42%", out var bsPct, out var bsDetail));
        Assert.Equal(42, bsPct);
        Assert.Contains("index progress 42%", bsDetail);

        Assert.True(IndexProgressParser.TryParse("Creating lwi index file 67%", out var lsmasPct, out _));
        Assert.Equal(67, lsmasPct);

        Assert.True(IndexProgressParser.TryParse("VideoSource track #0 index progress 100%", out var rawBsPct, out _));
        Assert.Equal(100, rawBsPct);

        Assert.True(IndexProgressParser.TryParse("Indexing, please wait... 53%", out var ffPct, out _));
        Assert.Equal(53, ffPct);

        Assert.False(IndexProgressParser.TryParse("[VS] Warning: matrix unspecified", out _, out _));
        Assert.False(IndexProgressParser.TryParse("Normal worker message 50%", out _, out _));

        // Comparison draft routes standard containers to FFMS2 first and TS/raw/unindexed streams to LSMAS/BS first
        var cmpDraft = ScriptPipeline.BuildCompareDraft(@"D:\video\src.mkv", @"D:\video\enc.mkv");
        Assert.Contains($"is_ts_or_raw = pl.endswith({MediaFormatCatalog.PythonNonStandardContainerTuple})", cmpDraft);
        Assert.Contains("\".m2ts\"", cmpDraft);
        Assert.Contains("\".ivf\"", cmpDraft);
        Assert.Equal(MediaSourceCategory.Image, MediaFormatCatalog.Classify("shot.exr"));
        Assert.Equal(MediaSourceCategory.Image, MediaFormatCatalog.Classify("shot.dpx"));
        Assert.Equal(MediaSourceCategory.Image, MediaFormatCatalog.Classify("shot.avif"));
        Assert.Contains("core.imwri.Read(file)", ScriptPipeline.BuildDraftForMediaFile(@"D:\img\shot.jxl", loaded));
        Assert.Contains("core.bs.VideoSource(mpls_path, cachemode=3, showprogress=True)", RepairScriptBuilder.BuildMplsSourceDraft(@"D:\BDMV\PLAYLIST\00800.mpls", loaded));
        var tsIdx = cmpDraft.IndexOf("(\"lsmas\", lambda: core.lsmas.LWLibavSource(p))", StringComparison.Ordinal);
        var ffIdx = cmpDraft.IndexOf("(\"ffms2\", lambda: core.ffms2.Source(p))", tsIdx + 1, StringComparison.Ordinal);
        Assert.True(tsIdx > 0 && ffIdx > tsIdx);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    [Fact]
    public async Task UpdateChecker_SemVer_GitHubAssetMatch_PyPiFallback_And_ChannelDetection()
    {
        // 1. SemVer comparison including prerelease & v-prefix
        Assert.True(UpdateChecker.CompareVersions("v0.1.6", "0.1.5") > 0);
        Assert.True(UpdateChecker.CompareVersions("0.2.0", "0.2.0-beta.1") > 0);
        Assert.True(UpdateChecker.CompareVersions("0.2.0-rc.2", "0.2.0-rc.1") > 0);
        Assert.Equal(0, UpdateChecker.CompareVersions("v0.1.5+abc123", "0.1.5"));
        Assert.True(UpdateChecker.CompareVersions("0.1.5", "0.1.6") < 0);

        // 2. GitHub Releases API parsing + platform asset match
        const string ghJson = """
            {
              "tag_name": "v0.1.6",
              "html_url": "https://github.com/frankie1024/VSScope/releases/tag/v0.1.6",
              "body": "## Highlights\n- 16-bit HDR PNG export",
              "published_at": "2026-12-30T10:00:00Z",
              "assets": [
                { "name": "vsscope-0.1.6-py3-none-win_amd64.whl", "browser_download_url": "https://example/wheel.whl", "size": 1000 },
                { "name": "VSScope-v0.1.6-win-x64.zip", "browser_download_url": "https://example/win.zip", "size": 52428800 },
                { "name": "VSScope-v0.1.6-linux-x64.tar.gz", "browser_download_url": "https://example/linux.tar.gz", "size": 48000000 }
              ]
            }
            """;
        var ghChecker = new UpdateChecker(() => new StubHttpHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(ghJson)
        }));
        var winRes = await ghChecker.CheckForUpdatesAsync(currentVersion: "0.1.5", platformRid: "win-x64");
        Assert.True(winRes.HasUpdate);
        Assert.Equal("0.1.6", winRes.LatestVersion);
        Assert.Equal("VSScope-v0.1.6-win-x64.zip", winRes.AssetName);
        Assert.Equal("https://example/win.zip", winRes.DownloadUrl);
        Assert.Equal("GitHub Releases", winRes.Source);

        var linuxRes = await ghChecker.CheckForUpdatesAsync(currentVersion: "0.1.6", platformRid: "linux-x64");
        Assert.False(linuxRes.HasUpdate);
        Assert.Equal("VSScope-v0.1.6-linux-x64.tar.gz", linuxRes.AssetName);

        // 3. PyPI fallback when GitHub returns 403 rate-limit
        var fallbackChecker = new UpdateChecker(() => new StubHttpHandler(req =>
        {
            if (req.RequestUri!.Host.Contains("github.com", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden);
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"info":{"version":"0.1.7"}}""")
            };
        }));
        var fbRes = await fallbackChecker.CheckForUpdatesAsync(currentVersion: "0.1.5", platformRid: "win-x64");
        Assert.True(fbRes.HasUpdate);
        Assert.Equal("0.1.7", fbRes.LatestVersion);
        Assert.Equal("PyPI", fbRes.Source);

        // 4. Install channel detection (PyPI wheel layout vs desktop portable)
        var tmpRoot = Path.Combine(Path.GetTempPath(), $"vsscope_ch_{Guid.NewGuid():N}");
        var wheelBin = Path.Combine(tmpRoot, "vsscope", "bin");
        Directory.CreateDirectory(wheelBin);
        try
        {
            File.WriteAllText(Path.Combine(tmpRoot, "vsscope", "__init__.py"), "__version__ = '0.1.5'\n");
            Assert.Equal(InstallChannel.PyPiWheel, UpdateChecker.DetectInstallChannel(wheelBin));
            Assert.Equal(InstallChannel.DesktopPortable, UpdateChecker.DetectInstallChannel(tmpRoot));
        }
        finally
        {
            Directory.Delete(tmpRoot, recursive: true);
        }
    }
}
