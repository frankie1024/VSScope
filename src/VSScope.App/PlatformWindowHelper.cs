using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media;

namespace VSScope.App;

internal static partial class PlatformWindowHelper
{
    private const uint IACE_DEFAULT = 0x0010;

    [LibraryImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImmAssociateContextEx(nint hWnd, nint hIMC, uint dwFlags);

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

    // Detaches/reattaches the Win32 IMM32/TSF IME context on a window so single-letter hotkeys (C/Z/F/S/B/etc.)
    // never trigger CJK IME candidate popups or VK_PROCESSKEY swallowing outside free-text inputs.
    public static void SetImeEnabled(Window window, bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var handle = window.TryGetPlatformHandle()?.Handle ?? 0;
            if (handle == 0) return;
            _ = ImmAssociateContextEx(handle, 0, enabled ? IACE_DEFAULT : 0u);
        }
        catch
        {
            // Ignore on minimal/non-IMM Windows environments.
        }
    }
}
