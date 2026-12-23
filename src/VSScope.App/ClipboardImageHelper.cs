using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VSScope.App;

internal static partial class ClipboardImageHelper
{
    public static Task<bool> TryCopyPngBytesAsync(byte[] pngBytes) =>
        Task.Run(() => TryCopyPngBytes(pngBytes));

    public static bool TryCopyPngBytes(byte[] pngBytes)
    {
        if (pngBytes.Length == 0) return false;

        if (OperatingSystem.IsWindows())
        {
            return TryCopyPngWindows(pngBytes);
        }

        if (OperatingSystem.IsLinux())
        {
            return TryPipeToLinuxTool("wl-copy", "--type image/png", pngBytes)
                || TryPipeToLinuxTool("xclip", "-selection clipboard -t image/png -i", pngBytes)
                || TryPipeToLinuxTool("xsel", "--clipboard --input", pngBytes);
        }

        return false;
    }

    private static bool TryCopyPngWindows(byte[] pngBytes)
    {
        var pngFormat = RegisterClipboardFormatW("PNG");
        if (pngFormat == 0) return false;

        const uint gmemMoveable = 0x0002;
        var hMem = GlobalAlloc(gmemMoveable, (nuint)pngBytes.Length);
        if (hMem == IntPtr.Zero) return false;

        var ptr = GlobalLock(hMem);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hMem);
            return false;
        }

        try
        {
            Marshal.Copy(pngBytes, 0, ptr, pngBytes.Length);
        }
        finally
        {
            GlobalUnlock(hMem);
        }

        var opened = false;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                opened = true;
                break;
            }
            Thread.Sleep(15);
        }
        if (!opened)
        {
            GlobalFree(hMem);
            return false;
        }

        try
        {
            EmptyClipboard();
            if (SetClipboardData(pngFormat, hMem) == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return false;
            }
            // Ownership transferred to Windows clipboard on success.
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static bool TryPipeToLinuxTool(string exe, string args, byte[] bytes)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null) return false;
            proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            proc.StandardInput.Close();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint RegisterClipboardFormatW(string lpszFormat);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(IntPtr hWndNewOwner);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalLock(IntPtr hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(IntPtr hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalFree(IntPtr hMem);
}
