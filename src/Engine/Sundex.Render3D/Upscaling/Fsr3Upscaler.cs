using System.Numerics;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Vector2 = OpenTK.Mathematics.Vector2;
using Vector4 = OpenTK.Mathematics.Vector4;

namespace Sundex.Render3D;

/// <summary>
///     AMD FSR 3.1 upscaling, ported from the FidelityFX SDK v1.1.4 shaders (MIT) under Assets/Shaders/Fsr3.
///     This class does what the SDK's ffx_fsr3upscaler.cpp does on the CPU: it owns the history textures, fills the
///     constant buffers and runs the passes. It runs on any GPU the renderer runs on.
/// </summary>
internal sealed class Fsr3Upscaler : IUpscaler
{
    private const float FltEpsilon = 1.1920929e-7f;

    private ComputePipeline[]? _pipelines;
    private Shader[]? _shaders;

    private Vector2i _renderSize, _outputSize;
    private bool _odd, _fresh;
    private FsrConstants _constants;

    // Pairs ping-pong by frame; the rest live for one frame.
    private GPUTexture? _dilatedMotion, _dilatedDepth, _prevNearestDepth, _intermediate, _shadingChange, _newLocks,
        _spdMips, _farthestDepthMip1, _spdCounter, _dilatedReactive, _frameInfo, _zero;
    private readonly GPUTexture?[] _accumulation = new GPUTexture?[2], _luma = new GPUTexture?[2],
        _lumaHistory = new GPUTexture?[2], _upscaled = new GPUTexture?[2];

    public string? UnavailableReason => null;

    private enum Pass { PrepareInputs, LumaPyramid, ShadingChangePyramid, ShadingChange, PrepareReactivity, LumaInstability, Accumulate, Rcas }

    public void Dispatch(ICommandList cmd, in UpscaleInputs inputs)
    {
        var reset = inputs.Reset;
        if (inputs.RenderSize != _renderSize || inputs.OutputSize != _outputSize)
        {
            CreateTextures(inputs.RenderSize, inputs.OutputSize);
            reset = true;
        }

        _pipelines ??= CreatePipelines();
        UpdateConstants(inputs, reset);

        var odd = _odd;
        _odd = !_odd;
        var accRead = _accumulation[odd ? 1 : 0]!;
        var accWrite = _accumulation[odd ? 0 : 1]!;
        var upscaledRead = _upscaled[odd ? 1 : 0]!;
        var upscaledWrite = _upscaled[odd ? 0 : 1]!;
        var lumaHistoryRead = _lumaHistory[odd ? 1 : 0]!;
        var lumaHistoryWrite = _lumaHistory[odd ? 0 : 1]!;
        var luma = _luma[odd ? 1 : 0]!;
        var prevLuma = _luma[odd ? 0 : 1]!;

        cmd.PushLabel("FSR 3");
        // Vulkan doesn't zero new memory, so history starts from a clear rather than whatever was there.
        if (_fresh)
        {
            foreach (var t in (ReadOnlySpan<GPUTexture?>)
                     [.._accumulation, .._luma, .._lumaHistory, .._upscaled, _spdCounter, _zero, _newLocks])
                Clear(cmd, t!, Vector4.Zero);
            _fresh = false;
        }

        if (reset)
        {
            Clear(cmd, accRead, Vector4.Zero);
            Clear(cmd, _frameInfo!, new Vector4(-1f, 1f, 0f, 0f));
        }

        // Prepare inputs keeps the largest depth per pixel with atomics, from 0 under reversed Z.
        Clear(cmd, _prevNearestDepth!, Vector4.Zero);
        for (var mip = 0; mip < _spdMips!.MipLevels; mip++)
            Clear(cmd, _spdMips, Vector4.Zero, mip);

        var r = _renderSize;
        var o = _outputSize;
        var srcGroups = new Vector2i((r.X + 7) / 8, (r.Y + 7) / 8);
        var dstGroups = new Vector2i((o.X + 7) / 8, (o.Y + 7) / 8);
        // Single-pass downsampling: one 256-thread group per 64x64 tile of the render size.
        var spdGroups = new Vector2i((r.X - 1) / 64 + 1, (r.Y - 1) / 64 + 1);
        var spd = new SpdConstants
        {
            Mips = (uint)Math.Min(MathF.Floor(MathF.Log2(Math.Max(r.X, r.Y))), 12f),
            NumWorkGroups = (uint)(spdGroups.X * spdGroups.Y),
            RenderWidth = (uint)r.X,
            RenderHeight = (uint)r.Y
        };

        Begin(cmd, Pass.PrepareInputs, 10);
        cmd.SetTexture(2, inputs.Velocity, Sampler.NearestClamp);
        cmd.SetTexture(3, inputs.Depth, Sampler.LinearClamp);
        cmd.SetTexture(4, inputs.Color, Sampler.LinearClamp);
        cmd.SetStorageTexture(5, _dilatedMotion!);
        cmd.SetStorageTexture(6, _dilatedDepth!);
        cmd.SetStorageTexture(7, _prevNearestDepth!);
        cmd.SetStorageTexture(8, _intermediate!);
        cmd.SetStorageTexture(9, luma);
        cmd.Dispatch(srcGroups.X, srcGroups.Y);

        Begin(cmd, Pass.LumaPyramid, 13);
        cmd.PushUniforms(14, spd);
        cmd.SetTexture(2, luma, Sampler.LinearClamp);
        cmd.SetTexture(3, _intermediate!, Sampler.LinearClamp);
        cmd.SetStorageTexture(4, _spdCounter!);
        cmd.SetStorageTexture(5, _frameInfo!);
        for (var mip = 0; mip < 6; mip++)
            cmd.SetStorageTexture(6 + mip, _spdMips, mip);
        cmd.SetStorageTexture(12, _farthestDepthMip1!);
        cmd.Dispatch(spdGroups.X, spdGroups.Y);

        Begin(cmd, Pass.ShadingChangePyramid, 13);
        cmd.PushUniforms(14, spd);
        cmd.SetTexture(2, luma, Sampler.LinearClamp);
        cmd.SetTexture(3, prevLuma, Sampler.LinearClamp);
        cmd.SetTexture(4, _dilatedMotion!, Sampler.LinearClamp);
        cmd.SetStorageTexture(6, _spdCounter!);
        for (var mip = 0; mip < 6; mip++)
            cmd.SetStorageTexture(7 + mip, _spdMips, mip);
        cmd.Dispatch(spdGroups.X, spdGroups.Y);

        Begin(cmd, Pass.ShadingChange, 4);
        cmd.SetTexture(2, _spdMips, Sampler.LinearMipmapClamp);
        cmd.SetStorageTexture(3, _shadingChange!);
        cmd.Dispatch((r.X / 2 + 7) / 8, (r.Y / 2 + 7) / 8);

        Begin(cmd, Pass.PrepareReactivity, 14);
        cmd.SetTexture(2, _prevNearestDepth!, Sampler.NearestClamp);
        cmd.SetTexture(3, _dilatedMotion!, Sampler.LinearClamp);
        cmd.SetTexture(4, _dilatedDepth!, Sampler.LinearClamp);
        cmd.SetTexture(5, inputs.Reactive, Sampler.LinearClamp);
        // No separate transparency and composition mask: the reactive mask covers it.
        cmd.SetTexture(6, _zero!, Sampler.LinearClamp);
        cmd.SetTexture(7, accRead, Sampler.LinearClamp);
        cmd.SetTexture(8, _shadingChange!, Sampler.LinearClamp);
        cmd.SetTexture(9, luma, Sampler.LinearClamp);
        cmd.SetStorageTexture(11, _dilatedReactive!);
        cmd.SetStorageTexture(12, _newLocks!);
        cmd.SetStorageTexture(13, accWrite);
        cmd.Dispatch(srcGroups.X, srcGroups.Y);

        Begin(cmd, Pass.LumaInstability, 11);
        cmd.SetTexture(3, _dilatedReactive!, Sampler.LinearClamp);
        cmd.SetTexture(4, _dilatedMotion!, Sampler.LinearClamp);
        cmd.SetTexture(5, _frameInfo!, Sampler.NearestClamp);
        cmd.SetTexture(6, lumaHistoryRead, Sampler.LinearClamp);
        cmd.SetTexture(7, _farthestDepthMip1!, Sampler.LinearClamp);
        cmd.SetTexture(8, luma, Sampler.LinearClamp);
        cmd.SetStorageTexture(9, lumaHistoryWrite);
        cmd.SetStorageTexture(10, _intermediate!);
        cmd.Dispatch(srcGroups.X, srcGroups.Y);

        Begin(cmd, Pass.Accumulate, 14);
        cmd.SetTexture(3, _dilatedReactive!, Sampler.LinearClamp);
        cmd.SetTexture(4, _dilatedMotion!, Sampler.LinearClamp);
        cmd.SetTexture(5, upscaledRead, Sampler.LinearClamp);
        cmd.SetTexture(7, _farthestDepthMip1!, Sampler.LinearClamp);
        cmd.SetTexture(8, luma, Sampler.LinearClamp);
        cmd.SetTexture(9, _intermediate!, Sampler.LinearClamp);
        cmd.SetTexture(10, inputs.Color, Sampler.LinearClamp);
        cmd.SetStorageTexture(11, upscaledWrite);
        cmd.SetStorageTexture(12, inputs.Output);
        cmd.SetStorageTexture(13, _newLocks!);
        cmd.Dispatch(dstGroups.X, dstGroups.Y);

        // Accumulate already wrote the unsharpened frame; RCAS overwrites it when sharpening.
        if (inputs.Sharpness > 0f)
        {
            Begin(cmd, Pass.Rcas, 5);
            cmd.PushUniforms(6, RcasConstants(inputs.Sharpness));
            cmd.SetTexture(3, upscaledWrite, Sampler.LinearClamp);
            cmd.SetStorageTexture(4, inputs.Output);
            cmd.Dispatch((o.X + 15) / 16, (o.Y + 15) / 16);
        }

        cmd.PopLabel();
    }

    private void Begin(ICommandList cmd, Pass pass, int constantsBinding)
    {
        cmd.SetComputePipeline(_pipelines![(int)pass]);
        cmd.PushUniforms(constantsBinding, _constants);
    }

    /// <summary>Fills the constants as ffxFsr3UpscalerContextDispatch does.</summary>
    private void UpdateConstants(in UpscaleInputs inputs, bool reset)
    {
        ref var c = ref _constants;
        var r = inputs.RenderSize;
        var o = inputs.OutputSize;

        c.PreviousRenderSize = c.RenderSize;
        c.RenderSize = r;
        c.MaxRenderSize = r;
        c.PreviousUpscaleSize = c.UpscaleSize;
        c.UpscaleSize = o;
        c.MaxUpscaleSize = o;
        c.PreviousJitter = c.Jitter;
        c.Jitter = inputs.Jitter;

        // Reversed, infinite projection: view depth = near / (device depth + epsilon).
        var aspect = (float)r.X / r.Y;
        var cotHalfFovY = 1f / MathF.Tan(inputs.VerticalFov * 0.5f);
        c.DeviceToViewDepth = new Vector4(-FltEpsilon, inputs.Near, aspect / cotHalfFovY, 1f / cotHalfFovY);
        c.TanHalfFov = MathF.Tan(inputs.VerticalFov * 0.5f) * aspect;
        c.ViewSpaceToMetersFactor = 1f;

        // The renderer's motion vectors are current minus previous UV; FSR wants previous minus current.
        c.MotionVectorScale = new Vector2(-1f, -1f);
        c.DownscaleFactor = new Vector2((float)r.X / o.X, (float)r.Y / o.Y);
        c.MotionVectorJitterCancellation = Vector2.Zero;

        // The jitter phase count follows the scale one step per frame, so locks survive a scale change.
        var ratio = (float)o.X / r.X;
        var phases = (int)(8f * ratio * ratio);
        c.JitterSequenceLength = reset || c.JitterSequenceLength == 0f
            ? phases
            : c.JitterSequenceLength + Math.Sign(phases - c.JitterSequenceLength);

        c.DeltaTime = Math.Clamp(inputs.DeltaTime, 0f, 1f);
        c.DeltaPreExposure = 1f;
        c.FrameIndex = reset ? 0f : c.FrameIndex + 1f;
        c.VelocityFactor = 1f;
        c.ReactivenessScale = 1f;
        c.ShadingChangeScale = 1f;
        c.AccumulationAddedPerFrame = 1f / 3f;
        c.MinDisocclusionAccumulation = -1f / 3f;
        c.Exposure = inputs.Exposure;
    }

    /// <summary>FsrRcasCon with the SDK's remap of sharpness 0..1 to 2..0 stops.</summary>
    private static RcasConstantsData RcasConstants(float sharpness)
    {
        var linear = MathF.Pow(2f, -(-2f * sharpness + 2f));
        var half = BitConverter.HalfToUInt16Bits((Half)linear);
        return new RcasConstantsData { X = BitConverter.SingleToUInt32Bits(linear), Y = half | ((uint)half << 16) };
    }

    private static void Clear(ICommandList cmd, GPUTexture texture, Vector4 value, int mip = 0)
    {
        var colors = new ColorAttachments();
        colors[0] = new ColorAttachment(texture, Clear: value, Mip: mip);
        cmd.BeginPass(new PassDescription { Colors = colors, ColorCount = 1 });
        cmd.EndPass();
    }

    private ComputePipeline[] CreatePipelines()
    {
        string[] names =
        [
            "prepare_inputs", "luma_pyramid", "shading_change_pyramid", "shading_change", "prepare_reactivity",
            "luma_instability", "accumulate", "rcas"
        ];
        _shaders = names.Select(n => Render3DShaders.LoadOwned($"Fsr3.fsr3_{n}")).ToArray();
        return _shaders.Select(s => new ComputePipeline(s)).ToArray();
    }

    private void CreateTextures(Vector2i render, Vector2i output)
    {
        DisposeTextures();
        _renderSize = render;
        _outputSize = output;
        _fresh = true;

        var half = new Vector2i(Math.Max(1, render.X / 2), Math.Max(1, render.Y / 2));
        _dilatedMotion = Texture(render, TextureFormat.Rg16Float);
        _dilatedDepth = Texture(render, TextureFormat.R32Float);
        _prevNearestDepth = Texture(render, TextureFormat.R32Uint, clearable: true);
        // Holds the farthest depth, then later in the frame the luma instability.
        _intermediate = Texture(render, TextureFormat.R16Float);
        _shadingChange = Texture(half, TextureFormat.R8Unorm);
        _newLocks = Texture(output, TextureFormat.R8Unorm, clearable: true);
        _spdMips = Texture(half, TextureFormat.Rg16Float, clearable: true,
            mips: BitOperations.Log2((uint)Math.Max(half.X, half.Y)) + 1);
        _farthestDepthMip1 = Texture(half, TextureFormat.R16Float);
        _spdCounter = Texture(Vector2i.One, TextureFormat.R32Uint, clearable: true);
        _dilatedReactive = Texture(render, TextureFormat.Rgba8Unorm);
        _frameInfo = Texture(Vector2i.One, TextureFormat.Rgba32Float, clearable: true);
        _zero = Texture(Vector2i.One, TextureFormat.R8Unorm, clearable: true);
        for (var i = 0; i < 2; i++)
        {
            _accumulation[i] = Texture(render, TextureFormat.R8Unorm, clearable: true);
            _luma[i] = Texture(render, TextureFormat.R16Float, clearable: true);
            _lumaHistory[i] = Texture(render, TextureFormat.Rgba16Float, clearable: true);
            _upscaled[i] = Texture(output, TextureFormat.Rgba16Float, clearable: true);
        }
    }

    private static GPUTexture Texture(Vector2i size, TextureFormat format, bool clearable = false, int mips = 1) => new()
    {
        Width = size.X,
        Height = size.Y,
        Format = format,
        MipLevels = mips,
        MipmapMode = MipmapMode.Disabled,
        Usage = TextureUsage.Sampled | TextureUsage.Storage | (clearable ? TextureUsage.RenderTarget : 0)
    };

    private void DisposeTextures()
    {
        foreach (var t in (ReadOnlySpan<GPUTexture?>)
                 [_dilatedMotion, _dilatedDepth, _prevNearestDepth, _intermediate, _shadingChange, _newLocks, _spdMips,
                  _farthestDepthMip1, _spdCounter, _dilatedReactive, _frameInfo, _zero,
                  .._accumulation, .._luma, .._lumaHistory, .._upscaled])
            t?.Dispose();
    }

    public void Dispose()
    {
        DisposeTextures();
        if (_shaders is not null)
            foreach (var s in _shaders)
                s.Dispose();
    }

    // Matches cbFSR3Upscaler in ffx_fsr3upscaler_callbacks_sundex.h (std140, 152 bytes).
    [StructLayout(LayoutKind.Sequential)]
    private struct FsrConstants
    {
        public Vector2i RenderSize, PreviousRenderSize, UpscaleSize, PreviousUpscaleSize, MaxRenderSize, MaxUpscaleSize;
        public Vector4 DeviceToViewDepth;
        public Vector2 Jitter, PreviousJitter, MotionVectorScale, DownscaleFactor, MotionVectorJitterCancellation;
        public float TanHalfFov, JitterSequenceLength, DeltaTime, DeltaPreExposure, ViewSpaceToMetersFactor, FrameIndex;
        public float VelocityFactor, ReactivenessScale, ShadingChangeScale, AccumulationAddedPerFrame,
            MinDisocclusionAccumulation, Exposure;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpdConstants
    {
        public uint Mips, NumWorkGroups, WorkGroupOffsetX, WorkGroupOffsetY, RenderWidth, RenderHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RcasConstantsData
    {
        public uint X, Y, Z, W;
    }
}
