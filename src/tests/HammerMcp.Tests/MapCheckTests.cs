using System.Buffers.Binary;
using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class MapCheckTests
{
    /// <summary>A box brush as Hammer writes it: three points per side, clockwise from outside.</summary>
    private static string Box(int id, Vector3 a, Vector3 b, string material = "BRICK/WALL")
    {
        string[] planes =
        [
            $"({a.X} {b.Y} {b.Z}) ({b.X} {b.Y} {b.Z}) ({b.X} {a.Y} {b.Z})", $"({a.X} {a.Y} {a.Z}) ({b.X} {a.Y} {a.Z}) ({b.X} {b.Y} {a.Z})",
            $"({a.X} {b.Y} {b.Z}) ({a.X} {a.Y} {b.Z}) ({a.X} {a.Y} {a.Z})", $"({b.X} {b.Y} {a.Z}) ({b.X} {a.Y} {a.Z}) ({b.X} {a.Y} {b.Z})",
            $"({b.X} {b.Y} {b.Z}) ({a.X} {b.Y} {b.Z}) ({a.X} {b.Y} {a.Z})", $"({b.X} {a.Y} {a.Z}) ({a.X} {a.Y} {a.Z}) ({a.X} {a.Y} {b.Z})",
        ];
        return $"solid\n{{\n\"id\" \"{id}\"\n" + string.Concat(planes.Select((p, i) =>
            $"side\n{{\n\"id\" \"{id * 10 + i}\"\n\"plane\" \"{p}\"\n\"material\" \"{material}\"\n}}\n")) + "}\n";
    }

    private static string World(params string[] solids) => "versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n" + string.Concat(solids) + "}\n";

    private static string Entity(int id, string cls, string keys = "", string solids = "") =>
        $"entity\n{{\n\"id\" \"{id}\"\n\"classname\" \"{cls}\"\n{keys}\n{solids}}}\n";

    private static Vector3 V(float x, float y, float z) => new(x, y, z);

    private static BrushOverlaps.Report Overlaps(string vmf, float depth = 1) => BrushOverlaps.Check(new StringReader(vmf), depth);

    private static CubemapCheck.Report Cubemaps(string vmf, CubemapCheck.Scheme? scheme = null) =>
        CubemapCheck.Check(VmfEntities.Parse(new StringReader(vmf)), VmfBrushSnapshot.Parse(new StringReader(vmf)), scheme);

    [Fact]
    public void BrushesThatOnlyTouchDoNotOverlap() =>
        Assert.Empty(Overlaps(World(Box(2, V(0, 0, 0), V(64, 64, 64)), Box(3, V(64, 0, 0), V(128, 64, 64)))).Hits);

    [Fact]
    public void OverlapsAreMeasuredAndSorted()
    {
        var r = Overlaps(World(
            Box(2, V(0, 0, 0), V(64, 64, 64)), Box(3, V(56, 0, 0), V(128, 64, 64)),      // 8 deep
            Box(4, V(500, 0, 0), V(564, 64, 64)), Box(5, V(500, 0, 0), V(564, 64, 64)),  // the same twice
            Box(6, V(900, 0, 0), V(1000, 100, 100)), Box(7, V(940, 40, 40), V(950, 50, 50))));

        Assert.Equal(["duplicate", "inside", "overlap"], r.Hits.Select(h => h.Kind));
        Assert.Equal((7, 6), (r.Hits[1].BrushId, r.Hits[1].OtherBrushId)); // the inner one comes first
        Assert.Equal(8, r.Hits[2].Depth, 0.1);
        Assert.Equal([56f, 0f, 0f], r.Hits[2].Min);
        Assert.Equal([64f, 64f, 64f], r.Hits[2].Max);
        Assert.Empty(Overlaps(World(Box(2, V(0, 0, 0), V(64, 64, 64)), Box(3, V(63.5f, 0, 0), V(128, 64, 64)))).Hits); // below the threshold
    }

    [Fact]
    public void InvisibleVolumesAndSkyAreNotStructure()
    {
        var wall = Box(2, V(0, 0, 0), V(64, 64, 64));
        Assert.Empty(Overlaps(World(wall, Box(3, V(0, 0, 0), V(64, 64, 64), "TOOLS/TOOLSCLIP"), Box(4, V(0, 0, 0), V(64, 64, 64), "TOOLS/TOOLSSKYBOX"))
                              + Entity(9, "trigger_once", solids: Box(5, V(0, 0, 0), V(64, 64, 64)))).Hits);
        Assert.Single(Overlaps(World(wall) + Entity(9, "func_detail", solids: Box(5, V(0, 0, 0), V(64, 64, 64)))).Hits);
    }

    [Fact]
    public void MeshInABrushIsMeasured()
    {
        var wall = ConvexSolid.FromBrush(VmfBrushSnapshot.Parse(new StringReader(World(Box(2, V(0, 0, 0), V(16, 256, 256))))).Brushes[0])!;

        Assert.Null(wall.Intersect(Cube(V(16, 100, 100), V(32, 116, 116)))); // stands against the wall
        var sunk = wall.Intersect(Cube(V(12, 100, 100), V(28, 116, 116)))!.Value;
        Assert.Equal(4, sunk.Depth, 0.1);
        Assert.False(sunk.Through);
        Assert.True(wall.Intersect(Cube(V(-8, 100, 100), V(24, 116, 116)))!.Value.Through);
        var buried = wall.Intersect(Cube(V(4, 100, 100), V(12, 108, 108)))!.Value;
        Assert.Equal(6 * 64, buried.Area, 1.0);
        Assert.False(buried.Through);
    }

    [Fact]
    public void MeshesCrossOnlyWhenTheyGoIntoEachOther()
    {
        var a = Cube(V(0, 0, 0), V(16, 16, 16));
        Assert.Null(TriangleCrossing.Find(a, Cube(V(16, 0, 0), V(32, 16, 16))));
        Assert.NotNull(TriangleCrossing.Find(a, Cube(V(10, 5, 5), V(32, 9, 9))));
    }

    [Fact]
    public void PropsThatMeetOnlyWithTheirCollisionGetAFiniteBox()
    {
        // thin models in fat collision bodies
        ModelClipping.Prop P(int id, float x)
        {
            var (mesh, body) = (Cube(V(x, 0, 0), V(x + 2, 2, 2)), Cube(V(x - 10, -10, -10), V(x + 12, 12, 12)));
            return new(id, "models/a.mdl", V(x - 10, -10, -10), V(x + 12, 12, 12), mesh, 24, [ConvexSolid.FromTriangles(body)!], body);
        }
        var hit = ModelClipping.AgainstProp(P(1, 0), P(2, 18), 1)!;
        Assert.Equal("collision", hit.Kind);
        Assert.Equal(4, hit.CollisionDepth);
        Assert.Equal([8f, -10f, -10f], hit.Min);
        System.Text.Json.JsonSerializer.Serialize(hit); // infinities would throw
    }

    [Fact]
    public void PhyPiecesComeOutInHammerUnits()
    {
        var phy = Phy(Cube(V(-8, -16, 0), V(8, 16, 64)));
        var points = PhyModel.Read(phy)!.Single();
        Assert.Equal(-16, points.Min(p => p.Y), 0.01);
        Assert.Equal(64, points.Max(p => p.Z), 0.01);
        Assert.Equal(8, points.Max(p => p.X), 0.01);

        var mdl = new byte[256];
        mdl[152] = 16; // $staticprop
        Assert.Equal(8, PhyModel.Read(phy, mdl)!.Single().Max(p => p.X), 0.01);
        mdl[152] = 0; // a quarter turn
        Assert.Equal(16, PhyModel.Read(phy, mdl)!.Single().Max(p => p.X), 0.01);

        for (var i = 0; i < phy.Length; i += 7)
            PhyModel.Read(phy.AsSpan(0, i)); // a cut file must not throw
    }

    [Fact]
    public void BlackMesaBoxesAreChecked()
    {
        const string box = "\"parallax\" \"1\"\n\"boxmin\" \"-96 -96 -96\"\n\"boxmax\" \"96 96 96\"";
        var r = Cubemaps(World(Box(2, V(1000, 0, 0), V(1064, 64, 64)))
            + Entity(10, "env_cubemap", "\"origin\" \"0 0 0\"\n" + box)
            + Entity(11, "env_cubemap", "\"origin\" \"200 0 0\"\n\"parallax\" \"0\"")
            + Entity(12, "env_cubemap", "\"origin\" \"300 0 0\"\n\"parallax\" \"1\"\n\"boxmin\" \"-96 -96 -96\"")
            + Entity(13, "env_cubemap", "\"origin\" \"400 0 0\"\n\"parallax\" \"1\"\n\"boxmin\" \"10 -96 -96\"\n\"boxmax\" \"96 96 96\"")
            + Entity(14, "env_cubemap", "\"origin\" \"500 0 0\"\n\"parallax\" \"1\"\n\"boxmin\" \"96 96 96\"\n\"boxmax\" \"-96 -96 -96\"")
            + Entity(15, "env_cubemap", "\"origin\" \"1032 32 32\"\n" + box)
            + Entity(16, "env_cubemap", "\"origin\" \"0 0 0\"\n" + box + "\n\"sides\" \"20 999\""));

        Assert.Equal((7, 3, 1, 5), (r.Total, r.Corrected, r.Uncorrected, r.WithProblems));
        CubemapCheck.Probe P(int id) => r.Probes.Single(p => p.Id == id);
        Assert.Empty(P(10).Problems);
        Assert.Contains("default size", P(10).Notes.Single());
        Assert.Equal(("off", 0), (P(11).Correction, P(11).Problems.Count));
        Assert.Contains("boxmax is missing", P(12).Problems.Single());
        Assert.Contains("does not contain", P(13).Problems.Single());
        Assert.Contains("below boxmax", P(14).Problems.Single());
        Assert.Contains("inside world brush 2", P(15).Problems.Single());
        Assert.Equal(2, P(16).Problems.Count);
        Assert.Contains("999", P(16).Problems[1]);
    }

    [Fact]
    public void ParallaxVolumesAreChecked()
    {
        string Room(int id, string name, int x) => Entity(id, "parallax_obb", $"\"targetname\" \"{name}\"", Box(id * 10, V(x, 0, 0), V(x + 256, 256, 128)));
        string Probe(int id, string name, int x) => Entity(id, "env_cubemap", $"\"origin\" \"{x} 128 64\"\n\"parallaxobb\" \"{name}\"");
        var r = Cubemaps(World() + Room(30, "a", 0) + Room(31, "twice", 1000) + Room(32, "twice", 1000) + Room(33, "alone", 2000)
            + Probe(10, "a", 128) + Probe(11, "a", 900) + Probe(12, "nowhere", 64) + Probe(13, "twice", 1100) + Probe(14, "", 2100));

        CubemapCheck.Probe P(int id) => r.Probes.Single(p => p.Id == id);
        Assert.Equal(("on", 0), (P(10).Correction, P(10).Problems.Count));
        Assert.Contains("outside", P(11).Problems.Single());
        Assert.Contains("no parallax_obb", P(12).Problems.Single());
        Assert.Contains("2 parallax volumes", P(13).Problems.Single());
        Assert.Equal("off", P(14).Correction);
        Assert.Single(P(14).Notes);
        Assert.Contains("'alone'", r.MapProblems.Single());
    }

    [Fact]
    public void CameraStaysInTheRoomAndSeesThePlace()
    {
        // a thing in the wall between two rooms' air; the wall is 16 thick and closed at the back by a block
        var solids = VmfBrushSnapshot.Parse(new StringReader(World(Box(2, V(0, -512, -512), V(16, 512, 512)), Box(3, V(16, -512, -512), V(512, 512, 512)))))
            .Brushes.Select(b => ConvexSolid.FromBrush(b)!).ToList();
        var spots = CameraSpots.Find(solids, V(-4, 0, 0), 32, 4);
        Assert.Equal(4, spots.Count);
        Assert.All(spots, s => Assert.True(s.X < 0));
        Assert.Empty(CameraSpots.Find(solids, V(200, 0, 0), 32, 4)); // walled in
        Assert.Equal(4, CameraSpots.Find([], V(0, 0, 0), 32, 4).Count);
    }

    private static Vector3[] Cube(Vector3 a, Vector3 b)
    {
        Vector3 P(int i) => new((i & 1) == 0 ? a.X : b.X, (i & 2) == 0 ? a.Y : b.Y, (i & 4) == 0 ? a.Z : b.Z);
        int[] quads = [0, 1, 3, 2, 4, 5, 7, 6, 0, 1, 5, 4, 2, 3, 7, 6, 0, 2, 6, 4, 1, 3, 7, 5];
        return [.. Enumerable.Range(0, 6).SelectMany(q => new[] { 0, 1, 2, 0, 2, 3 }.Select(k => P(quads[q * 4 + k])))];
    }

    /// <summary>A .phy with one convex piece: header, VPHY block, surface with a single tree node, ledge, triangles, points.</summary>
    private static byte[] Phy(Vector3[] triangles)
    {
        const int header = 16, vphy = 28, surface = 48, node = 28;
        int count = triangles.Length / 3, ledge = surface + node, points = ledge + 16 + count * 16;
        var size = vphy + points + triangles.Length * 16;
        var d = new byte[header + 4 + size];
        void Int(int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(at), v);
        Int(0, header);
        Int(8, 1);
        Int(header, size);
        "VPHY"u8.CopyTo(d.AsSpan(header + 4));
        var s = header + 4 + vphy;
        Int(s + 32, surface); // root of the tree
        "IVPS"u8.CopyTo(d.AsSpan(s + 44));
        Int(s + surface + 4, node); // a leaf: the ledge follows
        Int(s + ledge, points - ledge);
        BinaryPrimitives.WriteInt16LittleEndian(d.AsSpan(s + ledge + 12), (short)count);
        for (var i = 0; i < triangles.Length; i++)
        {
            Int(s + ledge + 16 + i / 3 * 16 + 4 + i % 3 * 4, i);
            var p = triangles[i] * 0.0254f;
            foreach (var (v, k) in new[] { (p.X, 0), (-p.Z, 1), (p.Y, 2) })
                BinaryPrimitives.WriteSingleLittleEndian(d.AsSpan(s + points + i * 16 + k * 4), v);
        }
        return d;
    }
}
