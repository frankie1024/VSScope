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
        Assert.Equal("cropped", nodes[1].Name);
        Assert.Equal("denoised", nodes[2].Name);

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
    }

    [Fact]
    public void VideoMetrics_FormatsTimecodeSarAndColorSummary()
    {
        Assert.Equal("00:00:01.001", VideoMetrics.FormatTimecode(24, 24000, 1001));
        Assert.Equal(1.185, VideoMetrics.ComputeSarRatio(32, 27), precision: 3);

        var hdr = new FrameColorProps(9, 0, 16, 9, 2, 0, 1, 1, "B", 1000f, 400f, 1000f, 0.005f, true);
        var summary = VideoMetrics.FormatColorSummary(hdr, 3840, 2160, isRgb: false);
        Assert.Contains("BT.2020ncl", summary);
        Assert.Contains("PQ", summary);
        Assert.Contains("Top-Left", summary);
        Assert.Contains("DV RPU", summary);
        Assert.False(VideoMetrics.IsDolbyVisionProfile5Likely(hdr));

        var dv5 = hdr with { Transfer = 2 };
        Assert.True(VideoMetrics.IsDolbyVisionProfile5Likely(dv5));
    }

    [Fact]
    public async Task Worker_MultiOutputSwitch_And_NodePreviewScript()
    {
        var exe = OperatingSystem.IsWindows() ? "vsscope-worker.exe" : "vsscope-worker";
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? workerPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "target", "release", exe);
            if (File.Exists(candidate)) { workerPath = candidate; break; }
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
}
