using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HammerMcp.Shell;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class ViewportTools(HammerTarget target)
{
    private static int _captureInProgress;

    [McpServerTool(Name = "viewport_capture", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Return PNG images of the active map's visible viewport panes in Valve Hammer or Hammer++. Shows the current camera and unsaved edits without changing the map, camera or render mode. Does not capture the desktop. Requires a non-minimized editor on Windows.")]
    public async Task<CallToolResult> CaptureAsync(
        [Description("3d (default), 2d (orthographic panes), or all.")] string views = "3d",
        [Description("Maximum width or height in pixels (128–2048). Preserves aspect ratio without upscaling.")] int maxSize = 1280,
        CancellationToken cancellationToken = default)
    {
        var view = views?.ToLowerInvariant() switch
        {
            "3d" => HammerViewportKind.Camera,
            "2d" => HammerViewportKind.Orthographic,
            "all" => HammerViewportKind.All,
            _ => (HammerViewportKind?)null,
        };
        if (view is null)
            return Error("views must be 3d, 2d or all.");
        if (maxSize is < 128 or > 2048)
            return Error("maxSize must be between 128 and 2048.");
        if (!OperatingSystem.IsWindows())
            return Error("Viewport capture requires Windows.");
        var editor = target.Current();
        if (editor is null)
            return Error($"No Hammer is attached; {target.AttachHint}.");

        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _captureInProgress, 1, 0) != 0)
            return Error("A viewport capture is already waiting for Hammer. Try again when the editor responds.");

        // PrintWindow has no cancellation or timeout. Keep at most one worker even if the request times out.
        var capture = Task.Run(() =>
        {
            try
            {
                var shot = HammerViewportCapture.Capture(editor, view.Value, maxSize);
                if (target.AttachedPid != editor.ProcessId)
                    return Error("The attached Hammer process changed during capture.");
                var content = new List<ContentBlock>(shot.Images.Count * 2 + shot.Warnings.Count);
                foreach (var warning in shot.Warnings)
                    content.Add(new TextContentBlock { Text = warning });
                foreach (var image in shot.Images)
                {
                    content.Add(new TextContentBlock { Text = $"{image.View} viewport ({image.Width} × {image.Height})" });
                    content.Add(ImageContentBlock.FromBytes(image.Png, "image/png"));
                }
                return new CallToolResult { Content = content, IsError = shot.Images.Count == 0 };
            }
            catch (Exception ex) when (ex is InvalidOperationException or ExternalException)
            {
                return Error(ex.Message);
            }
            finally
            {
                Volatile.Write(ref _captureInProgress, 0);
            }
        });
        try
        {
            return await capture.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
        }
        catch (TimeoutException)
        {
            return Error("Hammer did not finish the capture in time. Close any modal dialogs and make sure Hammer is responding.");
        }
    }

    [McpServerTool(Name = "look_around", Destructive = false, OpenWorld = false)]
    [Description("Pictures of one place in the open Source 1 map from several sides: moves Hammer's 3D camera around the point, takes a picture from each side and puts the camera back. Sides hidden by brushes of the saved map are avoided, so a thing in a wall is seen from where it shows. Use it to judge what check_model_clipping, check_brush_overlaps or check_cubemaps found: give the middle of the hit's min / max. Needs the injected adapter (Advanced mode); the map is not changed, the 2D views and any further 3D views end up at the first 3D camera. Not while a map is loading.")]
    public async Task<CallToolResult> LookAroundAsync(float x, float y, float z,
        [Description("How much to show around the point, in units: about half the size of the thing.")] float radius = 64,
        [Description("How many sides, 1-8.")] int sides = 4,
        [Description("Maximum width or height of each picture (128-2048).")] int maxSize = 800,
        CancellationToken cancellationToken = default)
    {
        if (!float.IsFinite(x + y + z) || !float.IsFinite(radius))
            return Error("x, y, z and radius must be numbers.");
        if (target.Adapter is not { CanMoveCamera: true } adapter)
            return Error("Moving the camera needs the injected adapter (Advanced mode) and a Hammer build whose layout knows it.");
        var center = new System.Numerics.Vector3(x, y, z);
        List<System.Numerics.Vector3> spots;
        var content = new List<ContentBlock>();
        try
        {
            var (path, _) = target.MapSource(false);
            spots = Core.Maps.CameraSpots.Find(path, center, Math.Clamp(radius, 8, 4096), Math.Clamp(sides, 1, 8));
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Error($"The saved map cannot be read: {e.Message}");
        }
        if (spots.Count == 0)
            return Error("The place is closed in by brushes on all sides: there is no point to look at it from.");
        System.Text.Json.Nodes.JsonObject before;
        try
        {
            before = await adapter.ReadLiveAsync("get_camera", cancellationToken);
            if ((string?)before["type"] == "error")
                return Error((string?)before["message"] ?? "the camera cannot be read");
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException or IOException)
        {
            return Error(e.Message);
        }
        var failed = false;
        using var drawing = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) && target.Current() is { } editor ? HammerViewportCapture.KeepDrawing(editor) : null;
        try
        {
            foreach (var spot in spots)
            {
                var moved = await adapter.MoveCameraAsync(spot, center, cancellationToken);
                if ((string?)moved["type"] == "error")
                {
                    failed = true;
                    content.Add(new TextContentBlock { Text = (string?)moved["message"] ?? "the camera did not move" });
                    break;
                }
                await Task.Delay(400, cancellationToken); // Hammer draws the view when it is idle
                content.Add(new TextContentBlock { Text = FormattableString.Invariant($"from {spot.X:0} {spot.Y:0} {spot.Z:0}") });
                var shot = await CaptureAsync("3d", maxSize, cancellationToken);
                content.AddRange(shot.Content);
                failed |= shot.IsError == true;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException or IOException)
        {
            failed = true;
            content.Add(new TextContentBlock { Text = e.Message });
        }
        finally
        {
            try
            {
                float At(string key, int i) => before[key]![i]!.GetValue<float>();
                var home = new System.Numerics.Vector3(At("position", 0), At("position", 1), At("position", 2));
                var back = await adapter.MoveCameraAsync(home, home + 256 * new System.Numerics.Vector3(At("forward", 0), At("forward", 1), At("forward", 2)));
                if ((string?)back["type"] == "error")
                    content.Add(new TextContentBlock { Text = $"The camera was not put back: {(string?)back["message"]}" });
            }
            catch (Exception e) when (e is InvalidOperationException or TimeoutException or IOException)
            {
                content.Add(new TextContentBlock { Text = $"The camera was not put back: {e.Message}" });
            }
        }
        return new() { Content = content, IsError = failed && !content.Any(c => c is ImageContentBlock) };
    }

    private static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };
}
