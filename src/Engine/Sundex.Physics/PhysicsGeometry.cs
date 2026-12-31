using OpenTK.Mathematics;

namespace Sundex.Physics;

/// <summary>A convex hull for <see cref="PhysicsWorld.AddHull" />. A world copies it, so it may be disposed after use.</summary>
public sealed unsafe class PhysicsHull : IDisposable
{
    private PhysicsHull(nint handle) => Handle = handle;

    internal nint Handle { get; private set; }

    // Box3D takes 256 half edges, which a hull of so many corners can't go over.
    private const int MostCorners = 44;

    /// <summary>
    ///     The hull of <paramref name="points" />, or null when they're too few, flat, or too thin to make one. A hull with
    ///     more edges than Box3D takes gets a simpler one from its farthest points.
    /// </summary>
    public static PhysicsHull? Create(ReadOnlySpan<Vector3> points) =>
        CreateExact(points) ?? (points.Length > MostCorners ? CreateExact(Farthest(points, MostCorners)) : null);

    // Each is the one farthest from those before it, so they're spread over the whole shape.
    private static Vector3[] Farthest(ReadOnlySpan<Vector3> points, int count)
    {
        var center = Vector3.Zero;
        foreach (var point in points) center += point / points.Length;
        var picked = new Vector3[count];
        var distances = new float[points.Length];
        Array.Fill(distances, float.PositiveInfinity);
        var next = 0;
        for (var i = 1; i < points.Length; i++)
            if ((points[i] - center).LengthSquared > (points[next] - center).LengthSquared) next = i;
        for (var n = 0; n < count; n++)
        {
            var last = picked[n] = points[next];
            for (var i = 0; i < points.Length; i++)
            {
                distances[i] = MathF.Min(distances[i], (points[i] - last).LengthSquared);
                if (distances[i] > distances[next]) next = i;
            }
        }
        return picked;
    }

    private static PhysicsHull? CreateExact(ReadOnlySpan<Vector3> points)
    {
        fixed (Vector3* p = points)
        {
            var handle = Native.HullCreate(p, points.Length);
            return handle == 0 ? null : new PhysicsHull(handle);
        }
    }

    public void Dispose()
    {
        if (Handle == 0) return;
        Native.HullDestroy(Handle);
        Handle = 0;
    }
}

/// <summary>
///     A triangle mesh for <see cref="PhysicsWorld.AddMesh" />, with counter-clockwise front faces. Meshes collide only
///     on static bodies. Shapes refer to it, so destroy them before disposing it.
/// </summary>
public sealed unsafe class PhysicsMesh : IDisposable
{
    private PhysicsMesh(nint handle, int triangleCount)
    {
        Handle = handle;
        TriangleCount = triangleCount;
    }

    internal nint Handle { get; private set; }
    public int TriangleCount { get; }

    /// <summary>A mesh of the triangles in <paramref name="indices" />, three per triangle, or null when it has none.</summary>
    public static PhysicsMesh? Create(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices)
    {
        if (vertices.Length < 3 || indices.Length < 3) return null;
        fixed (Vector3* v = vertices)
        fixed (int* i = indices)
        {
            var handle = Native.MeshCreate(v, vertices.Length, i, indices.Length / 3);
            return handle == 0 ? null : new PhysicsMesh(handle, indices.Length / 3);
        }
    }

    public void Dispose()
    {
        if (Handle == 0) return;
        Native.MeshDestroy(Handle);
        Handle = 0;
    }
}

/// <summary>
///     A grid of heights for <see cref="PhysicsWorld.AddHeightField" />, on static bodies only. Point (x, z) of the grid
///     sits at (x * scale.X, height * scale.Y, z * scale.Z) from its body. Each cell splits into two triangles along the
///     diagonal from (x + 1, z) to (x, z + 1). Shapes refer to it, so destroy them before disposing it.
/// </summary>
public sealed unsafe class PhysicsHeightField : IDisposable
{
    private PhysicsHeightField(nint handle) => Handle = handle;

    internal nint Handle { get; private set; }

    /// <summary>
    ///     A height field of <paramref name="countX" /> by <paramref name="countZ" /> points, row by row along x. Heights
    ///     are stored in 16 bits over <paramref name="minHeight" /> to <paramref name="maxHeight" />, rounded down, and
    ///     clamped to that range. Fields that meet should share the range so their edges line up.
    /// </summary>
    public static PhysicsHeightField Create(ReadOnlySpan<float> heights, int countX, int countZ, Vector3 scale,
        float minHeight, float maxHeight)
    {
        if (countX < 2 || countZ < 2 || heights.Length < countX * countZ)
            throw new ArgumentException($"A height field needs at least 2×2 points and {countX * countZ} heights.");
        fixed (float* h = heights)
        {
            var handle = Native.HeightFieldCreate(h, countX, countZ, scale, minHeight, maxHeight);
            if (handle == 0) throw new InvalidOperationException("Box3D rejected the height field.");
            return new PhysicsHeightField(handle);
        }
    }

    public void Dispose()
    {
        if (Handle == 0) return;
        Native.HeightFieldDestroy(Handle);
        Handle = 0;
    }
}
