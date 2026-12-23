using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using HammerMcp.Core.Assets;

namespace HammerMcp.Core.Maps;

/// <summary>Props of a Source 1 map that go into brushes or into each other, by the model's own triangles and its collision model.</summary>
public static class ModelClipping
{
    /// <summary>One overlap. Depths are in units; a null depth could not be measured.</summary>
    /// <param name="Kind">
    /// buried (the whole model is inside one brush), through (it comes out on the other side), sunk (it goes in), prop (two props), terrain (it goes into a displacement), under (wholly behind a displacement, just below its surface), collision (only the collision models meet, nothing shows), box
    /// (only the bounding boxes are known to overlap: the mesh could not be read).
    /// </param>
    public sealed record Hit(string Kind, int PropId, string Model, int? BrushId, string? BrushOwner, int? OtherPropId, string? OtherModel,
        float? Depth, float? CollisionDepth, int? InsidePercent, float[] Min, float[] Max);

    public sealed record Report(int Total, int Props, IReadOnlyDictionary<string, int> Kinds, IReadOnlyList<Hit> Hits, int CheckedProps, int CheckedBrushes, int CheckedDisplacements,
        IReadOnlyList<int> SkippedPropIds, IReadOnlyList<int> BoxOnlyPropIds, IReadOnlyList<int> BrokenBrushIds, string? Incomplete);

    /// <summary>A model as the game loads it: triangles, area and collision pieces in model space.</summary>
    private sealed record Shape(Vector3 Min, Vector3 Max, Vector3[]? Mesh, IReadOnlyList<Vector3[]>? Collision);

    internal sealed record Prop(int Id, string Model, Vector3 Min, Vector3 Max, Vector3[]? Mesh, float Area, ConvexSolid[]? Collision, Vector3[]? CollisionMesh);

    public static Report Check(string path, AssetResolver assets, float minDepth = 1, int limit = 100, TimeSpan? timeLimit = null)
    {
        VmfBrushSnapshot map;
        using (var reader = new StreamReader(path))
            map = VmfBrushSnapshot.Parse(reader);
        var (solids, _, broken) = MapSolid.Read(map);
        var sheets = new List<DisplacementSheet>();
        foreach (var brush in map.Brushes.Where(b => !b.Hidden && MapSolid.IsStructure(b) && b.Faces.Any(f => f.HasDisplacement)))
            if (DisplacementSheet.FromBrush(brush) is { } faces)
                sheets.AddRange(faces);
            else
                broken.Add(brush.Id);
        var clock = Stopwatch.StartNew();
        var most = timeLimit ?? TimeSpan.FromSeconds(45);
        var shapes = new Dictionary<string, Shape?>(StringComparer.OrdinalIgnoreCase);
        var props = new List<Prop>();
        var skipped = new List<int>();
        var hits = new List<Hit>();
        string? incomplete = null;

        var entities = VmfEntities.Read(path).Where(e => !e.Hidden && e.ClassName.StartsWith("prop_", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var e in entities)
        {
            if (clock.Elapsed > most)
            {
                incomplete = $"stopped after {most.TotalSeconds:0} s: {props.Count + skipped.Count} of {entities.Count} props checked";
                break;
            }
            if (Load(e, assets, shapes) is not { } prop)
            {
                skipped.Add(e.Id);
                continue;
            }
            foreach (var solid in solids)
                if (solid.Body.BoxOverlaps(prop.Min, prop.Max) && AgainstBrush(prop, solid, minDepth) is { } hit)
                    hits.Add(hit);
            if (AgainstTerrain(prop, sheets, minDepth) is { } ground)
                hits.Add(ground);
            foreach (var other in props)
                if (Overlaps(prop, other) && AgainstProp(prop, other, minDepth) is { } hit)
                    hits.Add(hit);
            props.Add(prop);
        }
        var order = new[] { "buried", "through", "sunk", "prop", "terrain", "under", "collision", "box" };
        var sorted = hits.OrderBy(h => Array.IndexOf(order, h.Kind)).ThenByDescending(h => MathF.Max(h.Depth ?? 0, h.CollisionDepth ?? 0)).ToList();
        return new(hits.Count, hits.SelectMany(h => new[] { h.PropId, h.OtherPropId ?? h.PropId }).Distinct().Count(), hits.GroupBy(h => h.Kind).ToDictionary(g => g.Key, g => g.Count()), sorted.Take(limit).ToList(), props.Count, solids.Count, sheets.Count,
            skipped, props.Where(p => p.Mesh is null).Select(p => p.Id).ToList(), broken, incomplete);
    }

    private static Hit? AgainstBrush(Prop prop, MapSolid solid, float minDepth)
    {
        if (prop.Mesh is null)
            return new("box", prop.Id, prop.Model, solid.Brush.Id, solid.Owner, null, null, null, null, null, XYZ(prop.Min), XYZ(prop.Max));
        var seen = solid.Body.Intersect(prop.Mesh);
        var solidHit = prop.CollisionMesh is { } c ? solid.Body.Intersect(c)?.Depth ?? 0 : (float?)null;
        if ((seen?.Depth ?? 0) < minDepth && (solidHit ?? 0) < minDepth)
            return null;
        var inside = seen is { } s && prop.Area > 0 ? (int)MathF.Round(MathF.Min(1, s.Area / prop.Area) * 100) : 0;
        var kind = (seen?.Depth ?? 0) < minDepth ? "collision" : inside >= 99 ? "buried" : seen is { Through: true } ? "through" : "sunk";
        return new(kind, prop.Id, prop.Model, solid.Brush.Id, solid.Owner, null, null, Round(seen?.Depth ?? 0), Round(solidHit), inside,
            XYZ(seen?.Min ?? prop.Min), XYZ(seen?.Max ?? prop.Max));
    }

    /// <summary>
    /// One hit per prop for all displacements it meets. A displacement is only a surface and what is below it may be a room, so a
    /// prop wholly behind it is told only when it hides right below the surface.
    /// </summary>
    internal static Hit? AgainstTerrain(Prop prop, IReadOnlyList<DisplacementSheet> sheets, float minDepth)
    {
        const float cover = 16;
        if (prop.Mesh is not { } mesh)
            return null;
        // not every surface above it: that may be the next floor
        var near = sheets.Where(s => Box(s.Min, s.Max)).ToList();
        var crossed = near.Select(s => (Sheet: s, Region: TriangleCrossing.Find(mesh, s.Mesh))).Where(x => x.Region is not null).ToList();
        var crosses = crossed.Count > 0;
        // depth counts from the surfaces it crosses: a steep one next to it says nothing
        var from = crossed.Select(x => x.Sheet).ToList();
        if (!crosses)
            from = near = sheets.Where(s => Box(s.Min - new Vector3(cover), s.Max + new Vector3(cover))).ToList();
        if (near.Count == 0)
            return null;
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        float below = 0, deepest = 0, shallowest = float.PositiveInfinity;
        DisplacementSheet? owner = null;
        void Measure(Vector3 p, DisplacementSheet s)
        {
            if (s.DepthOf(p) is not { } d)
                return;
            (min, max) = (Vector3.Min(min, p), Vector3.Max(max, p));
            shallowest = MathF.Min(shallowest, d);
            if (d > deepest)
                (deepest, owner) = (d, s);
        }
        foreach (var (s, _) in crossed)
            foreach (var p in s.Behind(mesh))
                Measure(p, s);
        for (var i = 0; i + 2 < mesh.Length; i += 3)
        {
            for (var k = 0; k < 3; k++)
                foreach (var s in from)
                    Measure(mesh[i + k], s);
            var centre = (mesh[i] + mesh[i + 1] + mesh[i + 2]) / 3;
            if (near.Any(s => s.DepthOf(centre) is not null))
                below += Vector3.Cross(mesh[i + 1] - mesh[i], mesh[i + 2] - mesh[i]).Length() / 2;
        }
        var percent = prop.Area > 0 ? (int)MathF.Round(MathF.Min(1, below / prop.Area) * 100) : 0;
        if (owner is null && crosses)
        {
            // it does cross, but no point of either is behind the other; a region flat along the surface means it stands on it
            var (sheet, region) = crossed.MaxBy(x => Vector3.Distance(x.Region!.Value.Min, x.Region.Value.Max));
            var (lo, hi) = region!.Value;
            return Vector3.Dot(hi - lo, Vector3.Abs(sheet.Normal)) < minDepth ? null
                : new("terrain", prop.Id, prop.Model, sheet.Brush.Id, "displacement", null, null, null, null, percent, XYZ(lo), XYZ(hi));
        }
        if (owner is null || deepest < minDepth || !crosses && (percent < 99 || shallowest > cover))
            return null;
        float? collision = prop.CollisionMesh is { } c ? c.Max(p => from.Max(s => s.DepthOf(p) ?? 0)) : null;
        return new(crosses ? "terrain" : "under", prop.Id, prop.Model, owner.Brush.Id, "displacement", null, null, Round(deepest), Round(collision), percent, XYZ(min), XYZ(max));

        bool Box(Vector3 lo, Vector3 hi) => lo.X <= prop.Max.X && hi.X >= prop.Min.X && lo.Y <= prop.Max.Y && hi.Y >= prop.Min.Y && lo.Z <= prop.Max.Z && hi.Z >= prop.Min.Z;
    }

    internal static Hit? AgainstProp(Prop a, Prop b, float minDepth)
    {
        if (a.Mesh is null || b.Mesh is null)
            return new("box", a.Id, a.Model, null, null, b.Id, b.Model, null, null, null, XYZ(Vector3.Max(a.Min, b.Min)), XYZ(Vector3.Min(a.Max, b.Max)));
        float? collision = null, depth = null;
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        if (a.Collision is not null && b.Collision is not null)
        {
            collision = 0;
            foreach (var x in a.Collision)
                foreach (var y in b.Collision)
                    if (x.Intersect(y) is { } o)
                    {
                        collision = MathF.Max(collision.Value, o.Depth);
                        (min, max) = (Vector3.Min(min, o.Min), Vector3.Max(max, o.Max));
                    }
        }
        // how deep the visible mesh of one goes into the body of the other: its collision pieces stand for the body
        foreach (var (mesh, body) in new[] { (a.Mesh, b.Collision), (b.Mesh, a.Collision) })
            foreach (var piece in body ?? [])
                if (piece.Intersect(mesh) is { } o)
                {
                    depth = MathF.Max(depth ?? 0, o.Depth);
                    (min, max) = (Vector3.Min(min, o.Min), Vector3.Max(max, o.Max));
                }
        // the meshes must really cross: a collision body is often fatter than the model (a prop wholly inside another one is
        // found only when they have collision models)
        var cross = TriangleCrossing.Find(a.Mesh, b.Mesh);
        if (cross is { } region)
        {
            var size = region.Max - region.Min;
            if (depth is null && MathF.Max(size.X, MathF.Max(size.Y, size.Z)) < minDepth || depth < minDepth && (collision ?? 0) < minDepth)
                return null;
            (min, max) = region;
        }
        else if ((collision ?? 0) < minDepth && (depth ?? 0) < minDepth || collision is null or 0)
            return null;
        return new(cross is null ? "collision" : "prop", a.Id, a.Model, null, null, b.Id, b.Model, cross is null ? 0 : Round(depth), Round(collision), null, XYZ(min), XYZ(max));
    }

    private static bool Overlaps(Prop a, Prop b) =>
        a.Min.X < b.Max.X && a.Max.X > b.Min.X && a.Min.Y < b.Max.Y && a.Max.Y > b.Min.Y && a.Min.Z < b.Max.Z && a.Max.Z > b.Min.Z;

    private static Prop? Load(VmfEntity e, AssetResolver assets, Dictionary<string, Shape?> shapes)
    {
        var model = e.KeyValues.GetValueOrDefault("model")?.Replace('\\', '/') ?? "";
        if (!shapes.TryGetValue(model, out var shape))
            shapes[model] = shape = ReadShape(assets, model);
        // uniformscale: prop_static of CS:GO and later branches; modelscale: dynamic props
        var scaleText = e.KeyValues.GetValueOrDefault("uniformscale") ?? e.KeyValues.GetValueOrDefault("modelscale") ?? "1";
        if (shape is null || e.Origin is not { } origin || VmfEntities.ParseVector(e.KeyValues.GetValueOrDefault("angles") ?? "0 0 0") is not { } angles
            || !float.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale))
            return null;
        Matrix4x4 place;
        try
        {
            place = StudioMesh.Transform(origin, angles, scale);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        Vector3[] Move(Vector3[] points) => Array.ConvertAll(points, p => Vector3.Transform(p, place));
        var mesh = shape.Mesh is null ? null : Move(shape.Mesh);
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (var p in mesh ?? Move([.. from x in new[] { shape.Min.X, shape.Max.X } from y in new[] { shape.Min.Y, shape.Max.Y }
                                           from z in new[] { shape.Min.Z, shape.Max.Z } select new Vector3(x, y, z)]))
            (min, max) = (Vector3.Min(min, p), Vector3.Max(max, p));
        float area = 0;
        for (var i = 0; mesh is not null && i + 2 < mesh.Length; i += 3)
            area += Vector3.Cross(mesh[i + 1] - mesh[i], mesh[i + 2] - mesh[i]).Length() / 2;
        // solid 0 = "Not Solid": nothing collides with it
        var pieces = e.KeyValues.GetValueOrDefault("solid") == "0" ? null : shape.Collision?.Select(Move).ToList();
        return new(e.Id, model, min, max, mesh, area, pieces?.Select(p => ConvexSolid.FromTriangles(p)).OfType<ConvexSolid>().ToArray(),
            pieces?.SelectMany(p => p).ToArray());
    }

    private static Shape? ReadShape(AssetResolver assets, string model)
    {
        if (!model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) || !model.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)
            || model.Contains(':') || model.Split('/').Any(s => s is "" or "." or ".."))
            return null;
        var mdl = assets.Read(model)?.Data;
        if (mdl is null || mdl.Length < 152 || !mdl.AsSpan(0, 4).SequenceEqual("IDST"u8) || BitConverter.ToInt32(mdl, 4) is < 44 or > 49)
            return null;
        Vector3 At(int i) => new(BitConverter.ToSingle(mdl, i), BitConverter.ToSingle(mdl, i + 4), BitConverter.ToSingle(mdl, i + 8));
        // the view box; some shipped props leave it empty and define only the hull
        (Vector3 Min, Vector3 Max)? box = null;
        foreach (var at in new[] { 128, 104 })
            if (box is null && At(at) is var lo && At(at + 12) is var hi && lo.X < hi.X && lo.Y < hi.Y && lo.Z < hi.Z && float.IsFinite((hi - lo).Length()))
                box = (lo, hi);
        var stem = model[..^4];
        Vector3[]? mesh = null;
        if (assets.Read(stem + ".vvd")?.Data is { } vvd && (assets.Read(stem + ".dx90.vtx") ?? assets.Read(stem + ".vtx"))?.Data is { } vtx)
            try
            {
                mesh = StudioMesh.Read(mdl, vvd, vtx, Matrix4x4.Identity);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException)
            {
                // flexed or unsupported: only the box is known
            }
        if (mesh is null && box is null)
            return null;
        var collision = assets.Read(stem + ".phy")?.Data is { } phy ? PhyModel.Read(phy) : null;
        return new(box?.Min ?? default, box?.Max ?? default, mesh, collision);
    }

    private static float? Round(float? v) => v is { } f ? MathF.Round(f, 1) : null;
    private static float[] XYZ(Vector3 v) => [MathF.Round(v.X, 1) + 0f, MathF.Round(v.Y, 1) + 0f, MathF.Round(v.Z, 1) + 0f]; // + 0: no "-0"
}
