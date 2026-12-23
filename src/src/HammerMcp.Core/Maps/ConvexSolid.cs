using System.Numerics;

namespace HammerMcp.Core.Maps;

/// <summary>A convex body (a brush, or one convex piece of a .phy) as outward planes plus its corner points and faces.</summary>
internal sealed class ConvexSolid
{
    /// <summary>Points this close to a plane count as lying on it.</summary>
    private const float Skin = 0.02f;
    private const float HalfWorld = 131072;

    public readonly record struct Side(Vector3 Normal, Vector3 Point)
    {
        /// <summary>Positive = outside.</summary>
        public float Distance(Vector3 p) => Vector3.Dot(Normal, p - Point);
    }

    public Side[] Sides { get; }
    /// <summary>One polygon per side, clockwise as seen from outside; empty for a side that does not touch the body.</summary>
    public Vector3[][] Faces { get; }
    public Vector3 Min { get; }
    public Vector3 Max { get; }

    private ConvexSolid(Side[] sides, Vector3[][] faces)
    {
        (Sides, Faces) = (sides, faces);
        Min = new(float.PositiveInfinity);
        Max = new(float.NegativeInfinity);
        foreach (var p in faces.SelectMany(f => f))
            (Min, Max) = (Vector3.Min(Min, p), Vector3.Max(Max, p));
    }

    /// <summary>A brush from its plane points, or null if the planes do not enclose a body.</summary>
    public static ConvexSolid? FromBrush(VmfBrush brush)
    {
        var sides = new Side[brush.Faces.Length];
        for (var i = 0; i < sides.Length; i++)
        {
            var points = VmfEntities.PlanePoints(brush.Faces[i].Plane).ToArray();
            if (points.Length != 3)
                return null;
            var normal = Vector3.Cross(points[0] - points[1], points[2] - points[1]);
            if (!(normal.Length() > 0) || !float.IsFinite(normal.Length()))
                return null;
            sides[i] = new(Vector3.Normalize(normal), points[1]);
        }
        return FromSides(sides);
    }

    /// <summary>A closed convex triangle mesh (3 points per triangle, any winding), or null if it is flat.</summary>
    public static ConvexSolid? FromTriangles(ReadOnlySpan<Vector3> triangles)
    {
        if (triangles.Length < 12)
            return null;
        var centre = Vector3.Zero;
        foreach (var p in triangles)
            centre += p / triangles.Length;
        var sides = new List<Side>();
        for (var i = 0; i + 2 < triangles.Length; i += 3)
        {
            var normal = Vector3.Cross(triangles[i + 1] - triangles[i], triangles[i + 2] - triangles[i]);
            if (!(normal.Length() > 1e-6f))
                continue;
            normal = Vector3.Normalize(normal);
            if (Vector3.Dot(normal, centre - triangles[i]) > 0)
                normal = -normal;
            var side = new Side(normal, triangles[i]);
            if (!sides.Any(s => Vector3.Dot(s.Normal, normal) > 0.9999f && MathF.Abs(s.Distance(side.Point)) < Skin))
                sides.Add(side);
        }
        return FromSides([.. sides]);
    }

    private static ConvexSolid? FromSides(Side[] sides)
    {
        if (sides.Length < 4)
            return null;
        var faces = new Vector3[sides.Length][];
        for (var i = 0; i < sides.Length; i++)
        {
            var n = sides[i].Normal;
            var u = Vector3.Normalize(Vector3.Cross(MathF.Abs(n.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX, n));
            var v = Vector3.Cross(n, u);
            // start near the plane's own point: big numbers would eat the precision
            List<Vector3> poly =
            [
                sides[i].Point + (u + v) * HalfWorld, sides[i].Point + (u - v) * HalfWorld,
                sides[i].Point + (-u - v) * HalfWorld, sides[i].Point + (v - u) * HalfWorld,
            ];
            for (var j = 0; j < sides.Length && poly.Count > 0; j++)
                if (j != i)
                    poly = Clip(poly, sides[j], 0);
            if (poly.Any(p => (p - sides[i].Point).Length() > HalfWorld / 2))
                return null; // open: the planes do not close the body
            faces[i] = poly.Count >= 3 ? [.. poly] : [];
        }
        return faces.Count(f => f.Length >= 3) >= 4 ? new(sides, faces) : null;
    }

    public bool BoxOverlaps(Vector3 min, Vector3 max) =>
        Min.X < max.X && Max.X > min.X && Min.Y < max.Y && Max.Y > min.Y && Min.Z < max.Z && Max.Z > min.Z;

    /// <summary>How far inside the body a point is (distance to the nearest side); negative = outside.</summary>
    public float DepthOf(Vector3 p)
    {
        var depth = float.PositiveInfinity;
        foreach (var side in Sides)
            depth = MathF.Min(depth, -side.Distance(p));
        return depth;
    }

    /// <summary>What of a triangle mesh is inside the body.</summary>
    /// <param name="Depth">Deepest found point: distance to the nearest side.</param>
    /// <param name="Area">Mesh area inside.</param>
    /// <param name="Through">The mesh enters one side and leaves through the opposite one.</param>
    public readonly record struct Overlap(float Depth, float Area, bool Through, Vector3 Min, Vector3 Max);

    public Overlap? Intersect(ReadOnlySpan<Vector3> triangles)
    {
        float depth = 0, area = 0;
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        var crossed = new bool[Sides.Length];
        var poly = new List<Vector3>(12);
        for (var i = 0; i + 2 < triangles.Length; i += 3)
        {
            Vector3 a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
            if (!BoxOverlaps(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)) + new Vector3(1e-4f)))
                continue;
            poly = [a, b, c];
            foreach (var side in Sides)
            {
                if (poly.Count == 0)
                    break;
                poly = Clip(poly, side, Skin);
            }
            if (poly.Count < 3)
                continue;
            var middle = Vector3.Zero;
            foreach (var p in poly)
            {
                middle += p / poly.Count;
                depth = MathF.Max(depth, DepthOf(p));
                (min, max) = (Vector3.Min(min, p), Vector3.Max(max, p));
            }
            depth = MathF.Max(depth, DepthOf(middle));
            area += Area(poly);
            for (var s = 0; s < Sides.Length; s++)
                // cut by this side: part of the triangle is outside it, and the cut reaches the side
                if (!crossed[s] && (Sides[s].Distance(a) > Skin || Sides[s].Distance(b) > Skin || Sides[s].Distance(c) > Skin))
                    foreach (var p in poly)
                        crossed[s] |= Sides[s].Distance(p) > -2 * Skin;
        }
        if (area <= 0)
            return null;
        var through = false;
        for (var i = 0; i < Sides.Length && !through; i++)
            for (var j = i + 1; j < Sides.Length && !through; j++)
                through = crossed[i] && crossed[j] && Vector3.Dot(Sides[i].Normal, Sides[j].Normal) < -0.9f;
        return new(depth, area, through, min, max);
    }

    /// <summary>
    /// Penetration of two bodies: the shortest push along a side of either that separates them, and the shared region's box.
    /// Null when they only touch.
    /// </summary>
    public (float Depth, Vector3 Min, Vector3 Max)? Intersect(ConvexSolid other)
    {
        if (!BoxOverlaps(other.Min, other.Max))
            return null;
        var depth = MathF.Min(Push(this, other), Push(other, this));
        if (depth <= Skin)
            return null;
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (var (body, cutter) in new[] { (this, other), (other, this) })
            foreach (var face in body.Faces)
            {
                List<Vector3> poly = [.. face];
                foreach (var side in cutter.Sides)
                {
                    if (poly.Count == 0)
                        break;
                    poly = Clip(poly, side, 0);
                }
                foreach (var p in poly)
                    (min, max) = (Vector3.Min(min, p), Vector3.Max(max, p));
            }
        // the sides alone do not rule out an edge-to-edge gap: then nothing is left after clipping
        return min.X <= max.X ? (depth, min, max) : null;

        static float Push(ConvexSolid a, ConvexSolid b)
        {
            var least = float.PositiveInfinity;
            for (var i = 0; i < a.Sides.Length; i++)
            {
                if (a.Faces[i].Length == 0)
                    continue;
                var deepest = float.NegativeInfinity;
                foreach (var face in b.Faces)
                    foreach (var p in face)
                        deepest = MathF.Max(deepest, -a.Sides[i].Distance(p));
                least = MathF.Min(least, deepest);
            }
            return least;
        }
    }

    public static float Area(IReadOnlyList<Vector3> poly)
    {
        var sum = Vector3.Zero;
        for (var i = 1; i + 1 < poly.Count; i++)
            sum += Vector3.Cross(poly[i] - poly[0], poly[i + 1] - poly[0]);
        return sum.Length() / 2;
    }

    /// <summary>The part of a polygon at least <paramref name="inset"/> inside a side.</summary>
    private static List<Vector3> Clip(List<Vector3> poly, Side side, float inset)
    {
        var result = new List<Vector3>(poly.Count + 1);
        var p = poly[^1];
        var pd = side.Distance(p) + inset;
        foreach (var q in poly)
        {
            var qd = side.Distance(q) + inset;
            if (pd < 0 != qd < 0 && pd != qd)
                result.Add(Vector3.Lerp(p, q, pd / (pd - qd)));
            if (qd < 0 || qd == 0 && inset == 0)
                result.Add(q);
            (p, pd) = (q, qd);
        }
        return result;
    }
}
