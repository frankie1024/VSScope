using Avalonia.Controls;
using Avalonia.Media;

namespace VSScope.App;

internal static class PlatformWindowHelper
{
    // Windows 11 uses native DWM Mica; Linux X11/Wayland avoids AcrylicBlur compositor artifacts by using solid Fluent 2 base.
    public static void ConfigureWindowSurface(Window window)
    {
        if (OperatingSystem.IsWindows())
        {
            window.TransparencyLevelHint = [WindowTransparencyLevel.Mica, WindowTransparencyLevel.None];
            window.Background = Brushes.Transparent;
        }
        else
        {
            window.TransparencyLevelHint = [WindowTransparencyLevel.None];
            window.Bind(Window.BackgroundProperty, window.GetResourceObservable("WindowBackgroundBrush"));
        }
    }
}
