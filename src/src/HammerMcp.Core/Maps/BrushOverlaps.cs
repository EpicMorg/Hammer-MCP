using System.Numerics;

namespace HammerMcp.Core.Maps;

/// <summary>Brushes that share volume: duplicates, one inside another, or overlapping corners.</summary>
public static class BrushOverlaps
{
    /// <param name="Kind">duplicate (same body), inside (the first is wholly inside the second), overlap.</param>
    /// <param name="Depth">The shortest move that separates them, in units.</param>
    public sealed record Hit(string Kind, int BrushId, string Owner, int OtherBrushId, string OtherOwner, float Depth, float[] Min, float[] Max);

    public sealed record Report(int Total, IReadOnlyDictionary<string, int> Kinds, IReadOnlyList<Hit> Hits, int CheckedBrushes,
        IReadOnlyList<int> DisplacementBrushIds, IReadOnlyList<int> BrokenBrushIds);

    public static Report Check(TextReader vmf, float minDepth = 1, int limit = 100)
    {
        var (solids, displacements, broken) = MapSolid.Read(VmfBrushSnapshot.Parse(vmf));
        solids.RemoveAll(s => s.IsSky); // sky brushes are run through walls on purpose
        solids.Sort((a, b) => a.Body.Min.X.CompareTo(b.Body.Min.X)); // sweep along X
        var hits = new List<Hit>();
        for (var i = 0; i < solids.Count; i++)
            for (var j = i + 1; j < solids.Count && solids[j].Body.Min.X < solids[i].Body.Max.X; j++)
            {
                var (a, b) = (solids[i], solids[j]);
                if (a.Body.Intersect(b.Body) is not { } o || o.Depth < minDepth)
                    continue;
                bool aInB = Inside(a.Body, b.Body), bInA = Inside(b.Body, a.Body);
                if (bInA && !aInB)
                    (a, b) = (b, a);
                hits.Add(new(aInB && bInA ? "duplicate" : aInB || bInA ? "inside" : "overlap", a.Brush.Id, a.Owner, b.Brush.Id, b.Owner,
                    MathF.Round(o.Depth, 1), XYZ(o.Min), XYZ(o.Max)));
            }
        var order = new[] { "duplicate", "inside", "overlap" };
        return new(hits.Count, hits.GroupBy(h => h.Kind).ToDictionary(g => g.Key, g => g.Count()),
            hits.OrderBy(h => Array.IndexOf(order, h.Kind)).ThenByDescending(h => h.Depth).Take(limit).ToList(), solids.Count, displacements, broken);
    }

    private static bool Inside(ConvexSolid a, ConvexSolid b) => a.Faces.All(f => f.All(p => b.DepthOf(p) > -0.1f));
    private static float[] XYZ(Vector3 v) => [MathF.Round(v.X, 1) + 0f, MathF.Round(v.Y, 1) + 0f, MathF.Round(v.Z, 1) + 0f]; // + 0: no "-0"
}
