using System.Buffers.Binary;
using System.Numerics;

namespace HammerMcp.Core.Maps;

/// <summary>
/// Collision model of a Source 1 prop (.phy): the convex pieces the game collides with, in model space and Hammer units.
/// Format as documented for the Source SDK's phyfile header and the IVP compact surface.
/// </summary>
public static class PhyModel
{
    private const float UnitsPerMetre = 1 / 0.0254f;

    /// <summary>
    /// Convex pieces as triangle lists; null when the file is not a readable collision model or has several solids
    /// (ragdolls and jointed props keep them in bone space, which the map does not tell).
    /// </summary>
    public static IReadOnlyList<Vector3[]>? Read(ReadOnlySpan<byte> file)
    {
        if (file.Length < 20 || Int(file, 0) < 16 || Int(file, 8) != 1)
            return null;
        try
        {
            var at = Int(file, 0);
            var solid = file.Slice(at + 4, Int(file, at));
            if (!solid[..4].SequenceEqual("VPHY"u8) || BinaryPrimitives.ReadInt16LittleEndian(solid[6..]) != 0)
                return null;
            var surface = solid[28..]; // after the VPHY header
            if (!surface.Slice(44, 4).SequenceEqual("IVPS"u8))
                return null;
            var pieces = new List<Vector3[]>();
            var nodes = new Stack<int>([Int(surface, 32)]);
            for (var visited = 0; nodes.Count > 0; visited++)
            {
                if (visited > 100_000)
                    return null;
                var node = nodes.Pop();
                var right = Int(surface, node);
                if (right != 0)
                {
                    nodes.Push(node + right);
                    nodes.Push(node + 28);
                    continue;
                }
                pieces.Add(Ledge(surface, node + Int(surface, node + 4)));
            }
            return pieces;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null; // truncated or damaged
        }
    }

    /// <summary>
    /// The same in the model's own axes. $staticprop models have it there already; for the others the solid is a quarter turn
    /// about Z away from the mesh (measured on shipped models, the boxes then match exactly).
    /// </summary>
    public static IReadOnlyList<Vector3[]>? Read(ReadOnlySpan<byte> file, ReadOnlySpan<byte> mdl)
    {
        const int staticProp = 16;
        if (Read(file) is not { } pieces || mdl.Length < 156)
            return null;
        return (Int(mdl, 152) & staticProp) != 0 ? pieces
            : pieces.Select(piece => Array.ConvertAll(piece, p => new Vector3(p.Y, -p.X, p.Z))).ToList();
    }

    private static Vector3[] Ledge(ReadOnlySpan<byte> surface, int at)
    {
        var points = at + Int(surface, at);
        int triangles = BinaryPrimitives.ReadInt16LittleEndian(surface[(at + 12)..]);
        var result = new Vector3[Math.Max(0, triangles) * 3];
        for (var i = 0; i < result.Length; i++)
        {
            // 16 bytes a triangle: a header, then three edges whose low 16 bits are the start point
            var point = points + 16 * BinaryPrimitives.ReadUInt16LittleEndian(surface[(at + 16 + i / 3 * 16 + 4 + i % 3 * 4)..]);
            float x = Float(surface, point), y = Float(surface, point + 4), z = Float(surface, point + 8);
            result[i] = new Vector3(x, z, -y) * UnitsPerMetre;
        }
        return result;
    }

    private static int Int(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadInt32LittleEndian(data[at..]);
    private static float Float(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadSingleLittleEndian(data[at..]);
}
