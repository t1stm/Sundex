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
    Vector3 DequantOffset,
    bool IsSkinned = false);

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
///     Every mesh's data in a few large GPU buffers, addressed by offset: positions (<c>Float</c> × 3), shading
///     attributes (<see cref="MeshAttributes" />, AoS), mesh-local indices, meshlets, and the meshlets' vertex
///     and triangle lists. Meshlet vertex entries hold pool vertex indices.
///     Supports both stack-style <see cref="Mark" />/<see cref="Rewind" /> and arbitrary streaming reclamation
///     via <see cref="Free(MeshHandle)" /> backed by coalescing free-list block allocators and frame-delayed retirement.
/// </summary>
public sealed class MeshPool(
    int initialVertexBytes = 1024 * 1024,
    int initialIndexBytes = 1024 * 1024,
    int initialMeshletBytes = 256 * 1024) : IDisposable
{
    private const BufferUsage PoolUsage =
        BufferUsage.Storage | BufferUsage.Vertex | BufferUsage.Index | BufferUsage.AccelerationStructureBuildInput;

    // Delay returning freed GPU slices to free lists so frames in flight never see overwritten geometry.
    private const int RetireDelayFrames = 3;

    private readonly List<MeshHandle> _meshes = [];
    private readonly List<int> _handleAllocationIds = [];
    private readonly Queue<int> _freeHandleIds = new();
    private readonly Dictionary<int, AllocationBlock> _allocations = new();
    private readonly Queue<(int AllocId, long ReadyFrame)> _retiredAllocations = new();
    private readonly Queue<(int HandleId, long ReadyFrame)> _retiredHandles = new();

    private readonly RangeFreeList _vertexFree = new();
    private readonly RangeFreeList _indexFree = new();
    private readonly RangeFreeList _meshletFree = new();
    private readonly RangeFreeList _meshletVertexFree = new();
    private readonly RangeFreeList _meshletTriFree = new();

    private readonly PoolStream _positions = new(initialVertexBytes);
    private readonly PoolStream _prevPositions = new(initialVertexBytes);
    private readonly PoolStream _attributes = new(initialVertexBytes);
    private readonly PoolStream _indices = new(initialIndexBytes);
    private readonly PoolStream _depthIndices = new(16);
    private readonly PoolStream _meshlets = new(initialMeshletBytes);
    private readonly PoolStream _meshletVertices = new(initialMeshletBytes);
    private readonly PoolStream _meshletTriangles = new(initialMeshletBytes);
    private readonly PoolStream _meshletMorphs = new(initialMeshletBytes);

    // Only skinned meshes move their vertices, so the earlier positions are a copy that's made with the first of them.
    private bool _hasPrevPositions;

    private bool _hasDepthIndices;

    private int _nextAllocationId = 1;
    private long _syncFrame;
    private uint _totalVertices;
    private uint _totalIndices;
    private uint _totalMeshlets;
    private uint _totalMeshletVertices;
    private uint _totalMeshletTriangleBytes;
    private uint _liveVertices;
    private uint _liveIndices;
    private int _liveMeshCount;

    public GpuOnlyBuffer PositionBuffer => _positions.Buffer;
    public GpuOnlyBuffer PrevPositionBuffer => HasSkinnedInstances ? _prevPositions.Buffer : _positions.Buffer;
    public GpuOnlyBuffer AttributeBuffer => _attributes.Buffer;
    public GpuOnlyBuffer IndexBuffer => _indices.Buffer;

    /// <summary>
    ///     Whether <see cref="DepthIndexBuffer" /> has indices of its own for meshes that are added from now on. Costs memory, and
    ///     gains where the vertex shader draws the scene.
    /// </summary>
    public bool SeparateDepthIndices { get; set; }

    /// <summary>
    ///     <see cref="IndexBuffer" /> for passes that need nothing but positions and the texture coordinates of masked materials.
    ///     The vertices of opaque triangles are the same one wherever they're at the same place, so fewer run.
    /// </summary>
    public GpuOnlyBuffer DepthIndexBuffer => _hasDepthIndices ? _depthIndices.Buffer : _indices.Buffer;

    public GpuOnlyBuffer MeshletBuffer => _meshlets.Buffer;
    public GpuOnlyBuffer MeshletVertexBuffer => _meshletVertices.Buffer;
    public GpuOnlyBuffer MeshletTriangleBuffer => _meshletTriangles.Buffer;

    /// <summary>For each entry of <see cref="MeshletVertexBuffer" />, the vertex it becomes in the next level of detail.</summary>
    public GpuOnlyBuffer MeshletMorphBuffer => _meshletMorphs.Buffer;

    public IReadOnlyList<MeshHandle> Meshes => _meshes;
    public bool HasSkinnedInstances { get; private set; }

    /// <summary>Number of active (unfreed) mesh handles.</summary>
    public int LiveMeshCount => _liveMeshCount;

    /// <summary>Number of active underlying vertex/index/meshlet allocation slabs.</summary>
    public int LiveAllocationCount => _allocations.Count - _retiredAllocations.Count;

    /// <summary>High-water vertex count across all pool buffers (steady across streaming once free lists warm up).</summary>
    public uint HighWaterVertices => _totalVertices;

    /// <summary>Currently live allocated vertices.</summary>
    public uint LiveVertices => _liveVertices;

    /// <summary>Free reusable vertices currently available in the free list.</summary>
    public uint FreeVertices => _vertexFree.TotalFree;

    /// <summary>High-water index count across the index buffer.</summary>
    public uint HighWaterIndices => _totalIndices;

    /// <summary>High-water meshlet count across the meshlet buffer.</summary>
    public uint HighWaterMeshlets => _totalMeshlets;

    /// <summary>Currently live allocated indices.</summary>
    public uint LiveIndices => _liveIndices;

    /// <summary>Changes on every <see cref="Rewind" /> or <see cref="Free(MeshHandle)" />, after which a mesh ID can name a different mesh.</summary>
    public int Generation { get; private set; }

    /// <summary>Which data a mesh ID names: never the same number for different data, and 0 once it's freed.</summary>
    public int AllocationOf(int meshId) => (uint)meshId < (uint)_handleAllocationIds.Count ? _handleAllocationIds[meshId] : 0;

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
        if (mark.MeshCount == _meshes.Count && _freeHandleIds.Count == 0 && _retiredAllocations.Count == 0) return;

        _meshes.RemoveRange(mark.MeshCount, _meshes.Count - mark.MeshCount);
        _handleAllocationIds.RemoveRange(mark.MeshCount, _handleAllocationIds.Count - mark.MeshCount);
        _freeHandleIds.Clear();
        _retiredHandles.Clear();
        _retiredAllocations.Clear();
        _vertexFree.Clear();
        _indexFree.Clear();
        _meshletFree.Clear();
        _meshletVertexFree.Clear();
        _meshletTriFree.Clear();

        // Keep only allocations still referenced by remaining handles.
        var survivingAllocs = new HashSet<int>();
        for (var i = 0; i < _handleAllocationIds.Count; i++)
            if (_handleAllocationIds[i] > 0) survivingAllocs.Add(_handleAllocationIds[i]);
        foreach (var id in _allocations.Keys.ToArray())
            if (!survivingAllocs.Contains(id)) _allocations.Remove(id);

        _liveMeshCount = 0;
        for (var i = 0; i < _handleAllocationIds.Count; i++)
            if (_handleAllocationIds[i] > 0) _liveMeshCount++;

        _liveVertices = 0;
        _liveIndices = 0;
        foreach (var block in _allocations.Values)
        {
            _liveVertices += block.VertexCount;
            _liveIndices += block.IndexCount;
        }

        _positions.Rewind(mark.PositionBytes);
        _prevPositions.Rewind(mark.PositionBytes);
        _attributes.Rewind(mark.AttributeBytes);
        _indices.Rewind(mark.IndexBytes);
        _depthIndices.Rewind(mark.IndexBytes);
        _meshlets.Rewind(mark.MeshletBytes);
        _meshletVertices.Rewind(mark.MeshletVertexBytes);
        _meshletMorphs.Rewind(mark.MeshletVertexBytes);
        _meshletTriangles.Rewind(mark.MeshletTriangleStreamBytes);
        _totalVertices = mark.Vertices;
        _totalIndices = mark.Indices;
        _totalMeshlets = mark.Meshlets;
        _totalMeshletVertices = mark.MeshletVertices;
        _totalMeshletTriangleBytes = mark.MeshletTriangleBytes;
        Generation++;
    }

    /// <summary>
    ///     Frees a previously allocated <see cref="MeshHandle" />. When the last handle sharing an underlying
    ///     vertex/index/meshlet slab is freed, its ranges are retired for <see cref="RetireDelayFrames" /> frames
    ///     and then returned to the coalescing free lists for reuse by future streamed meshes.
    /// </summary>
    public bool Free(MeshHandle handle, bool immediate = false)
    {
        if ((uint)handle.Id >= (uint)_handleAllocationIds.Count) return false;
        var allocId = _handleAllocationIds[handle.Id];
        if (allocId <= 0) return false;

        _handleAllocationIds[handle.Id] = 0;
        _meshes[handle.Id] = default;
        _liveMeshCount--;
        if (immediate)
            _freeHandleIds.Enqueue(handle.Id);
        else
            _retiredHandles.Enqueue((handle.Id, _syncFrame + RetireDelayFrames));

        if (_allocations.TryGetValue(allocId, out var block))
        {
            block.RefCount--;
            if (block.RefCount <= 0)
            {
                _liveVertices -= block.VertexCount;
                _liveIndices -= block.IndexCount;
                if (immediate)
                    ReleaseAllocationBlock(allocId);
                else
                    _retiredAllocations.Enqueue((allocId, _syncFrame + RetireDelayFrames));
            }
        }

        Generation++;
        return true;
    }

    /// <summary>Frees every handle in <paramref name="handles" />.</summary>
    public void Free(ReadOnlySpan<MeshHandle> handles, bool immediate = false)
    {
        for (var i = 0; i < handles.Length; i++)
            Free(handles[i], immediate);
    }

    /// <summary>Flushes retired allocations immediately (safe only when the GPU is idle).</summary>
    public void FlushRetiredImmediate()
    {
        while (_retiredHandles.Count > 0)
            _freeHandleIds.Enqueue(_retiredHandles.Dequeue().HandleId);
        while (_retiredAllocations.Count > 0)
            ReleaseAllocationBlock(_retiredAllocations.Dequeue().AllocId);
    }

    /// <summary>Adds a mesh and returns one handle that draws all of it.</summary>
    public MeshHandle Add(CookedMesh mesh)
    {
        var alloc = AllocateAndWrite(mesh);
        return Register(alloc.Id, mesh, alloc.FirstVertex, alloc.FirstIndex, (uint)mesh.Indices.Length, alloc.FirstMeshlet,
            (uint)mesh.Meshlets.Length, mesh.BoundsCenter, mesh.BoundsRadius);
    }

    /// <summary>Adds a mesh and returns a handle per LOD0 submesh, with the submesh's material index.</summary>
    public (MeshHandle Mesh, int Material)[] AddSubmeshes(CookedMesh mesh)
    {
        var alloc = AllocateAndWrite(mesh);
        return RegisterLodRange(alloc.Id, mesh, alloc.FirstVertex, alloc.FirstIndex, alloc.FirstMeshlet, 0);
    }

    /// <summary>
    ///     Adds a mesh once and returns LOD0 submeshes plus handles for any additional LOD levels in
    ///     <see cref="CookedMesh.Lods" />, all sharing the same uploaded vertex/index/meshlet buffers.
    /// </summary>
    public ((MeshHandle Mesh, int Material)[] Lod0, (MeshHandle[] Submeshes, float ScreenError)[] ExtraLods)
        AddSubmeshesWithLods(CookedMesh mesh)
    {
        var alloc = AllocateAndWrite(mesh);
        var lod0 = RegisterLodRange(alloc.Id, mesh, alloc.FirstVertex, alloc.FirstIndex, alloc.FirstMeshlet, 0);
        if (mesh.Lods.Length <= 1)
            return (lod0, []);

        var extra = new (MeshHandle[] Submeshes, float ScreenError)[mesh.Lods.Length - 1];
        for (var l = 1; l < mesh.Lods.Length; l++)
        {
            var lodSubs = RegisterLodRange(alloc.Id, mesh, alloc.FirstVertex, alloc.FirstIndex, alloc.FirstMeshlet, l);
            var handles = new MeshHandle[lodSubs.Length];
            for (var i = 0; i < lodSubs.Length; i++) handles[i] = lodSubs[i].Mesh;
            extra[l - 1] = (handles, mesh.Lods[l].ScreenError);
        }
        return (lod0, extra);
    }

    /// <summary>
    ///     Reserves a dynamic vertex slice in <see cref="PositionBuffer" />, <see cref="PrevPositionBuffer" />,
    ///     and <see cref="AttributeBuffer" /> for one animated skinned instance, returning standard
    ///     <see cref="MeshHandle" />s (with <see cref="MeshHandle.IsSkinned" /> set) so culling, both geometry paths,
    ///     shadow cascades, and RT BLAS refit treat it identically to static geometry.
    /// </summary>
    public SkinnedInstanceAllocation AllocateSkinnedInstance(SkinnedAssetBuffers asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        HasSkinnedInstances = true;
        var mesh = asset.SourceMesh;
        var alloc = AllocateAndWrite(mesh, isSkinned: true);
        var lod0 = RegisterLodRange(alloc.Id, mesh, alloc.FirstVertex, alloc.FirstIndex, alloc.FirstMeshlet, 0, isSkinned: true);
        (MeshHandle[] Submeshes, float ScreenError)[] extra = [];
        if (mesh.Lods.Length > 1)
        {
            extra = new (MeshHandle[] Submeshes, float ScreenError)[mesh.Lods.Length - 1];
            for (var l = 1; l < mesh.Lods.Length; l++)
            {
                var lodSubs = RegisterLodRange(alloc.Id, mesh, alloc.FirstVertex, alloc.FirstIndex, alloc.FirstMeshlet, l, isSkinned: true);
                var handles = new MeshHandle[lodSubs.Length];
                for (var i = 0; i < lodSubs.Length; i++) handles[i] = lodSubs[i].Mesh;
                extra[l - 1] = (handles, mesh.Lods[l].ScreenError);
            }
        }
        return new SkinnedInstanceAllocation(alloc.FirstVertex, (uint)mesh.VertexCount, lod0, extra);
    }

    private (MeshHandle Mesh, int Material)[] RegisterLodRange(
        int allocId, CookedMesh mesh, uint firstVertex, uint firstIndex, uint firstMeshlet, int lodIndex, bool isSkinned = false)
    {
        var (subOffset, subCount) = mesh.Lods.Length > lodIndex
            ? ((int)mesh.Lods[lodIndex].SubmeshOffset, (int)mesh.Lods[lodIndex].SubmeshCount)
            : (0, mesh.Submeshes.Length);
        var parts = new (MeshHandle, int)[subCount];
        for (var i = 0; i < subCount; i++)
        {
            var sub = mesh.Submeshes[subOffset + i];
            var center = (sub.BoundsMin + sub.BoundsMax) * 0.5f;
            parts[i] = (Register(allocId, mesh, firstVertex, firstIndex + sub.IndexOffset, sub.IndexCount,
                firstMeshlet + sub.MeshletOffset, sub.MeshletCount, center, (sub.BoundsMax - center).Length, isSkinned),
                sub.MaterialIndex);
        }
        return parts;
    }

    private MeshHandle Register(int allocId, CookedMesh mesh, uint firstVertex, uint firstIndex, uint indexCount,
        uint firstMeshlet, uint meshletCount, Vector3 center, float radius, bool isSkinned = false)
    {
        int id;
        if (_freeHandleIds.Count > 0)
        {
            id = _freeHandleIds.Dequeue();
            var handle = new MeshHandle(id, firstVertex, (uint)mesh.VertexCount, firstIndex, indexCount,
                firstMeshlet, meshletCount, center, radius, mesh.PositionMode, mesh.DequantScale, mesh.DequantOffset, isSkinned);
            _meshes[id] = handle;
            _handleAllocationIds[id] = allocId;
        }
        else
        {
            id = _meshes.Count;
            var handle = new MeshHandle(id, firstVertex, (uint)mesh.VertexCount, firstIndex, indexCount,
                firstMeshlet, meshletCount, center, radius, mesh.PositionMode, mesh.DequantScale, mesh.DequantOffset, isSkinned);
            _meshes.Add(handle);
            _handleAllocationIds.Add(allocId);
        }

        _allocations[allocId].RefCount++;
        _liveMeshCount++;
        return _meshes[id];
    }

    private AllocationBlock AllocateAndWrite(CookedMesh mesh, bool isSkinned = false)
    {
        if (mesh.Meshlets.Length == 0 && mesh.Indices.Length > 0)
            mesh.BuildMeshlets();

        var vertexCount = (uint)mesh.VertexCount;
        var indexCount = (uint)mesh.Indices.Length;
        var meshletCount = (uint)mesh.Meshlets.Length;
        var meshletVertexCount = (uint)mesh.MeshletVertices.Length;
        var paddedTriangleBytes = (uint)((mesh.MeshletTriangles.Length + 3) & ~3);

        var firstVertex = AllocateRange(_vertexFree, vertexCount, ref _totalVertices);
        var firstIndex = AllocateRange(_indexFree, indexCount, ref _totalIndices);
        var firstMeshlet = AllocateRange(_meshletFree, meshletCount, ref _totalMeshlets);
        var firstMeshletVertex = AllocateRange(_meshletVertexFree, meshletVertexCount, ref _totalMeshletVertices);
        var firstMeshletTriByte = AllocateRange(_meshletTriFree, paddedTriangleBytes, ref _totalMeshletTriangleBytes);

        // Positions are stored dequantized, so pulling and acceleration structure builds read one format.
        var positions = new Vector3[vertexCount];
        var attributes = new MeshAttributes[vertexCount];
        for (var i = 0; i < (int)vertexCount; i++)
        {
            positions[i] = mesh.DequantizePosition(i);
            attributes[i] = new MeshAttributes
            {
                Normal = i < mesh.Normals.Length ? mesh.Normals[i] : CookedMesh.EncodeOctahedral(Vector3.UnitY),
                Tangent = i < mesh.Tangents.Length ? mesh.Tangents[i] : CookedMesh.EncodeOctahedral(Vector3.UnitX),
                Uv = i < mesh.UVs.Length ? mesh.UVs[i] : default,
                // The lowest 16 bits hold the material slot, which moves the sign off 1 by less than a hundredth.
                TangentSign = BitConverter.UInt32BitsToSingle(
                    BitConverter.SingleToUInt32Bits(i < mesh.TangentSigns.Length && mesh.TangentSigns[i] < 0 ? -1f : 1f)
                    | (i < mesh.MaterialSlots.Length ? mesh.MaterialSlots[i] : 0u))
            };
        }

        var posByteOffset = checked((int)(firstVertex * (uint)Marshal.SizeOf<Vector3>()));
        var attrByteOffset = checked((int)(firstVertex * (uint)Marshal.SizeOf<MeshAttributes>()));
        var idxByteOffset = checked((int)(firstIndex * sizeof(uint)));
        var mletByteOffset = checked((int)(firstMeshlet * (uint)Marshal.SizeOf<MeshletDescriptor>()));
        var mvertByteOffset = checked((int)(firstMeshletVertex * sizeof(uint)));
        var mtriByteOffset = checked((int)firstMeshletTriByte);

        _positions.Write(posByteOffset, positions);
        if (_hasPrevPositions) _prevPositions.Write(posByteOffset, positions);
        _attributes.Write(attrByteOffset, attributes);
        _indices.Write(idxByteOffset, mesh.Indices);
        if (SeparateDepthIndices) _depthIndices.Write(idxByteOffset, isSkinned ? mesh.Indices : DepthIndices(mesh, positions));

        var meshlets = mesh.Meshlets.ToArray();
        var conservativeRadius = MathF.Max(mesh.BoundsRadius * 2.5f, 4f);
        for (var i = 0; i < meshlets.Length; i++)
        {
            meshlets[i].VertexOffset += firstMeshletVertex;
            meshlets[i].TriangleOffset += firstMeshletTriByte;
            if (isSkinned)
            {
                // Animated vertices can move and rotate away from bind-pose meshlet cones/spheres.
                meshlets[i].BoundsCenter = mesh.BoundsCenter;
                meshlets[i].BoundsRadius = conservativeRadius;
                meshlets[i].ConeCutoff = 2f;
            }
        }
        _meshlets.Write(mletByteOffset, meshlets);

        var meshletVertices = new uint[mesh.MeshletVertices.Length];
        for (var i = 0; i < meshletVertices.Length; i++)
            meshletVertices[i] = mesh.MeshletVertices[i] + firstVertex;
        _meshletVertices.Write(mvertByteOffset, meshletVertices);
        if (mesh.MeshletMorphs.Length == meshletVertices.Length)
            for (var i = 0; i < meshletVertices.Length; i++) meshletVertices[i] = mesh.MeshletMorphs[i] + firstVertex;
        _meshletMorphs.Write(mvertByteOffset, meshletVertices);

        var triangles = new byte[paddedTriangleBytes];
        mesh.MeshletTriangles.CopyTo(triangles, 0);
        _meshletTriangles.Write(mtriByteOffset, triangles);

        var block = new AllocationBlock
        {
            Id = _nextAllocationId++,
            FirstVertex = firstVertex,
            VertexCount = vertexCount,
            FirstIndex = firstIndex,
            IndexCount = indexCount,
            FirstMeshlet = firstMeshlet,
            MeshletCount = meshletCount,
            FirstMeshletVertex = firstMeshletVertex,
            MeshletVertexCount = meshletVertexCount,
            FirstMeshletTriByte = firstMeshletTriByte,
            MeshletTriByteCount = paddedTriangleBytes
        };
        _allocations[block.Id] = block;
        _liveVertices += vertexCount;
        _liveIndices += indexCount;
        return block;
    }

    private static uint[] DepthIndices(CookedMesh mesh, Vector3[] positions)
    {
        var first = new Dictionary<Vector3, uint>(positions.Length);
        var same = new uint[positions.Length];
        for (var i = 0u; i < positions.Length; i++)
            same[i] = first.TryAdd(positions[i], i) ? i : first[positions[i]];

        var indices = mesh.Indices.ToArray();
        foreach (var sub in mesh.Submeshes)
        {
            if ((uint)sub.MaterialIndex < (uint)mesh.Materials.Length && mesh.Materials[sub.MaterialIndex].AlphaMode == CookedAlphaMode.Mask) continue;
            foreach (ref var index in indices.AsSpan((int)sub.IndexOffset, (int)sub.IndexCount)) index = same[index];
        }
        return indices;
    }

    private static uint AllocateRange(RangeFreeList freeList, uint count, ref uint highWater)
    {
        if (count == 0) return highWater;
        if (freeList.TryAllocate(count, out var offset))
            return offset;
        var allocated = highWater;
        highWater += count;
        return allocated;
    }

    private void ReleaseAllocationBlock(int allocId)
    {
        if (!_allocations.Remove(allocId, out var block)) return;
        if (block.VertexCount > 0) _vertexFree.Free(block.FirstVertex, block.VertexCount);
        if (block.IndexCount > 0) _indexFree.Free(block.FirstIndex, block.IndexCount);
        if (block.MeshletCount > 0) _meshletFree.Free(block.FirstMeshlet, block.MeshletCount);
        if (block.MeshletVertexCount > 0) _meshletVertexFree.Free(block.FirstMeshletVertex, block.MeshletVertexCount);
        if (block.MeshletTriByteCount > 0) _meshletTriFree.Free(block.FirstMeshletTriByte, block.MeshletTriByteCount);
    }

    public void SyncToGpu(ICommandList commands)
    {
        _syncFrame++;
        while (_retiredHandles.Count > 0 && _retiredHandles.Peek().ReadyFrame <= _syncFrame)
            _freeHandleIds.Enqueue(_retiredHandles.Dequeue().HandleId);
        while (_retiredAllocations.Count > 0 && _retiredAllocations.Peek().ReadyFrame <= _syncFrame)
            ReleaseAllocationBlock(_retiredAllocations.Dequeue().AllocId);

        _positions.Sync(commands);
        if (HasSkinnedInstances)
        {
            if (!_hasPrevPositions) _prevPositions.CopyFrom(commands, _positions);
            _hasPrevPositions = true;
            _prevPositions.Sync(commands);
        }
        _attributes.Sync(commands);
        _indices.Sync(commands);
        if (SeparateDepthIndices)
        {
            // Meshes from before it was set have the same indices in both.
            if (!_hasDepthIndices) _depthIndices.CopyFrom(commands, _indices, keepWrites: true);
            _hasDepthIndices = true;
            _depthIndices.Sync(commands);
        }
        _meshlets.Sync(commands);
        _meshletVertices.Sync(commands);
        _meshletMorphs.Sync(commands);
        _meshletTriangles.Sync(commands);
    }

    public void Dispose()
    {
        _positions.Dispose();
        _prevPositions.Dispose();
        _attributes.Dispose();
        _indices.Dispose();
        _depthIndices.Dispose();
        _meshlets.Dispose();
        _meshletVertices.Dispose();
        _meshletMorphs.Dispose();
        _meshletTriangles.Dispose();
    }

    private sealed class AllocationBlock
    {
        public int Id;
        public int RefCount;
        public uint FirstVertex, VertexCount;
        public uint FirstIndex, IndexCount;
        public uint FirstMeshlet, MeshletCount;
        public uint FirstMeshletVertex, MeshletVertexCount;
        public uint FirstMeshletTriByte, MeshletTriByteCount;
    }

    /// <summary>Sorted coalescing best-fit free list for 1D buffer element ranges.</summary>
    private sealed class RangeFreeList
    {
        private readonly List<(uint Start, uint Count)> _blocks = [];

        public uint TotalFree { get; private set; }

        public void Clear()
        {
            _blocks.Clear();
            TotalFree = 0;
        }

        public bool TryAllocate(uint count, out uint start)
        {
            var bestIdx = -1;
            var bestSize = uint.MaxValue;
            for (var i = 0; i < _blocks.Count; i++)
            {
                var b = _blocks[i];
                if (b.Count >= count && b.Count < bestSize)
                {
                    bestSize = b.Count;
                    bestIdx = i;
                    if (b.Count == count) break;
                }
            }

            if (bestIdx < 0)
            {
                start = 0;
                return false;
            }

            var chosen = _blocks[bestIdx];
            start = chosen.Start;
            if (chosen.Count == count)
                _blocks.RemoveAt(bestIdx);
            else
                _blocks[bestIdx] = (chosen.Start + count, chosen.Count - count);
            TotalFree -= count;
            return true;
        }

        public void Free(uint start, uint count)
        {
            if (count == 0) return;
            TotalFree += count;

            var insertAt = 0;
            while (insertAt < _blocks.Count && _blocks[insertAt].Start < start)
                insertAt++;

            // Coalesce with previous block if contiguous.
            if (insertAt > 0 && _blocks[insertAt - 1].Start + _blocks[insertAt - 1].Count == start)
            {
                var prev = _blocks[insertAt - 1];
                start = prev.Start;
                count += prev.Count;
                _blocks.RemoveAt(insertAt - 1);
                insertAt--;
            }

            // Coalesce with next block if contiguous.
            if (insertAt < _blocks.Count && start + count == _blocks[insertAt].Start)
            {
                count += _blocks[insertAt].Count;
                _blocks.RemoveAt(insertAt);
            }

            _blocks.Insert(insertAt, (start, count));
        }
    }

    /// <summary>A pool buffer supporting both sequential appends and scattered writes into reclaimed free-list offsets.</summary>
    private sealed class PoolStream(int initialBytes)
    {
        private readonly List<(int Offset, byte[] Data)> _pendingWrites = [];
        private const int MostKeptStaging = 4 * 1024 * 1024;

        private int _highWaterBytes;
        private int _uploadedHighWater;
        private GpuBuffer<byte>? _staging;
        private byte[] _stagingScratch = [];
        private bool _replace;

        public GpuOnlyBuffer Buffer { get; private set; } = new(PoolUsage, Math.Max(16, initialBytes));

        public int Length => _highWaterBytes;

        public void Rewind(int bytes)
        {
            _pendingWrites.Clear();
            _highWaterBytes = bytes;
            if (bytes < _uploadedHighWater)
            {
                _uploadedHighWater = bytes;
                // Frames in flight may still read dropped bytes, so the next upload goes to a fresh buffer.
                _replace = true;
            }
        }

        public void Write<T>(int byteOffset, ReadOnlySpan<T> data) where T : unmanaged
        {
            if (data.IsEmpty) return;
            var raw = MemoryMarshal.AsBytes(data);
            var copy = raw.ToArray();
            _pendingWrites.Add((byteOffset, copy));
            var end = byteOffset + copy.Length;
            if (end > _highWaterBytes) _highWaterBytes = end;
        }

        /// <summary>Takes over everything that's uploaded in <paramref name="other" />.</summary>
        public void CopyFrom(ICommandList commands, PoolStream other, bool keepWrites = false)
        {
            if (!keepWrites) _pendingWrites.Clear();
            Buffer.Dispose();
            Buffer = new GpuOnlyBuffer(PoolUsage, other.Buffer.Capacity);
            _highWaterBytes = _uploadedHighWater = other._uploadedHighWater;
            _replace = false;
            if (_uploadedHighWater > 0) commands.CopyBuffer(other.Buffer, 0, Buffer, 0, _uploadedHighWater);
        }

        public void Sync(ICommandList commands)
        {
            if (_pendingWrites.Count == 0) return;

            var needed = _highWaterBytes;
            if (needed > Buffer.Capacity || _replace)
            {
                var next = new GpuOnlyBuffer(PoolUsage,
                    needed > Buffer.Capacity ? Math.Max(needed, Buffer.Capacity * 2) : Buffer.Capacity);
                _replace = false;
                var copyLen = Math.Min(_uploadedHighWater, next.Capacity);
                if (copyLen > 0) commands.CopyBuffer(Buffer, 0, next, 0, copyLen);
                Buffer.Dispose();
                Buffer = next;
            }

            var totalBytes = 0;
            for (var i = 0; i < _pendingWrites.Count; i++)
                totalBytes += _pendingWrites[i].Data.Length;

            if (_stagingScratch.Length < totalBytes)
                _stagingScratch = new byte[Math.Max(totalBytes, Math.Max(4096, _stagingScratch.Length * 2))];

            var cursor = 0;
            for (var i = 0; i < _pendingWrites.Count; i++)
            {
                var d = _pendingWrites[i].Data;
                d.CopyTo(_stagingScratch, cursor);
                cursor += d.Length;
            }

            _staging ??= new GpuBuffer<byte>(BufferUsage.Storage) { Placement = MemoryPlacement.Host };
            _staging.SetData(_stagingScratch.AsSpan(0, totalBytes));

            cursor = 0;
            for (var i = 0; i < _pendingWrites.Count; i++)
            {
                var (offset, d) = _pendingWrites[i];
                commands.CopyBuffer(_staging, cursor, Buffer, offset, d.Length);
                cursor += d.Length;
            }

            _uploadedHighWater = Math.Max(_uploadedHighWater, _highWaterBytes);
            _pendingWrites.Clear();
            if (totalBytes <= MostKeptStaging) return;
            // Opening a level uploads all of its meshes at once, and what streams in later is small.
            _pendingWrites.TrimExcess();
            _stagingScratch = [];
            _staging.Dispose();
            _staging = null;
        }

        public void Dispose()
        {
            Buffer.Dispose();
            _staging?.Dispose();
        }
    }
}
