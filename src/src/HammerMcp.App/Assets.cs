using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace HammerMcp.App;

/// <summary>Pictures embedded in hammer-mcp.exe.</summary>
internal static class Assets
{
    public static readonly Bitmap Ok = Picture("check_circle_16.png");
    public static readonly Bitmap Warning = Picture("warning_circle_16.png");
    public static readonly Bitmap Deny = Picture("deny_circle_16.png");
    public static readonly Bitmap Green = Picture("hammer-mcp-green-48.png");
    public static readonly Bitmap Red = Picture("hammer-mcp-red-48.png");

    public static WindowIcon Icon(string name) => new(Open($"media/{name}"));

    private static Bitmap Picture(string name)
    {
        using var stream = Open($"Resources/{name}");
        return new Bitmap(stream);
    }

    private static Stream Open(string path) => AssetLoader.Open(new Uri($"avares://hammer-mcp/{path}"));
}
