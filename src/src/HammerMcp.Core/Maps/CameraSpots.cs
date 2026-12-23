using System.Numerics;

namespace HammerMcp.Core.Maps;

/// <summary>Points to look at a place from: spread around it, in the open, with nothing solid in between.</summary>
public static class CameraSpots
{
    /// <param name="path">The saved .vmf; null or another format = nothing is known about walls.</param>
    public static List<Vector3> Find(string? path, Vector3 center, float radius, int count)
    {
        List<ConvexSolid> solids = [];
        if (path is not null && Path.GetExtension(path).Equals(".vmf", StringComparison.OrdinalIgnoreCase))
        {
            using var reader = new StreamReader(path);
            solids = MapSolid.Read(VmfBrushSnapshot.Parse(reader)).Solids.Select(s => s.Body).ToList();
        }
        return Find(solids, center, radius, count);
    }

    internal static List<Vector3> Find(IReadOnlyList<ConvexSolid> solids, Vector3 center, float radius, int count)
    {
        var far = radius * 2.5f + 16;
        var near = solids.Where(s => s.BoxOverlaps(center - new Vector3(far + 8), center + new Vector3(far + 8))).ToList();
        var open = new List<(Vector3 Direction, float Distance)>();
        foreach (var pitch in new[] { 25f, 0f, 55f, -25f, -55f })
            for (var yaw = 15; yaw < 360; yaw += 30)
            {
                var (sy, cy) = MathF.SinCos(yaw * MathF.PI / 180);
                var (sp, cp) = MathF.SinCos(pitch * MathF.PI / 180);
                var direction = new Vector3(cy * cp, sy * cp, sp);
                // the thing itself may be in a wall: only what stands between its edge and the camera counts
                var clear = Clear(near, center, direction, radius, far) - 4;
                if (clear >= radius * 1.2f && Reach(near, center, direction, radius) <= radius * 0.6f)
                    open.Add((direction, clear));
            }
        var result = new List<Vector3>();
        var chosen = new List<Vector3>();
        while (result.Count < count && open.Count > 0)
        {
            // far from the sides already taken, then the longer view
            var best = open.MaxBy(o => (chosen.Count == 0 ? 0 : -chosen.Max(c => Vector3.Dot(c, o.Direction))) + 0.5f * o.Distance / far);
            open.RemoveAll(o => Vector3.Dot(o.Direction, best.Direction) > 0.8f);
            chosen.Add(best.Direction);
            result.Add(center + best.Direction * best.Distance);
        }
        return result;
    }

    /// <summary>How near to the center a look from outside gets before a solid stops it: large = the thing is behind a wall.</summary>
    private static float Reach(List<ConvexSolid> solids, Vector3 center, Vector3 direction, float from)
    {
        var reach = 0f;
        foreach (var solid in solids)
        {
            float enter = 0, leave = from;
            foreach (var side in solid.Sides)
            {
                var start = side.Distance(center);
                var slope = Vector3.Dot(side.Normal, direction);
                if (MathF.Abs(slope) < 1e-6f)
                {
                    if (start > 0)
                        leave = float.NegativeInfinity;
                }
                else if (slope < 0)
                    enter = MathF.Max(enter, -start / slope);
                else
                    leave = MathF.Min(leave, -start / slope);
            }
            if (enter < leave)
                reach = MathF.Max(reach, leave);
        }
        return reach;
    }

    /// <summary>How far one can go from the edge of the thing before a solid; 0 when the edge itself is inside one.</summary>
    private static float Clear(List<ConvexSolid> solids, Vector3 center, Vector3 direction, float from, float to)
    {
        foreach (var solid in solids)
        {
            float enter = from, leave = to;
            foreach (var side in solid.Sides)
            {
                var start = side.Distance(center);
                var slope = Vector3.Dot(side.Normal, direction);
                if (MathF.Abs(slope) < 1e-6f)
                {
                    if (start > 0)
                        leave = float.NegativeInfinity;
                }
                else if (slope < 0)
                    enter = MathF.Max(enter, -start / slope);
                else
                    leave = MathF.Min(leave, -start / slope);
            }
            if (enter < leave)
                to = enter <= from ? 0 : MathF.Min(to, enter);
            if (to <= from)
                return 0;
        }
        return to;
    }
}
