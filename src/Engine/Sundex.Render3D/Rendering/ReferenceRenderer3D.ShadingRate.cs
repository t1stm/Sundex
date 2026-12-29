using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    private const int ErrorTileSize = 8;

    private GPUTexture? _shadingErrors, _shadingRates;
    private TextureHandle _hShadingErrors, _hShadingRates;
    private ComputePipeline? _shadingErrorPipeline, _shadingRatePipeline;
    private bool _shadingRateActive, _shadingErrorsValid;

    /// <summary>
    ///     Lets neighbouring pixels share a shaded color where the last frame shows no visible difference between them.
    ///     Edges stay as sharp, as depth and coverage keep their full resolution. Only pipelines with
    ///     <see cref="PipelineDescription.CoarseShading" /> take part. It has no effect without
    ///     <see cref="SupportsVariableRateShading" />, nor on what <see cref="VisBufferActive" /> shades in compute.
    /// </summary>
    public bool VariableRateShading { get; set; } = true;

    public bool SupportsVariableRateShading => _device.Capabilities.ShadingRateTexelSize > 0;

    private void PrepareShadingRate(int width, int height)
    {
        _shadingRateActive = VariableRateShading && SupportsVariableRateShading
                             // Else the visibility buffer leaves no pass that could take part.
                             && (!VisBufferActive || _scene.CustomGeometry.Count > 0)
                             && MsaaSamples <= _device.Capabilities.ShadingRateMaxSamples
                             && !RtOverridesHdr && !LinearHdrOutput && ShadingView == ShadingView.Lit;
        if (!_shadingRateActive)
        {
            DisposeShadingRate();
            return;
        }

        var texel = _device.Capabilities.ShadingRateTexelSize;
        var tiles = TileCount(width, height, ErrorTileSize);
        var rates = TileCount(width, height, texel);
        if (_shadingErrors is not null && _shadingErrors.Width == tiles.X && _shadingErrors.Height == tiles.Y) return;
        DisposeShadingRate();
        _shadingErrors = new GPUTexture
        {
            Width = tiles.X, Height = tiles.Y, Format = TextureFormat.Rg16Float, MipmapMode = MipmapMode.Disabled,
            Usage = TextureUsage.Storage | TextureUsage.Sampled
        };
        _shadingRates = new GPUTexture
        {
            Width = rates.X, Height = rates.Y, Format = TextureFormat.R8Uint, MipmapMode = MipmapMode.Disabled,
            Usage = TextureUsage.Storage | TextureUsage.ShadingRate
        };
    }

    private static Vector2i TileCount(int width, int height, int tile) => new((width + tile - 1) / tile, (height + tile - 1) / tile);

    private void ImportShadingRate()
    {
        if (!_shadingRateActive) return;
        _hShadingErrors = _graph.Import(_shadingErrors!);
        _hShadingRates = _graph.Import(_shadingRates!);
    }

    private void AddShadingRatePass(PassState state)
    {
        if (!_shadingRateActive) return;
        _graph.AddPass("ShadingRate", state,
            static (ref b, in s) =>
            {
                b.Read(s.Renderer._hHiZDepth);
                b.Read(s.Renderer._hShadingErrors);
                b.Write(s.Renderer._hShadingRates);
            },
            static (cmd, in res, in s) => s.Renderer.PickShadingRates(cmd, res));
    }

    private void PickShadingRates(ICommandList cmd, in PassResources res)
    {
        var size = RenderSize;
        var rates = res.GetTexture(_hShadingRates);
        cmd.SetComputePipeline(_shadingRatePipeline ??= new ComputePipeline(_shaders.ShadingRate));
        cmd.SetTexture(2, res.GetTexture(_hHiZDepth), Sampler.NearestClamp);
        cmd.SetTexture(3, res.GetTexture(_hShadingErrors), Sampler.NearestClamp);
        cmd.SetStorageTexture(4, rates);
        cmd.PushConstants(new ShadingRatePush
        {
            ClipToPrevClip = _clipToPrevClip,
            Size = size,
            TexelSize = (uint)_device.Capabilities.ShadingRateTexelSize,
            MaxError = _shadingErrorsValid ? RenderRates.CoarseShadingMaxError : -1f,
            Frame = (uint)_frameIndex,
            RefreshFrames = RenderRates.CoarseShadingRefreshFrames
        });
        cmd.Dispatch((rates.Width + 7) / 8, (rates.Height + 7) / 8);
    }

    private void AddShadingErrorPass(PassState state)
    {
        if (!_shadingRateActive) return;
        _graph.AddPass("ShadingError", state,
            static (ref b, in s) =>
            {
                b.Read(s.Renderer._hHdrShaded);
                b.Write(s.Renderer._hShadingErrors);
                b.SideEffects();
            },
            static (cmd, in res, in s) => s.Renderer.MeasureShadingErrors(cmd, res));
    }

    private void MeasureShadingErrors(ICommandList cmd, in PassResources res)
    {
        var errors = res.GetTexture(_hShadingErrors);
        cmd.SetComputePipeline(_shadingErrorPipeline ??= new ComputePipeline(_shaders.ShadingError));
        cmd.SetTexture(2, res.GetTexture(_hHdrShaded), Sampler.NearestClamp);
        cmd.SetStorageTexture(3, errors);
        cmd.PushConstants(new ShadingErrorPush { Size = RenderSize, Exposure = AppliedExposure });
        cmd.Dispatch((errors.Width + 7) / 8, (errors.Height + 7) / 8);
        _shadingErrorsValid = true;
    }

    private void DisposeShadingRate()
    {
        _shadingErrors?.Dispose();
        _shadingRates?.Dispose();
        _shadingErrors = _shadingRates = null;
        _shadingErrorsValid = false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShadingErrorPush
    {
        public Vector2i Size;
        public float Exposure;
        public uint Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShadingRatePush
    {
        public Matrix4 ClipToPrevClip;
        public Vector2i Size;
        public uint TexelSize;
        public float MaxError;
        public uint Frame, RefreshFrames;
    }
}
