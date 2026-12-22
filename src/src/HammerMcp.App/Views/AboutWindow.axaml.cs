using System.Diagnostics;
using System.Reflection;
using EpicMorg.VGUI.Avalonia.Controls;

namespace HammerMcp.App.Views;

public partial class AboutWindow : VguiWindow
{
    private const int FirstYear = 2026;

    public AboutWindow()
    {
        InitializeComponent();
        labelVersion.Text = $"Version {AppVersion}";
        var year = DateTime.Now.Year;
        labelLicense.Text = year > FirstYear ? $"(c) {FirstYear}-{year}, MIT" : $"(c) {FirstYear}, MIT";
        labelInfo.Text = "MCP server that connects AI agents to Valve Hammer Editor.\n\n"
                         + "EpicMorg and Hammer MCP Server are NOT affiliated with Valve Corporation.\n\n"
                         + "This program is free and open-source under the MIT license. Feel free to support the author.";
        buttonOK.Click += (_, _) => Close();
    }

    /// <summary>
    /// Product version of hammer-mcp.exe (its version resource), without the "+commit" build metadata, e.g. "0.2.0";
    /// falls back to the assembly's informational version.
    /// </summary>
    public static string AppVersion
    {
        get
        {
            var file = Environment.ProcessPath is { } exe && File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe).ProductVersion : null;
            var version = !string.IsNullOrWhiteSpace(file) ? file
                : typeof(AboutWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            var plus = version.IndexOf('+');
            return plus < 0 ? version : version[..plus];
        }
    }
}
