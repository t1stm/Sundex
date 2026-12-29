using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

// What the passes between the visibility buffer and its shading read of each pixel: the normal, roughness, motion and depth
// of the surface that covers most of it.
public sealed partial class ReferenceRenderer3D
{
    // Bit 0: alpha-masked, 1: multisampled, 2: its edges, 3: keeps the specular variance, 4: with late custom geometry.
    private readonly ComputePipeline?[] _visEmitGltf = new ComputePipeline?[32];
    private readonly ComputePipeline?[] _visEmitCustom = new ComputePipeline?[2]; // single-sampled, multisampled
    private TextureHandle _hSpecularVariance, _hDominantDepth;
    private bool _hasVisFallbackDepth;

    // Only for multisampled frames. Others have one surface per pixel, whose depth is the scene's.
    private GPUTexture? _dominantDepth;

    // The depth that goes with _hNormalRoughnessResolved.
    private TextureHandle _hSurfaceDepth;

    /// <summary>Whether the shading takes the normals that were found for the passes before it, for tests and timings.</summary>
    internal bool VisReusesNormals { get; set; } = true;

    /// <summary>The last multisampled frame's depth of the surface that covers most of each pixel, for tests.</summary>
    internal GPUTexture? DominantDepthTexture => _dominantDepth;

    private bool VisEmitsNormals => VisBufferActive && IndirectGiActive;

    private void PrepareVisNormals(int width, int height)
    {
        _hasVisFallbackDepth = false;
        if (VisEmitsNormals)
            foreach (var custom in _scene.CustomGeometry)
                _hasVisFallbackDepth |= !InVisBuffer(custom) && custom.HasVisFallbackDepth;

        var wanted = VisEmitsNormals && Multisampled;
        if (_dominantDepth is not null && (!wanted || _dominantDepth.Width != width || _dominantDepth.Height != height))
        {
            _dominantDepth.Dispose();
            _dominantDepth = null;
        }
        if (!wanted || _dominantDepth is not null) return;
        _dominantDepth = new GPUTexture
        {
            Width = width,
            Height = height,
            Format = TextureFormat.R32Float,
            Usage = TextureUsage.RenderTarget | TextureUsage.Storage | TextureUsage.Sampled,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };
        _device.RegisterBindless(_dominantDepth);
    }

    // Goes after the clusters, which hold the decals, and before the first pass that reads any of it.
    private void AddVisEmitPass(PassState state, PassQueue queue) =>
        _graph.AddPass("VisEmitNormalRoughness", queue, state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Read(r._hVisBuffer);
                b.Read(r._hVisWorklist);
                b.Read(r._hVisDispatches, BufferAccess.Indirect);
                b.Read(r._hInstanceFrameMeta);
                b.Read(r._hDepth);
                if (r._scene.Decals.Count > 0)
                {
                    b.Read(r._hDecalClusterCounts);
                    b.Read(r._hDecalClusterIndices);
                }
                b.Write(r._hNormalRoughnessResolved);
                b.Write(r._hSpecularVariance);
                b.Write(r._hVelocityResolved);
                if (!r.Multisampled) return;
                b.Read(r._hVisPixelClasses);
                b.Read(r._hVisEdgeWorklist);
                if (r._scene.CustomGeometry.Count > 0) b.Read(r._hNormalRoughness);
                b.Write(r._hDominantDepth);
            },
            static (cmd, in res, in s) => s.Renderer.EmitVisNormals(cmd, res));

    private void EmitVisNormals(ICommandList cmd, in PassResources res)
    {
        var normals = res.GetTexture(_hNormalRoughnessResolved);
        var velocity = res.GetTexture(_hVelocityResolved);
        var hasCustom = _scene.CustomGeometry.Count > 0;
        // The start of a render pass is a barrier too, as in ShadeVisBuffer.
        var colors = new ColorAttachments();
        colors[0] = new ColorAttachment(velocity, Clear: Vector4.Zero);
        // Single-sampled, custom geometry drew its normals there with its depth.
        colors[1] = new ColorAttachment(normals, Clear: hasCustom && !Multisampled ? null : Vector4.Zero);
        if (Multisampled) colors[2] = new ColorAttachment(_dominantDepth!, Clear: Vector4.Zero);
        if (OrdersForCompute)
        {
            // The compute queue has no render passes. The render graph puts barriers around its passes.
            for (var i = 0; i < (Multisampled ? 3 : 2); i++)
                if (colors[i].Clear is { } clear) cmd.ClearTexture(colors[i].Texture, clear);
        }
        else
        {
            cmd.BeginPass(new PassDescription { Colors = colors, ColorCount = Multisampled ? 3 : 2 });
            cmd.EndPass();
        }

        var dispatches = res.GetBuffer(_hVisDispatches);
        for (var masked = 0; masked < (_culling.Opaque.Buckets[1].Count > 0 ? 2 : 1); masked++)
        for (var edges = 0; edges < (Multisampled ? 2 : 1); edges++)
        {
            cmd.SetComputePipeline(VisEmitPipeline(masked == 1, edges == 1));
            cmd.SetStorageBuffer(2, _scene.Materials.Buffer, writable: false);
            BindVisGeometry(cmd);
            cmd.SetTexture(11, res.GetTexture(_hVisBuffer), Sampler.NearestClamp);
            cmd.SetStorageBuffer(13, res.GetBuffer(_hVisWorklist), writable: false);
            cmd.SetStorageBuffer(14, dispatches, writable: false);
            cmd.SetStorageTexture(15, normals);
            cmd.SetStorageTexture(16, velocity);
            cmd.SetStorageTexture(19, res.GetTexture(_hSpecularVariance));
            if (Multisampled)
            {
                cmd.SetStorageBuffer(17, res.GetBuffer(_hVisEdgeWorklist), writable: false);
                cmd.SetStorageTexture(20, _dominantDepth!);
            }
            else cmd.SetTexture(12, res.GetTexture(_hDepth), Sampler.NearestClamp);
            cmd.DispatchIndirect(dispatches,
                (int)(masked == 1 ? VisKind.GltfAlphaMask : VisKind.GltfOpaque) * Marshal.SizeOf<VisArchetypeDispatch>() + edges * 3 * sizeof(uint));
        }

        if (HasVisBufferGeometry(_scene, MsaaSamples))
        {
            var pixels = new VisBufferContext
            {
                Ids = res.GetTexture(_hVisBuffer),
                Dispatches = dispatches,
                Worklist = res.GetBuffer(_hVisWorklist),
                EdgeWorklist = Multisampled ? res.GetBuffer(_hVisEdgeWorklist) : null,
                Velocity = velocity,
                NormalRoughness = normals,
                DominantDepth = _dominantDepth
            };
            foreach (var custom in _scene.CustomGeometry)
                if (InVisBuffer(custom)) custom.EmitVisNormals(cmd, in _customContext, in pixels);
        }

        if (Multisampled ? hasCustom : _hasVisFallbackDepth)
        {
            cmd.SetComputePipeline(_visEmitCustom[Multisampled ? 1 : 0] ??=
                new ComputePipeline(Multisampled ? _shaders.VisEmitCustomMsaa : _shaders.VisEmitCustom));
            cmd.SetTexture(3, res.GetTexture(_hVisBuffer), Sampler.NearestClamp);
            cmd.SetTexture(4, res.GetTexture(_hDepth), Sampler.NearestClamp);
            if (Multisampled)
            {
                cmd.SetTexture(5, res.GetTexture(_hNormalRoughness), Sampler.NearestClamp);
                cmd.SetTexture(6, res.GetTexture(_hVisPixelClasses), Sampler.NearestClamp);
                cmd.SetStorageTexture(7, _dominantDepth!);
            }
            cmd.SetStorageTexture(15, normals);
            DispatchOverPixels(cmd);
        }

        if (OrdersForCompute) return;
        // And this one is for the ray tracing passes, which read the normals and depth by bindless index.
        colors[0] = colors[0] with { Clear = null };
        cmd.BeginPass(new PassDescription { Colors = colors, ColorCount = 1 });
        cmd.EndPass();
    }

    private ComputePipeline VisEmitPipeline(bool masked, bool edges)
    {
        var late = !Multisampled && _customTwoPhase;
        ref var pipeline = ref _visEmitGltf[(masked ? 1 : 0) | (Multisampled ? 2 : 0) | (edges ? 4 : 0) | (VisReusesNormals ? 8 : 0) | (late ? 16 : 0)];
        if (pipeline is not null) return pipeline;
        var constants = default(ShaderConstants);
        if (masked) constants = constants.With("AlphaMask", true);
        if (edges) constants = constants.With("Edges", true);
        if (VisReusesNormals) constants = constants.With("KeepVariance", true);
        if (late) constants = constants.With("LateCustomGeometry", true);
        return pipeline = new ComputePipeline(Multisampled ? _shaders.VisEmitGltfMsaa : _shaders.VisEmitGltf, constants);
    }
}
