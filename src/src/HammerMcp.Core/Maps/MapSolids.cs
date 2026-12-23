using System.Numerics;

namespace HammerMcp.Core.Maps;

/// <summary>The brushes of a map a player would see or bump into, as convex bodies.</summary>
internal sealed record MapSolid(VmfBrush Brush, ConvexSolid Body)
{
    // brushes the compiler removes or that are only volumes; nodraw stays: it is often the back of a real wall
    private static readonly HashSet<string> Volumes = new(StringComparer.OrdinalIgnoreCase)
    {
        "toolstrigger", "toolsclip", "toolsplayerclip", "toolsnpcclip", "toolsgrenadeclip", "toolsdroneclip", "toolsinvisible", "toolsinvisibleladder",
        "toolshint", "toolsskip", "toolsareaportal", "toolsoccluder", "toolsorigin", "toolsfog", "toolsblock_los", "toolsblocklight",
        "toolsblockbullets", "toolsinvisibledisplacement", "toolscontrolclip",
    };

    public static (List<MapSolid> Solids, List<int> Displacements, List<int> Broken) Read(VmfBrushSnapshot map)
    {
        var solids = new List<MapSolid>();
        var displacements = new List<int>();
        var broken = new List<int>();
        foreach (var brush in map.Brushes)
        {
            if (brush.Hidden || !IsStructure(brush))
                continue;
            if (brush.Faces.Any(f => f.HasDisplacement))
                displacements.Add(brush.Id); // only the displaced surface is left of it in the game
            else if (ConvexSolid.FromBrush(brush) is { } body)
                solids.Add(new(brush, body));
            else
                broken.Add(brush.Id);
        }
        return (solids, displacements, broken);
    }

    internal static bool IsStructure(VmfBrush brush)
    {
        if (brush.EntityId is not null && !(brush.ClassName.StartsWith("func_", StringComparison.OrdinalIgnoreCase)
                                            && !brush.ClassName.StartsWith("func_areaportal", StringComparison.OrdinalIgnoreCase)
                                            && brush.ClassName.ToLowerInvariant() is not ("func_ladder" or "func_useableladder" or "func_occluder" or "func_viscluster"
                                                or "func_instance_parms" or "func_nobuild" or "func_nav_blocker" or "func_buyzone" or "func_bomb_target" or "func_detail_blocker"
                                                or "func_dustcloud" or "func_dustmotes" or "func_smokevolume" or "func_precipitation" or "func_respawnroom")))
            return false;
        return !brush.Faces.All(f => Volumes.Contains(f.Material[(f.Material.LastIndexOf('/') + 1)..]));
    }

    public string Owner => Brush.EntityId is { } id ? $"{Brush.ClassName} {id}" : IsSky ? "sky" : "world";

    public bool IsSky => Brush.Faces.All(f => f.Material.Contains("toolsskybox", StringComparison.OrdinalIgnoreCase));
}
