using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D;
using Sundex.Reactive;

namespace Sundex.Components.Tests;

[Collection("VulkanGpu")]
public class RtSceneManagerTests(ITestOutputHelper output)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ProbeResult
    {
        public uint Hit;
        public uint Kind;
        public uint Flags;
        public uint MaterialId;
        public float NormalX;
        public float NormalY;
        public float NormalZ;
        public float HitT;
    }

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private sealed class TwoGeometryCustomProvider : ICustomGeometry3D, IRtGeometryProvider, IDisposable
    {
        private readonly GpuBuffer<RtVertex> _verts = new(BufferUsage.Storage | BufferUsage.Vertex | BufferUsage.AccelerationStructureBuildInput);
        private readonly GpuBuffer<ushort> _indices = new(BufferUsage.Storage | BufferUsage.Index | BufferUsage.AccelerationStructureBuildInput);
        private readonly GpuAccelerationStructure _blas = new(topLevel: false);
        private bool _built;

        public TwoGeometryCustomProvider()
        {
            var upNormal = RtVertex.PackOctNormal(Vector3.UnitZ);
            var leafNormal = RtVertex.PackOctNormal(Vector3.Normalize(new Vector3(0f, 0.6f, 0.8f)));
            var uv = RtVertex.PackHalfUV(new Vector2(0.5f, 0.5f));
            var tint = RtVertex.PackTintAo(255, 255, 255, 255);

            // Geometry 0 (TreeStem): triangle centered around (-4, 0, 0) facing +Z
            // Geometry 1 (TreeLeaf): triangle centered around (+4, 0, 0) facing (0, 0.6, 0.8)
            _verts.SetData([
                new RtVertex { Position = new Vector3(-5f, -1f, 0f), PackedOctNormal = upNormal, PackedHalfUV = uv, PackedTintAo = tint },
                new RtVertex { Position = new Vector3(-3f, -1f, 0f), PackedOctNormal = upNormal, PackedHalfUV = uv, PackedTintAo = tint },
                new RtVertex { Position = new Vector3(-4f,  1f, 0f), PackedOctNormal = upNormal, PackedHalfUV = uv, PackedTintAo = tint },
                new RtVertex { Position = new Vector3( 3f, -1f, 0f), PackedOctNormal = leafNormal, PackedHalfUV = uv, PackedTintAo = tint },
                new RtVertex { Position = new Vector3( 5f, -1f, 0f), PackedOctNormal = leafNormal, PackedHalfUV = uv, PackedTintAo = tint },
                new RtVertex { Position = new Vector3( 4f,  1f, 0f), PackedOctNormal = leafNormal, PackedHalfUV = uv, PackedTintAo = tint }
            ]);
            _indices.SetData([0, 1, 2, 0, 1, 2]);
        }

        public bool IsBuilt => _built;
        public GpuAccelerationStructure Blas => _blas;

        public void PrepareRtGeometry(ICommandList commands, in Render3DContext context, ref RtBuildBudget budget)
        {
            if (_built) return;
            if (!budget.CanBuild(64UL * 1024UL)) return;

            var stride = Marshal.SizeOf<RtVertex>();
            var geom0 = new BlasTriangleGeometry(
                VertexBuffer: _verts,
                VertexByteOffset: 0,
                VertexStride: stride,
                MaxVertexIndex: 2,
                IndexBuffer: _indices,
                IndexByteOffset: 0,
                PrimitiveCount: 1,
                Index16: true,
                Opaque: true);
            var geom1 = new BlasTriangleGeometry(
                VertexBuffer: _verts,
                VertexByteOffset: (ulong)(3 * stride),
                VertexStride: stride,
                MaxVertexIndex: 2,
                IndexBuffer: _indices,
                IndexByteOffset: 3 * sizeof(ushort),
                PrimitiveCount: 1,
                Index16: true,
                Opaque: false);

            commands.BuildBlas(_blas, [geom0, geom1],
                AccelerationStructureFlags.PreferFastTrace | AccelerationStructureFlags.AllowCompaction);
            commands.RequestBlasCompaction(_blas);
            budget.RecordBuild(64UL * 1024UL);
            _built = true;
        }

        public void CollectRtInstances(in Render3DContext context, RtInstanceCollector collector)
        {
            if (!_built || _blas.DeviceAddress == 0) return;

            var inst = RtGeometryRecord.CreateTlasInstance(
                Matrix4.Identity,
                _blas.DeviceAddress,
                customIndex: 0u,
                mask: RtRayMask.TreeStem | RtRayMask.TreeLeaf);

            var rec0 = new RtGeometryRecord
            {
                PositionAddr = _verts.DeviceAddress,
                AttributeAddr = 0,
                IndexAddr = _indices.DeviceAddress,
                FirstVertex = 0,
                FirstIndex = 0,
                MaterialId = 101u,
                KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.TreeStem, RtGeometryFlags.Index16)
            };
            var rec1 = new RtGeometryRecord
            {
                PositionAddr = _verts.DeviceAddress,
                AttributeAddr = 0,
                IndexAddr = _indices.DeviceAddress,
                FirstVertex = 3,
                FirstIndex = 3,
                MaterialId = 202u,
                KindAndFlags = RtGeometryRecord.PackKindAndFlags(
                    RtGeometryKind.TreeLeaf,
                    RtGeometryFlags.Index16 | RtGeometryFlags.DoubleSided | RtGeometryFlags.ThinTransmissive)
            };

            collector.AddInstance(inst, [rec0, rec1]);
        }

        public void Dispose()
        {
            _blas.Dispose();
            _verts.Dispose();
            _indices.Dispose();
        }
    }

    private static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    private static bool IsOpenGlForced() =>
        string.Equals(SundexEnvironment.RenderBackend, "OpenGL",
            StringComparison.OrdinalIgnoreCase);

    private static void AssertNoValidationWarningsOrErrors(CaptureSink sink)
    {
        var problems = sink.Events
            .Where(e =>
            {
                if (e.Level >= LogEventLevel.Warning) return true;
                var msg = e.RenderMessage();
                return msg.Contains("Validation Error", StringComparison.OrdinalIgnoreCase)
                       || msg.Contains("Validation Warning", StringComparison.OrdinalIgnoreCase)
                       || msg.Contains("DebugUtilsMessageSeverityWarningBitExt", StringComparison.Ordinal)
                       || msg.Contains("DebugUtilsMessageSeverityErrorBitExt", StringComparison.Ordinal);
            })
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected Vulkan validation warnings/errors:\n" + string.Join('\n', problems));
    }

    private static (NativeWindow Window, IGraphicsDevice Device, CaptureSink Sink) CreateVulkanDevice(string title)
    {
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var sink = new CaptureSink();
        var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        var nws = new NativeWindowSettings
        {
            ClientSize = new Vector2i(128, 128),
            Title = title,
            StartVisible = false
        };
        backend.ConfigureWindow(nws);
        var window = new NativeWindow(nws);
        var device = backend.CreateDevice(window, logger);
        return (window, device, sink);
    }

    private static string FindRender3DShaderDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Engine", "Sundex.Render3D", "Assets", "Shaders");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Engine/Sundex.Render3D/Assets/Shaders.");
    }

    [Fact]
    public void RtVertex_And_RtGeometryRecord_HaveExactStd430ByteLayouts()
    {
        Assert.Equal(24, Marshal.SizeOf<RtVertex>());
        Assert.Equal(0, (int)Marshal.OffsetOf<RtVertex>(nameof(RtVertex.Position)));
        Assert.Equal(12, (int)Marshal.OffsetOf<RtVertex>(nameof(RtVertex.PackedOctNormal)));
        Assert.Equal(16, (int)Marshal.OffsetOf<RtVertex>(nameof(RtVertex.PackedHalfUV)));
        Assert.Equal(20, (int)Marshal.OffsetOf<RtVertex>(nameof(RtVertex.PackedTintAo)));

        Assert.Equal(80, Marshal.SizeOf<RtGeometryRecord>());
        Assert.Equal(0, (int)Marshal.OffsetOf<RtGeometryRecord>(nameof(RtGeometryRecord.PositionAddr)));
        Assert.Equal(8, (int)Marshal.OffsetOf<RtGeometryRecord>(nameof(RtGeometryRecord.AttributeAddr)));
        Assert.Equal(16, (int)Marshal.OffsetOf<RtGeometryRecord>(nameof(RtGeometryRecord.IndexAddr)));
        Assert.Equal(24, (int)Marshal.OffsetOf<RtGeometryRecord>(nameof(RtGeometryRecord.FirstVertex)));
        Assert.Equal(28, (int)Marshal.OffsetOf<RtGeometryRecord>(nameof(RtGeometryRecord.FirstIndex)));
        Assert.Equal(32, (int)Marshal.OffsetOf<RtGeometryRecord>(nameof(RtGeometryRecord.MaterialId)));
        Assert.Equal(36, (int)Marshal.OffsetOf<RtGeometryRecord>(nameof(RtGeometryRecord.KindAndFlags)));
        Assert.Equal(40, (int)Marshal.OffsetOf<RtGeometryRecord>(nameof(RtGeometryRecord.Pad0)));
        Assert.Equal(44, (int)Marshal.OffsetOf<RtGeometryRecord>(nameof(RtGeometryRecord.Pad1)));
        Assert.Equal(48, (int)Marshal.OffsetOf<RtGeometryRecord>(nameof(RtGeometryRecord.DequantScale)));
        Assert.Equal(64, (int)Marshal.OffsetOf<RtGeometryRecord>(nameof(RtGeometryRecord.DequantOffset)));

        var packed = RtGeometryRecord.PackKindAndFlags(
            RtGeometryKind.TreeLeaf,
            RtGeometryFlags.Index16 | RtGeometryFlags.DoubleSided | RtGeometryFlags.ThinTransmissive | RtGeometryFlags.AlphaTested,
            extra: 0xAB);
        Assert.Equal(RtGeometryKind.TreeLeaf, RtGeometryRecord.UnpackKind(packed));
        Assert.Equal(
            RtGeometryFlags.Index16 | RtGeometryFlags.DoubleSided | RtGeometryFlags.ThinTransmissive | RtGeometryFlags.AlphaTested,
            RtGeometryRecord.UnpackFlags(packed));
        Assert.Equal((byte)0xAB, RtGeometryRecord.UnpackExtra(packed));

        // Verify OpenTK row-vector Matrix4 -> Vulkan 3x4 row-major transpose equivalence.
        var m = Matrix4.CreateScale(2f, 0.5f, 3f) *
                Matrix4.CreateRotationY(0.7f) *
                Matrix4.CreateTranslation(10f, -4f, 7f);
        var inst = RtGeometryRecord.CreateTlasInstance(in m, blasDeviceAddress: 0x1234UL, customIndex: 5u, mask: RtRayMask.MeshPool);
        var local = new Vector3(1.5f, -2.25f, 0.75f);
        var expected = Vector3.TransformPosition(local, m);
        var v4 = new Vector4(local, 1f);
        var actual = new Vector3(Vector4.Dot(inst.Row0, v4), Vector4.Dot(inst.Row1, v4), Vector4.Dot(inst.Row2, v4));
        Assert.InRange(MathF.Abs(actual.X - expected.X), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(actual.Y - expected.Y), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(actual.Z - expected.Z), 0f, 1e-4f);
    }

    [Fact]
    public void RtInstanceCollector_AssignsExactRecordBaseIndices_AndPreservesRayMasks()
    {
        var collector = new RtInstanceCollector();

        var i0 = TlasInstanceData.Identity(0x1000UL, customIndex: 999u, mask: RtRayMask.MeshPool);
        var i1 = TlasInstanceData.Identity(0x2000UL, customIndex: 888u, mask: RtRayMask.TreeStem | RtRayMask.TreeLeaf);
        var i2 = TlasInstanceData.Identity(0x3000UL, customIndex: 777u, mask: RtRayMask.Terrain);

        var rMesh = new RtGeometryRecord { MaterialId = 1u, KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.MeshPool) };
        var rStem = new RtGeometryRecord { MaterialId = 2u, KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.TreeStem) };
        var rLeaf = new RtGeometryRecord { MaterialId = 3u, KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.TreeLeaf) };
        var rTerr = new RtGeometryRecord { MaterialId = 4u, KindAndFlags = RtGeometryRecord.PackKindAndFlags(RtGeometryKind.Terrain) };

        collector.AddInstance(i0, in rMesh);
        collector.AddInstance(i1, [rStem, rLeaf]);
        collector.AddInstance(i2, in rTerr);

        Assert.Equal(3, collector.InstanceCount);
        Assert.Equal(4, collector.RecordCount);

        var insts = collector.Instances;
        var recs = collector.Records;
        Assert.Equal(0u, insts[0].CustomIndexAndMask & 0x00FF_FFFFu);
        Assert.Equal(RtRayMask.MeshPool, (byte)(insts[0].CustomIndexAndMask >> 24));
        Assert.Equal(1u, insts[1].CustomIndexAndMask & 0x00FF_FFFFu);
        Assert.Equal((byte)(RtRayMask.TreeStem | RtRayMask.TreeLeaf), (byte)(insts[1].CustomIndexAndMask >> 24));
        Assert.Equal(3u, insts[2].CustomIndexAndMask & 0x00FF_FFFFu);
        Assert.Equal(RtRayMask.Terrain, (byte)(insts[2].CustomIndexAndMask >> 24));

        Assert.Equal(1u, recs[0].MaterialId);
        Assert.Equal(2u, recs[1].MaterialId);
        Assert.Equal(3u, recs[2].MaterialId);
        Assert.Equal(4u, recs[3].MaterialId);
    }

    [Fact]
    public void RtInstanceCollector_LeansOnlyWhatTheLightsSee()
    {
        var collector = new RtInstanceCollector();
        var record = new RtGeometryRecord();
        collector.AddInstance(TlasInstanceData.Identity(0x1000UL, mask: RtRayMask.TreeStem), in record, new Vector2(0.5f, -0.25f));
        collector.AddInstance(TlasInstanceData.Identity(0x2000UL, mask: RtRayMask.TreeStemDetail), in record, new Vector2(0.5f, -0.25f));
        collector.AddInstance(TlasInstanceData.Identity(0x3000UL, mask: RtRayMask.MeshPool), in record);

        Assert.Equal([0x1000UL, 0x3000UL], collector.Instances.ToArray().Select(i => i.BlasDeviceAddress));
        Assert.Equal([0x2000UL, 0x3000UL], collector.LightInstances.ToArray().Select(i => i.BlasDeviceAddress));
        Assert.Equal(new Vector4(1f, 0f, 0f, 0f), collector.Instances[0].Row0);
        // A point 4 m up moves 2 m along x and -1 m along z.
        var leaning = collector.LightInstances[0];
        var top = new Vector4(0f, 4f, 0f, 1f);
        Assert.Equal(new Vector3(2f, 4f, -1f),
            new Vector3(Vector4.Dot(leaning.Row0, top), Vector4.Dot(leaning.Row1, top), Vector4.Dot(leaning.Row2, top)));
        Assert.Equal(1u, leaning.CustomIndexAndMask & 0x00FF_FFFFu);
    }

    [Fact]
    public void RtBuildBudget_EnforcesBuildAndScratchLimits_WithoutStarvingFirstBuild()
    {
        var budget = new RtBuildBudget(maxBlasBuildsPerFrame: 2, maxScratchBytesPerFrame: 1024);
        Assert.True(budget.CanBuild(4096)); // First build never starves even if larger than scratch budget
        budget.RecordBuild(4096);
        Assert.Equal(1, budget.RemainingBuilds);
        Assert.Equal(0UL, budget.RemainingScratchBytes);
        Assert.False(budget.CanBuild(1)); // Scratch exhausted for subsequent builds

        var b2 = new RtBuildBudget(maxBlasBuildsPerFrame: 2, maxScratchBytesPerFrame: 1024);
        Assert.True(b2.CanBuild(256));
        b2.RecordBuild(256);
        Assert.True(b2.CanBuild(256));
        b2.RecordBuild(256);
        Assert.False(b2.CanBuild(1)); // Max builds reached
    }

    [Fact]
    public void RtSceneManager_MultiMeshAndCustomProvider_ShadesExactWorldNormalsAndKinds()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        Assert.SkipUnless(!IsOpenGlForced(), "OpenGL backend forced; skipping Vulkan RayQuery test.");
        GLFWProvider.CheckForMainThread = false;
        Assert.SkipUnless(new VulkanBackend(DeviceRequirements.Renderer3D).Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var tempDir = Directory.CreateTempSubdirectory("sundex-rt-phase2-scene-");
        try
        {
            var (win, dev, sink) = CreateVulkanDevice("RtSceneManagerIntegration");
            using (win)
            using (dev)
            {
                if (!dev.Capabilities.SupportsRayQuery || !dev.Capabilities.SupportsAccelerationStructure)
                    return;

                var shaderPath = Path.Combine(tempDir.FullName, "rt_scene_probe.slang");
                File.WriteAllText(shaderPath, """
                    import r3d_rt_common;

                    struct ProbeResult
                    {
                        uint hit;
                        uint kind;
                        uint flags;
                        uint materialId;
                        float normalX;
                        float normalY;
                        float normalZ;
                        float hitT;
                    };

                    [[vk::binding(0, 0)]] RaytracingAccelerationStructure SceneTlas;
                    [[vk::binding(1, 0)]] StructuredBuffer<RtGeometryRecord> RtRecords;
                    [[vk::binding(2, 0)]] RWStructuredBuffer<ProbeResult> OutResults;

                    [shader("compute")]
                    [numthreads(4, 1, 1)]
                    void computeMain(uint3 tid : SV_DispatchThreadID)
                    {
                        // 4 probes shooting along -Z from z = +5:
                        // 0: (0, 0, 5)  -> rotated/scaled MeshPool box at (0, 0, 0)
                        // 1: (0, 4, 5)  -> MeshPool sphere at (0, 4, 0)
                        // 2: (-4, 0, 5) -> custom provider geom 0 (TreeStem, RtVertex, Index16)
                        // 3: (+4, 0, 5) -> custom provider geom 1 (TreeLeaf, RtVertex, Index16)
                        float3 origins[4] = {
                            float3( 0.0, 0.0, 5.0),
                            float3( 0.0, 4.0, 5.0),
                            float3(-4.0, 0.0, 5.0),
                            float3( 4.0, 0.0, 5.0)
                        };

                        uint idx = tid.x;
                        RayDesc ray;
                        ray.Origin = origins[idx];
                        ray.Direction = float3(0.0, 0.0, -1.0);
                        ray.TMin = 0.001;
                        ray.TMax = 50.0;

                        RayQuery<RAY_FLAG_NONE> q;
                        q.TraceRayInline(SceneTlas, RAY_FLAG_NONE, RT_MASK_ALL, ray);
                        while (q.Proceed())
                        {
                            if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
                                q.CommitNonOpaqueTriangleHit();
                        }

                        ProbeResult r;
                        r.hit = 0u;
                        r.kind = 0u;
                        r.flags = 0u;
                        r.materialId = 0u;
                        r.normalX = 0.0;
                        r.normalY = 0.0;
                        r.normalZ = 0.0;
                        r.hitT = 0.0;

                        if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
                        {
                            uint recIdx = q.CommittedInstanceID() + q.CommittedGeometryIndex();
                            RtGeometryRecord rec = RtRecords[recIdx];
                            float3 worldPos;
                            float3 worldN = RtInterpolateHitNormal(
                                rec,
                                q.CommittedPrimitiveIndex(),
                                q.CommittedTriangleBarycentrics(),
                                q.CommittedObjectToWorld3x4(),
                                worldPos);

                            r.hit = 1u;
                            r.kind = RtRecordKind(rec);
                            r.flags = RtRecordFlags(rec);
                            r.materialId = rec.MaterialId;
                            r.normalX = worldN.x;
                            r.normalY = worldN.y;
                            r.normalZ = worldN.z;
                            r.hitT = q.CommittedRayT();
                        }

                        OutResults[idx] = r;
                    }
                    """);

                var bundle = ShaderBundleCompiler.Compile(shaderPath, new ShaderCompileOptions
                {
                    IncludeDirectories = [FindRender3DShaderDir()]
                });
                using var shader = new Shader(null, "rt_scene_probe", bundle);
                var pipe = new ComputePipeline(shader);

                using var scene = new Scene3DData
                {
                    MeshPool = new MeshPool(),
                    OpaqueScene = new GpuScene(16),
                    TransparentScene = new GpuScene(4),
                    Materials = new MaterialTable(),
                    Lights = new LightTable(),
                    Textures = []
                };

                var matBox = scene.Materials.Add(new MaterialRecord { BaseColorFactor = Vector4.One, EmissiveAndRoughness = new Vector4(0, 0, 0, 0.5f) });
                var matSphere = scene.Materials.Add(new MaterialRecord { BaseColorFactor = Vector4.One, EmissiveAndRoughness = new Vector4(0, 0, 0, 0.5f) });

                var boxMesh = scene.MeshPool.Add(ProceduralSceneBuilder.CreateBoxMesh(2f, 2f, 2f));
                var sphereMesh = scene.MeshPool.Add(ProceduralSceneBuilder.CreateSphereMesh(1f, 24, 16));

                // Non-uniformly scaled & rotated box at origin (45° around Y, scale (2, 1, 0.5)):
                // Ray along -Z through (0, 0, 5) hits the rotated +Z face whose local normal is (0, 0, 1).
                var boxTransform = Matrix4.CreateScale(2f, 1f, 0.5f) * Matrix4.CreateRotationY(MathHelper.PiOver4);
                scene.OpaqueScene.AddInstance(boxTransform, boxMesh, matBox);
                scene.OpaqueScene.AddInstance(Matrix4.CreateTranslation(0f, 4f, 0f), sphereMesh, matSphere);

                var customProvider = new TwoGeometryCustomProvider();
                scene.CustomGeometry.Add(customProvider);

                using var rtScene = new RtSceneManager { MaxBlasBuildsPerFrame = 2 };
                var camera = new PerspectiveCamera(new Vector3(0f, 0f, 5f), (128, 128));
                var context = new Render3DContext
                {
                    Camera = camera,
                    Scene = scene,
                    View = camera.GetViewMatrix(),
                    ViewProjection = camera.GetVPMatrix(),
                    PrevViewProjection = camera.GetVPMatrix(),
                    ScreenProj = new Vector4(128, 128, 1, 1),
                    CascadeViewProjections = ReadOnlyMemory<Matrix4>.Empty,
                    Time = 0f,
                    DeltaTime = 1f / 60f,
                    FrameIndex = 1,
                    Samples = 1
                };

                // Frame 1: budget=2 builds the 2 MeshPool BLASes, defers customProvider to Frame 2.
                {
                    var cmd = dev.BeginFrame();
                    scene.MeshPool.SyncToGpu(cmd);
                    scene.OpaqueScene.SyncToGpu(cmd);
                    scene.Materials.SyncToGpu(cmd);
                    rtScene.MaintainBlases(cmd, in context);
                    rtScene.BuildTlas(cmd, in context);
                    dev.EndFrame();
                }
                Assert.Equal(2, rtScene.CachedMeshBlasCount);
                Assert.False(customProvider.IsBuilt);
                Assert.Equal(2, rtScene.InstanceCount);
                Assert.Equal(2, rtScene.RecordCount);

                // Frame 2: builds customProvider BLAS (2 geometries) -> 3 instances, 4 records!
                {
                    var cmd = dev.BeginFrame();
                    rtScene.MaintainBlases(cmd, in context);
                    rtScene.BuildTlas(cmd, in context);
                    dev.EndFrame();
                }
                Assert.True(customProvider.IsBuilt);
                Assert.Equal(3, rtScene.InstanceCount);
                Assert.Equal(4, rtScene.RecordCount);

                // Pump 3 more frames so async compaction completes for all BLASes.
                for (var f = 0; f < 3; f++)
                {
                    var cmd = dev.BeginFrame();
                    rtScene.MaintainBlases(cmd, in context);
                    rtScene.BuildTlas(cmd, in context);
                    dev.EndFrame();
                }
                Assert.True(rtScene.TryGetMeshBlas(boxMesh.Id, out var boxBlas) && boxBlas!.IsCompacted);
                Assert.True(rtScene.TryGetMeshBlas(sphereMesh.Id, out var sphereBlas) && sphereBlas!.IsCompacted);
                Assert.True(customProvider.Blas.IsCompacted);
                Assert.True(rtScene.IsSettled);

                // A freed mesh takes only its own BLAS along, and a second manager has nothing to build again.
                var spare = scene.MeshPool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
                scene.MeshPool.Free(spare);
                using (var second = new RtSceneManager(rtScene))
                {
                    var cmd = dev.BeginFrame();
                    second.MaintainBlases(cmd, in context);
                    second.BuildTlas(cmd, in context);
                    dev.EndFrame();
                    Assert.True(second.IsSettled);
                    Assert.Equal(3, second.InstanceCount);
                }
                Assert.True(rtScene.TryGetMeshBlas(boxMesh.Id, out var kept) && ReferenceEquals(kept, boxBlas));

                var outBytes = Marshal.SizeOf<ProbeResult>() * 4;
                using var outputBuffer = new GpuOnlyBuffer(BufferUsage.Storage, outBytes);
                using var readback = new ReadbackBuffer(outBytes);

                {
                    var cmd = dev.BeginFrame();
                    rtScene.MaintainBlases(cmd, in context);
                    rtScene.BuildTlas(cmd, in context);
                    cmd.SetComputePipeline(pipe);
                    cmd.SetAccelerationStructure(0, rtScene.Tlas);
                    cmd.SetStorageBuffer(1, rtScene.RecordBuffer, writable: false);
                    cmd.SetStorageBuffer(2, outputBuffer, writable: true);
                    cmd.Dispatch(1, 1, 1);
                    cmd.CopyToReadback(outputBuffer, 0, readback, outBytes);
                    dev.EndFrame();
                }

                var raw = new byte[outBytes];
                var got = false;
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    if (readback.TryRead(raw, out _)) { got = true; break; }
                    var cmd = dev.BeginFrame();
                    cmd.CompactPendingBlases();
                    dev.EndFrame();
                }
                Assert.True(got, "Timed out waiting for RT scene probe readback.");

                var results = MemoryMarshal.Cast<byte, ProbeResult>(raw);
                for (var i = 0; i < 4; i++)
                {
                    output.WriteLine(
                        $"Probe {i}: hit={results[i].Hit} kind={results[i].Kind} flags=0x{results[i].Flags:X} mat={results[i].MaterialId} N=({results[i].NormalX:F3},{results[i].NormalY:F3},{results[i].NormalZ:F3}) t={results[i].HitT:F3}");
                }

                // Probe 0: rotated & non-uniformly scaled MeshPool box.
                // Verify world normal matches cofactor(boxTransform) * localFaceNormal (facing +Z/+X or +Z/-X).
                Assert.Equal(1u, results[0].Hit);
                Assert.Equal((uint)RtGeometryKind.MeshPool, results[0].Kind);
                Assert.Equal(matBox, results[0].MaterialId);
                var n0 = new Vector3(results[0].NormalX, results[0].NormalY, results[0].NormalZ);
                Assert.InRange(n0.Length, 0.99f, 1.01f);
                Assert.True(n0.Z > 0.5f, $"Expected box front-facing normal to point toward +Z, got {n0}");
                Assert.InRange(MathF.Abs(n0.Y), 0f, 0.02f);

                // Probe 1: MeshPool sphere at (0, 4, 0), radius 1 -> hit at (0, 4, 1), t = 4, N = (0, 0, 1).
                Assert.Equal(1u, results[1].Hit);
                Assert.Equal((uint)RtGeometryKind.MeshPool, results[1].Kind);
                Assert.Equal(matSphere, results[1].MaterialId);
                Assert.InRange(results[1].HitT, 3.95f, 4.05f);
                Assert.InRange(results[1].NormalX, -0.05f, 0.05f);
                Assert.InRange(results[1].NormalY, -0.05f, 0.05f);
                Assert.InRange(results[1].NormalZ, 0.95f, 1.01f);

                // Probe 2: Custom provider Geometry 0 (TreeStem, RtVertex, Index16) -> t = 5, N = (0, 0, 1).
                Assert.Equal(1u, results[2].Hit);
                Assert.Equal((uint)RtGeometryKind.TreeStem, results[2].Kind);
                Assert.Equal((uint)RtGeometryFlags.Index16, results[2].Flags);
                Assert.Equal(101u, results[2].MaterialId);
                Assert.InRange(results[2].HitT, 4.99f, 5.01f);
                Assert.InRange(results[2].NormalZ, 0.99f, 1.01f);

                // Probe 3: Custom provider Geometry 1 (TreeLeaf, RtVertex, Index16 | DoubleSided | ThinTransmissive).
                Assert.Equal(1u, results[3].Hit);
                Assert.Equal((uint)RtGeometryKind.TreeLeaf, results[3].Kind);
                Assert.Equal((uint)(RtGeometryFlags.Index16 | RtGeometryFlags.DoubleSided | RtGeometryFlags.ThinTransmissive), results[3].Flags);
                Assert.Equal(202u, results[3].MaterialId);
                Assert.InRange(results[3].HitT, 4.99f, 5.01f);
                Assert.InRange(results[3].NormalY, 0.59f, 0.61f);
                Assert.InRange(results[3].NormalZ, 0.79f, 0.81f);
            }

            AssertNoValidationWarningsOrErrors(sink);
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public void ReferenceRenderer3D_RtDebugModes_RenderCleanlyAndRespectCapabilities()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        Assert.SkipUnless(!IsOpenGlForced(), "OpenGL backend forced; skipping Vulkan RayQuery test.");
        GLFWProvider.CheckForMainThread = false;
        Assert.SkipUnless(new VulkanBackend(DeviceRequirements.Renderer3D).Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var (win, dev, sink) = CreateVulkanDevice("ReferenceRenderer3DRtDebug");
        using (win)
        using (dev)
        {
            using var renderer = new ReferenceRenderer3D(dev);
            using var scene = ProceduralSceneBuilder.BuildArchitecturalScene(dev);
            using var target = new GPUTexture
            {
                Width = 128,
                Height = 128,
                Format = TextureFormat.Rgba8Unorm,
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            var camera = new PerspectiveCamera(new Vector3(0f, 3f, 14f), (128, 128));
            camera.Front = Vector3.Normalize(new Vector3(0f, -0.1f, -1f));
            camera.UpdateMatrix();

            var expectedRt = dev.Capabilities.SupportsRayQuery && dev.Capabilities.SupportsAccelerationStructure;
            Assert.Equal(expectedRt, renderer.SupportsRayTracing);
            if (!expectedRt)
            {
                Assert.Null(renderer.RtScene);
                renderer.RtGiEnabled = true;
                renderer.RtDebugMode = RtDebugMode.PrimaryNormals;
                var cmd = dev.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                dev.EndFrame();
            }
            else
            {
                Assert.NotNull(renderer.RtScene);
                renderer.RtDebugMode = RtDebugMode.PrimaryNormals;
                for (var f = 0; f < 3; f++)
                {
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                    dev.EndFrame();
                }
                Assert.True(renderer.RtScene!.HasBuiltTlas);
                Assert.True(renderer.RtScene.InstanceCount > 0);
                Assert.Equal(renderer.RtScene.InstanceCount, renderer.RtScene.RecordCount);

                renderer.RtDebugMode = RtDebugMode.GeometryKind;
                {
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                    dev.EndFrame();
                }
            }
        }

        AssertNoValidationWarningsOrErrors(sink);
    }

    [Fact]
    public void ReferenceRenderer3D_Phase5RadianceCache_RendersCleanlyWithMsaaAndRespectsCapabilities()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        Assert.SkipUnless(!IsOpenGlForced(), "OpenGL backend forced; skipping Vulkan RayQuery test.");
        GLFWProvider.CheckForMainThread = false;
        Assert.SkipUnless(new VulkanBackend(DeviceRequirements.Renderer3D).Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var (win, dev, sink) = CreateVulkanDevice("ReferenceRenderer3DPhase5Cache");
        using (win)
        using (dev)
        {
            using var renderer = new ReferenceRenderer3D(dev) { Samples = 4 };
            using var scene = ProceduralSceneBuilder.BuildArchitecturalScene(dev);
            using var target = new GPUTexture
            {
                Width = 128,
                Height = 128,
                Format = TextureFormat.Rgba8Unorm,
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            var camera = new PerspectiveCamera(new Vector3(0f, 3f, 14f), (128, 128));
            camera.Front = Vector3.Normalize(new Vector3(0f, -0.1f, -1f));
            camera.UpdateMatrix();

            var expectedRt = dev.Capabilities.SupportsRayQuery && dev.Capabilities.SupportsAccelerationStructure;
            Assert.Equal(expectedRt, renderer.SupportsRayTracing);
            if (!expectedRt)
            {
                Assert.Null(renderer.RtCache);
                renderer.RtGiEnabled = true;
                var cmd = dev.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                dev.EndFrame();
            }
            else
            {
                Assert.NotNull(renderer.RtCache);
                Assert.False(renderer.RtCache!.IsInitialized);

                // Off frame must keep cache uninitialized (zero VRAM allocated).
                renderer.RtGiEnabled = false;
                {
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                    dev.EndFrame();
                }
                Assert.False(renderer.RtCache.IsInitialized);

                // Enable Phase 5 RTGI across 5 frames (4x MSAA) to exercise seed -> evict -> update -> forward BDA lookup.
                renderer.RtGiEnabled = true;
                for (var f = 0; f < 5; f++)
                {
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                    dev.EndFrame();
                }
                Assert.True(renderer.RtCache.IsInitialized);
                Assert.NotEqual(0UL, renderer.RtCache.HashKeyLo.DeviceAddress);
                Assert.NotEqual(0UL, renderer.RtCache.HashKeyHi.DeviceAddress);
                Assert.NotEqual(0UL, renderer.RtCache.CellData.DeviceAddress);

                // Also verify Samples = 1 path (_hHiZDepth == _hDepth) with RTGI live.
                renderer.Samples = 1;
                for (var f = 0; f < 2; f++)
                {
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                    dev.EndFrame();
                }

                // Clean runtime toggle back off.
                renderer.RtGiEnabled = false;
                {
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                    dev.EndFrame();
                }
            }
        }

        AssertNoValidationWarningsOrErrors(sink);
    }

    [Fact]
    public void ReferenceRenderer3D_Phase6FinalGather_RendersAndSwitchesQualityCleanlyWithMsaa()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        Assert.SkipUnless(!IsOpenGlForced(), "OpenGL backend forced; skipping Vulkan RayQuery test.");
        GLFWProvider.CheckForMainThread = false;
        Assert.SkipUnless(new VulkanBackend(DeviceRequirements.Renderer3D).Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var (win, dev, sink) = CreateVulkanDevice("ReferenceRenderer3DPhase6FinalGather");
        using (win)
        using (dev)
        {
            using var renderer = new ReferenceRenderer3D(dev) { Samples = 4 };
            using var scene = ProceduralSceneBuilder.BuildArchitecturalScene(dev);
            using var target = new GPUTexture
            {
                Width = 128,
                Height = 128,
                Format = TextureFormat.Rgba8Unorm,
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            using var resizedTarget = new GPUTexture
            {
                Width = 160,
                Height = 120,
                Format = TextureFormat.Rgba8Unorm,
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            var camera = new PerspectiveCamera(new Vector3(0f, 3f, 14f), (128, 128));
            camera.Front = Vector3.Normalize(new Vector3(0f, -0.1f, -1f));
            camera.UpdateMatrix();

            var expectedRt = dev.Capabilities.SupportsRayQuery && dev.Capabilities.SupportsAccelerationStructure;
            Assert.Equal(expectedRt, renderer.SupportsRayTracing);
            if (!expectedRt)
            {
                Assert.Null(renderer.RtFinalGather);
                renderer.RtGiQuality = RtGiQuality.FinalGatherHalfRes;
                Assert.True(renderer.RtGiEnabled);
                var cmd = dev.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                dev.EndFrame();
            }
            else
            {
                Assert.NotNull(renderer.RtFinalGather);
                Assert.False(renderer.RtFinalGather!.IsAllocated);

                // Verify RtGiQuality <-> RtGiEnabled synchronization.
                renderer.RtGiQuality = RtGiQuality.Off;
                Assert.False(renderer.RtGiEnabled);
                renderer.RtGiEnabled = true;
                Assert.Equal(RtGiQuality.CacheOnly, renderer.RtGiQuality);

                // CacheOnly frame must NOT allocate Phase 6 final-gather targets.
                {
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                    dev.EndFrame();
                }
                Assert.False(renderer.RtFinalGather.IsAllocated);

                // HalfRes 4x MSAA over 5 frames with camera motion to exercise temporal reprojection & upsample.
                renderer.RtGiQuality = RtGiQuality.FinalGatherHalfRes;
                Assert.True(renderer.RtGiEnabled);
                for (var f = 0; f < 5; f++)
                {
                    camera.Position = new Vector3(f * 0.25f, 3f, 14f - f * 0.15f);
                    camera.UpdateMatrix();
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                    dev.EndFrame();
                }
                Assert.True(renderer.RtFinalGather.IsAllocated);
                Assert.True(renderer.RtFinalGather.HalfRes);
                Assert.Equal(64, renderer.RtFinalGather.TraceWidth);
                Assert.Equal(64, renderer.RtFinalGather.TraceHeight);
                Assert.True(renderer.RtFinalGather.IndirectGiBindlessIndex >= 0);
                Assert.True(renderer.RtFinalGather.NormalRoughnessBindlessIndex >= 0);

                // Runtime switch to FullRes 4x MSAA over 4 frames + motion.
                renderer.RtGiQuality = RtGiQuality.FinalGatherFullRes;
                for (var f = 0; f < 4; f++)
                {
                    camera.Position = new Vector3(1.25f - f * 0.2f, 3f, 13.4f);
                    camera.UpdateMatrix();
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                    dev.EndFrame();
                }
                Assert.False(renderer.RtFinalGather.HalfRes);
                Assert.Equal(128, renderer.RtFinalGather.TraceWidth);
                Assert.Equal(128, renderer.RtFinalGather.TraceHeight);

                // Viewport resize + switch back to HalfRes + Samples = 1.
                camera.Viewport = (160, 120);
                camera.UpdateMatrix();
                renderer.RtGiQuality = RtGiQuality.FinalGatherHalfRes;
                renderer.Samples = 1;
                for (var f = 0; f < 3; f++)
                {
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 160, 120, 1f / 60f, resizedTarget);
                    dev.EndFrame();
                }
                Assert.Equal(160, renderer.RtFinalGather.FullWidth);
                Assert.Equal(120, renderer.RtFinalGather.FullHeight);
                Assert.Equal(80, renderer.RtFinalGather.TraceWidth);
                Assert.Equal(60, renderer.RtFinalGather.TraceHeight);

                // Runtime switch CacheOnly -> Off -> HalfRes (with 4x MSAA restored).
                renderer.Samples = 4;
                renderer.RtGiQuality = RtGiQuality.CacheOnly;
                {
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                    dev.EndFrame();
                }
                renderer.RtGiQuality = RtGiQuality.Off;
                {
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                    dev.EndFrame();
                }
                renderer.RtGiQuality = RtGiQuality.FinalGatherHalfRes;
                for (var f = 0; f < 2; f++)
                {
                    var cmd = dev.BeginFrame();
                    renderer.RenderFrame(cmd, scene, camera, 128, 128, 1f / 60f, target);
                    dev.EndFrame();
                }
            }
        }

        AssertNoValidationWarningsOrErrors(sink);
    }

    [Fact]
    public void LightTlas_CullsStaticInstancesOutsideLampReach_And_RefitsTransformOnlyUpdates()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        Assert.SkipUnless(!IsOpenGlForced(), "OpenGL backend forced; skipping Vulkan RayQuery test.");
        GLFWProvider.CheckForMainThread = false;
        Assert.SkipUnless(new VulkanBackend(DeviceRequirements.Renderer3D).Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var previousValidation = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            var (win, dev, sink) = CreateVulkanDevice("RtSceneManagerLightTlasRefit");
            using (win)
            using (dev)
            {
                Assert.SkipUnless(dev.Capabilities.SupportsRayQuery && dev.Capabilities.SupportsAccelerationStructure,
                    "Vulkan device does not support ray queries / acceleration structures.");

                var tempDir = Path.Combine(Path.GetTempPath(), $"sundex_rt_light_tlas_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempDir);
                try
                {
                    var shaderPath = Path.Combine(tempDir, "rt_light_tlas_probe.slang");
                    File.WriteAllText(shaderPath, """
                        import r3d_rt_common;

                        struct ProbeResult
                        {
                            uint hit;
                            uint kind;
                            uint flags;
                            uint materialId;
                            float normalX;
                            float normalY;
                            float normalZ;
                            float hitT;
                        };

                        [[vk::binding(0, 0)]] RaytracingAccelerationStructure LightTlas;
                        [[vk::binding(1, 0)]] StructuredBuffer<RtGeometryRecord> RtRecords;
                        [[vk::binding(2, 0)]] RWStructuredBuffer<ProbeResult> OutResults;

                        [shader("compute")]
                        [numthreads(2, 1, 1)]
                        void computeMain(uint3 tid : SV_DispatchThreadID)
                        {
                            uint idx = tid.x;
                            if (idx >= 2u) return;

                            RayDesc ray;
                            ray.Origin = idx == 0u ? float3(0.0, 2.0, 5.0) : float3(2.5, 2.0, 5.0);
                            ray.Direction = float3(0.0, 0.0, -1.0);
                            ray.TMin = 0.001;
                            ray.TMax = 20.0;

                            RayQuery<RAY_FLAG_NONE> q;
                            q.TraceRayInline(LightTlas, RAY_FLAG_NONE, 0xFFu, ray);
                            while (q.Proceed()) { }

                            ProbeResult r;
                            r.hit = 0u;
                            r.kind = 0u;
                            r.flags = 0u;
                            r.materialId = 0u;
                            r.normalX = 0.0;
                            r.normalY = 0.0;
                            r.normalZ = 0.0;
                            r.hitT = 0.0;

                            if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
                            {
                                uint recIdx = q.CommittedInstanceID() + q.CommittedGeometryIndex();
                                RtGeometryRecord rec = RtRecords[recIdx];
                                r.hit = 1u;
                                r.kind = RtRecordKind(rec);
                                r.flags = RtRecordFlags(rec);
                                r.materialId = rec.MaterialId;
                                r.hitT = q.CommittedRayT();
                            }

                            OutResults[idx] = r;
                        }
                        """);

                    var bundle = ShaderBundleCompiler.Compile(shaderPath, new ShaderCompileOptions
                    {
                        IncludeDirectories = [FindRender3DShaderDir()]
                    });
                    using var shader = new Shader(null, "rt_light_tlas_probe", bundle);
                    var pipe = new ComputePipeline(shader);

                    using var scene = new Scene3DData
                    {
                        MeshPool = new MeshPool(),
                        OpaqueScene = new GpuScene(32),
                        TransparentScene = new GpuScene(4),
                        Materials = new MaterialTable(),
                        Lights = new LightTable(),
                        Textures = []
                    };

                    var matFar = scene.Materials.Add(new MaterialRecord { BaseColorFactor = Vector4.One });
                    var matNear = scene.Materials.Add(new MaterialRecord { BaseColorFactor = Vector4.One });
                    var boxMesh = scene.MeshPool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));

                    // Distant static casters outside any active light's reach (placed first so in-range RecordBuffer indices are non-zero).
                    for (var i = 0; i < 10; i++)
                        scene.OpaqueScene.AddInstance(Matrix4.CreateTranslation(500f + i * 10f, 2f, 0f), boxMesh, matFar);

                    // Caster inside point light reach, plus one inside and one behind a spotlight cone.
                    var nearBox = scene.OpaqueScene.AddInstance(Matrix4.CreateTranslation(0f, 2f, 0f), boxMesh, matNear);
                    scene.OpaqueScene.AddInstance(Matrix4.CreateTranslation(20f, 2f, 0f), boxMesh, matNear);
                    scene.OpaqueScene.AddInstance(Matrix4.CreateTranslation(20f, 8f, 0f), boxMesh, matFar); // behind spotlight apex

                    // Point light covering nearBox, spotlight pointing down at (20, 2, 0), plus 10 extra lights to exercise the spatial grid.
                    scene.Lights.AddPointLight(new Vector3(0f, 4f, 0f), 10f, Vector3.One, 300f);
                    scene.Lights.AddSpotLight(new Vector3(20f, 4f, 0f), -Vector3.UnitY, 10f, Vector3.One, 300f, 25f, 35f);
                    for (var i = 0; i < 10; i++)
                        scene.Lights.AddPointLight(new Vector3(-100f - i * 12f, 4f, 0f), 5f, Vector3.One, 200f);
                    // Distant light beyond LightShadowDistance, whose nearby box should also be excluded.
                    scene.Lights.AddPointLight(new Vector3(500f, 4f, 0f), 8f, Vector3.One, 200f);

                    using var rtScene = new RtSceneManager { MaxBlasBuildsPerFrame = 8 };
                    var camera = new PerspectiveCamera(new Vector3(0f, 3f, 8f), (128, 128));
                    var context = new Render3DContext
                    {
                        Camera = camera,
                        Scene = scene,
                        View = camera.GetViewMatrix(),
                        ViewProjection = camera.GetVPMatrix(),
                        PrevViewProjection = camera.GetVPMatrix(),
                        ScreenProj = new Vector4(128, 128, 1, 1),
                        CascadeViewProjections = ReadOnlyMemory<Matrix4>.Empty,
                        Time = 0f,
                        DeltaTime = 1f / 60f,
                        FrameIndex = 1,
                        Samples = 1,
                        LightShadowDistance = 200f
                    };

                    // Pump initial frames so BLAS builds and async compaction settle.
                    for (var f = 0; f < 4; f++)
                    {
                        var cmd = dev.BeginFrame();
                        if (f == 0)
                        {
                            scene.MeshPool.SyncToGpu(cmd);
                            scene.OpaqueScene.SyncToGpu(cmd);
                            scene.Materials.SyncToGpu(cmd);
                        }
                        rtScene.MaintainBlases(cmd, in context);
                        rtScene.BuildTlas(cmd, in context, lightShadows: true);
                        dev.EndFrame();
                    }

                    Assert.True(rtScene.IsSettled);
                    Assert.Equal(13, rtScene.InstanceCount);
                    Assert.Equal(2, rtScene.LightInstanceCount); // only nearBox and spotlight-cone box
                    Assert.True(rtScene.HasBuiltLightTlas);

                    // Unchanged frame skips LightTlas build completely.
                    {
                        var cmd = dev.BeginFrame();
                        rtScene.MaintainBlases(cmd, in context);
                        rtScene.BuildTlas(cmd, in context, lightShadows: true);
                        dev.EndFrame();
                    }
                    Assert.True(rtScene.LastLightTlasSkipped);
                    Assert.False(rtScene.LastLightTlasUpdated);

                    // Transform-only movement across 4 consecutive frames refits LightTlas in place (across FramesInFlight ping-pong).
                    var outBytes = Marshal.SizeOf<ProbeResult>() * 2;
                    using var outputBuffer = new GpuOnlyBuffer(BufferUsage.Storage, outBytes);
                    using var readback = new ReadbackBuffer(outBytes);
                    float[] xPositions = [0.6f, 1.2f, 1.8f, 2.5f];
                    for (var step = 0; step < xPositions.Length; step++)
                    {
                        scene.OpaqueScene.UpdateTransform(nearBox, Matrix4.CreateTranslation(xPositions[step], 2f, 0f));
                        var cmd = dev.BeginFrame();
                        scene.OpaqueScene.SyncToGpu(cmd);
                        rtScene.MaintainBlases(cmd, in context);
                        rtScene.BuildTlas(cmd, in context, lightShadows: true);
                        cmd.EmitAccelerationStructureBarrier();
                        cmd.SetComputePipeline(pipe);
                        cmd.SetAccelerationStructure(0, rtScene.LightTlas);
                        cmd.SetStorageBuffer(1, rtScene.RecordBuffer, writable: false);
                        cmd.SetStorageBuffer(2, outputBuffer, writable: true);
                        cmd.Dispatch(1, 1, 1);
                        if (step == xPositions.Length - 1)
                            cmd.CopyToReadback(outputBuffer, 0, readback, outBytes);
                        dev.EndFrame();

                        Assert.False(rtScene.LastLightTlasSkipped);
                        Assert.True(rtScene.LastLightTlasUpdated);
                    }

                    var raw = new byte[outBytes];
                    var got = false;
                    for (var attempt = 0; attempt < 6; attempt++)
                    {
                        if (readback.TryRead(raw, out _)) { got = true; break; }
                        var cmd = dev.BeginFrame();
                        cmd.CompactPendingBlases();
                        dev.EndFrame();
                    }
                    Assert.True(got, "Timed out waiting for LightTlas refit probe readback.");

                    var results = MemoryMarshal.Cast<byte, ProbeResult>(raw);
                    Assert.Equal(0u, results[0].Hit); // old position (0, 2, 0) is now clear
                    Assert.Equal(1u, results[1].Hit); // new position (2.5, 2, 0) hits the refit box
                    Assert.Equal(matNear, results[1].MaterialId); // RecordBuffer CustomIndex preserved across culling & refit
                    Assert.InRange(results[1].HitT, 4.45f, 4.55f);

                    // Adding a new in-range caster changes LightTlas topology and triggers a full rebuild.
                    scene.OpaqueScene.AddInstance(Matrix4.CreateTranslation(-2.5f, 2f, 0f), boxMesh, matNear);
                    {
                        var cmd = dev.BeginFrame();
                        scene.OpaqueScene.SyncToGpu(cmd);
                        rtScene.MaintainBlases(cmd, in context);
                        rtScene.BuildTlas(cmd, in context, lightShadows: true);
                        dev.EndFrame();
                    }
                    Assert.False(rtScene.LastLightTlasSkipped);
                    Assert.False(rtScene.LastLightTlasUpdated);
                    Assert.Equal(3, rtScene.LightInstanceCount);
                }
                finally
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }
            }

            AssertNoValidationWarningsOrErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previousValidation;
        }
    }
}
