using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using VSScope.Core;

namespace VSScope.App;

internal static partial class Program
{
    private static readonly string VersionString = ResolveVersion();
    private const uint AttachParentProcess = 0xFFFFFFFF;
    private const string SingleInstanceMutexName = "Local\\VSScope.SingleInstance.v1";

    private static string ResolveVersion()
    {
        var info = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    }

    private static string BuildHelpText() => $"""
        VSScope {VersionString} — VapourSynth Script Editor & Frame-Accurate Previewer

        Usage:
          vsscope                              Launch VSScope
          vsscope <file> [-f N]                Open script / video / image (optional seek)
          vsscope <a> <b> [...] [-f N]         Compare 2+ videos or images (Wipe)
          vsscope preview <file> [-f N]        Open & immediately preview script / media
          vsscope compare <a> <b> [...] [-f N] Compare 2+ videos or images (Wipe)
          vsscope goto <N>                     Seek running preview window to frame N
          vsscope focus                        Bring running window to front

        Options:
          -f, --frame <N>                      Seek to frame N
          -t, --theme <dark|light|system>      Override UI theme
          --fe-pipe <name>                     Attach external FlowEncode bridge (F9)
          -h, --help                           Show help
          -v, --version                        Show version
        """;

    [STAThread]
    public static int Main(string[] args)
    {
        if (TryHandleInfoFlags(args))
        {
            return 0;
        }

        var req = CliParser.Parse(args);
        Mutex? singleInstanceMutex = null;
        var createdNew = true;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out createdNew);
            }
            catch
            {
                singleInstanceMutex = null;
                createdNew = true;
            }
        }
        using var _ = singleInstanceMutex;

        if (args.Length > 0)
        {
            PlatformWindowHelper.AllowAnyForegroundActivation();
            if (InstanceBridge.TryForwardToExistingInstanceAsync(req, timeoutMs: 300).GetAwaiter().GetResult())
            {
                return 0;
            }
        }
        else if (!createdNew)
        {
            PlatformWindowHelper.AllowAnyForegroundActivation();
            if (InstanceBridge.TryForwardToExistingInstanceAsync(new CliRequest("focus"), timeoutMs: 300).GetAwaiter().GetResult())
            {
                return 0;
            }
        }

        if (req.Action is "goto" or "focus")
        {
            WriteConsoleMessage($"vsscope: no running VSScope instance found for '{req.Action}'.", isError: true);
            return 1;
        }

        App.InitialRequest = args.Length > 0 ? req : null;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    private static bool TryHandleInfoFlags(string[] args)
    {
        var wantHelp = args.Any(static a => a is "-h" or "--help");
        var wantVersion = args.Any(static a => a is "-v" or "-V" or "--version");
        if (!wantHelp && !wantVersion) return false;

        WriteConsoleMessage(wantHelp ? BuildHelpText() : $"vsscope {VersionString}", isError: false);
        return true;
    }

    private static void WriteConsoleMessage(string text, bool isError)
    {
        var redirected = isError ? Console.IsErrorRedirected : Console.IsOutputRedirected;
        var attached = OperatingSystem.IsWindows() && !redirected && AttachConsole(AttachParentProcess);
        try
        {
            if (isError) Console.Error.WriteLine(text);
            else Console.WriteLine(text);
        }
        catch { }
        finally
        {
            if (attached) FreeConsole();
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(uint dwProcessId);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeConsole();
}
