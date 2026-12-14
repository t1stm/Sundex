using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Editor.Picking;

/// <summary>A bounding volume hierarchy over a mesh's triangles, for exact ray picking. Immutable once built.</summary>
public sealed class MeshBvh
{
    private const int LeafTriangles = 4;
    private const int MaxDepth = 64;

    private struct Node
    {
        public Vector3 Min, Max;

        // A leaf holds Count triangles from Start in _order; an inner node has Count 0 and children Start, Start + 1.
        public int Start, Count;
    }

    private readonly Vector3[] _vertices;
    private readonly int[] _indices;
    private readonly int[] _order;
    private readonly List<Node> _nodes = [];

    /// <param name="vertices">Vertex positions.</param>
    /// <param name="indices">Three vertex indices per triangle.</param>
    public MeshBvh(Vector3[] vertices, int[] indices)
    {
        if (indices.Length % 3 != 0) throw new ArgumentException("Indices must come in threes.", nameof(indices));
        _vertices = vertices;
        _indices = indices;
        _order = new int[indices.Length / 3];
        for (var i = 0; i < _order.Length; i++) _order[i] = i;
        var centroids = new Vector3[_order.Length];
        for (var t = 0; t < centroids.Length; t++)
        {
            var (a, b, c) = Triangle(t);
            centroids[t] = (a + b + c) / 3f;
        }
        if (_order.Length == 0) return;
        _nodes.Add(default);
        Build(0, 0, _order.Length, centroids, 0);
    }

    /// <summary>A BVH over the finest level of detail of <paramref name="mesh" />, every submesh's triangles.</summary>
    public static MeshBvh FromCookedMesh(CookedMesh mesh)
    {
        var vertices = new Vector3[mesh.VertexCount];
        for (var i = 0; i < vertices.Length; i++) vertices[i] = mesh.DequantizePosition(i);
        var (first, count) = mesh.Lods.Length > 0
            ? ((int)mesh.Lods[0].SubmeshOffset, (int)mesh.Lods[0].SubmeshCount)
            : (0, mesh.Submeshes.Length);
        var total = 0;
        for (var s = first; s < first + count; s++) total += (int)mesh.Submeshes[s].IndexCount;
        var indices = new int[total - total % 3];
        var at = 0;
        for (var s = first; s < first + count && at < indices.Length; s++)
        {
            var submesh = mesh.Submeshes[s];
            for (var i = 0; i < submesh.IndexCount && at < indices.Length; i++)
                indices[at++] = (int)mesh.Indices[submesh.IndexOffset + i];
        }
        return new MeshBvh(vertices, indices);
    }

    public int TriangleCount => _order.Length;
    public ReadOnlySpan<Vector3> Vertices => _vertices;

    public (Vector3 A, Vector3 B, Vector3 C) Triangle(int triangle) =>
        (_vertices[_indices[triangle * 3]], _vertices[_indices[triangle * 3 + 1]], _vertices[_indices[triangle * 3 + 2]]);

    /// <summary>
    ///     The nearest triangle, from either side, that the ray <paramref name="origin" /> + t <paramref name="direction" />
    ///     meets with 0 &lt;= t &lt;= <paramref name="maxT" />. <paramref name="direction" /> needn't be unit length; t
    ///     is in its units.
    /// </summary>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxT, out float t, out int triangle)
    {
        t = maxT;
        triangle = -1;
        if (_nodes.Count == 0) return false;
        var inverse = new Vector3(1f / direction.X, 1f / direction.Y, 1f / direction.Z);
        Span<int> stack = stackalloc int[MaxDepth + 1];
        var top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            var node = _nodes[stack[--top]];
            if (!HitsBox(origin, inverse, node.Min, node.Max, t)) continue;
            if (node.Count == 0)
            {
                stack[top++] = node.Start;
                stack[top++] = node.Start + 1;
                continue;
            }
            for (var i = node.Start; i < node.Start + node.Count; i++)
            {
                var (a, b, c) = Triangle(_order[i]);
                if (IntersectTriangle(origin, direction, a, b, c, out var hit) && hit <= t)
                {
                    t = hit;
                    triangle = _order[i];
                }
            }
        }
        return triangle >= 0;
    }

    /// <summary>Möller–Trumbore, both sides. <paramref name="t" /> is in units of <paramref name="direction" />.</summary>
    public static bool IntersectTriangle(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, Vector3 c, out float t)
    {
        t = 0f;
        var e1 = b - a;
        var e2 = c - a;
        var p = Vector3.Cross(direction, e2);
        var det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-12f) return false;
        var inv = 1f / det;
        var s = origin - a;
        var u = Vector3.Dot(s, p) * inv;
        if (u < 0f || u > 1f) return false;
        var q = Vector3.Cross(s, e1);
        var v = Vector3.Dot(direction, q) * inv;
        if (v < 0f || u + v > 1f) return false;
        t = Vector3.Dot(e2, q) * inv;
        return t >= 0f;
    }

    /// <summary>Slab test of the ray against a box, up to <paramref name="maxT" />.</summary>
    public static bool HitsBox(Vector3 origin, Vector3 inverseDirection, Vector3 min, Vector3 max, float maxT)
    {
        var t1 = (min - origin) * inverseDirection;
        var t2 = (max - origin) * inverseDirection;
        var near = MathF.Max(MathF.Max(MathF.Min(t1.X, t2.X), MathF.Min(t1.Y, t2.Y)), MathF.Min(t1.Z, t2.Z));
        var far = MathF.Min(MathF.Min(MathF.Max(t1.X, t2.X), MathF.Max(t1.Y, t2.Y)), MathF.Max(t1.Z, t2.Z));
        // NaN from a zero direction against a slab face compares false, which keeps the box.
        return !(near > far) && !(far < 0f) && !(near > maxT);
    }

    // Fills the reserved slot nodeIndex: a median split on the longest axis of the centroids' bounds.
    private void Build(int nodeIndex, int start, int count, Vector3[] centroids, int depth)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var cMin = min;
        var cMax = max;
        for (var i = start; i < start + count; i++)
        {
            var (a, b, c) = Triangle(_order[i]);
            min = Vector3.ComponentMin(min, Vector3.ComponentMin(a, Vector3.ComponentMin(b, c)));
            max = Vector3.ComponentMax(max, Vector3.ComponentMax(a, Vector3.ComponentMax(b, c)));
            cMin = Vector3.ComponentMin(cMin, centroids[_order[i]]);
            cMax = Vector3.ComponentMax(cMax, centroids[_order[i]]);
        }

        if (count <= LeafTriangles || depth >= MaxDepth - 1)
        {
            _nodes[nodeIndex] = new Node { Min = min, Max = max, Start = start, Count = count };
            return;
        }

        var extent = cMax - cMin;
        var axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
        Array.Sort(_order, start, count, Comparer<int>.Create((x, y) => centroids[x][axis].CompareTo(centroids[y][axis])));
        var half = count / 2;
        // Children sit next to each other, so an inner node names only the first.
        var left = _nodes.Count;
        _nodes.Add(default);
        _nodes.Add(default);
        _nodes[nodeIndex] = new Node { Min = min, Max = max, Start = left, Count = 0 };
        Build(left, start, half, centroids, depth + 1);
        Build(left + 1, start + half, count - half, centroids, depth + 1);
    }
}
