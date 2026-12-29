using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MsaaResolvePush
    {
        public Vector2i Size;
        public uint Samples;
        public float Exposure;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DepthCopyPush
    {
        public Vector2i Size;
        public uint Pad0;
        public uint Pad1;
    }

    private void CopySceneDepth(ICommandList cmd, GPUTexture srcDepth, GPUTexture dstDepth)
    {
        cmd.SetComputePipeline(_depthCopy ??= new ComputePipeline(_shaders.DepthCopy));
        cmd.SetTexture(2, srcDepth, Sampler.NearestClamp);
        cmd.SetStorageTexture(3, dstDepth);
        cmd.PushConstants(new DepthCopyPush { Size = new Vector2i(dstDepth.Width, dstDepth.Height) });
        cmd.Dispatch((dstDepth.Width + 7) / 8, (dstDepth.Height + 7) / 8);
    }

    private void DrawCustomPostProcess(ICommandList cmd, in PassResources res)
    {
        var context = _customContext with { SceneDepth = res.GetTexture(_hHiZDepth) };
        var src = res.GetTexture(_hHdrResolved);
        var ping = res.GetTexture(_hHdrPostPing);
        var pong = _customPostProcessCount > 1 ? res.GetTexture(_hHdrPostPong) : ping;
        var dst = ping;
        var index = 0;
        foreach (var custom in _scene.CustomGeometry)
        {
            if (!custom.ShouldDrawPostProcess(in context)) continue;
            custom.DrawPostProcess(cmd, in context, src, dst);
            src = dst;
            dst = (++index & 1) == 1 ? pong : ping;
        }
    }

    private void ResolveMsaaHdr(ICommandList cmd, GPUTexture hdr, GPUTexture resolved)
    {
        MultisampledColor = hdr;
        cmd.SetComputePipeline(_msaaResolve ??= new ComputePipeline(_shaders.MsaaResolve));
        cmd.SetTexture(2, hdr, Sampler.NearestClamp);
        cmd.SetStorageTexture(3, resolved);
        cmd.PushConstants(new MsaaResolvePush
        {
            Size = new Vector2i(resolved.Width, resolved.Height),
            Samples = (uint)MsaaSamples,
            Exposure = AppliedExposure
        });
        cmd.Dispatch((resolved.Width + 7) / 8, (resolved.Height + 7) / 8);
    }

    private void Bloom(ICommandList cmd, in PassResources res)
    {
        cmd.BeginPass(new PassDescription(res.GetTexture(_hBloom[0]), Vector4.Zero));
        cmd.SetPipeline(_bloomPrefilter);
        cmd.SetTexture(2, res.GetTexture(_hPostColor), Sampler.LinearClamp);
        // The threshold follows auto exposure, so the moon and bright stars still bloom at night.
        var threshold = BloomThreshold / MathF.Pow(2f, AutoExposureEv);
        // A window seen from a dark room by day is many stops too bright. The clamp drops faster than exposure rises, or
        // its glow would hide the wall around it.
        var clamp = 64f * MathF.Pow(2f, -1.4f * DeepShadeExposureStrength * MathF.Max(AutoExposureEv, 0f));
        cmd.PushConstants(new BloomPush { Threshold = threshold, Knee = threshold * 0.5f, Clamp = clamp });
        cmd.Draw(3);
        cmd.EndPass();

        for (var level = 1; level < BloomLevels; level++)
            Kawase(cmd, res.GetTexture(_hBloom[level - 1]), res.GetTexture(_hBloom[level]), up: false);
        for (var level = BloomLevels - 1; level >= 1; level--)
            Kawase(cmd, res.GetTexture(_hBloom[level]), res.GetTexture(_hBloom[level - 1]), up: true);
    }

    // One pass of the 2D path's dual Kawase shader, into a target half or twice the source's size.
    private void Kawase(ICommandList cmd, GPUTexture source, GPUTexture target, bool up)
    {
        cmd.BeginPass(new PassDescription(target));
        cmd.SetPipeline(_kawase);
        cmd.SetVertexBuffer(0, _quadPositions);
        cmd.SetIndexBuffer(_quadIndices);
        cmd.SetTexture(2, source, Sampler.LinearClamp);
        cmd.PushUniforms(1, new Vector4(BloomOffset, up ? 1f : 0f, 0f, 0f));
        cmd.DrawIndexed(6);
        cmd.EndPass();
    }

    // tonemap.slang's curve that only encodes for the display (4), or raw linear HDR output (5).
    private const uint PassthroughCurve = 4;
    private const uint LinearHdrCurve = 5;

    private void Tonemap(ICommandList cmd, in PassResources res)
    {
        cmd.BeginPass(new PassDescription(_target, new Vector4(0, 0, 0, 1)));
        cmd.SetPipeline(_tonemap);
        // A frame smaller than the target stretches bilinearly here.
        cmd.SetTexture(2, res.GetTexture(_hPostColor), Sampler.LinearClamp);
        cmd.SetTexture(3, res.GetTexture(_hBloom[0]), Sampler.LinearClamp);
        // Bound whatever the curve, since the shader declares it.
        cmd.SetTexture(4, _tonyMcMapfaceLut ??= LoadTonyMcMapface(), Sampler.LinearClamp);
        // A debug view shows its term as it is: no exposure, bloom, night vision or curve.
        var debugView = ShadingView != ShadingView.Lit;
        var linearHdr = LinearHdrOutput && !debugView && !RtDebugActive;
        // A target without room above white gets the SDR picture.
        var hdr = _device.Capabilities.HdrOutput && _target is null or { Format: TextureFormat.Rgba16Float }
                  && !debugView && !RtDebugActive;
        cmd.PushConstants(new TonemapPush
        {
            HdrHeadroom = hdr ? MathF.Max(1f, HdrHeadroom) : 1f,
            Exposure = RtDebugActive || debugView || linearHdr ? 1f : AppliedExposure,
            BloomIntensity = RtOverridesHdr || debugView || linearHdr ? 0f : BloomIntensity,
            Curve = linearHdr ? LinearHdrCurve : debugView ? PassthroughCurve : (uint)Tonemapper,
            NightVision = RtDebugActive || debugView || linearHdr ? Vector2.Zero : NightVision
        });
        cmd.Draw(3);
        cmd.EndPass();
    }

    private void DrawOverlays(ICommandList cmd, in PassResources res)
    {
        var context = _customContext with { SceneDepth = res.GetTexture(_hHiZDepth) };
        cmd.BeginPass(new PassDescription(_target));
        foreach (var custom in _scene.CustomGeometry)
            if (custom.DrawsOverlay) custom.DrawOverlay(cmd, in context);
        cmd.EndPass();
    }

    /// <summary>
    ///     Tony McMapface's 48³ LUT, shipped as a DDS of R9G9B9E5 texels: three 9-bit mantissas sharing a 5-bit
    ///     exponent. The GPU table has no such format, so it is widened to half floats.
    /// </summary>
    private static GPUTexture LoadTonyMcMapface()
    {
        const int size = 48;
        const int headerBytes = 148; // DDS magic and header, then the DX10 header
        using var stream = typeof(ReferenceRenderer3D).Assembly.GetManifestResourceStream("Sundex.Render3D.Assets.Luts.tony_mc_mapface.dds")
                           ?? throw new InvalidOperationException("Tony McMapface's LUT isn't embedded.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (bytes.Length != headerBytes + size * size * size * 4)
            throw new InvalidDataException("Tony McMapface's LUT isn't a 48³ R9G9B9E5 DDS.");

        var texels = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(headerBytes));
        var rgba = new Half[texels.Length * 4];
        for (var i = 0; i < texels.Length; i++)
        {
            var texel = texels[i];
            // Exponent bias 15, less 9 for the mantissa bits.
            var exponent = (int)(texel >> 27) - 24;
            rgba[i * 4] = (Half)float.ScaleB(texel & 0x1FF, exponent);
            rgba[i * 4 + 1] = (Half)float.ScaleB(texel >> 9 & 0x1FF, exponent);
            rgba[i * 4 + 2] = (Half)float.ScaleB(texel >> 18 & 0x1FF, exponent);
            rgba[i * 4 + 3] = Half.One;
        }

        var lut = new GPUTexture
        {
            Width = size,
            Height = size,
            DepthOrLayers = size,
            Dimension = TextureDimension.Texture3D,
            Format = TextureFormat.Rgba16Float,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };
        lut.QueueUpload(0, 0, MemoryMarshal.AsBytes(rgba.AsSpan()));
        return lut;
    }
}
