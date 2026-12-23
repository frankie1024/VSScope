using Avalonia;
using VSScope.Core;

namespace VSScope.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var req = CliParser.Parse(args);
        if (args.Length > 0 && InstanceBridge.TryForwardToExistingInstanceAsync(req).GetAwaiter().GetResult())
        {
            return;
        }

        App.InitialRequest = args.Length > 0 ? req : null;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
