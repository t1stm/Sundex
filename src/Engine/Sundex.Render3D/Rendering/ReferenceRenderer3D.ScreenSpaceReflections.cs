using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    /// <summary>
    ///     Reflections of what is on screen on smooth opaque surfaces, for GPUs without ray tracing. They come with
    ///     <see cref="ScreenSpaceGi" />, whose last frame and surface normals they use.
    /// </summary>
    public bool ScreenSpaceReflections { get; set; }

    /// <summary>
    ///     Makes surfaces reflect the sky above them, sharp or blurred by their roughness, instead of one ambient color.
    ///     Also serves as the directional rough-specular fallback when ray-traced lighting is active. Does nothing without
    ///     <see cref="Atmosphere" /> or with <see cref="SimpleShading" />.
    /// </summary>
    public bool SkyReflections { get; set; }

    private const int SkyReflectionWidth = 128, SkyReflectionHeight = 64;
    // SkyReflection in r3d_lighting.slang counts on 4.
    private const int SkyReflectionMips = 4;
    private const int SsrDepthMips = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct SsrInfo
    {
        public Vector2 NdcToViewMul, NdcToViewAdd;
        public Vector2i FullSize, PyramidSize;
        public float MaxDistance, Thickness, MaxRoughness;
        public uint HistoryValid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SkyReflectionPush
    {
        public Vector3 Ground;
        public float Roughness;
        public Vector2i Size;
        public uint Samples, Pad;
    }

    private GPUTexture? _ssrDepth; // nearest depths from half resolution up (ssr_depth.slang)
    private GPUTexture? _skyReflection; // the sky, rougher from mip to mip (sky_env.slang)
    private Vector3 _skyReflectionGround;
    private ComputePipeline? _ssrDepthPipeline, _ssr, _skyReflectionPipeline;

    private bool SsrActive => ScreenSpaceReflections && _ssgiActive;
    private bool SkyReflectionsActive => SkyReflections && Atmosphere.Enabled && !SimpleShading && !RtOverridesHdr;

    /// <summary>The size of the depth pyramid's first mip: half of the picture, up to where all of its mips halve exactly.</summary>
    internal static Vector2i SsrPyramidSize(int width, int height)
    {
        const int block = 1 << (SsrDepthMips - 1);
        return new Vector2i(((width + 1) / 2 + block - 1) / block * block, ((height + 1) / 2 + block - 1) / block * block);
    }

    private void PrepareScreenSpaceReflections(int width, int height)
    {
        var size = SsrPyramidSize(width, height);
        if (!SsrActive || _ssrDepth is not null && (_ssrDepth.Width != size.X || _ssrDepth.Height != size.Y))
        {
            _ssrDepth?.Dispose();
            _ssrDepth = null;
        }
        if (SsrActive) _ssrDepth ??= CreateGtaoTexture(size.X, size.Y, SsrDepthMips);

        if (!SkyReflectionsActive)
        {
            _skyReflection?.Dispose();
            _skyReflection = null;
        }
        else if (_skyReflection is null)
        {
            _skyReflection = CreateGtaoTexture(SkyReflectionWidth, SkyReflectionHeight, SkyReflectionMips, TextureFormat.Rgba16Float);
            _device.RegisterBindless(_skyReflection);
            _skyReflectionGround = new Vector3(float.NaN); // equal to no color, so that it's filled
        }
    }

    private void DisposeScreenSpaceReflections()
    {
        _ssrDepth?.Dispose();
        _skyReflection?.Dispose();
    }

    private void AddSkyReflectionPass(PassState state, bool skyChanged)
    {
        var ground = _frameData.AmbientGround.Xyz * _frameData.AmbientSky.W;
        if (_skyReflection is null || !skyChanged && ground == _skyReflectionGround) return;
        _skyReflectionGround = ground;
        _graph.AddPass("SkyReflections", state,
            static (ref b, in _) =>
            {
                b.SideEffects();
                b.OverlapsCompute();
            },
            static (cmd, in _, in s) => s.Renderer.FilterSkyReflection(cmd));
    }

    private void FilterSkyReflection(ICommandList cmd)
    {
        cmd.SetComputePipeline(_skyReflectionPipeline ??= new ComputePipeline(_shaders.SkyEnv));
        cmd.SetTexture(2, _atmosphere.SkyLut, Sampler.LinearMipmapRepeat);
        for (var mip = 0; mip < SkyReflectionMips; mip++)
        {
            var size = new Vector2i(SkyReflectionWidth >> mip, SkyReflectionHeight >> mip);
            cmd.SetStorageTexture(3, _skyReflection!, mip);
            cmd.PushConstants(new SkyReflectionPush
            {
                Ground = _skyReflectionGround,
                Roughness = mip / (SkyReflectionMips - 1f),
                Size = size,
                Samples = mip == 0 ? 1u : 64u
            });
            cmd.Dispatch((size.X + 7) / 8, (size.Y + 7) / 8);
        }
    }

    private void AddScreenSpaceReflectionsPass(PassState state)
    {
        _hReflections = _graph.Import(_reflections!);
        _graph.AddPass("SSR", state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Read(r._hScreenDepth);
                b.Read(r._hGatherDepth);
                b.Read(r._hNormalRoughnessResolved);
                b.Write(r._hReflections);
                b.SideEffects();
            },
            static (cmd, in res, in s) => s.Renderer.DispatchSsr(cmd, res));
    }

    private void DispatchSsr(ICommandList cmd, in PassResources res)
    {
        var depth = res.GetTexture(_hScreenDepth);
        var pyramid = _ssrDepth!;
        cmd.SetComputePipeline(_ssrDepthPipeline ??= new ComputePipeline(_shaders.SsrDepth));
        cmd.SetTexture(2, depth, Sampler.NearestClamp);
        for (var mip = 0; mip < SsrDepthMips; mip++) cmd.SetStorageTexture(3 + mip, pyramid, mip);
        cmd.PushConstants(new Vector4i(depth.Width, depth.Height, 0, 0));
        cmd.Dispatch(pyramid.Width / 16, pyramid.Height / 16);

        var gtao = GtaoConstantsFor(depth.Width, depth.Height);
        cmd.SetComputePipeline(_ssr ??= new ComputePipeline(_shaders.Ssr));
        cmd.PushUniforms(8, SceneHistoryFrameData());
        cmd.PushUniforms(10, new SsrInfo
        {
            NdcToViewMul = gtao.NdcToViewMul,
            NdcToViewAdd = JitteredNdcToViewAdd(gtao),
            FullSize = gtao.ViewportSize,
            PyramidSize = new Vector2i(pyramid.Width, pyramid.Height),
            MaxDistance = 300f,
            Thickness = 0.25f,
            MaxRoughness = 0.45f,
            HistoryValid = SceneHistoryValid ? 1u : 0u
        });
        cmd.SetTexture(11, res.GetTexture(_hGatherDepth), Sampler.NearestClamp);
        cmd.SetTexture(12, res.GetTexture(_hNormalRoughnessResolved), Sampler.NearestClamp);
        cmd.SetTexture(13, pyramid, Sampler.NearestClamp);
        cmd.SetTexture(14, _sceneHistory!, Sampler.LinearMipmapClamp);
        cmd.SetStorageTexture(15, res.GetTexture(_hReflections));
        cmd.Dispatch((depth.Width + 7) / 8, (depth.Height + 7) / 8);
    }
}
