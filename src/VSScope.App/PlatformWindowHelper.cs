using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;

namespace VSScope.App;

internal static partial class PlatformWindowHelper
{
    private const uint IACE_DEFAULT = 0x0010;
    private const uint ASFW_ANY = 0xFFFFFFFF;
    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint GW_OWNER = 4;
    private static readonly nint HWND_TOPMOST = new(-1);
    private static readonly nint HWND_NOTOPMOST = new(-2);

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [LibraryImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImmAssociateContextEx(nint hWnd, nint hIMC, uint dwFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint dwProcessId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BringWindowToTop(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint hWnd, uint uCmd);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowTextLengthW(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    // Windows 11 uses native DWM Mica; Linux X11/Wayland avoids AcrylicBlur compositor artifacts by using solid Fluent 2 base.
    public static void ConfigureWindowSurface(Window window, bool clampToScreenOnOpen = true)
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

        if (clampToScreenOnOpen)
        {
            void OnOpened(object? sender, EventArgs e)
            {
                window.Opened -= OnOpened;
                ClampWindowToWorkingArea(window, chromeHeightAllowance: 40.0);
            }
            window.Opened += OnOpened;
        }
    }

    // Ensures a window's logical DIP size and physical pixel position fit within the target monitor's working area
    // across all resolutions and DPI scales (e.g., 1920x1080@150% = 1280x688 DIPs, 1366x768, 4K@200%).
    public static void ClampWindowToWorkingArea(Window window, double chromeHeightAllowance = 40.0, bool clampPosition = false)
    {
        if (window.WindowState != WindowState.Normal) return;

        Screen? screen = null;
        try
        {
            var screens = window.Screens;
            if (screens is null) return;
            if (!window.IsVisible && window.WindowStartupLocation == WindowStartupLocation.Manual)
            {
                screen = screens.ScreenFromPoint(window.Position)
                    ?? (window.Owner is Window owner ? screens.ScreenFromWindow(owner) : null)
                    ?? screens.Primary
                    ?? screens.All.FirstOrDefault();
            }
            else if (window.IsVisible)
            {
                screen = screens.ScreenFromWindow(window)
                    ?? screens.ScreenFromPoint(window.Position)
                    ?? (window.Owner is Window owner ? screens.ScreenFromWindow(owner) : null)
                    ?? screens.Primary
                    ?? screens.All.FirstOrDefault();
            }
            else
            {
                screen = (window.Owner is Window owner ? screens.ScreenFromWindow(owner) : null)
                    ?? screens.Primary
                    ?? screens.All.FirstOrDefault();
            }
        }
        catch
        {
            return;
        }

        if (screen is null) return;
        var scale = screen.Scaling is > 0 and var s && double.IsFinite(s) ? s : 1.0;
        var wa = screen.WorkingArea;
        if (wa.Width <= 0 || wa.Height <= 0) return;

        var maxW = Math.Max(320.0, wa.Width / scale - 16.0);
        var maxH = Math.Max(240.0, wa.Height / scale - chromeHeightAllowance - 12.0);

        if (window.MinWidth > maxW)
        {
            window.MinWidth = Math.Floor(maxW);
        }
        if (window.MinHeight > maxH)
        {
            window.MinHeight = Math.Floor(maxH);
        }

        var autoW = window.SizeToContent is SizeToContent.Width or SizeToContent.WidthAndHeight;
        var autoH = window.SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight;

        if (!autoW && double.IsFinite(window.Width) && window.Width > maxW)
        {
            window.Width = Math.Floor(maxW);
        }
        if (!autoH && double.IsFinite(window.Height) && window.Height > maxH)
        {
            window.Height = Math.Floor(maxH);
        }
        if (autoH && (!double.IsFinite(window.MaxHeight) || window.MaxHeight > maxH))
        {
            window.MaxHeight = Math.Floor(maxH);
        }

        if (clampPosition || window.WindowStartupLocation == WindowStartupLocation.Manual)
        {
            var effW = double.IsFinite(window.Width) ? window.Width : window.Bounds.Width;
            var effH = double.IsFinite(window.Height) ? window.Height : window.Bounds.Height;
            var pxW = (int)Math.Round(Math.Max(effW, window.MinWidth) * scale);
            var pxH = (int)Math.Round((Math.Max(effH, window.MinHeight) + chromeHeightAllowance) * scale);

            var maxX = Math.Max(wa.X, wa.Right - Math.Min(pxW, wa.Width));
            var maxY = Math.Max(wa.Y, wa.Bottom - Math.Min(pxH, wa.Height));
            var clampedX = Math.Clamp(window.Position.X, wa.X, maxX);
            var clampedY = Math.Clamp(window.Position.Y, wa.Y, maxY);
            if (clampedX != window.Position.X || clampedY != window.Position.Y)
            {
                window.Position = new PixelPoint(clampedX, clampedY);
            }
        }
    }

    // Grants foreground activation permission to the existing primary instance before forwarding a CLI/Explorer open request.
    public static void AllowAnyForegroundActivation()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            _ = AllowSetForegroundWindow(ASFW_ANY);
        }
        catch { }
    }

    // Reliably un-minimizes and brings a window to the OS foreground even when triggered from a background IPC bridge.
    public static void RestoreAndBringToFront(Window window)
    {
        if (!window.IsVisible)
        {
            window.Show();
        }

        if (!OperatingSystem.IsWindows())
        {
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }
            window.Activate();
            return;
        }

        try
        {
            var hwnd = window.TryGetPlatformHandle()?.Handle ?? 0;
            if (hwnd != 0)
            {
                RestoreAndFocusHwnd(hwnd, forceRestore: window.WindowState == WindowState.Minimized);
            }
            else if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }
        }
        catch
        {
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }
        }

        window.Activate();
    }

    // Restores (if minimized) and activates an external Windows application (e.g. FlowEncode) from our foreground process.
    public static bool TryRestoreAndFocusExternalProcess(string processName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(processName)) return false;
        try
        {
            var pids = new HashSet<uint>();
            nint directHwnd = 0;
            foreach (var p in Process.GetProcessesByName(processName))
            {
                try
                {
                    pids.Add((uint)p.Id);
                    if (directHwnd == 0)
                    {
                        p.Refresh();
                        if (p.MainWindowHandle != 0)
                        {
                            directHwnd = p.MainWindowHandle;
                        }
                    }
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }

            if (pids.Count == 0) return false;

            var targetHwnd = directHwnd;
            if (targetHwnd == 0)
            {
                EnumWindows((hWnd, lParam) =>
                {
                    _ = GetWindowThreadProcessId(hWnd, out var pid);
                    if (!pids.Contains(pid)) return true;
                    if (GetWindow(hWnd, GW_OWNER) != 0) return true;
                    if (!IsWindowVisible(hWnd) && !IsIconic(hWnd)) return true;
                    if (GetWindowTextLengthW(hWnd) <= 0) return true;
                    targetHwnd = hWnd;
                    return false;
                }, IntPtr.Zero);
            }

            if (targetHwnd == 0) return false;
            RestoreAndFocusHwnd(targetHwnd, forceRestore: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void RestoreAndFocusHwnd(nint hwnd, bool forceRestore)
    {
        if (IsIconic(hwnd) || forceRestore)
        {
            _ = ShowWindow(hwnd, SW_RESTORE);
        }
        else
        {
            _ = ShowWindow(hwnd, SW_SHOW);
        }

        _ = BringWindowToTop(hwnd);
        var ok = SetForegroundWindow(hwnd);

        if (!ok || GetForegroundWindow() != hwnd)
        {
            var fg = GetForegroundWindow();
            var fgThread = fg != 0 ? GetWindowThreadProcessId(fg, out _) : 0u;
            var curThread = GetCurrentThreadId();
            var attached = fgThread != 0 && fgThread != curThread && AttachThreadInput(fgThread, curThread, true);
            try
            {
                _ = BringWindowToTop(hwnd);
                _ = SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached) _ = AttachThreadInput(fgThread, curThread, false);
            }
        }

        if (GetForegroundWindow() != hwnd)
        {
            // Last-resort Z-order nudge if Windows foreground lock is still active.
            var flags = SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW;
            _ = SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, flags);
            _ = SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, flags);
            _ = SetForegroundWindow(hwnd);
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
