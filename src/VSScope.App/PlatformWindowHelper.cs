using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media;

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
