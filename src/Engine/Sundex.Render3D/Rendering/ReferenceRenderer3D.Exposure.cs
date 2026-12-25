using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    private const int HistogramBins = 256;
    private const float HistogramMinEv = -16f;
    private const float HistogramRangeEv = 24f;

    /// <summary>The scene luminance that gets 0 EV: a meadow at noon under the default sun.</summary>
    private const float KeyLuminance = 0.22f;

    private readonly GpuOnlyBuffer _exposureHistogram = new(BufferUsage.Storage, HistogramBins * sizeof(uint));
    private readonly ReadbackBuffer[] _exposureReadback = [new(HistogramBins * sizeof(uint)), new(HistogramBins * sizeof(uint)), new(HistogramBins * sizeof(uint))];
    private readonly bool[] _exposureSlotValid = new bool[3];
    private ComputePipeline? _exposureHistogramPipeline;
    private BufferHandle _hExposureHistogram;
    private bool _snapExposure = true;

    /// <summary>Adapts exposure to the scene's brightness. Off, <see cref="Exposure" /> alone sets it.</summary>
    public bool AutoExposure { get; set; }

    /// <summary>The share of a change in scene brightness that auto exposure cancels.</summary>
    public float AutoExposureStrength { get; set; } = 1f;

    /// <summary>
    ///     The share that auto exposure cancels of what is darker than <see cref="DeepShadeEv" />, such as a room seen from
    ///     inside by day. Below <see cref="AutoExposureStrength" /> it has no effect.
    /// </summary>
    public float DeepShadeExposureStrength { get; set; }

    /// <summary>How far under a meadow at noon deep shade starts.</summary>
    private const float DeepShadeEv = -2.5f;

    /// <summary>The lowest and highest EV auto exposure applies.</summary>
    public Vector2 AutoExposureRangeEv { get; set; } = new(-4f, 6f);

    /// <summary>How fast auto exposure adapts, per second: to a brighter scene, then to a darker one.</summary>
    public Vector2 AdaptationSpeed { get; set; } = new(3f, 1f);

    /// <summary>The EV auto exposure applies on top of <see cref="Exposure" />; 0 while it is off.</summary>
    public float AutoExposureEv { get; private set; }

    /// <summary>
    ///     Scene luminances where rod vision starts, and where it takes over fully: darker pixels turn desaturated
    ///     and blue. Zero turns it off.
    /// </summary>
    public Vector2 NightVision { get; set; }

    /// <summary>The exposure the tonemapper and the upscalers apply.</summary>
    private float AppliedExposure => Exposure * MathF.Pow(2f, AutoExposureEv);

    // 0 to 1: how much exposure lifts a dark scene. It lifts the noise of indirect light with it, so the gather works harder.
    private float GatherDarkness => Math.Clamp((MathF.Log2(AppliedExposure) - 3f) / 3f, 0f, 1f);

    /// <summary>Moves <see cref="AutoExposureEv" /> toward the target from the histogram of a few frames ago.</summary>
    private void UpdateAutoExposure(float dt)
    {
        // A debug view isn't exposed, so exposure holds where the lit frame left it.
        if (ShadingView != ShadingView.Lit) return;
        if (!AutoExposure || RtDebugActive)
        {
            AutoExposureEv = 0f;
            _snapExposure = true;
            return;
        }

        // The ring is written at _frameIndex % 3, so the next slot is the oldest.
        var slot = (_frameIndex + 1) % _exposureReadback.Length;
        Span<uint> bins = stackalloc uint[HistogramBins];
        if (!_exposureSlotValid[slot] || !_exposureReadback[slot].TryRead(MemoryMarshal.AsBytes(bins), out _)) return;

        var target = Math.Clamp(
            ExposureTarget(MeanEv(bins) - MathF.Log2(KeyLuminance), AutoExposureStrength, DeepShadeExposureStrength),
            AutoExposureRangeEv.X, AutoExposureRangeEv.Y);
        if (_snapExposure)
        {
            AutoExposureEv = target;
            _snapExposure = false;
            return;
        }
        var speed = target < AutoExposureEv ? AdaptationSpeed.X : AdaptationSpeed.Y;
        AutoExposureEv += (target - AutoExposureEv) * (1f - MathF.Exp(-dt * speed));
    }

    /// <summary>The EV that answers a scene <paramref name="sceneEv" /> brighter than the key luminance.</summary>
    internal static float ExposureTarget(float sceneEv, float strength, float deepShadeStrength) =>
        -strength * sceneEv + MathF.Max(deepShadeStrength - strength, 0f) * MathF.Max(DeepShadeEv - sceneEv, 0f);

    /// <summary>The weighted mean log₂ luminance of the 10th to 90th percentile, so the sun and deep shadow don't pump it.</summary>
    private static float MeanEv(ReadOnlySpan<uint> bins)
    {
        double total = 0;
        foreach (var b in bins) total += b;
        if (total <= 0) return MathF.Log2(KeyLuminance);

        double low = total * 0.1, high = total * 0.9, seen = 0, sum = 0, weight = 0;
        for (var i = 0; i < bins.Length; i++)
        {
            var count = Math.Min(seen + bins[i], high) - Math.Max(seen, low);
            seen += bins[i];
            if (count <= 0) continue;
            sum += count * (HistogramMinEv + HistogramRangeEv * i / (HistogramBins - 1));
            weight += count;
        }
        return weight > 0 ? (float)(sum / weight) : MathF.Log2(KeyLuminance);
    }

    private void AddExposurePass(PassState state)
    {
        if (!AutoExposure || RtDebugActive || ShadingView != ShadingView.Lit) return;
        // Four is no multiple of the ring's size, so every slot still gets its turn.
        if (SimpleShading && _frameIndex % 4 != 0 && !_snapExposure) return;
        _hExposureHistogram = _graph.Import(_exposureHistogram);
        _graph.AddPass("ExposureHistogram", state,
            static (ref b, in s) =>
            {
                b.Read(s.Renderer._hHdrShaded);
                b.Write(s.Renderer._hExposureHistogram);
                b.SideEffects();
            },
            static (cmd, in res, in s) => s.Renderer.ExposureHistogram(cmd, res));
    }

    // ponytail: the CPU takes the percentile mean of the read-back bins, so no averaging pass.
    private void ExposureHistogram(ICommandList cmd, in PassResources res)
    {
        var size = RenderSize;
        var histogram = res.GetBuffer(_hExposureHistogram);
        cmd.FillBuffer(histogram, 0, HistogramBins * sizeof(uint), 0);
        cmd.SetComputePipeline(_exposureHistogramPipeline ??= new ComputePipeline(_shaders.ExposureHistogram));
        cmd.SetTexture(2, res.GetTexture(_hHdrShaded), Sampler.NearestClamp);
        cmd.SetStorageBuffer(3, histogram, writable: true);
        cmd.PushConstants(new HistogramPush { Width = (uint)size.X, Height = (uint)size.Y, MinEv = HistogramMinEv, RangeEv = HistogramRangeEv });
        cmd.Dispatch((size.X + 15) / 16, (size.Y + 15) / 16);
        var slot = _frameIndex % _exposureReadback.Length;
        cmd.CopyToReadback(histogram, 0, _exposureReadback[slot], HistogramBins * sizeof(uint));
        _exposureSlotValid[slot] = true;
    }

    private void DisposeExposure()
    {
        _exposureHistogram.Dispose();
        foreach (var r in _exposureReadback) r.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HistogramPush
    {
        public uint Width, Height;
        public float MinEv, RangeEv;
    }
}
