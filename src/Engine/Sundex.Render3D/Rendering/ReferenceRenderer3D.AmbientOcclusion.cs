using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    /// <summary>
    ///     Screen-space ambient occlusion from Intel's XeGTAO (MIT) while RT GI is off: after the depth prepass, the
    ///     opaque lit shaders darken their ambient light by it. RT GI's own lighting already holds this occlusion.
    /// </summary>
    public bool AmbientOcclusion { get; set; }

    /// <summary>The world-space radius XeGTAO looks for occluders within, in meters.</summary>
    public float AmbientOcclusionRadius { get; set; } = 0.5f;

    /// <summary>
    ///     Makes <see cref="AmbientOcclusion" /> also find where the unblocked light comes from. Corners then take the sky or
    ///     ground color of the side they are open to, keep the light that bounces between bright surfaces, and lose the
    ///     reflections of what is blocked.
    /// </summary>
    public bool BentNormals { get; set; }

    // XeGTAO's GTAOConstants (r3d_xegtao.slang).
    [StructLayout(LayoutKind.Sequential)]
    private struct GtaoConstants
    {
        public Vector2i ViewportSize;
        public Vector2 ViewportPixelSize;
        public Vector2 DepthUnpackConsts;
        public Vector2 CameraTanHalfFov;
        public Vector2 NdcToViewMul;
        public Vector2 NdcToViewAdd;
        public Vector2 NdcToViewMulXPixelSize;
        public float EffectRadius, EffectFalloffRange, RadiusMultiplier, Padding0;
        public float FinalValuePower, DenoiseBlurBeta, SampleDistributionPower, ThinOccluderCompensation;
        public float DepthMipSamplingOffset;
        public int NoiseIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GtaoDenoisePush
    {
        public GtaoConstants Consts;
        public uint FinalApply, Pad0, Pad1, Pad2;
    }

    private const int GtaoDepthMips = 5;
    // _gtaoViewDepth needs 5 mip levels (TransientTexture is single-mip), and _gtaoFinal is bindless-registered.
    // _gtaoBentNormal exists only with BentNormals.
    private GPUTexture? _gtaoViewDepth, _gtaoFinal, _gtaoBentNormal;
    private ComputePipeline? _gtaoPrefilter, _gtaoMain, _gtaoDenoise, _gtaoMainBent, _gtaoDenoiseBent;
    private TextureHandle _hGtao, _hGtaoBentNormal, _hGtaoAo, _hGtaoAoBlurred, _hGtaoEdges;
    private bool _gtaoActive;

    private TextureHandle _hScreenDepth;
    private ComputePipeline? _screenDepthPipeline;

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenDepthPush
    {
        public Vector2i Size;
        public uint Samples, Pad;
    }

    // Each pixel's nearest depth sample, for ambient occlusion under MSAA (screen_depth.slang).
    private void ResolveScreenDepth(ICommandList cmd, GPUTexture depth, GPUTexture nearest)
    {
        cmd.SetComputePipeline(_screenDepthPipeline ??= new ComputePipeline(_shaders.ScreenDepth));
        cmd.SetTexture(2, depth, Sampler.NearestClamp);
        cmd.SetStorageTexture(3, nearest);
        cmd.PushConstants(new ScreenDepthPush { Size = new Vector2i(nearest.Width, nearest.Height), Samples = (uint)MsaaSamples });
        cmd.Dispatch((nearest.Width + 7) / 8, (nearest.Height + 7) / 8);
    }

    private void PrepareAmbientOcclusion(int width, int height)
    {
        _gtaoActive = AmbientOcclusion && !RtCacheActive && !RtFinalGatherActive;
        if (!_gtaoActive)
        {
            DisposeAmbientOcclusion();
            return;
        }
        if (_gtaoFinal is null || _gtaoFinal.Width != width || _gtaoFinal.Height != height)
        {
            DisposeAmbientOcclusion();
            _gtaoViewDepth = CreateGtaoTexture(width, height, GtaoDepthMips);
            _gtaoFinal = CreateGtaoTexture(width, height);
            _device.RegisterBindless(_gtaoFinal);
        }
        if (_gtaoFinal.BindlessIndex < 0) _gtaoActive = false;
        if (!BentNormals && !ScreenSpaceGiWanted)
        {
            _gtaoBentNormal?.Dispose();
            _gtaoBentNormal = null;
        }
        else if (_gtaoBentNormal is null)
        {
            _gtaoBentNormal = CreateGtaoTexture(width, height, format: TextureFormat.Rgba8Unorm);
            _device.RegisterBindless(_gtaoBentNormal);
        }
    }

    private static GPUTexture CreateGtaoTexture(int width, int height, int mips = 1,
        TextureFormat format = TextureFormat.R32Float) => new()
    {
        Width = width,
        Height = height,
        Format = format,
        Usage = TextureUsage.Storage | TextureUsage.Sampled,
        MipLevels = mips,
        MipmapMode = MipmapMode.Disabled
    };

    private void DisposeAmbientOcclusion()
    {
        _gtaoViewDepth?.Dispose();
        _gtaoViewDepth = null;
        _gtaoFinal?.Dispose();
        _gtaoFinal = null;
        _gtaoBentNormal?.Dispose();
        _gtaoBentNormal = null;
    }

    // XeGTAO.h's GTAOUpdateConstants with its default settings, for Sundex's reversed-Z infinite projection.
    private GtaoConstants GtaoConstantsFor(int width, int height)
    {
        var pixel = new Vector2(1f / width, 1f / height);
        var tanHalfFov = new Vector2(1f / MathF.Abs(_frameData.ScreenProj.Z), 1f / MathF.Abs(_frameData.ScreenProj.W));
        var mul = new Vector2(tanHalfFov.X * 2f, tanHalfFov.Y * -2f);
        return new GtaoConstants
        {
            ViewportSize = new Vector2i(width, height),
            ViewportPixelSize = pixel,
            DepthUnpackConsts = new Vector2(_frameData.CameraPosNear.W, 0f),
            CameraTanHalfFov = tanHalfFov,
            NdcToViewMul = mul,
            NdcToViewAdd = new Vector2(-tanHalfFov.X, tanHalfFov.Y),
            NdcToViewMulXPixelSize = mul * pixel,
            EffectRadius = MathF.Max(AmbientOcclusionRadius, 1e-3f),
            EffectFalloffRange = 0.615f,
            RadiusMultiplier = 1.457f,
            FinalValuePower = 2.2f,
            DenoiseBlurBeta = 1.2f,
            SampleDistributionPower = 2f,
            ThinOccluderCompensation = 0f,
            DepthMipSamplingOffset = 3.3f,
            // The noise moves each frame only where an upscaler accumulates frames.
            NoiseIndex = Upscaling ? (int)(_frameIndex % 64) : 0
        };
    }

    private static ShaderConstants WithBentNormals => default(ShaderConstants).With("BentNormals", true);

    private void DrawAmbientOcclusion(ICommandList cmd, in PassResources res)
    {
        var depth = res.GetTexture(_hScreenDepth);
        var gtaoAo = res.GetTexture(_hGtaoAo);
        var gtaoEdges = res.GetTexture(_hGtaoEdges);
        var width = depth.Width;
        var height = depth.Height;
        var consts = GtaoConstantsFor(width, height);

        cmd.SetComputePipeline(_gtaoPrefilter ??= new ComputePipeline(_shaders.GtaoPrefilter));
        cmd.SetTexture(2, depth, Sampler.NearestClamp);
        for (var mip = 0; mip < GtaoDepthMips; mip++) cmd.SetStorageTexture(3 + mip, _gtaoViewDepth!, mip);
        cmd.PushConstants(consts);
        cmd.Dispatch((width + 15) / 16, (height + 15) / 16);

        cmd.SetComputePipeline(_gtaoBentNormal is null
            ? _gtaoMain ??= new ComputePipeline(_shaders.GtaoMain)
            : _gtaoMainBent ??= new ComputePipeline(_shaders.GtaoMain, WithBentNormals));
        cmd.SetTexture(2, _gtaoViewDepth!, Sampler.NearestClamp);
        cmd.SetStorageTexture(3, gtaoAo);
        cmd.SetStorageTexture(4, gtaoEdges);
        cmd.PushConstants(consts);
        cmd.Dispatch((width + 7) / 8, (height + 7) / 8);

        // Without an upscaler's temporal accumulation, XeGTAO suggests more than its one "sharp" denoise pass.
        cmd.SetComputePipeline(_gtaoBentNormal is null
            ? _gtaoDenoise ??= new ComputePipeline(_shaders.GtaoDenoise)
            : _gtaoDenoiseBent ??= new ComputePipeline(_shaders.GtaoDenoise, WithBentNormals));
        var source = gtaoAo;
        if (!Upscaling)
        {
            var gtaoBlurred = res.GetTexture(_hGtaoAoBlurred);
            DenoiseAmbientOcclusion(cmd, consts, source, gtaoEdges, gtaoBlurred, depth, finalApply: false);
            source = gtaoBlurred;
        }
        DenoiseAmbientOcclusion(cmd, consts, source, gtaoEdges, _gtaoFinal!, depth, finalApply: true);
    }

    private void DenoiseAmbientOcclusion(ICommandList cmd, in GtaoConstants consts, GPUTexture source,
        GPUTexture edges, GPUTexture target, GPUTexture depth, bool finalApply)
    {
        cmd.SetTexture(2, source, Sampler.NearestClamp);
        cmd.SetTexture(3, edges, Sampler.NearestClamp);
        cmd.SetStorageTexture(4, target);
        cmd.SetTexture(5, depth, Sampler.NearestClamp);
        // The shader names this binding in every pass, so it holds the target where there are no bent normals to write.
        cmd.SetStorageTexture(6, _gtaoBentNormal ?? target);
        cmd.PushConstants(new GtaoDenoisePush { Consts = consts, FinalApply = finalApply ? 1u : 0u });
        cmd.Dispatch((consts.ViewportSize.X + 15) / 16, (consts.ViewportSize.Y + 7) / 8);
    }
}
