using System.Buffers.Binary;
using System.Numerics;

namespace HammerMcp.Core.Maps;

/// <summary>
/// Where the bones of a Source 1 model stand in the first frame of its first sequence: that is how the game and Hammer draw a prop.
/// The stored vertices are in the reference pose, which for models without $staticprop is often turned a quarter about Z.
/// </summary>
internal static class StudioPose
{
    private const int BoneSize = 216;

    /// <summary>One matrix per bone, reference pose to drawn pose; null for $staticprop models, whose vertices are used as they are.</summary>
    public static Matrix4x4[]? Read(ReadOnlySpan<byte> mdl)
    {
        const int staticProp = 16;
        if (mdl.Length < 240 || (Int(mdl, 152) & staticProp) != 0)
            return null;
        try
        {
            int count = Int(mdl, 156), bones = Int(mdl, 160);
            if (count is <= 0 or > 256)
                throw new InvalidDataException("Malformed bone table.");
            var local = new (Vector3 Pos, Quaternion Rot)[count];
            for (var i = 0; i < count; i++)
            {
                var b = bones + i * BoneSize;
                local[i] = (Vector(mdl, b + 32), new(Float(mdl, b + 44), Float(mdl, b + 48), Float(mdl, b + 52), Float(mdl, b + 56)));
            }
            FirstFrame(mdl, bones, local);
            var world = new Matrix4x4[count];
            var skin = new Matrix4x4[count];
            for (var i = 0; i < count; i++)
            {
                var b = bones + i * BoneSize;
                var parent = Int(mdl, b + 4);
                world[i] = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(local[i].Rot)) * Matrix4x4.CreateTranslation(local[i].Pos);
                if (parent >= i)
                    throw new InvalidDataException("Malformed bone table.");
                if (parent >= 0)
                    world[i] *= world[parent];
                skin[i] = PoseToBone(mdl, b + 96) * world[i];
            }
            return skin;
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Malformed bone table.");
        }
    }

    /// <summary>Bones the animation does not list keep the place given in the bone table.</summary>
    private static void FirstFrame(ReadOnlySpan<byte> mdl, int bones, (Vector3 Pos, Quaternion Rot)[] local)
    {
        const int rawPos = 1, rawRot = 2, animPos = 4, animRot = 8, delta = 16, rawRot2 = 32;
        if (Int(mdl, 180) <= 0 || Int(mdl, 188) <= 0)
            return; // sequences come from another file ($includemodel)
        var sequence = Int(mdl, 192);
        int index = Short(mdl, sequence + Int(mdl, sequence + 60));
        if (index < 0 || index >= Int(mdl, 180))
            return;
        var desc = Int(mdl, 184) + index * 100;
        int block = Int(mdl, desc + 52), at = Int(mdl, desc + 56);
        if (Int(mdl, desc + 84) != 0) // long animations are cut into sections
        {
            var section = desc + Int(mdl, desc + 80);
            (block, at) = (Int(mdl, section), Int(mdl, section + 4));
        }
        if (block != 0 || at == 0)
            return; // kept in an .ani file
        at += desc;
        for (var n = 0; n < local.Length; n++)
        {
            int bone = mdl[at], flags = mdl[at + 1], next = Short(mdl, at + 2);
            if (bone >= local.Length || (flags & delta) != 0)
                return;
            var b = bones + bone * BoneSize;
            var data = at + 4;
            var (pos, rot) = local[bone];
            if ((flags & rawRot) != 0)
            {
                rot = Quaternion48(mdl, data);
                data += 6;
            }
            else if ((flags & rawRot2) != 0)
            {
                rot = Quaternion64(mdl, data);
                data += 8;
            }
            else if ((flags & animRot) != 0)
            {
                var angles = Values(mdl, data) * Vector(mdl, b + 84) + Vector(mdl, b + 60);
                rot = Quaternion.CreateFromRotationMatrix(Matrix4x4.CreateRotationX(angles.X) * Matrix4x4.CreateRotationY(angles.Y) * Matrix4x4.CreateRotationZ(angles.Z));
                data += 6;
            }
            if ((flags & rawPos) != 0)
                pos = new(Half(mdl, data), Half(mdl, data + 2), Half(mdl, data + 4));
            else if ((flags & animPos) != 0)
                pos = Values(mdl, data) * Vector(mdl, b + 72) + Vector(mdl, b + 32);
            local[bone] = (pos, rot);
            if (next == 0)
                return;
            at += next;
        }
    }

    /// <summary>First value of three run-length coded curves; a curve without data stays at zero.</summary>
    private static Vector3 Values(ReadOnlySpan<byte> mdl, int at)
    {
        Span<float> v = stackalloc float[3];
        for (var i = 0; i < 3; i++)
            if (Short(mdl, at + 2 * i) is var offset and > 0)
                v[i] = Short(mdl, at + offset + 2);
        return new(v[0], v[1], v[2]);
    }

    private static Quaternion Quaternion48(ReadOnlySpan<byte> mdl, int at)
    {
        int x = UShort(mdl, at), y = UShort(mdl, at + 2), z = UShort(mdl, at + 4);
        return Unit((x - 32768) / 32768f, (y - 32768) / 32768f, ((z & 0x7FFF) - 16384) / 16384f, (z & 0x8000) != 0);
    }

    private static Quaternion Quaternion64(ReadOnlySpan<byte> mdl, int at)
    {
        var bits = BinaryPrimitives.ReadUInt64LittleEndian(mdl[at..]);
        float Part(int shift) => ((int)(bits >> shift & 0x1FFFFF) - 1048576) / 1048576.5f;
        return Unit(Part(0), Part(21), Part(42), bits >> 63 != 0);
    }

    private static Quaternion Unit(float x, float y, float z, bool negative)
    {
        var w = MathF.Sqrt(MathF.Max(0, 1 - x * x - y * y - z * z));
        return new(x, y, z, negative ? -w : w);
    }

    /// <summary>A row-major 3x4 matrix as the row-vector matrix System.Numerics uses.</summary>
    private static Matrix4x4 PoseToBone(ReadOnlySpan<byte> mdl, int at) => new(
        Float(mdl, at), Float(mdl, at + 16), Float(mdl, at + 32), 0, Float(mdl, at + 4), Float(mdl, at + 20), Float(mdl, at + 36), 0,
        Float(mdl, at + 8), Float(mdl, at + 24), Float(mdl, at + 40), 0, Float(mdl, at + 12), Float(mdl, at + 28), Float(mdl, at + 44), 1);

    private static int Int(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadInt32LittleEndian(d[at..]);
    private static int Short(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadInt16LittleEndian(d[at..]);
    private static int UShort(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadUInt16LittleEndian(d[at..]);
    private static float Half(ReadOnlySpan<byte> d, int at) => (float)BinaryPrimitives.ReadHalfLittleEndian(d[at..]);
    private static float Float(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadSingleLittleEndian(d[at..]);
    private static Vector3 Vector(ReadOnlySpan<byte> d, int at) => new(Float(d, at), Float(d, at + 4), Float(d, at + 8));
}
