using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using EpicMorg.VGUI.Avalonia;
using HammerMcp.App.Views;

namespace HammerMcp.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Switches the VGUI colour scheme of every open window.</summary>
    public static void ApplyScheme(VguiScheme scheme)
    {
        if (Current?.Styles.OfType<VguiTheme>().FirstOrDefault() is { } theme && theme.Scheme != scheme)
            theme.Scheme = scheme;
    }
}
