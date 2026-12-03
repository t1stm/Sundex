using OpenTK.Mathematics;

namespace Sundex.Engine.Renderer.Assets;

public sealed partial class CookedMesh
{
    public static (CookedSnorm16x4[] Quantized, Vector3 Scale, Vector3 Offset) QuantizePositions(
        ReadOnlySpan<Vector3> positions, out Vector3 boundsMin, out Vector3 boundsMax)
    {
        if (positions.Length == 0)
        {
            boundsMin = Vector3.Zero;
            boundsMax = Vector3.Zero;
            return ([], Vector3.One, Vector3.Zero);
        }

        boundsMin = new Vector3(float.MaxValue);
        boundsMax = new Vector3(float.MinValue);
        foreach (var position in positions)
        {
            boundsMin = Vector3.ComponentMin(boundsMin, position);
            boundsMax = Vector3.ComponentMax(boundsMax, position);
        }

        var center = (boundsMin + boundsMax) * 0.5f;
        var halfExtent = (boundsMax - boundsMin) * 0.5f;
        var scale = new Vector3(
            Math.Max(halfExtent.X, 1e-6f),
            Math.Max(halfExtent.Y, 1e-6f),
            Math.Max(halfExtent.Z, 1e-6f));

        var result = new CookedSnorm16x4[positions.Length];
        for (var i = 0; i < positions.Length; i++)
        {
            var n = (positions[i] - center) / scale;
            result[i] = new CookedSnorm16x4
            {
                X = (short)Math.Clamp((int)MathF.Round(n.X * 32767f), -32767, 32767),
                Y = (short)Math.Clamp((int)MathF.Round(n.Y * 32767f), -32767, 32767),
                Z = (short)Math.Clamp((int)MathF.Round(n.Z * 32767f), -32767, 32767),
                W = 32767
            };
        }
        return (result, scale, center);
    }

    public static CookedOctahedral16x2 EncodeOctahedral(Vector3 v)
    {
        var len = v.Length;
        if (len > 1e-8f) v /= len;
        else v = Vector3.UnitZ;

        var sum = MathF.Abs(v.X) + MathF.Abs(v.Y) + MathF.Abs(v.Z);
        var ox = v.X / sum;
        var oy = v.Y / sum;
        if (v.Z < 0f) FoldOctahedral(ref ox, ref oy);
        return new CookedOctahedral16x2
        {
            X = (short)Math.Clamp((int)MathF.Round(ox * 32767f), -32767, 32767),
            Y = (short)Math.Clamp((int)MathF.Round(oy * 32767f), -32767, 32767)
        };
    }

    public static Vector3 DecodeOctahedral(CookedOctahedral16x2 oct)
    {
        var ox = oct.X / 32767f;
        var oy = oct.Y / 32767f;
        var z = 1f - MathF.Abs(ox) - MathF.Abs(oy);
        if (z < 0f) FoldOctahedral(ref ox, ref oy);
        return Vector3.Normalize(new Vector3(ox, oy, z));
    }

    // Reflects a point of the lower hemisphere across the octahedron's diagonals.
    private static void FoldOctahedral(ref float ox, ref float oy)
    {
        var nx = (1f - MathF.Abs(oy)) * (ox >= 0f ? 1f : -1f);
        var ny = (1f - MathF.Abs(ox)) * (oy >= 0f ? 1f : -1f);
        ox = nx;
        oy = ny;
    }
}
