using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VSScope.Core;

namespace VSScope.App;

public sealed partial class MonitorWindow : Window
{
    public event Action<KeyEventArgs>? MonitorKeyPressed;

    public bool IsGpuInteropReady { get; private set; }

    public MonitorWindow()
    {
        InitializeComponent();
        Opened += async (_, _) =>
        {
            await MonitorHost.InitializeGpuInteropAsync();
            IsGpuInteropReady = MonitorHost.SupportsZeroCopy;
        };
        KeyDown += (_, e) =>
        {
            if (e.Key is Key.Escape or Key.F11)
            {
                e.Handled = true;
                Close();
                return;
            }
            MonitorKeyPressed?.Invoke(e);
        };
        Closed += (_, _) => MonitorHost.Dispose();
    }

    public async Task PresentExternalAsync(SharedSurfaceInfo surface, bool sarEnabled, double sarRatio, string hudText)
    {
        MonitorHost.SetSar(sarEnabled, sarRatio);
        HudInfoText.Text = hudText;
        if (!IsGpuInteropReady)
        {
            await MonitorHost.InitializeGpuInteropAsync();
            IsGpuInteropReady = MonitorHost.SupportsZeroCopy;
        }
        if (IsGpuInteropReady)
        {
            await MonitorHost.PresentExternalSurfaceAsync(surface, takeHandleOwnership: false);
        }
    }

    public void PresentShm(SharedFrameBuffer shm, int width, int height, bool sarEnabled, double sarRatio, string hudText)
    {
        MonitorHost.SetSar(sarEnabled, sarRatio);
        HudInfoText.Text = hudText;
        MonitorHost.PresentShmFrame(shm, width, height);
    }

    public void ResetSurface() => MonitorHost.ResetSurface();

    private void OnFitClicked(object? sender, RoutedEventArgs e) => MonitorHost.SetZoom(fit: true, factor: 1.0);
    private void OnOneToOneClicked(object? sender, RoutedEventArgs e) => MonitorHost.SetZoom(fit: false, factor: 1.0);
    private void OnExitClicked(object? sender, RoutedEventArgs e) => Close();
}
