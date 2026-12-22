using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Scene;

namespace Sundex.Render3D;

/// <summary>
///     Unified ray-tracing scene manager for <see cref="ReferenceRenderer3D" />. Lazily builds and compacts one BLAS per
///     <see cref="MeshHandle.Id" /> in <see cref="MeshPool" />, aggregates <see cref="GpuScene" /> instances and
///     <see cref="IRtGeometryProvider" /> custom producers into one global TLAS, and uploads the matching
///     <see cref="RtGeometryRecord" /> hit-data indirection table.
/// </summary>
public sealed class RtSceneManager : IDisposable
{
    private const int MeshPositionStride = 12; // 3x float32 dequantized positions in MeshPool.PositionBuffer
    private const ulong MinEstimatedBlasScratchBytes = 64UL * 1024UL;
    private const ulong EstimatedScratchBytesPerTriangle = 256UL;

    private readonly Dictionary<int, GpuAccelerationStructure> _meshBlases = [];
    private readonly RtInstanceCollector _collector = new();
    private MeshPool? _cachedMeshPool;
    private int _cachedMeshPoolGeneration;
    private TlasInstanceData[] _builtInstances = [];
    private int _builtCount;
    private bool _blasesChanged;
    private bool _disposed;

    public RtSceneManager()
    {
        Tlas = new GpuAccelerationStructure(topLevel: true);
        LightTlas = new GpuAccelerationStructure(topLevel: true);
        InstanceBuffer = CreateInstanceBuffer();
        LightInstanceBuffer = CreateInstanceBuffer();
        RecordBuffer = new GpuBuffer<RtGeometryRecord>(BufferUsage.Storage)
        {
            Placement = MemoryPlacement.DeviceMapped
        };

        static GpuBuffer<TlasInstanceData> CreateInstanceBuffer() =>
            new(BufferUsage.Storage | BufferUsage.AccelerationStructureBuildInput) { Placement = MemoryPlacement.DeviceMapped };
    }

    /// <summary>The scene that bounced light traces. It is only rebuilt when something in it changes.</summary>
    public GpuAccelerationStructure Tlas { get; }

    /// <summary>The scene that the point and spot lights' shadow rays trace, with trees leaning in the wind as they are drawn.</summary>
    public GpuAccelerationStructure LightTlas { get; }

    public GpuBuffer<TlasInstanceData> InstanceBuffer { get; }
    public GpuBuffer<TlasInstanceData> LightInstanceBuffer { get; }
    public GpuBuffer<RtGeometryRecord> RecordBuffer { get; }

    /// <summary>Maximum number of new BLAS builds allowed per frame across MeshPool and custom RT providers.</summary>
    public int MaxBlasBuildsPerFrame { get; set; } = 4;

    /// <summary>Approximate scratch byte budget per frame across MeshPool and custom RT providers.</summary>
    public ulong MaxScratchBytesPerFrame { get; set; } = 8UL * 1024UL * 1024UL;

    /// <summary>Whether instances from <see cref="Scene3DData.TransparentScene" /> are also emitted into the TLAS.</summary>
    public bool IncludeTransparentScene { get; set; }

    public int InstanceCount { get; private set; }
    public int RecordCount { get; private set; }
    public int CachedMeshBlasCount => _meshBlases.Count;
    public bool HasBuiltTlas { get; private set; }

    public bool TryGetMeshBlas(int meshId, out GpuAccelerationStructure? blas) =>
        _meshBlases.TryGetValue(meshId, out blas);

    /// <summary>
    ///     Runs BLAS compaction and builds missing <see cref="MeshPool" /> and <see cref="IRtGeometryProvider" /> BLASes
    ///     within the per-frame <see cref="RtBuildBudget" />.
    /// </summary>
    public void MaintainBlases(ICommandList commands, in Render3DContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var pool = context.Scene.MeshPool;
        if (!ReferenceEquals(_cachedMeshPool, pool) || _cachedMeshPoolGeneration != pool.Generation)
        {
            ClearMeshBlases();
            _cachedMeshPool = pool;
            _cachedMeshPoolGeneration = pool.Generation;
        }

        commands.CompactPendingBlases();

        _blasesChanged = false;
        var budget = new RtBuildBudget(MaxBlasBuildsPerFrame, MaxScratchBytesPerFrame);
        BuildMissingMeshBlases(commands, pool, ref budget);

        foreach (var custom in context.Scene.CustomGeometry)
        {
            if (custom is IRtGeometryProvider provider)
                provider.PrepareRtGeometry(commands, in context, ref budget);
        }
        _blasesChanged |= budget.BuildsUsed > 0;
    }

    /// <summary>
    ///     Collects all ready <see cref="GpuScene" /> and <see cref="IRtGeometryProvider" /> instances, uploads
    ///     them and <see cref="RecordBuffer" />, and builds <see cref="Tlas" /> if it changed, and <see cref="LightTlas" /> if
    ///     <paramref name="lightShadows" /> need it.
    /// </summary>
    public void BuildTlas(ICommandList commands, in Render3DContext context, bool lightShadows = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _collector.Clear();

        var scene = context.Scene;
        CollectGpuSceneInstances(scene.MeshPool, scene.OpaqueScene, scene.Materials);
        if (IncludeTransparentScene)
            CollectGpuSceneInstances(scene.MeshPool, scene.TransparentScene, scene.Materials);

        foreach (var custom in scene.CustomGeometry)
        {
            if (custom is IRtGeometryProvider provider)
                provider.CollectRtInstances(in context, _collector);
        }

        InstanceCount = _collector.InstanceCount;
        RecordCount = _collector.RecordCount;

        // Never empty, as an empty buffer has no address to build from or bind.
        RecordBuffer.SetData(RecordCount > 0 ? _collector.Records : [default]);

        var instances = _collector.Instances;
        if (!HasBuiltTlas || _blasesChanged
            || !MemoryMarshal.AsBytes(instances).SequenceEqual(MemoryMarshal.AsBytes(_builtInstances.AsSpan(0, _builtCount))))
        {
            if (_builtInstances.Length < instances.Length)
                _builtInstances = new TlasInstanceData[Math.Max(instances.Length, _builtInstances.Length * 2)];
            instances.CopyTo(_builtInstances);
            _builtCount = instances.Length;
            Build(commands, Tlas, InstanceBuffer, instances);
            HasBuiltTlas = true;
        }

        if (lightShadows) Build(commands, LightTlas, LightInstanceBuffer, _collector.LightInstances);

        static void Build(ICommandList commands, GpuAccelerationStructure tlas, GpuBuffer<TlasInstanceData> buffer,
            ReadOnlySpan<TlasInstanceData> instances)
        {
            buffer.SetData(instances.Length > 0 ? instances : [default]);
            commands.BuildTlas(tlas, buffer, instances.Length, AccelerationStructureFlags.PreferFastTrace);
        }
    }

    private void BuildMissingMeshBlases(ICommandList commands, MeshPool pool, ref RtBuildBudget budget)
    {
        var meshes = pool.Meshes;
        for (var i = 0; i < meshes.Count; i++)
        {
            var mesh = meshes[i];
            if (mesh.IndexCount < 3 || mesh.VertexCount == 0) continue;

            var primCount = (int)(mesh.IndexCount / 3);
            var geom = new BlasTriangleGeometry(
                VertexBuffer: pool.PositionBuffer,
                VertexByteOffset: mesh.FirstVertex * (ulong)MeshPositionStride,
                VertexStride: MeshPositionStride,
                MaxVertexIndex: (int)mesh.VertexCount - 1,
                IndexBuffer: pool.IndexBuffer,
                IndexByteOffset: mesh.FirstIndex * sizeof(uint),
                PrimitiveCount: primCount,
                Index16: false,
                Opaque: true);

            if (_meshBlases.TryGetValue(mesh.Id, out var existing))
            {
                if (!mesh.IsSkinned) continue;
                // Fast in-place BLAS refit for animated skinned meshes right after compute skinning completes.
                commands.BuildBlas(existing, [geom],
                    AccelerationStructureFlags.PreferFastTrace | AccelerationStructureFlags.AllowUpdate,
                    update: true);
                _blasesChanged = true;
                continue;
            }

            var estimatedScratch = Math.Max(MinEstimatedBlasScratchBytes, (ulong)primCount * EstimatedScratchBytesPerTriangle);
            if (!budget.CanBuild(estimatedScratch)) break;

            var blas = new GpuAccelerationStructure(topLevel: false);
            if (mesh.IsSkinned)
            {
                commands.BuildBlas(blas, [geom],
                    AccelerationStructureFlags.PreferFastTrace | AccelerationStructureFlags.AllowUpdate,
                    update: false);
            }
            else
            {
                commands.BuildBlas(blas, [geom],
                    AccelerationStructureFlags.PreferFastTrace | AccelerationStructureFlags.AllowCompaction,
                    update: false);
                commands.RequestBlasCompaction(blas);
            }

            _meshBlases[mesh.Id] = blas;
            budget.RecordBuild(estimatedScratch);
        }
    }

    private void CollectGpuSceneInstances(MeshPool pool, GpuScene gpuScene, MaterialTable materials)
    {
        var count = gpuScene.InstanceCount;
        if (count == 0) return;

        var posAddr = pool.PositionBuffer.DeviceAddress;
        var attrAddr = pool.AttributeBuffer.DeviceAddress;
        var idxAddr = pool.IndexBuffer.DeviceAddress;
        if (posAddr == 0 || idxAddr == 0) return;

        var meshes = pool.Meshes;
        var transforms = gpuScene.Transforms;
        var meshIndices = gpuScene.MeshIndices;
        var materialIndices = gpuScene.MaterialIndices;
        var flags = gpuScene.Flags;

        for (var i = 0; i < count; i++)
        {
            var meshId = (int)meshIndices[i];
            if ((uint)meshId >= (uint)meshes.Count) continue;
            if (!_meshBlases.TryGetValue(meshId, out var blas) || blas.DeviceAddress == 0) continue;

            var mesh = meshes[meshId];
            if (mesh.IndexCount < 3 || mesh.VertexCount == 0) continue;

            var rawMask = GpuScene.UnpackRayMask(flags[i]);
            if (rawMask == 0) continue;
            var castShadows = GpuScene.UnpackCastShadows(flags[i]);
            var rayMask = rawMask == 0xFF
                ? (castShadows ? RtRayMask.MeshPool : RtRayMask.MeshPoolNoShadow)
                : rawMask;

            var matId = materialIndices[i];
            var rtFlags = RtGeometryFlags.None;
            var instFlags = GeometryInstanceFlags.None;
            if ((int)matId < materials.Count && materials[(int)matId].AlphaMode == MaterialAlphaMode.Mask)
            {
                rtFlags |= RtGeometryFlags.AlphaTested | RtGeometryFlags.DoubleSided;
                instFlags |= GeometryInstanceFlags.TriangleFacingCullDisable | GeometryInstanceFlags.ForceNoOpaque;
            }

            var tlasInst = RtGeometryRecord.CreateTlasInstance(
                in transforms[i],
                blas.DeviceAddress,
                customIndex: 0u,
                mask: rayMask,
                flags: instFlags);

            var record = new RtGeometryRecord
            {
                PositionAddr = posAddr,
                AttributeAddr = attrAddr,
                IndexAddr = idxAddr,
                FirstVertex = mesh.FirstVertex,
                FirstIndex = mesh.FirstIndex,
                MaterialId = matId,
                KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.MeshPool, rtFlags),
                DequantScale = new Vector4(mesh.DequantScale, (float)mesh.PositionMode),
                DequantOffset = new Vector4(mesh.DequantOffset, 0f)
            };

            _collector.AddInstance(tlasInst, in record);
        }
    }

    private void ClearMeshBlases()
    {
        foreach (var blas in _meshBlases.Values)
            blas.Dispose();
        _meshBlases.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearMeshBlases();
        Tlas.Dispose();
        LightTlas.Dispose();
        InstanceBuffer.Dispose();
        LightInstanceBuffer.Dispose();
        RecordBuffer.Dispose();
    }
}
