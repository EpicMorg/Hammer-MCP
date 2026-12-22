using Avalonia;
using Avalonia.Controls;

namespace HammerMcp.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args) =>
        // the window hides to the tray, so closing it must not end the app
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
