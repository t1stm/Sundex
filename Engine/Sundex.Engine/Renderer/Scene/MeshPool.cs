using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Renderer.Scene;

public readonly record struct MeshHandle(
    int Id,
    uint FirstVertex,
    uint VertexCount,
    uint FirstIndex,
    uint IndexCount,
    uint FirstMeshlet,
    uint MeshletCount,
    Vector3 BoundsCenter,
    float BoundsRadius,
    MeshPositionMode PositionMode,
    Vector3 DequantScale,
    Vector3 DequantOffset);

/// <summary>One vertex's shading attributes in the pool's attribute stream.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct MeshAttributes
{
    public CookedOctahedral16x2 Normal;
    public CookedOctahedral16x2 Tangent;
    public CookedHalf2 Uv;
    public float TangentSign;
}

/// <summary>Where a <see cref="MeshPool" /> ended when <see cref="MeshPool.Mark" /> was called.</summary>
public readonly record struct MeshPoolMark(
    int MeshCount,
    uint Vertices,
    uint Indices,
    uint Meshlets,
    uint MeshletVertices,
    uint MeshletTriangleBytes,
    int PositionBytes,
    int AttributeBytes,
    int IndexBytes,
    int MeshletBytes,
    int MeshletVertexBytes,
    int MeshletTriangleStreamBytes);

/// <summary>
///     Every mesh's data in a few large buffers, addressed by offset: positions (<c>Float</c> × 3), shading
///     attributes (<see cref="MeshAttributes" />, AoS), mesh-local indices, meshlets, and the meshlets' vertex
///     and triangle lists. Meshlet vertex entries hold pool vertex indices.
/// </summary>
public sealed class MeshPool(
    int initialVertexBytes = 1024 * 1024,
    int initialIndexBytes = 1024 * 1024,
    int initialMeshletBytes = 256 * 1024) : IDisposable
{
    private const BufferUsage PoolUsage =
        BufferUsage.Storage | BufferUsage.Vertex | BufferUsage.Index | BufferUsage.AccelerationStructureBuildInput;

    private readonly List<MeshHandle> _meshes = [];
    private readonly PoolStream _positions = new(initialVertexBytes);
    private readonly PoolStream _attributes = new(initialVertexBytes);
    private readonly PoolStream _indices = new(initialIndexBytes);
    private readonly PoolStream _meshlets = new(initialMeshletBytes);
    private readonly PoolStream _meshletVertices = new(initialMeshletBytes);
    private readonly PoolStream _meshletTriangles = new(initialMeshletBytes);
    private uint _totalVertices;
    private uint _totalIndices;
    private uint _totalMeshlets;
    private uint _totalMeshletVertices;
    private uint _totalMeshletTriangleBytes;

    public GpuOnlyBuffer PositionBuffer => _positions.Buffer;
    public GpuOnlyBuffer AttributeBuffer => _attributes.Buffer;
    public GpuOnlyBuffer IndexBuffer => _indices.Buffer;
    public GpuOnlyBuffer MeshletBuffer => _meshlets.Buffer;
    public GpuOnlyBuffer MeshletVertexBuffer => _meshletVertices.Buffer;
    public GpuOnlyBuffer MeshletTriangleBuffer => _meshletTriangles.Buffer;

    public IReadOnlyList<MeshHandle> Meshes => _meshes;

    /// <summary>Changes on every <see cref="Rewind" />, after which a mesh ID can name a different mesh.</summary>
    public int Generation { get; private set; }

    /// <summary>Where the pool ends now, to <see cref="Rewind" /> to later.</summary>
    public MeshPoolMark Mark() => new(_meshes.Count, _totalVertices, _totalIndices, _totalMeshlets,
        _totalMeshletVertices, _totalMeshletTriangleBytes, _positions.Length, _attributes.Length, _indices.Length,
        _meshlets.Length, _meshletVertices.Length, _meshletTriangles.Length);

    /// <summary>
    ///     Drops every mesh added after <paramref name="mark" />, so their space is used again. Their handles stop being
    ///     valid, and their IDs go to the next meshes added.
    /// </summary>
    public void Rewind(in MeshPoolMark mark)
    {
        if (mark.MeshCount > _meshes.Count)
            throw new ArgumentOutOfRangeException(nameof(mark), "The mark is past the end of the pool.");
        if (mark.MeshCount == _meshes.Count) return;

        _meshes.RemoveRange(mark.MeshCount, _meshes.Count - mark.MeshCount);
        _positions.Rewind(mark.PositionBytes);
        _attributes.Rewind(mark.AttributeBytes);
        _indices.Rewind(mark.IndexBytes);
        _meshlets.Rewind(mark.MeshletBytes);
        _meshletVertices.Rewind(mark.MeshletVertexBytes);
        _meshletTriangles.Rewind(mark.MeshletTriangleStreamBytes);
        _totalVertices = mark.Vertices;
        _totalIndices = mark.Indices;
        _totalMeshlets = mark.Meshlets;
        _totalMeshletVertices = mark.MeshletVertices;
        _totalMeshletTriangleBytes = mark.MeshletTriangleBytes;
        Generation++;
    }

    /// <summary>Adds a mesh and returns one handle that draws all of it.</summary>
    public MeshHandle Add(CookedMesh mesh)
    {
        var (firstVertex, firstIndex, firstMeshlet) = Append(mesh);
        return Register(mesh, firstVertex, firstIndex, (uint)mesh.Indices.Length, firstMeshlet,
            (uint)mesh.Meshlets.Length, mesh.BoundsCenter, mesh.BoundsRadius);
    }

    /// <summary>Adds a mesh and returns a handle per LOD0 submesh, with the submesh's material index.</summary>
    public (MeshHandle Mesh, int Material)[] AddSubmeshes(CookedMesh mesh)
    {
        var (firstVertex, firstIndex, firstMeshlet) = Append(mesh);
        return RegisterLodRange(mesh, firstVertex, firstIndex, firstMeshlet, 0);
    }

    /// <summary>
    ///     Adds a mesh once and returns LOD0 submeshes plus handles for any additional LOD levels in
    ///     <see cref="CookedMesh.Lods" />, all sharing the same uploaded vertex/index/meshlet buffers.
    /// </summary>
    public ((MeshHandle Mesh, int Material)[] Lod0, (MeshHandle[] Submeshes, float ScreenError)[] ExtraLods)
        AddSubmeshesWithLods(CookedMesh mesh)
    {
        var (firstVertex, firstIndex, firstMeshlet) = Append(mesh);
        var lod0 = RegisterLodRange(mesh, firstVertex, firstIndex, firstMeshlet, 0);
        if (mesh.Lods.Length <= 1)
            return (lod0, []);

        var extra = new (MeshHandle[] Submeshes, float ScreenError)[mesh.Lods.Length - 1];
        for (var l = 1; l < mesh.Lods.Length; l++)
        {
            var lodSubs = RegisterLodRange(mesh, firstVertex, firstIndex, firstMeshlet, l);
            var handles = new MeshHandle[lodSubs.Length];
            for (var i = 0; i < lodSubs.Length; i++) handles[i] = lodSubs[i].Mesh;
            extra[l - 1] = (handles, mesh.Lods[l].ScreenError);
        }
        return (lod0, extra);
    }

    private (MeshHandle Mesh, int Material)[] RegisterLodRange(
        CookedMesh mesh, uint firstVertex, uint firstIndex, uint firstMeshlet, int lodIndex)
    {
        var (subOffset, subCount) = mesh.Lods.Length > lodIndex
            ? ((int)mesh.Lods[lodIndex].SubmeshOffset, (int)mesh.Lods[lodIndex].SubmeshCount)
            : (0, mesh.Submeshes.Length);
        var parts = new (MeshHandle, int)[subCount];
        for (var i = 0; i < subCount; i++)
        {
            var sub = mesh.Submeshes[subOffset + i];
            var center = (sub.BoundsMin + sub.BoundsMax) * 0.5f;
            parts[i] = (Register(mesh, firstVertex, firstIndex + sub.IndexOffset, sub.IndexCount,
                firstMeshlet + sub.MeshletOffset, sub.MeshletCount, center, (sub.BoundsMax - center).Length),
                sub.MaterialIndex);
        }
        return parts;
    }

    private MeshHandle Register(CookedMesh mesh, uint firstVertex, uint firstIndex, uint indexCount,
        uint firstMeshlet, uint meshletCount, Vector3 center, float radius)
    {
        var handle = new MeshHandle(_meshes.Count, firstVertex, (uint)mesh.VertexCount, firstIndex, indexCount,
            firstMeshlet, meshletCount, center, radius, mesh.PositionMode, mesh.DequantScale, mesh.DequantOffset);
        _meshes.Add(handle);
        return handle;
    }

    private (uint FirstVertex, uint FirstIndex, uint FirstMeshlet) Append(CookedMesh mesh)
    {
        if (mesh.Meshlets.Length == 0 && mesh.Indices.Length > 0)
            mesh.BuildMeshlets();

        var firstVertex = _totalVertices;
        var firstIndex = _totalIndices;
        var firstMeshlet = _totalMeshlets;
        var vertexCount = mesh.VertexCount;

        // Positions are stored dequantized, so pulling and acceleration structure builds read one format.
        var positions = new Vector3[vertexCount];
        var attributes = new MeshAttributes[vertexCount];
        for (var i = 0; i < vertexCount; i++)
        {
            positions[i] = mesh.DequantizePosition(i);
            attributes[i] = new MeshAttributes
            {
                Normal = i < mesh.Normals.Length ? mesh.Normals[i] : CookedMesh.EncodeOctahedral(Vector3.UnitY),
                Tangent = i < mesh.Tangents.Length ? mesh.Tangents[i] : CookedMesh.EncodeOctahedral(Vector3.UnitX),
                Uv = i < mesh.UVs.Length ? mesh.UVs[i] : default,
                TangentSign = i < mesh.TangentSigns.Length && mesh.TangentSigns[i] < 0 ? -1f : 1f
            };
        }
        _positions.Append(positions);
        _attributes.Append(attributes);
        _indices.Append(mesh.Indices);

        var meshlets = mesh.Meshlets.ToArray();
        for (var i = 0; i < meshlets.Length; i++)
        {
            meshlets[i].VertexOffset += _totalMeshletVertices;
            meshlets[i].TriangleOffset += _totalMeshletTriangleBytes;
        }
        _meshlets.Append(meshlets);

        var meshletVertices = new uint[mesh.MeshletVertices.Length];
        for (var i = 0; i < meshletVertices.Length; i++)
            meshletVertices[i] = mesh.MeshletVertices[i] + firstVertex;
        _meshletVertices.Append(meshletVertices);

        // Shaders read the triangle bytes as 32-bit words, so each mesh's run is padded to 4 bytes.
        var paddedTriangles = (mesh.MeshletTriangles.Length + 3) & ~3;
        var triangles = new byte[paddedTriangles];
        mesh.MeshletTriangles.CopyTo(triangles, 0);
        _meshletTriangles.Append(triangles);

        _totalVertices += (uint)vertexCount;
        _totalIndices += (uint)mesh.Indices.Length;
        _totalMeshlets += (uint)meshlets.Length;
        _totalMeshletVertices += (uint)meshletVertices.Length;
        _totalMeshletTriangleBytes += (uint)paddedTriangles;
        return (firstVertex, firstIndex, firstMeshlet);
    }

    public void SyncToGpu(ICommandList commands)
    {
        _positions.Sync(commands);
        _attributes.Sync(commands);
        _indices.Sync(commands);
        _meshlets.Sync(commands);
        _meshletVertices.Sync(commands);
        _meshletTriangles.Sync(commands);
    }

    public void Dispose()
    {
        _positions.Dispose();
        _attributes.Dispose();
        _indices.Dispose();
        _meshlets.Dispose();
        _meshletVertices.Dispose();
        _meshletTriangles.Dispose();
    }

    /// <summary>A pool buffer and the bytes added since its last upload.</summary>
    private sealed class PoolStream(int initialBytes)
    {
        private readonly List<byte> _pending = [];
        private int _uploadedBytes;
        private GpuBuffer<byte>? _staging;
        private bool _replace;

        public GpuOnlyBuffer Buffer { get; private set; } = new(PoolUsage, Math.Max(16, initialBytes));

        public int Length => _uploadedBytes + _pending.Count;

        public void Rewind(int bytes)
        {
            if (bytes >= _uploadedBytes)
            {
                var keep = bytes - _uploadedBytes;
                _pending.RemoveRange(keep, _pending.Count - keep);
                return;
            }

            _pending.Clear();
            _uploadedBytes = bytes;
            // Frames in flight may still read the dropped bytes, so the next upload goes to a fresh buffer.
            _replace = true;
        }

        public void Append<T>(ReadOnlySpan<T> data) where T : unmanaged =>
            _pending.AddRange(MemoryMarshal.AsBytes(data));

        public void Sync(ICommandList commands)
        {
            if (_pending.Count == 0) return;
            var needed = _uploadedBytes + _pending.Count;
            if (needed > Buffer.Capacity || _replace)
            {
                var next = new GpuOnlyBuffer(PoolUsage,
                    needed > Buffer.Capacity ? Math.Max(needed, Buffer.Capacity * 2) : Buffer.Capacity);
                _replace = false;
                if (_uploadedBytes > 0) commands.CopyBuffer(Buffer, 0, next, 0, _uploadedBytes);
                Buffer.Dispose();
                Buffer = next;
            }

            _staging ??= new GpuBuffer<byte>(BufferUsage.Storage) { Placement = MemoryPlacement.Host };
            _staging.SetData(CollectionsMarshal.AsSpan(_pending));
            commands.CopyBuffer(_staging, 0, Buffer, _uploadedBytes, _pending.Count);
            _uploadedBytes = needed;
            _pending.Clear();
        }

        public void Dispose()
        {
            Buffer.Dispose();
            _staging?.Dispose();
        }
    }
}
