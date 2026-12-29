using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    private const float MinRenderScale = 0.33f;

    private float _renderScale = 1f;
    private readonly DynamicScale _dynamicScale = new();
    private long _lastFrameStart;
    private Fsr3Upscaler? _fsr3;
    private FfxUpscaler? _fsr4;
    private ComputePipeline? _upscaleInputs;

    // This frame's upscaler, or null when it renders without one.
    private IUpscaler? _upscaler;
    private bool _resetHistory = true;
    private Vector2i _outputSize;
    private Vector2 _jitterPixels;
    private TextureHandle _hOpaqueColor, _hReactive, _hUpscaleDepth, _hUpscaled, _hPostColor;

    /// <summary>The last upscaled frame's reactive mask, for tests.</summary>
    internal GPUTexture? ReactiveTexture { get; private set; }

    /// <summary>The temporal upscaler that resolves the frame (overridable via <c>SUNDEX_UPSCALER</c>).</summary>
    public Upscaler Upscaler { get; set; }

    /// <summary>
    ///     The fraction of the output size, per axis, that the scene renders at: 0.33 to 1 (overridable via
    ///     <c>SUNDEX_RENDER_SCALE</c>). Without an upscaler, Tonemap stretches a smaller frame bilinearly.
    /// </summary>
    public float RenderScale
    {
        get => _renderScale;
        set => _renderScale = Math.Clamp(value, MinRenderScale, 1f);
    }

    /// <summary>
    ///     The frames per second to hold by rendering at down to 0.8 of <see cref="RenderScale" />, without an upscaler. 0 keeps
    ///     the scale.
    /// </summary>
    public int TargetFrameRate
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            _dynamicScale.Reset();
        }
    }

    /// <summary>Sharpening after the upscale, 0 (off) to 1.</summary>
    public float UpscaleSharpness { get; set; }

    /// <summary>The size the last frame's scene rendered at, before any upscale.</summary>
    public Vector2i RenderSize { get; private set; }

    /// <summary>The upscaler the last frame ran, or <see cref="Upscaler.Off" />.</summary>
    public Upscaler ActiveUpscaler { get; private set; }

    /// <summary>Why <paramref name="upscaler" /> can't run on this device, or null when it can.</summary>
    public string? UpscalerUnavailableReason(Upscaler upscaler) => upscaler switch
    {
        Upscaler.Fsr3 => (_fsr3 ??= new Fsr3Upscaler()).UnavailableReason,
        Upscaler.Fsr4 => (_fsr4 ??= new FfxUpscaler(_device)).UnavailableReason,
        _ => null
    };

    /// <summary>Drops all that is remembered from earlier frames for the picture, as a camera cut needs.</summary>
    public void ResetTemporalHistory()
    {
        _resetHistory = true;
        _rtFinalGather?.InvalidateHistory();
        _sceneHistoryFrame = -2;
        _fogFrame = -2;
        _fogLampFrame = -2;
        _fogSkyFrame = -2;
        _glossyFrame = -2;
        _softShadowHistoryFrame = -2;
        _ptRestirFrame = -2;
        _rtPathFrameCount = 0;
        _atmosphere.ResetClouds();
        _hasPrevVP = false;
    }

    private bool Upscaling => _upscaler is not null;

    internal bool ReusesSceneDepthForUpscale => _upscaler == _fsr4 && _needsSceneDepth;

    private static Upscaler ParseUpscalerEnv(string value) => value.Trim().ToLowerInvariant() switch
    {
        "fsr3" => Upscaler.Fsr3,
        "fsr4" => Upscaler.Fsr4,
        _ => Upscaler.Off
    };

    /// <summary>Picks this frame's upscaler and turns the output size into the render size.</summary>
    private void BeginUpscaleFrame(ref int width, ref int height)
    {
        _outputSize = new Vector2i(width, height);
        // The RT debug views and path tracer write the final image themselves, at full size.
        var debugView = RtOverridesHdr;
        var upscaler = debugView ? Upscaler.Off : Upscaler;
        _upscaler = upscaler switch
        {
            Upscaler.Fsr3 when UpscalerUnavailableReason(upscaler) is null => _fsr3,
            Upscaler.Fsr4 when UpscalerUnavailableReason(upscaler) is null => _fsr4,
            _ => null
        };
        ActiveUpscaler = _upscaler is null ? Upscaler.Off : upscaler;
        // History from before a stretch without the upscaler is stale.
        if (_upscaler is null) _resetHistory = true;

        var now = Stopwatch.GetTimestamp();
        if (TargetFrameRate > 0 && _lastFrameStart != 0)
            _dynamicScale.Add((float)Stopwatch.GetElapsedTime(_lastFrameStart, now).TotalMilliseconds, 1000f / TargetFrameRate);
        _lastFrameStart = now;
        var scale = debugView ? 1f : Upscaling ? _renderScale : Math.Max(_renderScale * _dynamicScale.Scale, MinRenderScale);
        width = Math.Max(1, (int)MathF.Round(width * scale));
        height = Math.Max(1, (int)MathF.Round(height * scale));
        RenderSize = new Vector2i(width, height);

        // Textures sharpen by the upscale ratio and one level more, as AMD recommends, while FSR runs.
        _device.MipLodBias = Upscaling ? MathF.Log2((float)width / _outputSize.X) - 1f : 0f;
    }

    /// <summary>Jitters the projection over a Halton sequence long enough to cover each output pixel.</summary>
    private void JitterCamera(PerspectiveCamera camera, int width, int height)
    {
        if (!UseJitter && !Upscaling)
        {
            _jitterPixels = Vector2.Zero;
            return;
        }

        var ratio = (float)_outputSize.X / width;
        var phases = Math.Max(1, (int)(8f * ratio * ratio)); // As FSR counts them
        var index = _frameIndex % phases + 1;
        _jitterPixels = new Vector2(Halton(index, 2) - 0.5f, Halton(index, 3) - 0.5f);
        // Pixel y runs down and NDC y up.
        camera.Jitter = new Vector2(2f * _jitterPixels.X / width, -2f * _jitterPixels.Y / height);
    }

    private void CreateUpscaleTextures(int width, int height)
    {
        const TextureUsage storage = TextureUsage.Storage | TextureUsage.Sampled;
        if (_needsSceneColor || Upscaling)
        {
            var opaqueUsage = _needsSceneColor && Multisampled
                ? TextureUsage.Sampled | TextureUsage.RenderTarget | TextureUsage.Storage
                : TextureUsage.Sampled | TextureUsage.RenderTarget;
            _hOpaqueColor = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.Rgba16Float, opaqueUsage));
        }
        else
        {
            _hOpaqueColor = default;
        }

        if (!Upscaling)
        {
            _hPostColor = _hHdrShaded;
            return;
        }

        _hReactive = _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.R8Unorm, storage));
        // The FSR 4 library views every input as a colour image, which a depth buffer can't be.
        // When OpaqueColorSnapshot already copies depth into _hSceneDepthCopy, reuse it directly.
        _hUpscaleDepth = _upscaler == _fsr4
            ? _needsSceneDepth
                ? _hSceneDepthCopy
                : _graph.CreateTexture(new TransientTexture(width, height, TextureFormat.R32Float, storage))
            : _hHiZDepth;
        _hUpscaled = _graph.CreateTexture(new TransientTexture(_outputSize.X, _outputSize.Y, TextureFormat.Rgba16Float, storage));
        _hPostColor = _hUpscaled;
    }

    private void AddUpscalePasses(PassState state)
    {
        if (!Upscaling) return;

        _graph.AddPass("UpscaleInputs", state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Read(r._hHiZDepth);
                b.Read(r._hOpaqueColor);
                b.Read(r._hHdrShaded);
                b.Write(r._hVelocityResolved);
                b.Write(r._hReactive);
                if (r._hUpscaleDepth != r._hHiZDepth)
                {
                    if (r.ReusesSceneDepthForUpscale) b.Read(r._hUpscaleDepth);
                    else b.Write(r._hUpscaleDepth);
                }
            },
            static (cmd, in res, in s) => s.Renderer.DispatchUpscaleInputs(cmd, res));

        _graph.AddPass("Upscale", state,
            static (ref b, in s) =>
            {
                var r = s.Renderer;
                b.Read(r._hHdrShaded);
                b.Read(r._hUpscaleDepth);
                b.Read(r._hVelocityResolved);
                b.Read(r._hReactive);
                b.Write(r._hUpscaled);
            },
            static (cmd, in res, in s) => s.Renderer.DispatchUpscale(cmd, res));
    }

    /// <summary>Gives the sky camera motion and builds the reactive mask from the colour before and after transparents.</summary>
    private void DispatchUpscaleInputs(ICommandList cmd, in PassResources res)
    {
        var size = RenderSize;
        cmd.SetComputePipeline(_upscaleInputs ??= new ComputePipeline(_shaders.UpscaleInputs));
        cmd.SetTexture(2, res.GetTexture(_hHiZDepth), Sampler.NearestClamp);
        cmd.SetTexture(3, res.GetTexture(_hOpaqueColor), Sampler.NearestClamp);
        cmd.SetTexture(4, res.GetTexture(_hHdrShaded), Sampler.NearestClamp);
        cmd.SetStorageTexture(5, res.GetTexture(_hVelocityResolved));
        ReactiveTexture = res.GetTexture(_hReactive);
        cmd.SetStorageTexture(6, ReactiveTexture);
        cmd.PushConstants(new UpscaleInputsPush
        {
            // Row vectors: clip to world with this frame's camera, then world to last frame's clip.
            ClipToPrevClip = _clipToPrevClip,
            Width = (uint)size.X,
            Height = (uint)size.Y,
            Exposure = AppliedExposure
        });
        cmd.Dispatch((size.X + 7) / 8, (size.Y + 7) / 8);

        if (_hUpscaleDepth != _hHiZDepth && !ReusesSceneDepthForUpscale)
            CopySceneDepth(cmd, res.GetTexture(_hHiZDepth), res.GetTexture(_hUpscaleDepth));
    }

    private void DispatchUpscale(ICommandList cmd, in PassResources res)
    {
        var camera = _customContext.Camera;
        _upscaler!.Dispatch(cmd, new UpscaleInputs
        {
            Color = res.GetTexture(_hHdrShaded),
            Depth = res.GetTexture(_hUpscaleDepth),
            Velocity = res.GetTexture(_hVelocityResolved),
            Reactive = res.GetTexture(_hReactive),
            Output = res.GetTexture(_hUpscaled),
            RenderSize = RenderSize,
            OutputSize = _outputSize,
            Jitter = _jitterPixels,
            Exposure = AppliedExposure,
            Sharpness = Math.Clamp(UpscaleSharpness, 0f, 1f),
            DeltaTime = _dt,
            Near = camera.NearPlane,
            VerticalFov = camera.FieldOfViewY,
            Reset = _resetHistory
        });
        _resetHistory = false;
    }

    private void DisposeUpscalers()
    {
        _fsr3?.Dispose();
        _fsr4?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UpscaleInputsPush
    {
        public Matrix4 ClipToPrevClip;
        public uint Width;
        public uint Height;
        public float Exposure;
        public float Pad;
    }
}
