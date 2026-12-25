using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Scene;

namespace Sundex.Render3D;

/// <summary>One BLAS per mesh of a <see cref="MeshPool" /> that something draws, kept until that mesh is freed.</summary>
internal sealed class RtMeshBlases : IDisposable
{
    private const int MeshPositionStride = 12; // 3x float32 dequantized positions in MeshPool.PositionBuffer
    private const ulong MinEstimatedBlasScratchBytes = 64UL * 1024UL;
    private const ulong EstimatedScratchBytesPerTriangle = 256UL;

    // By mesh ID. IDs are used again, but never with the same allocation.
    private (GpuAccelerationStructure? Blas, int Allocation)[] _entries = [];
    private readonly List<int> _skinned = [];
    private MeshPool? _pool;
    private int _generation;

    public int Count { get; private set; }

    /// <summary>Changes when a BLAS is built, updated or removed.</summary>
    public int Version { get; private set; }

    public GpuAccelerationStructure? Find(int meshId) => (uint)meshId < (uint)_entries.Length ? _entries[meshId].Blas : null;

    /// <summary>Removes the BLASes of meshes that are gone, and moves the skinned ones along.</summary>
    public void Update(ICommandList commands, MeshPool pool)
    {
        if (!ReferenceEquals(_pool, pool)) Clear();
        else if (_generation != pool.Generation)
        {
            for (var id = 0; id < _entries.Length; id++)
                if (_entries[id].Blas is not null && _entries[id].Allocation != pool.AllocationOf(id))
                    Remove(id);
        }
        _pool = pool;
        _generation = pool.Generation;
        if (_entries.Length < pool.Meshes.Count) Array.Resize(ref _entries, Math.Max(pool.Meshes.Count, _entries.Length * 2));

        // Fast in-place BLAS refit for animated skinned meshes right after compute skinning completes.
        foreach (var id in _skinned)
        {
            commands.BuildBlas(_entries[id].Blas!, [Geometry(pool, pool.Meshes[id])],
                AccelerationStructureFlags.PreferFastTrace | AccelerationStructureFlags.AllowUpdate, update: true);
            Version++;
        }
    }

    /// <summary>Builds the BLASes that the instances of a scene still miss, as far as the budget goes.</summary>
    public void Build(ICommandList commands, MeshPool pool, GpuScene scene, ref RtBuildBudget budget)
    {
        var meshIndices = scene.MeshIndices;
        for (var i = 0; i < scene.InstanceCount; i++)
        {
            var id = (int)meshIndices[i];
            if ((uint)id >= (uint)pool.Meshes.Count || _entries[id].Blas is not null) continue;
            var mesh = pool.Meshes[id];
            if (mesh.IndexCount < 3 || mesh.VertexCount == 0) continue;

            var estimatedScratch = Math.Max(MinEstimatedBlasScratchBytes, mesh.IndexCount / 3 * EstimatedScratchBytesPerTriangle);
            if (!budget.CanBuild(estimatedScratch)) return;

            var blas = new GpuAccelerationStructure(topLevel: false);
            commands.BuildBlas(blas, [Geometry(pool, mesh)], AccelerationStructureFlags.PreferFastTrace
                | (mesh.IsSkinned ? AccelerationStructureFlags.AllowUpdate : AccelerationStructureFlags.AllowCompaction), update: false);
            if (mesh.IsSkinned) _skinned.Add(id);
            else commands.RequestBlasCompaction(blas);

            _entries[id] = (blas, pool.AllocationOf(id));
            Count++;
            Version++;
            budget.RecordBuild(estimatedScratch);
        }
    }

    private static BlasTriangleGeometry Geometry(MeshPool pool, in MeshHandle mesh) => new(
        VertexBuffer: pool.PositionBuffer,
        VertexByteOffset: mesh.FirstVertex * (ulong)MeshPositionStride,
        VertexStride: MeshPositionStride,
        MaxVertexIndex: (int)mesh.VertexCount - 1,
        IndexBuffer: pool.IndexBuffer,
        IndexByteOffset: mesh.FirstIndex * (ulong)sizeof(uint),
        PrimitiveCount: (int)(mesh.IndexCount / 3),
        Index16: false,
        Opaque: true);

    private void Remove(int id)
    {
        _entries[id].Blas!.Dispose();
        _entries[id] = default;
        _skinned.Remove(id);
        Count--;
        Version++;
    }

    private void Clear()
    {
        for (var id = 0; id < _entries.Length; id++)
            if (_entries[id].Blas is not null) Remove(id);
    }

    public void Dispose() => Clear();
}
