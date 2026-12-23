using System.Numerics;

namespace HammerMcp.Core.Maps;

/// <summary>The visible surface of one displacement face: open, with nothing solid behind it in the game.</summary>
internal sealed class DisplacementSheet
{
    private const int Cells = 16;

    public VmfBrush Brush { get; }
    public Vector3[] Mesh { get; }
    public Vector3 Min { get; }
    public Vector3 Max { get; }

    public Vector3 Normal => _normal;

    private readonly Vector3 _normal, _u, _v;
    private readonly Vector2 _lo, _step;
    private readonly List<int>?[] _grid = new List<int>?[Cells * Cells];

    private DisplacementSheet(VmfBrush brush, Vector3 normal, Vector3[] mesh)
    {
        (Brush, Mesh, _normal) = (brush, mesh, normal);
        Min = mesh.Aggregate(Vector3.Min);
        Max = mesh.Aggregate(Vector3.Max);
        _u = Vector3.Normalize(Vector3.Cross(MathF.Abs(normal.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX, normal));
        _v = Vector3.Cross(normal, _u);
        var flat = Array.ConvertAll(mesh, Flat);
        _lo = flat.Aggregate(Vector2.Min);
        _step = Vector2.Max((flat.Aggregate(Vector2.Max) - _lo) / Cells, new Vector2(1e-3f));
        for (var i = 0; i < flat.Length; i += 3)
        {
            var from = Cell(Vector2.Min(flat[i], Vector2.Min(flat[i + 1], flat[i + 2])));
            var to = Cell(Vector2.Max(flat[i], Vector2.Max(flat[i + 1], flat[i + 2])));
            for (var x = from.X; x <= to.X; x++)
                for (var y = from.Y; y <= to.Y; y++)
                    (_grid[y * Cells + x] ??= []).Add(i);
        }
    }

    /// <summary>Every displaced face of the brush, or null if one cannot be read.</summary>
    public static IReadOnlyList<DisplacementSheet>? FromBrush(VmfBrush brush)
    {
        if (ConvexSolid.FromBrush(brush) is not { } body)
            return null;
        var sheets = new List<DisplacementSheet>();
        for (var i = 0; i < brush.Faces.Length; i++)
            if (brush.Faces[i].HasDisplacement)
            {
                if (Build(body.Faces[i], brush.Faces[i].Displacement ?? "") is not { } mesh)
                    return null;
                sheets.Add(new(brush, body.Sides[i].Normal, mesh));
            }
        return sheets;
    }

    private static Vector3[]? Build(Vector3[] face, string data)
    {
        // clipping may leave a corner twice
        var corners = face.Where((p, i) => Vector3.Distance(p, face[(i + 1) % face.Length]) > 0.05f).ToArray();
        if (corners.Length != 4)
            return null;
        DisplacementSupport.Field field;
        try
        {
            field = DisplacementSupport.Parse(data);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        var start = 0;
        for (var i = 1; i < 4; i++)
            if (Vector3.Distance(corners[i], field.Start) < Vector3.Distance(corners[start], field.Start))
                start = i;
        var (a, b, c, d) = (corners[start], corners[(start + 1) % 4], corners[(start + 2) % 4], corners[(start + 3) % 4]);
        int cells = 1 << field.Power, side = cells + 1;
        var points = new Vector3[side * side];
        for (var i = 0; i < side; i++)
            for (var j = 0; j < side; j++)
            {
                float row = (float)i / cells, column = (float)j / cells;
                points[i * side + j] = Vector3.Lerp(Vector3.Lerp(a, b, row), Vector3.Lerp(d, c, row), column) + field.Moves[i * side + j];
            }
        var mesh = new List<Vector3>(cells * cells * 6);
        for (var r = 0; r < cells; r++)
            for (var k = 0; k < cells; k++)
            {
                int p = r * side + k, q = p + 1, s = p + side, t = s + 1;
                int[] order = ((r + k) & 1) == 0 ? [p, q, t, p, t, s] : [p, q, s, q, t, s];
                mesh.AddRange(order.Select(o => points[o]));
            }
        return [.. mesh];
    }

    /// <summary>How far a point is behind the surface, measured to the plane of the triangle in front of it; null = not behind it.</summary>
    public float? DepthOf(Vector3 point)
    {
        var p = Flat(point);
        if (p.X < _lo.X || p.Y < _lo.Y || p.X > _lo.X + _step.X * Cells || p.Y > _lo.Y + _step.Y * Cells)
            return null;
        var (x, y) = Cell(p);
        float? depth = null;
        foreach (var i in _grid[y * Cells + x] ?? [])
        {
            Vector2 a = Flat(Mesh[i]), b = Flat(Mesh[i + 1]), c = Flat(Mesh[i + 2]);
            float area = Cross(b - a, c - a), v = Cross(p - a, c - a) / area, w = Cross(b - a, p - a) / area;
            if (!(MathF.Abs(area) > 1e-6f) || v < -1e-4f || w < -1e-4f || v + w > 1.0001f)
                continue;
            var above = Vector3.Dot(Mesh[i] + v * (Mesh[i + 1] - Mesh[i]) + w * (Mesh[i + 2] - Mesh[i]) - point, _normal);
            var tilt = Vector3.Normalize(Vector3.Cross(Mesh[i + 1] - Mesh[i], Mesh[i + 2] - Mesh[i]));
            if (above > 0)
                depth = MathF.Max(depth ?? 0, above * MathF.Abs(Vector3.Dot(tilt, _normal)));
        }
        return depth;
    }

    /// <summary>Points of another mesh straight behind the surface's own grid points: finds ground that comes up through a large triangle.</summary>
    public IEnumerable<Vector3> Behind(Vector3[] other)
    {
        var points = Mesh.Distinct().Select(p => (Point: p, Flat: Flat(p))).ToArray();
        for (var i = 0; i + 2 < other.Length; i += 3)
        {
            Vector2 a = Flat(other[i]), b = Flat(other[i + 1]), c = Flat(other[i + 2]);
            Vector2 lo = Vector2.Min(a, Vector2.Min(b, c)), hi = Vector2.Max(a, Vector2.Max(b, c));
            var area = Cross(b - a, c - a);
            if (!(MathF.Abs(area) > 1e-6f))
                continue;
            foreach (var (point, p) in points)
            {
                if (p.X < lo.X || p.Y < lo.Y || p.X > hi.X || p.Y > hi.Y)
                    continue;
                float v = Cross(p - a, c - a) / area, w = Cross(b - a, p - a) / area;
                if (v < 0 || w < 0 || v + w > 1)
                    continue;
                var hit = other[i] + v * (other[i + 1] - other[i]) + w * (other[i + 2] - other[i]);
                if (Vector3.Dot(point - hit, _normal) > 0)
                    yield return hit;
            }
        }
    }

    private Vector2 Flat(Vector3 p) => new(Vector3.Dot(p, _u), Vector3.Dot(p, _v));

    private (int X, int Y) Cell(Vector2 p)
    {
        var c = (p - _lo) / _step;
        return (Math.Clamp((int)c.X, 0, Cells - 1), Math.Clamp((int)c.Y, 0, Cells - 1));
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
}
