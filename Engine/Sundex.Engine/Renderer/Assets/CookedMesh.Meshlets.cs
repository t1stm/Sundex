using OpenTK.Mathematics;

namespace Sundex.Engine.Renderer.Assets;

public sealed partial class CookedMesh
{
    /// <summary>Splits every submesh into meshlets, replacing the mesh's meshlet data.</summary>
    public void BuildMeshlets()
    {
        var positions = new Vector3[VertexCount];
        for (var i = 0; i < positions.Length; i++) positions[i] = DequantizePosition(i);

        var meshlets = new List<MeshletDescriptor>();
        var vertices = new List<uint>();
        var triangles = new List<byte>();
        for (var s = 0; s < Submeshes.Length; s++)
        {
            ref var submesh = ref Submeshes[s];
            submesh.MeshletOffset = (uint)meshlets.Count;
            BuildMeshlets(positions, Indices.AsSpan((int)submesh.IndexOffset, (int)submesh.IndexCount),
                meshlets, vertices, triangles);
            submesh.MeshletCount = (uint)meshlets.Count - submesh.MeshletOffset;
        }

        Meshlets = [.. meshlets];
        MeshletVertices = [.. vertices];
        MeshletTriangles = [.. triangles];
    }

    /// <summary>
    ///     Greedily packs triangles in index order into meshlets of up to <see cref="MaxMeshletVertices" /> vertices
    ///     and <see cref="MaxMeshletTriangles" /> triangles, with a bounding sphere and a normal cone from the
    ///     triangles' face normals. A cutoff of 1 disables cone culling.
    /// </summary>
    public static void BuildMeshlets(
        ReadOnlySpan<Vector3> positions,
        ReadOnlySpan<uint> indices,
        List<MeshletDescriptor> meshlets,
        List<uint> meshletVertices,
        List<byte> meshletTriangles)
    {
        var localMap = new Dictionary<uint, byte>(MaxMeshletVertices);
        var vertices = new List<uint>(MaxMeshletVertices);
        var triangles = new List<byte>(MaxMeshletTriangles * 3);
        var faceNormals = new List<Vector3>(MaxMeshletTriangles);

        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            var i0 = indices[t];
            var i1 = indices[t + 1];
            var i2 = indices[t + 2];
            var needed = (localMap.ContainsKey(i0) ? 0 : 1) +
                         (localMap.ContainsKey(i1) || i1 == i0 ? 0 : 1) +
                         (localMap.ContainsKey(i2) || i2 == i0 || i2 == i1 ? 0 : 1);
            if (vertices.Count + needed > MaxMeshletVertices || faceNormals.Count + 1 > MaxMeshletTriangles)
            {
                Flush(positions, vertices, triangles, faceNormals, meshlets, meshletVertices, meshletTriangles);
                localMap.Clear();
            }

            triangles.Add(Local(i0));
            triangles.Add(Local(i1));
            triangles.Add(Local(i2));
            var n = Vector3.Cross(positions[(int)i1] - positions[(int)i0], positions[(int)i2] - positions[(int)i0]);
            faceNormals.Add(n.LengthSquared > 1e-20f ? Vector3.Normalize(n) : Vector3.Zero);
        }
        Flush(positions, vertices, triangles, faceNormals, meshlets, meshletVertices, meshletTriangles);
        return;

        byte Local(uint vertex)
        {
            if (localMap.TryGetValue(vertex, out var local)) return local;
            local = (byte)vertices.Count;
            localMap[vertex] = local;
            vertices.Add(vertex);
            return local;
        }
    }

    private static void Flush(
        ReadOnlySpan<Vector3> positions,
        List<uint> vertices,
        List<byte> triangles,
        List<Vector3> faceNormals,
        List<MeshletDescriptor> meshlets,
        List<uint> meshletVertices,
        List<byte> meshletTriangles)
    {
        if (faceNormals.Count == 0) return;

        var center = Vector3.Zero;
        foreach (var v in vertices) center += positions[(int)v];
        center /= vertices.Count;
        var radius2 = 0f;
        foreach (var v in vertices) radius2 = MathF.Max(radius2, (positions[(int)v] - center).LengthSquared);

        var axis = Vector3.Zero;
        foreach (var n in faceNormals) axis += n;
        var cutoff = 1f;
        if (axis.LengthSquared > 1e-8f)
        {
            axis = Vector3.Normalize(axis);
            var minDot = 1f;
            foreach (var n in faceNormals) minDot = MathF.Min(minDot, Vector3.Dot(n, axis));
            // The test is dot(view, axis) >= cutoff, so a cone wider than 90 degrees never culls.
            if (minDot > 0f) cutoff = MathF.Sqrt(1f - minDot * minDot);
        }
        else
        {
            axis = Vector3.UnitY;
        }

        meshlets.Add(new MeshletDescriptor
        {
            VertexOffset = (uint)meshletVertices.Count,
            VertexCount = (uint)vertices.Count,
            TriangleOffset = (uint)meshletTriangles.Count,
            TriangleCount = (uint)faceNormals.Count,
            BoundsCenter = center,
            BoundsRadius = MathF.Sqrt(radius2),
            ConeApex = center,
            ConeAxis = axis,
            ConeCutoff = cutoff
        });
        meshletVertices.AddRange(vertices);
        meshletTriangles.AddRange(triangles);
        vertices.Clear();
        triangles.Clear();
        faceNormals.Clear();
    }
}
