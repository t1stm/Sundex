using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace Sundex.Render3D;

/// <summary>
///     Where the sun's shadow cascades are read (after s&amp;box's ShadowReceivers, MIT): the camera's frustum between
///     its near plane and the farthest depth of each cascade's box, widened by a margin. Matches ShadowReceivers in
///     r3d_shadow_receivers.slang. A cascade among the first <see cref="CulledCascades" /> may leave out casters whose
///     shadow can't reach that space, so it only holds every caster for points inside it.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct ShadowReceivers3D
{
    public Vector4 Plane0, Plane1, Plane2, Plane3;
    public Vector4 Depth;
    public Vector4 Range;
    public Vector4 Light;

    /// <summary>How many cascades, from the first, may leave casters out.</summary>
    public readonly int CulledCascades => (int)Light.W;

    /// <summary>
    ///     The receiver space of a camera: <paramref name="viewProjection" /> without jitter, and the cascades'
    ///     <paramref name="cascades" /> to bound how deep each is read.
    /// </summary>
    public static ShadowReceivers3D For(in Matrix4 viewProjection, Vector3 position, Vector3 forward, float near,
        ReadOnlySpan<Matrix4> cascades, Vector3 lightDirection, int culledCascades, float margin)
    {
        // Row vectors: clip = p * M, so clip.x is p against column 0, and so on.
        var c0 = viewProjection.Column0;
        var c1 = viewProjection.Column1;
        var c3 = viewProjection.Column3;
        forward = Vector3.Normalize(forward);
        var r = new ShadowReceivers3D
        {
            Plane0 = SidePlane(c3 + c0, margin),
            Plane1 = SidePlane(c3 - c0, margin),
            Plane2 = SidePlane(c3 + c1, margin),
            Plane3 = SidePlane(c3 - c1, margin),
            Depth = new Vector4(forward, -Vector3.Dot(forward, position)),
            Light = new Vector4(Vector3.Normalize(lightDirection), Math.Clamp(culledCascades, 0, 3))
        };

        // The deepest corner of each cascade's box (clip x, y in -1..1, reversed-Z depth in 0..1).
        Span<float> far = stackalloc float[3];
        for (var c = 0; c < 3; c++)
        {
            var toWorld = cascades[c].Inverted();
            var deepest = float.MinValue;
            for (var i = 0; i < 8; i++)
            {
                var corner = new Vector4((i & 1) == 0 ? -1f : 1f, (i & 2) == 0 ? -1f : 1f, (i & 4) == 0 ? 0f : 1f, 1f) * toWorld;
                var world = corner.Xyz / corner.W;
                deepest = MathF.Max(deepest, Vector3.Dot(forward, world - position));
            }
            far[c] = deepest + margin;
        }
        r.Range = new Vector4(near - margin, far[0], far[1], far[2]);
        return r;
    }

    private static Vector4 SidePlane(Vector4 plane, float margin)
    {
        var length = plane.Xyz.Length;
        return new Vector4(plane.Xyz / length, plane.W / length + margin);
    }
}
