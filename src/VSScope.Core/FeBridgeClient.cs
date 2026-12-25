using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace VSScope.Core;

public static partial class FeBridgeClient
{
    public const string DefaultPipeName = "FlowEncode.VSBridge.v1";

    private static readonly nint HkeyCurrentUser = unchecked((nint)0x80000001);
    private static readonly nint HkeyLocalMachine = unchecked((nint)0x80000002);
    private const uint KeyRead = 0x20019;
    private const uint RegSz = 1;
    private const uint RegExpandSz = 2;

    private const string FlowEncodeInnoUninstallKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{679B3447-8856-4CA5-99F4-291221F43274}_is1";

    private const string FlowEncodeInnoUninstallWow64Key =
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{679B3447-8856-4CA5-99F4-291221F43274}_is1";

    public static async Task<(bool Sent, string? Reply)> TrySendAsync(
        FeBridgeMessage message,
        string pipeName = DefaultPipeName,
        int timeoutMs = 600,
        CancellationToken ct = default)
    {
        try
        {
            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioCts.CancelAfter(Math.Max(timeoutMs * 4, 2500));
            using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
            var payload = JsonSerializer.Serialize(message, BridgeJsonContext.Default.FeBridgeMessage);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            await writer.WriteLineAsync(payload.AsMemory(), ioCts.Token).ConfigureAwait(false);
            var reply = await reader.ReadLineAsync(ioCts.Token).ConfigureAwait(false);
            return (true, reply);
        }
        catch
        {
            return (false, null);
        }
    }

    /// <summary>
    /// Launches FlowEncode, waits until both its bridge pipe and MainWindow are ready (avoiding cold-start races),
    /// then delivers the encode_script payload over the bridge pipe.
    /// </summary>
    public static async Task<(bool Sent, string? Reply, bool Launched)> TryLaunchAndSendAsync(
        FeBridgeMessage message,
        string flowEncodeExecutable,
        string pipeName = DefaultPipeName,
        Action? onBeforeSend = null,
        int maxWaitMs = 15000,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(flowEncodeExecutable) || !File.Exists(flowEncodeExecutable))
        {
            return (false, null, false);
        }

        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = flowEncodeExecutable,
                WorkingDirectory = Path.GetDirectoryName(flowEncodeExecutable) ?? Environment.CurrentDirectory,
                UseShellExecute = false
            };
            proc = Process.Start(psi);
            if (proc is null)
            {
                return (false, null, false);
            }
        }
        catch
        {
            return (false, null, false);
        }

        using (proc)
        {
            var sw = Stopwatch.StartNew();
            var ping = new FeBridgeMessage("ping", null, null, null);
            var pipeReady = false;
            var windowReadyAtMs = -1L;

            while (sw.ElapsedMilliseconds < maxWaitMs && !ct.IsCancellationRequested)
            {
                if (!pipeReady)
                {
                    var (ok, _) = await TrySendAsync(ping, pipeName, timeoutMs: 250, ct).ConfigureAwait(false);
                    if (ok) pipeReady = true;
                }

                if (pipeReady)
                {
                    var hasWindow = false;
                    try
                    {
                        if (!proc.HasExited)
                        {
                            proc.Refresh();
                            hasWindow = proc.MainWindowHandle != 0;
                        }
                        else
                        {
                            // Single-instance handoff exited after forwarding to an existing FE instance; check any running FlowEncode window.
                            hasWindow = HasAnyRunningFlowEncodeWindow();
                        }
                    }
                    catch
                    {
                        hasWindow = HasAnyRunningFlowEncodeWindow();
                    }

                    if (hasWindow)
                    {
                        if (windowReadyAtMs < 0)
                        {
                            windowReadyAtMs = sw.ElapsedMilliseconds;
                        }
                        // Give MainWindow constructor + DispatcherQueue a short settle window after HWND creation.
                        if (sw.ElapsedMilliseconds - windowReadyAtMs >= 250)
                        {
                            onBeforeSend?.Invoke();
                            var (sent, reply) = await TrySendAsync(message, pipeName, timeoutMs: 1500, ct).ConfigureAwait(false);
                            if (sent)
                            {
                                return (true, reply, true);
                            }
                        }
                    }
                    else if (sw.ElapsedMilliseconds >= 4500)
                    {
                        // Fallback if MainWindowHandle isn't reported (e.g. non-standard shell) but pipe is alive
                        onBeforeSend?.Invoke();
                        var (sent, reply) = await TrySendAsync(message, pipeName, timeoutMs: 1500, ct).ConfigureAwait(false);
                        if (sent)
                        {
                            return (true, reply, true);
                        }
                    }
                }

                try
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            return (false, null, true);
        }
    }

    private static bool HasAnyRunningFlowEncodeWindow()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("FlowEncode"))
            {
                try
                {
                    if (p.MainWindowHandle != 0) return true;
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Locates the installed FlowEncode executable on Windows (env vars, running process, parent sidecar,
    /// Inno Setup / Uninstall registry keys, App Paths, common install directories, or PATH).
    /// </summary>
    public static string? TryDetectFlowEncodeExecutable()
    {
        if (!OperatingSystem.IsWindows()) return null;

        // 1. Explicit environment variable override
        foreach (var envName in new[] { "FLOWENCODE_EXE", "FLOWENCODE_PATH" })
        {
            var raw = Environment.GetEnvironmentVariable(envName)?.Trim().Trim('"');
            if (NormalizeFlowEncodeExe(raw) is { } fromEnv) return fromEnv;
        }

        // 2. Currently running FlowEncode process
        try
        {
            foreach (var p in Process.GetProcessesByName("FlowEncode"))
            {
                try
                {
                    var modulePath = p.MainModule?.FileName;
                    if (NormalizeFlowEncodeExe(modulePath) is { } fromProc) return fromProc;
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { }

        // 3. Sidecar / parent directories (when VSScope lives inside FlowEncode\tools\vsscope or FlowEncode\VSScope)
        try
        {
            var dir = AppContext.BaseDirectory;
            for (var depth = 0; depth < 4 && !string.IsNullOrWhiteSpace(dir); depth++)
            {
                var candidate = Path.Combine(dir, "FlowEncode.exe");
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }
        catch { }

        // 4. Windows Registry (direct Inno Setup AppId key, general Uninstall scan, App Paths)
        if (TryDetectFromWindowsRegistry() is { } fromReg) return fromReg;

        // 5. Common install directories
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string?[] commonDirs =
        [
            !string.IsNullOrWhiteSpace(localAppData) ? Path.Combine(localAppData, "Programs", "FlowEncode") : null,
            !string.IsNullOrWhiteSpace(localAppData) ? Path.Combine(localAppData, "FlowEncode") : null,
            !string.IsNullOrWhiteSpace(programFiles) ? Path.Combine(programFiles, "FlowEncode") : null,
            !string.IsNullOrWhiteSpace(programFilesX86) ? Path.Combine(programFilesX86, "FlowEncode") : null
        ];
        foreach (var d in commonDirs)
        {
            if (NormalizeFlowEncodeExe(d) is { } fromCommon) return fromCommon;
        }

        // 6. PATH lookup
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (NormalizeFlowEncodeExe(rawDir.Trim('"')) is { } fromPath) return fromPath;
            }
        }

        return null;
    }

    public static string? NormalizeFlowEncodeExe(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        var clean = candidate.Trim();
        // Strip optional ",0" icon index suffix from DisplayIcon registry values (e.g. "\"C:\\...\\FlowEncode.exe\",0")
        var commaIdx = clean.LastIndexOf(',');
        if (commaIdx > 0)
        {
            var beforeComma = clean[..commaIdx].Trim().Trim('"');
            if (beforeComma.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                clean = beforeComma;
            }
        }
        clean = clean.Trim().Trim('"');
        try
        {
            if (File.Exists(clean) && clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFullPath(clean);
            }
            if (Directory.Exists(clean))
            {
                var exe = Path.Combine(clean, "FlowEncode.exe");
                if (File.Exists(exe)) return Path.GetFullPath(exe);
            }
        }
        catch { }
        return null;
    }

    private static string? TryDetectFromWindowsRegistry()
    {
        nint[] roots = [HkeyCurrentUser, HkeyLocalMachine];
        string[] directKeys = [FlowEncodeInnoUninstallKey, FlowEncodeInnoUninstallWow64Key];

        foreach (var root in roots)
        {
            foreach (var keyPath in directKeys)
            {
                if (TryResolveUninstallKey(root, keyPath) is { } found) return found;
            }

            if (ReadRegistryString(root, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\FlowEncode.exe", null) is { } appPath
                && NormalizeFlowEncodeExe(appPath) is { } fromAppPath)
            {
                return fromAppPath;
            }
        }

        // Fallback: enumerate Uninstall subkeys for any FlowEncode installation regardless of installer GUID
        string[] uninstallParents =
        [
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        ];
        foreach (var root in roots)
        {
            foreach (var parent in uninstallParents)
            {
                if (RegOpenKeyExW(root, parent, 0, KeyRead, out var hParent) != 0) continue;
                try
                {
                    var nameBuf = new char[256];
                    for (uint idx = 0; idx < 2048; idx++)
                    {
                        var nameLen = (uint)nameBuf.Length;
                        var rc = RegEnumKeyExW(hParent, idx, nameBuf, ref nameLen, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                        if (rc != 0) break;
                        var subName = new string(nameBuf, 0, (int)nameLen);
                        var fullSub = $@"{parent}\{subName}";
                        var displayName = ReadRegistryString(root, fullSub, "DisplayName");
                        if (!string.IsNullOrWhiteSpace(displayName)
                            && displayName.StartsWith("FlowEncode", StringComparison.OrdinalIgnoreCase)
                            && TryResolveUninstallKey(root, fullSub) is { } found)
                        {
                            return found;
                        }
                    }
                }
                finally
                {
                    _ = RegCloseKey(hParent);
                }
            }
        }

        return null;
    }

    private static string? TryResolveUninstallKey(nint root, string subKey)
    {
        foreach (var valueName in new[] { "InstallLocation", "Inno Setup: App Path", "DisplayIcon" })
        {
            var raw = ReadRegistryString(root, subKey, valueName);
            if (NormalizeFlowEncodeExe(raw) is { } found) return found;
        }
        return null;
    }

    private static string? ReadRegistryString(nint root, string subKey, string? valueName)
    {
        if (RegOpenKeyExW(root, subKey, 0, KeyRead, out var hKey) != 0) return null;
        try
        {
            uint size = 0;
            if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out var type, null, ref size) != 0
                || (type != RegSz && type != RegExpandSz)
                || size == 0)
            {
                return null;
            }
            var buf = new byte[size];
            if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out _, buf, ref size) != 0) return null;
            var val = Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0');
            return type == RegExpandSz ? Environment.ExpandEnvironmentVariables(val) : val;
        }
        finally
        {
            _ = RegCloseKey(hKey);
        }
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyExW(
        nint hKey, string lpSubKey, uint ulOptions, uint samDesired, out nint phkResult);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueExW(
        nint hKey, string? lpValueName, nint lpReserved, out uint lpType, byte[]? lpData, ref uint lpcbData);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegEnumKeyExW(
        nint hKey, uint dwIndex, [Out] char[] lpName, ref uint lpcchName,
        nint lpReserved, nint lpClass, nint lpcchClass, nint lpftLastWriteTime);

    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(nint hKey);
}
