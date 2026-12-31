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
    private const int MaxConsecutiveLightTlasRefits = 64;
    private const AccelerationStructureFlags LightTlasFlags =
        AccelerationStructureFlags.PreferFastTrace | AccelerationStructureFlags.AllowUpdate;

    private readonly RtMeshBlases _meshBlases;
    private readonly bool _ownsMeshBlases;
    private readonly RtInstanceCollector _collector = new();
    private readonly RtLightReachFilter _lightReach = new();
    private int _seenMeshVersion;
    private TlasInstanceData[] _builtInstances = [];
    private int _builtCount;
    private TlasInstanceData[] _builtLightInstances = [];
    private int _builtLightCount;
    private int _lightTlasRefitCount;
    private bool _tlasBlasesChanged;
    private bool _lightTlasBlasesChanged;
    private bool _disposed;

    /// <param name="sharesMeshesWith">Another manager of the same meshes, which must outlive this one. Both use and fill its BLASes.</param>
    public RtSceneManager(RtSceneManager? sharesMeshesWith = null)
    {
        _ownsMeshBlases = sharesMeshesWith is null;
        _meshBlases = sharesMeshesWith?._meshBlases ?? new RtMeshBlases();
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
    public int MaxBlasBuildsPerFrame { get; set; } = 64;

    /// <summary>Approximate scratch byte budget per frame across MeshPool and custom RT providers.</summary>
    public ulong MaxScratchBytesPerFrame { get; set; } = 8UL * 1024UL * 1024UL;

    /// <summary>Whether instances from <see cref="Scene3DData.TransparentScene" /> are also emitted into the TLAS.</summary>
    public bool IncludeTransparentScene { get; set; } = true;

    public int InstanceCount { get; private set; }
    public int LightInstanceCount { get; private set; }
    public int RecordCount { get; private set; }
    public int CachedMeshBlasCount => _meshBlases.Count;
    public bool HasBuiltTlas { get; private set; }
    public bool HasBuiltLightTlas { get; private set; }
    public bool LastLightTlasUpdated { get; private set; }
    public bool LastLightTlasSkipped { get; private set; }

    /// <summary>Whether the last frame had nothing left to build, so that rays see everything there is.</summary>
    public bool IsSettled { get; private set; }

    public bool TryGetMeshBlas(int meshId, out GpuAccelerationStructure? blas) => (blas = _meshBlases.Find(meshId)) is not null;

    /// <summary>
    ///     Runs BLAS compaction and builds missing <see cref="MeshPool" /> and <see cref="IRtGeometryProvider" /> BLASes
    ///     within the per-frame <see cref="RtBuildBudget" />.
    /// </summary>
    public void MaintainBlases(ICommandList commands, in Render3DContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        commands.CompactPendingBlases();

        var scene = context.Scene;
        var budget = new RtBuildBudget(MaxBlasBuildsPerFrame, MaxScratchBytesPerFrame);
        _meshBlases.Update(commands, scene.MeshPool);
        _meshBlases.Build(commands, scene.MeshPool, scene.OpaqueScene, ref budget);
        if (IncludeTransparentScene) _meshBlases.Build(commands, scene.MeshPool, scene.TransparentScene, ref budget);

        foreach (var custom in scene.CustomGeometry)
        {
            if (custom is IRtGeometryProvider provider)
                provider.PrepareRtGeometry(commands, in context, ref budget);
        }
        IsSettled = budget.BuildsUsed == 0;
        var blasesChanged = !IsSettled || _seenMeshVersion != _meshBlases.Version;
        _tlasBlasesChanged |= blasesChanged;
        _lightTlasBlasesChanged |= blasesChanged;
        _seenMeshVersion = _meshBlases.Version;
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
        if (lightShadows)
            _lightReach.Build(scene.Lights.Bounds, scene.Lights.Shades, context.Camera.Position, context.LightShadowDistance);

        CollectGpuSceneInstances(scene.MeshPool, scene.OpaqueScene, scene.Materials, lightShadows);
        if (IncludeTransparentScene)
            CollectGpuSceneInstances(scene.MeshPool, scene.TransparentScene, scene.Materials, lightShadows);

        foreach (var custom in scene.CustomGeometry)
        {
            if (custom is IRtGeometryProvider provider)
                provider.CollectRtInstances(in context, _collector);
        }

        InstanceCount = _collector.InstanceCount;
        LightInstanceCount = _collector.LightInstances.Length;
        RecordCount = _collector.RecordCount;

        // Never empty, as an empty buffer has no address to build from or bind.
        RecordBuffer.SetData(RecordCount > 0 ? _collector.Records : [default]);

        var instances = _collector.Instances;
        if (!HasBuiltTlas || _tlasBlasesChanged
            || !MemoryMarshal.AsBytes(instances).SequenceEqual(MemoryMarshal.AsBytes(_builtInstances.AsSpan(0, _builtCount))))
        {
            if (_builtInstances.Length < instances.Length)
                _builtInstances = new TlasInstanceData[Math.Max(instances.Length, _builtInstances.Length * 2)];
            instances.CopyTo(_builtInstances);
            _builtCount = instances.Length;
            Build(commands, Tlas, InstanceBuffer, instances, AccelerationStructureFlags.PreferFastTrace, update: false);
            HasBuiltTlas = true;
            _tlasBlasesChanged = false;
        }

        LastLightTlasUpdated = false;
        LastLightTlasSkipped = false;
        if (lightShadows)
        {
            var lightInstances = _collector.LightInstances;
            var builtLight = _builtLightInstances.AsSpan(0, _builtLightCount);
            if (HasBuiltLightTlas && !_lightTlasBlasesChanged
                && MemoryMarshal.AsBytes(lightInstances).SequenceEqual(MemoryMarshal.AsBytes(builtLight)))
            {
                LastLightTlasSkipped = true;
            }
            else
            {
                var canUpdate = HasBuiltLightTlas
                    && lightInstances.Length > 0
                    && _lightTlasRefitCount < MaxConsecutiveLightTlasRefits
                    && HasSameTopology(lightInstances, builtLight);

                if (_builtLightInstances.Length < lightInstances.Length)
                    _builtLightInstances = new TlasInstanceData[Math.Max(lightInstances.Length, _builtLightInstances.Length * 2)];
                lightInstances.CopyTo(_builtLightInstances);
                _builtLightCount = lightInstances.Length;

                Build(commands, LightTlas, LightInstanceBuffer, lightInstances, LightTlasFlags, update: canUpdate);
                HasBuiltLightTlas = true;
                _lightTlasBlasesChanged = false;
                _lightTlasRefitCount = canUpdate ? _lightTlasRefitCount + 1 : 0;
                LastLightTlasUpdated = canUpdate;
            }
        }

        static void Build(ICommandList commands, GpuAccelerationStructure tlas, GpuBuffer<TlasInstanceData> buffer,
            ReadOnlySpan<TlasInstanceData> instances, AccelerationStructureFlags flags, bool update)
        {
            buffer.SetData(instances.Length > 0 ? instances : [default]);
            commands.BuildTlas(tlas, buffer, instances.Length, flags, update);
        }
    }

    private static bool HasSameTopology(ReadOnlySpan<TlasInstanceData> current, ReadOnlySpan<TlasInstanceData> previous)
    {
        if (current.Length != previous.Length) return false;
        for (var i = 0; i < current.Length; i++)
        {
            ref readonly var a = ref current[i];
            ref readonly var b = ref previous[i];
            if (a.BlasDeviceAddress != b.BlasDeviceAddress
                || a.CustomIndexAndMask != b.CustomIndexAndMask
                || a.SbtOffsetAndFlags != b.SbtOffsetAndFlags)
                return false;
        }
        return true;
    }

    private void CollectGpuSceneInstances(MeshPool pool, GpuScene gpuScene, MaterialTable materials, bool lightShadows)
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
        var bounds = gpuScene.Bounds;
        var flags = gpuScene.Flags;

        for (var i = 0; i < count; i++)
        {
            var meshId = (int)meshIndices[i];
            if ((uint)meshId >= (uint)meshes.Count) continue;
            if (_meshBlases.Find(meshId) is not { DeviceAddress: not 0 } blas) continue;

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
            ref readonly var world = ref transforms[i];
            if (Vector3.Dot(world.Row0.Xyz, Vector3.Cross(world.Row1.Xyz, world.Row2.Xyz)) < 0f)
                instFlags |= GeometryInstanceFlags.TriangleFlipFacing;
            if ((int)matId < materials.Count)
            {
                var alphaMode = materials[(int)matId].AlphaMode;
                if (alphaMode == MaterialAlphaMode.Mask)
                {
                    rtFlags |= RtGeometryFlags.AlphaTested | RtGeometryFlags.DoubleSided;
                    instFlags |= GeometryInstanceFlags.TriangleFacingCullDisable | GeometryInstanceFlags.ForceNoOpaque;
                }
                else if (alphaMode == MaterialAlphaMode.Blend)
                {
                    rtFlags |= RtGeometryFlags.ThinDielectric | RtGeometryFlags.DoubleSided;
                    instFlags |= GeometryInstanceFlags.TriangleFacingCullDisable | GeometryInstanceFlags.ForceNoOpaque;
                }
            }

            var tlasInst = RtGeometryRecord.CreateTlasInstance(
                in world,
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

            var inLightTlas = lightShadows
                && (rayMask & RtRayMask.LightShadows) != 0
                && _lightReach.Intersects(in bounds[i]);
            _collector.AddInstance(tlasInst, in record, includeInLightTlas: inLightTlas);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsMeshBlases) _meshBlases.Dispose();
        Tlas.Dispose();
        LightTlas.Dispose();
        InstanceBuffer.Dispose();
        LightInstanceBuffer.Dispose();
        RecordBuffer.Dispose();
    }
}
