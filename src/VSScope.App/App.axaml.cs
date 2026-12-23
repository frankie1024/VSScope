using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using VSScope.Core;

namespace VSScope.App;

public sealed partial class App : Application
{
    internal static CliRequest? InitialRequest { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(InitialRequest);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
