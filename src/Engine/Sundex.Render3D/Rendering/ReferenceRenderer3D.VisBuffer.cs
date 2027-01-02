using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D;

/// <summary>How <see cref="ReferenceRenderer3D" /> shades opaque geometry.</summary>
public enum OpaquePipelineMode : uint
{
    /// <summary>In the fragment shaders of a second geometry pass, after the depth prepass.</summary>
    ForwardPlus,

    /// <summary>
    ///     In compute, from a buffer of the triangle that each sample shows. Forward+ draws custom geometry, and whole frames
    ///     that this can't do yet (<see cref="ReferenceRenderer3D.VisBufferActive" />).
    /// </summary>
    VisibilityBuffer
}

/// <summary>The indirect dispatches and the parts of the worklists of one kind of pixel. Matches VisDispatch in vis_common.slang.</summary>
[StructLayout(LayoutKind.Sequential, Size = 40)]
internal struct VisArchetypeDispatch
{
    public uint InteriorGroupsX, InteriorGroupsY, InteriorGroupsZ;
    public uint EdgeGroupsX, EdgeGroupsY, EdgeGroupsZ;
    public uint InteriorBaseOffset, InteriorCount;
    public uint EdgeBaseOffset, EdgeCount;
}

/// <summary>What the visibility buffer's classification counted in a frame, in pixels unless it says otherwise.</summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
public record struct VisBufferStats
{
    /// <summary>
    ///     Pixels shaded once in compute. With <see cref="CustomOcclusion.TwoPhase" /> some of them can be hidden by custom geometry
    ///     from the late depth prepass, which then draws over them, unless the frame is multisampled.
    /// </summary>
    public uint InteriorPixels;

    /// <summary>Multisampled pixels that show more than one triangle, or one on some of their samples, in compute.</summary>
    public uint EdgePixels;

    /// <summary>Surfaces of edge pixels, each of which is shaded once, that the frame needed room for.</summary>
    public uint PeakEdgePoolUsed;

    /// <summary>Edge pixels shaded as interior ones, as there was no room left for their samples.</summary>
    public uint EdgePoolOverflowPixels;

    /// <summary>Pixels that show custom geometry and nothing that compute shades.</summary>
    public uint ForwardFallbackPixels;
    public uint SkyPixels;

    /// <summary>Those of <see cref="EdgePixels" /> that show different triangles of one mesh and nothing else.</summary>
    public uint SeamPixels;
}

public sealed partial class ReferenceRenderer3D
{
    // Must match vis_common.slang.
    private const int VisKinds = 8;
    private const uint VisMaxMeshlets = 1u << 25;
    // PackPixel's bits for one coordinate, and those of an edge table entry for a place in the pool.
    private const int VisMaxSize = 1 << 14;
    private const int VisMaxEdgeSamples = (1 << 24) - 1;
    private const int VisTileListStart = 5 * sizeof(uint); // after the arguments of its draw

    [StructLayout(LayoutKind.Sequential)]
    private struct VisGeometryData
    {
        public Matrix4 ViewProj;
        public ulong Indices, VertexTemplate, InstanceFrameMeta, Pad;
    }

    private Pipeline[]? _visBuffer; // opaque, alpha-masked
    private ComputePipeline? _visClassify, _visBuildArgs, _visCompact;
    // Bit 0: alpha-masked, 1: with light probes, 2: multisampled, 3: its edges, 4: reuses the normals from VisNormals.cs.
    private readonly ComputePipeline?[] _visShadeGltf = new ComputePipeline?[32];
    private TextureHandle _hVisBuffer;
    private BufferHandle _hVisCounts, _hVisDispatches, _hVisWorklist, _hVisStats, _hInstanceFrameMeta;

    // For 4 samples per pixel.
    private readonly ComputePipeline?[] _visClassifyMsaa = new ComputePipeline?[2]; // without and with late custom geometry
    private ComputePipeline? _visCompactMsaa, _visVelocity;
    private Pipeline? _visComposite, _visCompositeEdges;
    private TextureHandle _hVisPixelClasses, _hVisEdgeTable;
    private BufferHandle _hVisEdgeTiles, _hVisEdgeWorklist, _hVisEdgePool;
    private int _visEdgeSamples;
    private Vector2i _visEdgeSamplesFor;

    private GpuOnlyBuffer? _visStats;
    // As the culling statistics: one readback per frame in flight plus one, so a frame reads one whose fence it waited on.
    private readonly ReadbackBuffer?[] _visStatsReadback = new ReadbackBuffer?[3];

    /// <summary>How opaque geometry is shaded (overridable via <c>SUNDEX_OPAQUE_PIPELINE=forward|visbuf</c>).</summary>
    public OpaquePipelineMode OpaquePipeline { get; set; } = OpaquePipelineMode.VisibilityBuffer;

    /// <summary>
    ///     The most recent visibility buffer statistics the GPU has finished; they trail the frame by the frames in flight.
    ///     Zero while <see cref="VisBufferActive" /> is false.
    /// </summary>
    public VisBufferStats LastVisBufferStats { get; private set; }

    /// <summary>This frame's <see cref="VisBufferStats" />, for shaders to count in; null while <see cref="VisBufferActive" /> is false.</summary>
    internal GpuOnlyBuffer? VisBufferStatsBuffer => _visStats;

    /// <summary>
    ///     Whether the last frame was shaded from the visibility buffer. With <see cref="OpaquePipelineMode.VisibilityBuffer" />
    ///     too, Forward+ still draws the whole frame with 2 or 8 samples per pixel, for simple shading, for ray-traced debug views
    ///     and the reference path tracer, and without opaque glTF geometry or custom geometry that supports it.
    /// </summary>
    public bool VisBufferActive { get; private set; }

    /// <summary>The last frame's visibility buffer and <see cref="VisArchetypeDispatch" />es, for tests.</summary>
    internal GPUTexture? VisBufferTexture { get; private set; }

    internal GpuBuffer? VisDispatches { get; private set; }

    /// <summary>The last multisampled frame's textures, for tests: its color and depth, and what vis_classify_msaa made.</summary>
    internal GPUTexture? MultisampledColor { get; private set; }

    internal GPUTexture? VisDepthTexture { get; private set; }
    internal GPUTexture? VisPixelClasses { get; private set; }

    /// <summary>
    ///     How many surfaces of edge pixels there is room for at first. 0 is one per pixel, and tests set less. It grows when a
    ///     frame turns out to need more, which the CPU learns two frames later.
    /// </summary>
    internal int VisInitialEdgeSamples { get; set; }

    private bool CanUseVisBuffer(Scene3DData scene) =>
        OpaquePipeline == OpaquePipelineMode.VisibilityBuffer
        && (!Multisampled || MsaaSamples == 4 && _device.Capabilities is { SupportsMultisampledIds: true, SupportsSampleShading: true })
        && RenderSize.X <= VisMaxSize && RenderSize.Y <= VisMaxSize
        && !SimpleShading && !RtOverridesHdr
        && (scene.OpaqueScene.InstanceCount > 0 || HasVisBufferGeometry(scene, MsaaSamples))
        && _device.Capabilities.SupportsPrimitiveId
        && scene.MeshPool.HighWaterMeshlets <= VisMaxMeshlets;

    private static bool HasVisBufferGeometry(Scene3DData scene, int samples)
    {
        foreach (var custom in scene.CustomGeometry)
            if (custom.SupportsVisBufferFor(samples)) return true;
        return false;
    }

    // Whether compute shades custom geometry, rather than the forward pass.
    private bool InVisBuffer(ICustomGeometry3D custom) => VisBufferActive && custom.SupportsVisBufferFor(MsaaSamples);

    private void CreateVisBufferResources(int width, int height)
    {
        if (!VisBufferActive) return;
        _hVisBuffer = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Rg32Uint, Samples: MsaaSamples));
        _hVisCounts = _graph.CreateBuffer(new TransientBuffer(BufferUsage.Storage, 32 * sizeof(uint)));
        _hVisDispatches = _graph.CreateBuffer(new TransientBuffer(BufferUsage.Storage | BufferUsage.Indirect,
            VisKinds * Marshal.SizeOf<VisArchetypeDispatch>()));
        _hVisWorklist = _graph.CreateBuffer(new TransientBuffer(BufferUsage.Storage, width * height * sizeof(uint)));
        _hVisStats = _graph.Import(_visStats!);
        _hInstanceFrameMeta = _graph.Import(_culling.InstanceFrameMeta!);
        const TextureUsage usage = TextureUsage.Storage | TextureUsage.Sampled;
        if (IndirectGiActive) _hSpecularVariance = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.R16Float, usage));
        if (!Multisampled) return;
        if (_dominantDepth is not null) _hDominantDepth = _graph.Import(_dominantDepth);
        _hVisPixelClasses = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.R8Uint, usage));
        _hVisEdgeTable = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.R32Uint, usage));
        var tiles = TileCount(width, height, 8);
        _hVisEdgeTiles = _graph.CreateBuffer(new TransientBuffer(BufferUsage.Storage | BufferUsage.Indirect,
            VisTileListStart + tiles.X * tiles.Y * sizeof(uint)));
        _hVisEdgeWorklist = _graph.CreateBuffer(new TransientBuffer(BufferUsage.Storage, _visEdgeSamples * 2 * sizeof(uint)));
        _hVisEdgePool = _graph.CreateBuffer(new TransientBuffer(BufferUsage.Storage, _visEdgeSamples * 2 * sizeof(uint)));
    }

    // Takes the place of a depth prepass: the one of what was visible last frame, or the late one of what became visible.
    private void AddVisBufferPass(string name, bool late) =>
        _graph.AddPass(name, new PassState(this, late ? 1 : 0),
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Depth(r._hDepth, clear: s.Index == 0 ? 0f : null);
                if (r.Multisampled) b.Depth(r._hHiZDepth);
                b.Color(r._hVisBuffer, s.Index == 0 ? Vector4.Zero : null);
                if (r.IndirectGiActive && r._scene.CustomGeometry.Count > 0) b.Color(r._hNormalRoughness, s.Index == 0 ? Vector4.Zero : null);
                if (r._hasOpaqueGeometry) b.Read(s.Index == 0 ? r._hPrevVisible : r._hNewlyVisible, BufferAccess.Indirect);
            },
            static (cmd, in res, in s) => s.Renderer.DrawVisBuffer(cmd, res, late: s.Index == 1));

    private void DrawVisBuffer(ICommandList cmd, in PassResources res, bool late)
    {
        var target = res.GetTexture(_hVisBuffer);
        var depth = new DepthAttachment(res.GetTexture(_hDepth), Clear: late ? null : 0f, Store: true);
        VisBufferTexture = target;
        VisDepthTexture = depth.Texture;
        // Custom geometry's depth shaders have no id to write, so it can't share a pass with the visibility buffer. It comes
        // first, so that only the glTF in front of it gets into the buffer.
        // ponytail: its late geometry leaves the earlier pass's glTF behind it in there. That is shaded for nothing, and the
        // forward pass draws over it. It ends when custom geometry writes the buffer itself. Multisampled, vis_classify_msaa
        // tells such samples by their depth.
        if (_scene.CustomGeometry.Count > 0 && (!late || _customTwoPhase))
        {
            var normals = new ColorAttachments();
            if (IndirectGiActive) normals[0] = new ColorAttachment(res.GetTexture(_hNormalRoughness), Clear: late ? null : Vector4.Zero);
            cmd.BeginPass(new PassDescription { Colors = normals, ColorCount = IndirectGiActive ? 1 : 0, Depth = depth });
            cmd.SetView(_viewProj);
            cmd.PushUniforms(8, _frameData);
            DrawCustomDepth(cmd, late, visBuffer: true);
            cmd.EndPass();
            depth = depth with { Clear = null };
        }

        var colors = new ColorAttachments();
        colors[0] = new ColorAttachment(target, Clear: late ? null : Vector4.Zero);
        if (Multisampled) depth = depth with { Resolve = res.GetTexture(_hHiZDepth) };
        cmd.BeginPass(new PassDescription { Colors = colors, ColorCount = 1, Depth = depth });
        cmd.SetView(_viewProj);
        if (_scene.CustomGeometry.Count > 0) cmd.PushUniforms(8, _frameData);
        foreach (var custom in _scene.CustomGeometry)
        {
            // After the late custom geometry, which has no id to put in place of the ones it hides.
            if (InVisBuffer(custom))
            {
                if (late == _customTwoPhase) custom.DrawVisBuffer(cmd, in _customContext);
            }
            else if (_hasVisFallbackDepth && !late && custom.HasVisFallbackDepth) custom.DrawVisFallbackDepth(cmd, in _customContext);
        }
        _visBuffer ??= [VisBufferPipeline(masked: false), VisBufferPipeline(masked: true)];
        for (var bucket = 0; bucket < 2; bucket++)
            DrawGeometry(cmd, _scene.OpaqueScene, _culling.Opaque, late ? _culling.NewlyVisible : _culling.PrevVisible, bucket, _visBuffer[bucket], NoCascade);
        cmd.EndPass();
    }

    private Pipeline VisBufferPipeline(bool masked) =>
        new(new PipelineDescription(_culling.MeshShaders ? _shaders.VisMesh : _shaders.VisVertex, [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(masked ? CullMode.None : CullMode.Back),
            Constants = masked ? default(ShaderConstants).With("AlphaMask", true) : default
        });

    private void AddVisClassifyPasses(PassState state, PassQueue queue)
    {
        _graph.AddPass("VisClassify", queue, state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Read(r._hVisBuffer);
                b.Read(r._hDepth);
                b.Write(r._hVisCounts);
                if (!r.Multisampled) return;
                b.Read(r._hInstanceFrameMeta);
                b.Write(r._hVisPixelClasses);
                b.Write(r._hVisEdgeTable);
                b.Write(r._hVisEdgeTiles);
            },
            static (cmd, in res, in s) => s.Renderer.ClassifyVisBuffer(cmd, res));

        _graph.AddPass("VisBuildArgs", queue, state,
            static (ref b, in s) =>
            {
                b.Read(s.Renderer._hVisCounts);
                b.Write(s.Renderer._hVisCounts);
                b.Write(s.Renderer._hVisDispatches);
                b.Write(s.Renderer._hVisStats);
            },
            static (cmd, in res, in s) => s.Renderer.BuildVisDispatches(cmd, res));

        _graph.AddPass("VisCompact", queue, state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Read(r._hVisBuffer);
                b.Read(r._hVisDispatches);
                b.Write(r._hVisCounts);
                b.Write(r._hVisWorklist);
                if (!r.Multisampled) return;
                b.Read(r._hVisPixelClasses);
                b.Read(r._hVisEdgeTable);
                b.Write(r._hVisEdgeWorklist);
            },
            static (cmd, in res, in s) => s.Renderer.CompactVisBuffer(cmd, res));
    }

    private void ClassifyVisBuffer(ICommandList cmd, in PassResources res)
    {
        var counts = res.GetBuffer(_hVisCounts);
        cmd.FillBuffer(counts, 0, counts.Capacity, 0);
        if (Multisampled)
        {
            var tiles = res.GetBuffer(_hVisEdgeTiles);
            cmd.FillBuffer(tiles, 0, VisTileListStart, 0);
            cmd.FillBuffer(tiles, 0, sizeof(uint), 6);
            cmd.SetComputePipeline(_visClassifyMsaa[_customTwoPhase ? 1 : 0] ??= new ComputePipeline(_shaders.VisClassifyMsaa,
                default(ShaderConstants).With("LateCustomGeometry", _customTwoPhase)));
            BindVisGeometry(cmd);
            VisPixelClasses = res.GetTexture(_hVisPixelClasses);
            cmd.SetStorageBuffer(6, tiles, writable: true);
            cmd.SetStorageTexture(7, VisPixelClasses);
            cmd.SetStorageTexture(11, res.GetTexture(_hVisEdgeTable));
        }
        else cmd.SetComputePipeline(_visClassify ??= new ComputePipeline(_shaders.VisClassify));
        cmd.SetTexture(3, res.GetTexture(_hVisBuffer), Sampler.NearestClamp);
        cmd.SetTexture(4, res.GetTexture(_hDepth), Sampler.NearestClamp);
        cmd.SetStorageBuffer(5, counts, writable: true);
        DispatchOverPixels(cmd);
    }

    private void BuildVisDispatches(ICommandList cmd, in PassResources res)
    {
        VisDispatches = res.GetBuffer(_hVisDispatches);
        cmd.SetComputePipeline(_visBuildArgs ??= new ComputePipeline(_shaders.VisBuildArgs));
        cmd.SetStorageBuffer(3, res.GetBuffer(_hVisCounts), writable: true);
        cmd.SetStorageBuffer(4, VisDispatches, writable: true);
        cmd.SetStorageBuffer(5, _visStats!, writable: true);
        cmd.Dispatch(1);
    }

    private void CompactVisBuffer(ICommandList cmd, in PassResources res)
    {
        if (Multisampled)
        {
            cmd.SetComputePipeline(_visCompactMsaa ??= new ComputePipeline(_shaders.VisCompactMsaa));
            cmd.SetTexture(7, res.GetTexture(_hVisPixelClasses), Sampler.NearestClamp);
            cmd.SetTexture(11, res.GetTexture(_hVisEdgeTable), Sampler.NearestClamp);
            cmd.SetStorageBuffer(12, res.GetBuffer(_hVisEdgeWorklist), writable: true);
        }
        else cmd.SetComputePipeline(_visCompact ??= new ComputePipeline(_shaders.VisCompact));
        cmd.SetTexture(3, res.GetTexture(_hVisBuffer), Sampler.NearestClamp);
        cmd.SetStorageBuffer(4, res.GetBuffer(_hVisDispatches), writable: false);
        cmd.SetStorageBuffer(5, res.GetBuffer(_hVisCounts), writable: true);
        cmd.SetStorageBuffer(6, res.GetBuffer(_hVisWorklist), writable: true);
        DispatchOverPixels(cmd);
    }

    // One 8x8 group per block of the frame, whose size the shader takes in its push constants. vis_classify_msaa takes the
    // room for edge samples after it.
    private void DispatchOverPixels(ICommandList cmd)
    {
        cmd.PushConstants(new Vector4i(RenderSize.X, RenderSize.Y, _visEdgeSamples, 0));
        cmd.Dispatch((RenderSize.X + 7) / 8, (RenderSize.Y + 7) / 8);
    }

    private void AddVisShadePasses(PassState state)
    {
        for (var bucket = 0; bucket < 2; bucket++)
        {
            // The first one also clears the color.
            if (bucket == 1 && _culling.Opaque.Buckets[1].Count == 0) continue;
            _graph.AddPass(bucket == 0 ? "VisShade_GltfOpaque" : "VisShade_GltfAlphaMask", state with { Index = bucket },
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hVisBuffer);
                    b.Read(r._hVisWorklist);
                    b.Read(r._hVisDispatches, BufferAccess.Indirect);
                    b.Read(r._hInstanceFrameMeta);
                    r.ReadLighting(ref b);
                    b.Write(r._hHdrResolved);
                    b.Write(r._hVelocityResolved);
                    if (r.VisEmitsNormals)
                    {
                        b.Read(r._hNormalRoughnessResolved);
                        b.Read(r._hSpecularVariance);
                    }
                    if (r.Multisampled)
                    {
                        b.Read(r._hVisEdgeWorklist);
                        b.Write(r._hVisEdgePool);
                    }
                    else b.Read(r._hDepth);
                },
                static (cmd, in res, in s) => s.Renderer.ShadeVisBuffer(cmd, res, masked: s.Index == 1));
        }

        if (HasVisBufferGeometry(_scene, MsaaSamples))
            _graph.AddPass("VisShade_Custom", state,
                static (ref b, in s) =>
                {
                    var r = s.Renderer;
                    b.Read(r._hVisBuffer);
                    b.Read(r._hVisWorklist);
                    b.Read(r._hVisDispatches, BufferAccess.Indirect);
                    r.ReadLighting(ref b);
                    b.Write(r._hHdrResolved);
                    b.Write(r._hVelocityResolved);
                    if (!r.Multisampled) return;
                    b.Read(r._hVisEdgeWorklist);
                    b.Write(r._hVisEdgePool);
                },
                static (cmd, in res, in s) => s.Renderer.ShadeVisCustom(cmd, res));

        if (!Multisampled) return;
        _graph.AddPass("VisCompositeMsaa", state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Read(r._hHdrResolved);
                b.Read(r._hVisPixelClasses);
                b.Read(r._hVisEdgeTable);
                b.Read(r._hVisEdgePool);
                b.Read(r._hVisEdgeTiles, BufferAccess.Indirect);
                b.Color(r._hHdr, new Vector4(0, 0, 0, 1));
            },
            static (cmd, in res, in s) => s.Renderer.CompositeVisBuffer(cmd, res));
    }

    // Multisampled, the color of each pixel goes where the finished frame resolves to later, as nothing else is in there yet.
    private void ShadeVisBuffer(ICommandList cmd, in PassResources res, bool masked)
    {
        var hdr = res.GetTexture(_hHdrResolved);
        var velocity = res.GetTexture(_hVelocityResolved);
        if (!masked)
        {
            // The start of a render pass also makes all that was written before readable by address and bindless index, which
            // the shader does a lot and which a dispatch wouldn't wait for.
            var colors = new ColorAttachments();
            colors[0] = new ColorAttachment(hdr, Clear: new Vector4(0, 0, 0, 1));
            colors[1] = new ColorAttachment(velocity, Clear: Vector4.Zero);
            // The motion may be there already (EmitVisNormals).
            cmd.BeginPass(new PassDescription { Colors = colors, ColorCount = VisEmitsNormals ? 1 : 2 });
            cmd.EndPass();
        }

        var kind = masked ? VisKind.GltfAlphaMask : VisKind.GltfOpaque;
        var dispatches = res.GetBuffer(_hVisDispatches);
        for (var edges = 0; edges < (Multisampled ? 2 : 1); edges++)
        {
            cmd.SetComputePipeline(VisShadePipeline(masked, edges == 1));
            cmd.SetStorageBuffer(2, _scene.Materials.Buffer, writable: false);
            BindLighting(cmd, res);
            BindVisGeometry(cmd);
            cmd.SetTexture(11, res.GetTexture(_hVisBuffer), Sampler.NearestClamp);
            cmd.SetStorageBuffer(13, res.GetBuffer(_hVisWorklist), writable: false);
            cmd.SetStorageBuffer(14, dispatches, writable: false);
            cmd.SetStorageTexture(15, hdr);
            cmd.SetStorageTexture(16, velocity);
            // The shader names both even if it doesn't reuse them, and then any texture does.
            cmd.SetTexture(19, VisEmitsNormals ? res.GetTexture(_hNormalRoughnessResolved) : _atmosphere.SkyLut, Sampler.NearestClamp);
            cmd.SetTexture(20, VisEmitsNormals ? res.GetTexture(_hSpecularVariance) : _atmosphere.SkyLut, Sampler.NearestClamp);
            if (Multisampled)
            {
                cmd.SetStorageBuffer(17, res.GetBuffer(_hVisEdgeWorklist), writable: false);
                cmd.SetStorageBuffer(18, res.GetBuffer(_hVisEdgePool), writable: true);
            }
            else cmd.SetTexture(12, res.GetTexture(_hDepth), Sampler.NearestClamp);
            cmd.DispatchIndirect(dispatches, (int)kind * Marshal.SizeOf<VisArchetypeDispatch>() + edges * 3 * sizeof(uint));
        }
    }

    // After ShadeVisBuffer, whose render pass also makes what this reads by address and bindless index readable.
    private void ShadeVisCustom(ICommandList cmd, in PassResources res)
    {
        BindLighting(cmd, res);
        cmd.PushUniforms(8, _frameData);
        var pixels = new VisBufferContext
        {
            Ids = res.GetTexture(_hVisBuffer),
            Dispatches = res.GetBuffer(_hVisDispatches),
            Worklist = res.GetBuffer(_hVisWorklist),
            EdgeWorklist = Multisampled ? res.GetBuffer(_hVisEdgeWorklist) : null,
            Velocity = res.GetTexture(_hVelocityResolved),
            Color = res.GetTexture(_hHdrResolved),
            EdgePool = Multisampled ? res.GetBuffer(_hVisEdgePool) : null,
            ReusePrepassNR = VisEmitsNormals && VisReusesNormals && _rtFinalGather is { IsAllocated: true, NormalRoughnessBindlessIndex: >= 0 }
        };
        foreach (var custom in _scene.CustomGeometry)
            if (InVisBuffer(custom)) custom.ShadeVisBuffer(cmd, in _customContext, in pixels);
    }

    private ComputePipeline VisShadePipeline(bool masked, bool edges)
    {
        var probes = _scene.Probes.Count > 0;
        var reuse = VisEmitsNormals && VisReusesNormals;
        ref var pipeline = ref _visShadeGltf[(masked ? 1 : 0) | (probes ? 2 : 0) | (Multisampled ? 4 : 0) | (edges ? 8 : 0) | (reuse ? 16 : 0)];
        if (pipeline is not null) return pipeline;
        var constants = default(ShaderConstants);
        if (masked) constants = constants.With("AlphaMask", true);
        if (!probes) constants = constants.With("LightProbes", false);
        if (edges) constants = constants.With("Edges", true);
        if (reuse) constants = constants.With("ReusePrepassNR", true);
        return pipeline = new ComputePipeline(Multisampled ? _shaders.VisShadeGltfMsaa : _shaders.VisShadeGltf, constants);
    }

    // What the shaders get from an id to its triangle with.
    private void BindVisGeometry(ICommandList cmd)
    {
        cmd.PushUniforms(8, _frameData);
        cmd.PushUniforms(9, Geometry(_scene.OpaqueScene, _culling.Opaque, _culling.PrevVisible));
        cmd.PushUniforms(10, new VisGeometryData
        {
            ViewProj = _viewProj,
            Indices = _scene.MeshPool.IndexBuffer.DeviceAddress,
            VertexTemplate = _culling.Opaque.VertexTemplate.DeviceAddress,
            InstanceFrameMeta = _culling.InstanceFrameMeta!.DeviceAddress
        });
    }

    private void CompositeVisBuffer(ICommandList cmd, in PassResources res)
    {
        var tiles = res.GetBuffer(_hVisEdgeTiles);
        var colors = new ColorAttachments();
        colors[0] = new ColorAttachment(res.GetTexture(_hHdr), Clear: new Vector4(0, 0, 0, 1));
        cmd.BeginPass(new PassDescription { Colors = colors, ColorCount = 1 });
        cmd.SetPipeline(_visComposite ??= new Pipeline(new PipelineDescription(_shaders.VisComposite, [], BlendMode.Opaque)));
        cmd.SetTexture(2, res.GetTexture(_hHdrResolved), Sampler.NearestClamp);
        cmd.Draw(3);

        cmd.SetPipeline(_visCompositeEdges ??= new Pipeline(new PipelineDescription(_shaders.VisCompositeEdges, [], BlendMode.Opaque)
        {
            Raster = new RasterState(CullMode.None)
        }));
        cmd.SetStorageBuffer(3, tiles, writable: false);
        cmd.SetTexture(4, res.GetTexture(_hVisPixelClasses), Sampler.NearestClamp);
        cmd.SetTexture(5, res.GetTexture(_hVisEdgeTable), Sampler.NearestClamp);
        cmd.SetStorageBuffer(6, res.GetBuffer(_hVisEdgePool), writable: false);
        cmd.PushConstants(new Vector2(2f / RenderSize.X, 2f / RenderSize.Y));
        cmd.SetIndexBuffer(_quadIndices);
        cmd.DrawIndexedIndirect(tiles, 0, 1);
        cmd.EndPass();
    }

    // The visibility buffer's shading wrote the motion of each pixel's largest surface, but for custom geometry's.
    private void AddVisVelocityPass(PassState state) =>
        _graph.AddPass("VisVelocity", state,
            static (ref b, in s) =>
            {
                b.Read(s.Renderer._hVelocity);
                b.Read(s.Renderer._hVisPixelClasses);
                b.Write(s.Renderer._hVelocityResolved);
            },
            static (cmd, in res, in s) =>
            {
                var r = s.Renderer;
                cmd.SetComputePipeline(r._visVelocity ??= new ComputePipeline(r._shaders.VisVelocity));
                cmd.SetTexture(3, res.GetTexture(r._hVisPixelClasses), Sampler.NearestClamp);
                cmd.SetTexture(4, res.GetTexture(r._hVelocity), Sampler.NearestClamp);
                cmd.SetStorageTexture(5, res.GetTexture(r._hVelocityResolved));
                r.DispatchOverPixels(cmd);
            });

    private void BeginVisBufferFrame(ICommandList commands)
    {
        if (!VisBufferActive)
        {
            DisposeVisBufferStats();
            return;
        }

        VisBufferStats stats = default;
        if (_visStatsReadback[(_frameIndex + 1) % _visStatsReadback.Length] is { } readback &&
            readback.TryRead(MemoryMarshal.AsBytes(new Span<VisBufferStats>(ref stats)), out _))
            LastVisBufferStats = stats;
        // After a change of size the first ones are still about the old one.
        var counted = stats.InteriorPixels + stats.EdgePixels + stats.ForwardFallbackPixels + stats.SkyPixels;
        if (Multisampled) MakeRoomForEdgeSamples(counted == (uint)(RenderSize.X * RenderSize.Y) ? stats.PeakEdgePoolUsed : 0u);
        _visStats ??= new GpuOnlyBuffer(BufferUsage.Storage, Marshal.SizeOf<VisBufferStats>());
        commands.FillBuffer(_visStats, 0, _visStats.Capacity, 0);
    }

    private void MakeRoomForEdgeSamples(uint used)
    {
        var most = (int)Math.Min(4L * RenderSize.X * RenderSize.Y, VisMaxEdgeSamples);
        if (_visEdgeSamplesFor != RenderSize)
        {
            _visEdgeSamplesFor = RenderSize;
            _visEdgeSamples = Math.Min(VisInitialEdgeSamples > 0 ? VisInitialEdgeSamples : RenderSize.X * RenderSize.Y, most);
        }
        if (used <= _visEdgeSamples || _visEdgeSamples >= most) return;
        var room = (int)Math.Min(used + used / 4, most);
        Logger?.Warning("Visibility buffer: a frame needed room for {Used} edge samples and had {Room}. It has {NewRoom} now.", used, _visEdgeSamples, room);
        _visEdgeSamples = room;
    }

    private void ReadVisBufferStats(ICommandList commands)
    {
        if (_visStats is null) return;
        var readback = _visStatsReadback[_frameIndex % _visStatsReadback.Length] ??= new ReadbackBuffer(_visStats.Capacity);
        commands.CopyToReadback(_visStats, 0, readback, readback.ByteSize);
    }

    private void DisposeVisBufferStats()
    {
        if (_visStats is null) return;
        _visStats.Dispose();
        _visStats = null;
        foreach (ref var readback in _visStatsReadback.AsSpan())
        {
            readback?.Dispose();
            readback = null;
        }
        LastVisBufferStats = default;
    }
}
