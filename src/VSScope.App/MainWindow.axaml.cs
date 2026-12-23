using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VSScope.Core;

namespace VSScope.App;

public sealed partial class MainWindow : Window
{
    private readonly WorkerClient _worker = new();
    private readonly SharedFrameBuffer _shm = new();
    private OutputDescriptor? _activeOutput;
    private bool _workerSupportsZeroCopy;

    public MainWindow()
    {
        InitializeComponent();
        ScriptEditor.Text = """
            import vapoursynth as vs
            from vsview import set_output

            core = vs.core
            base = core.std.BlankClip(width=1920, height=1080, format=vs.YUV420P10, length=120, color=[512, 480, 540])
            clip = base.std.SetFrameProps(_Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0)
            set_output(clip, "1080p SDR BT.709")
            """;

        KeyDown += OnWindowKeyDown;
        Opened += async (_, _) => await EnsureWorkerStartedAsync();
        Closed += async (_, _) =>
        {
            PreviewHost.Dispose();
            _shm.Dispose();
            await _worker.DisposeAsync();
        };
    }

    private static string? LocateWorkerExecutable()
    {
        var exeName = OperatingSystem.IsWindows() ? "vsscope-worker.exe" : "vsscope-worker";
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, exeName),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "target", "release", exeName)),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "target", "debug", exeName))
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private async Task EnsureWorkerStartedAsync()
    {
        try
        {
            await PreviewHost.InitializeGpuInteropAsync();

            var path = LocateWorkerExecutable();
            if (path is null)
            {
                RuntimeBadge.Text = "Worker binary missing (run cargo build --release)";
                return;
            }

            // Pass Avalonia's exact DXGI LUID and PID so worker matches GPU and exports zero-copy NT handles.
            var info = await _worker.StartAsync(
                path,
                preferredLuid: PreviewHost.CompositorLuid,
                uiPid: (uint)Environment.ProcessId);

            _workerSupportsZeroCopy = PreviewHost.SupportsZeroCopy && info.ExternalMemorySupported;
            var transport = _workerSupportsZeroCopy ? "Zero-Copy GPU" : "SHM Fallback";
            RuntimeBadge.Text = $"{info.VsVersion} · {info.GpuName ?? "CPU"} · {transport}";
            StatusText.Text = "Worker ready.";
        }
        catch (Exception ex)
        {
            RuntimeBadge.Text = "Worker startup failed";
            StatusText.Text = ex.Message;
        }
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5)
        {
            e.Handled = true;
            await EvaluateAndRenderAsync();
        }
    }

    private async void OnEvalClicked(object? sender, RoutedEventArgs e) => await EvaluateAndRenderAsync();

    private async void OnViewOptionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_activeOutput is not null && _worker.IsRunning)
        {
            await RenderActiveFrameAsync();
        }
    }

    private RenderViewParams CurrentViewParams()
    {
        var toneMap = (ToneMapComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "passthrough";
        var filter = (FilterComboBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "none";
        return new RenderViewParams(ToneMapMode: toneMap, DisplayFilter: filter);
    }

    private async Task EvaluateAndRenderAsync()
    {
        try
        {
            if (!_worker.IsRunning)
            {
                await EnsureWorkerStartedAsync();
            }

            var eval = await _worker.EvalScriptAsync(ScriptEditor.Text ?? string.Empty, "scratch.vpy");
            if (eval.Outputs.Count == 0)
            {
                _activeOutput = null;
                StatusText.Text = "Script evaluated with 0 video outputs.";
                return;
            }

            _activeOutput = eval.Outputs[0];
            StatusText.Text = $"Evaluated {eval.Outputs.Count} output(s) in {eval.EvalMs:F2} ms · [{_activeOutput.Index}] {_activeOutput.Name}";
            await RenderActiveFrameAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Worker error (editor text preserved): {ex.Message}";
        }
    }

    private async Task RenderActiveFrameAsync()
    {
        if (_activeOutput is null) return;
        try
        {
            SharedFrameBuffer? shmArg = null;
            if (!_workerSupportsZeroCopy)
            {
                var requiredBytes = checked((int)_activeOutput.Width * (int)_activeOutput.Height * 4);
                _shm.EnsureCapacity(requiredBytes);
                shmArg = _shm;
            }

            var rendered = await _worker.RenderFrameAsync(
                _activeOutput.Index,
                0,
                CurrentViewParams(),
                useExternalSurface: _workerSupportsZeroCopy,
                shm: shmArg,
                includeAllProps: false);

            var w = (int)rendered.Width;
            var h = (int)rendered.Height;

            if (rendered.ExternalSurface is { } ext)
            {
                await PreviewHost.PresentExternalSurfaceAsync(ext);
                ViewportPlaceholder.IsVisible = false;
            }
            else if (rendered.ShmBytesWritten == w * h * 4)
            {
                PreviewHost.PresentShmFrame(_shm, w, h);
                ViewportPlaceholder.IsVisible = false;
            }

            ViewportStats.Text =
                $"{_activeOutput.Name} · {rendered.Width}x{rendered.Height} {_activeOutput.FormatName} · " +
                $"{PreviewHost.ActiveTransportLabel} · GPU {rendered.GpuRenderMs:F2} ms / Total {rendered.TotalMs:F2} ms · Cache={rendered.CacheHit}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Render error: {ex.Message}";
        }
    }

    private async void OnRestartWorkerClicked(object? sender, RoutedEventArgs e)
    {
        _activeOutput = null;
        PreviewHost.ResetSurface();
        StatusText.Text = "Restarting isolated vsscope-worker...";
        await EnsureWorkerStartedAsync();
    }
}
