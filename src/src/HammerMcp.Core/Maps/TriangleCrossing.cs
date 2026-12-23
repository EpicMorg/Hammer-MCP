using System.Numerics;

namespace HammerMcp.Core.Maps;

/// <summary>Where two triangle meshes cross each other.</summary>
internal static class TriangleCrossing
{
    private const float Skin = 0.02f;

    /// <summary>The box around all crossing points, or null when the meshes do not cross (touching flat does not count).</summary>
    public static (Vector3 Min, Vector3 Max)? Find(Vector3[] a, Vector3[] b)
    {
        var (aMin, aMax) = Bounds(a);
        var (bMin, bMax) = Bounds(b);
        var (lo, hi) = (Vector3.Max(aMin, bMin), Vector3.Min(aMax, bMax));
        if (lo.X >= hi.X || lo.Y >= hi.Y || lo.Z >= hi.Z)
            return null;
        // only triangles in the shared box matter; the smaller set goes into a grid
        List<int> first = Within(a, lo, hi), second = Within(b, lo, hi);
        if (first.Count > second.Count)
            (a, b, first, second) = (b, a, second, first);
        if (first.Count == 0)
            return null;
        var cells = Math.Clamp((int)MathF.Cbrt(second.Count), 1, 32);
        var step = (hi - lo) / cells;
        var grid = new Dictionary<(int, int, int), List<int>>();
        foreach (var i in second)
            foreach (var cell in Cells(b, i))
                (grid.TryGetValue(cell, out var list) ? list : grid[cell] = []).Add(i);
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        var tried = new HashSet<int>();
        foreach (var i in first)
        {
            tried.Clear();
            foreach (var cell in Cells(a, i))
                foreach (var j in grid.GetValueOrDefault(cell) ?? [])
                {
                    if (!tried.Add(j))
                        continue;
                    for (var e = 0; e < 3; e++)
                    {
                        if (Pierce(a[i + e], a[i + (e + 1) % 3], b[j], b[j + 1], b[j + 2]) is { } p)
                            (min, max) = (Vector3.Min(min, p), Vector3.Max(max, p));
                        if (Pierce(b[j + e], b[j + (e + 1) % 3], a[i], a[i + 1], a[i + 2]) is { } q)
                            (min, max) = (Vector3.Min(min, q), Vector3.Max(max, q));
                    }
                }
        }
        return min.X <= max.X ? (min, max) : null;

        IEnumerable<(int, int, int)> Cells(Vector3[] mesh, int i)
        {
            var from = (Vector3.Min(mesh[i], Vector3.Min(mesh[i + 1], mesh[i + 2])) - lo) / step;
            var to = (Vector3.Max(mesh[i], Vector3.Max(mesh[i + 1], mesh[i + 2])) - lo) / step;
            int At(float v) => Math.Clamp((int)MathF.Floor(v), 0, cells - 1);
            for (var x = At(from.X); x <= At(to.X); x++)
                for (var y = At(from.Y); y <= At(to.Y); y++)
                    for (var z = At(from.Z); z <= At(to.Z); z++)
                        yield return (x, y, z);
        }
    }

    /// <summary>Where the segment goes through the triangle; both ends must be clear of its plane.</summary>
    private static Vector3? Pierce(Vector3 from, Vector3 to, Vector3 a, Vector3 b, Vector3 c)
    {
        var normal = Vector3.Cross(b - a, c - a);
        var length = normal.Length();
        if (!(length > 1e-6f))
            return null;
        normal /= length;
        float d0 = Vector3.Dot(normal, from - a), d1 = Vector3.Dot(normal, to - a);
        if (MathF.Abs(d0) < Skin || MathF.Abs(d1) < Skin || d0 > 0 == d1 > 0)
            return null;
        var p = Vector3.Lerp(from, to, d0 / (d0 - d1));
        return Side(a, b) && Side(b, c) && Side(c, a) ? p : null;

        bool Side(Vector3 u, Vector3 v) => Vector3.Dot(Vector3.Cross(v - u, p - u), normal) >= 0;
    }

    private static List<int> Within(Vector3[] mesh, Vector3 lo, Vector3 hi)
    {
        var result = new List<int>();
        for (var i = 0; i + 2 < mesh.Length; i += 3)
        {
            var min = Vector3.Min(mesh[i], Vector3.Min(mesh[i + 1], mesh[i + 2]));
            var max = Vector3.Max(mesh[i], Vector3.Max(mesh[i + 1], mesh[i + 2]));
            if (min.X <= hi.X && max.X >= lo.X && min.Y <= hi.Y && max.Y >= lo.Y && min.Z <= hi.Z && max.Z >= lo.Z)
                result.Add(i);
        }
        return result;
    }

    private static (Vector3, Vector3) Bounds(Vector3[] mesh)
    {
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (var p in mesh)
            (min, max) = (Vector3.Min(min, p), Vector3.Max(max, p));
        return (min - new Vector3(Skin), max + new Vector3(Skin)); // a flat mesh has a box without volume
    }
}
