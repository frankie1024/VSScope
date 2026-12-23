using System.Runtime.InteropServices;
using Avalonia;
using VSScope.Core;

namespace VSScope.App;

internal static partial class Program
{
    private const string VersionString = "0.1.0";
    private const uint AttachParentProcess = 0xFFFFFFFF;

    private const string HelpText = $"""
        VSScope {VersionString} — VapourSynth Editor & WYSIWYG Previewer

        Usage:
          vsscope                          Launch VSScope
          vsscope <file> [-f N]            Open script / video / image (optional seek)
          vsscope <a...> <b...> [-f N]     Compare 2+ videos or images (Wipe)
          vsscope goto <N>                 Seek running preview window to frame N
          vsscope focus                    Bring running window to front

        Options:
          -f, --frame <N>                  Seek to frame N
          -t, --theme <dark|light|system>  Override UI theme
          --fe-pipe <name>                 Attach FlowEncode bridge (F9)
          -h, --help                       Show help
          -v, --version                    Show version
        """;

    [STAThread]
    public static int Main(string[] args)
    {
        if (TryHandleInfoFlags(args))
        {
            return 0;
        }

        var req = CliParser.Parse(args);
        if (args.Length > 0 && InstanceBridge.TryForwardToExistingInstanceAsync(req).GetAwaiter().GetResult())
        {
            return 0;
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

        var attached = OperatingSystem.IsWindows() && !Console.IsOutputRedirected && AttachConsole(AttachParentProcess);
        try
        {
            Console.WriteLine(wantHelp ? HelpText : $"vsscope {VersionString}");
        }
        catch { }
        finally
        {
            if (attached) FreeConsole();
        }
        return true;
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
