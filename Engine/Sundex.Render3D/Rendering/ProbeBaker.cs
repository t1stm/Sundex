using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>Result of baking a single interior reflection + L2 SH irradiance probe.</summary>
public sealed record BakedProbeResult(
    Ktx2Image CubemapKtx2,
    SphericalHarmonicsL2 Sh,
    int FaceSize,
    int MipCount);

/// <summary>
///     Captures 6 linear-HDR cubemap faces at a probe location using <see cref="ReferenceRenderer3D" />,
///     runs a GPU GGX specular prefilter pass + L2 Spherical Harmonics projection, and packs the result
///     into a 6-face <see cref="Ktx2Image" /> (BC6H UFLOAT or RGBA16F) ready to save as <c>Assets/Probes/&lt;id&gt;.ktx2</c>.
/// </summary>
public sealed class ProbeBaker : IDisposable
{
    public const int DefaultFaceSize = 128;

    private static readonly (Vector3 Front, Vector3 Up)[] FaceAxes =
    [
        (new Vector3( 1f,  0f,  0f), new Vector3(0f,  1f,  0f)), // +X
        (new Vector3(-1f,  0f,  0f), new Vector3(0f,  1f,  0f)), // -X
        (new Vector3( 0f,  1f,  0f), new Vector3(0f,  0f, -1f)), // +Y
        (new Vector3( 0f, -1f,  0f), new Vector3(0f,  0f,  1f)), // -Y
        (new Vector3( 0f,  0f,  1f), new Vector3(0f,  1f,  0f)), // +Z
        (new Vector3( 0f,  0f, -1f), new Vector3(0f,  1f,  0f))  // -Z
    ];

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyPush
    {
        public uint Face;
        public uint Size;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrefilterPush
    {
        public uint SrcSize;
        public uint DstSize;
        public float Roughness;
        public uint SampleCount;
    }

    private readonly Shader _copyShader;
    private readonly Shader _prefilterShader;
    private readonly ComputePipeline _copyPipeline;
    private readonly ComputePipeline _prefilterPipeline;

    public ProbeBaker()
    {
        _copyShader = Render3DShaders.LoadOwned("probe_capture_copy");
        _prefilterShader = Render3DShaders.LoadOwned("probe_prefilter");
        _copyPipeline = new ComputePipeline(_copyShader);
        _prefilterPipeline = new ComputePipeline(_prefilterShader);
    }

    /// <summary>
    ///     Renders 6 HDR cubemap faces at <paramref name="position" /> (outside an active frame) and produces
    ///     a prefiltered specular cubemap KTX2 and L2 diffuse irradiance SH.
    /// </summary>
    public BakedProbeResult Bake(
        IGraphicsDevice device,
        ReferenceRenderer3D renderer,
        Scene3DData scene,
        Vector3 position,
        int faceSize = DefaultFaceSize,
        bool compressBc6h = true,
        float nearPlane = 0.1f,
        int ggxSamples = 64)
    {
        if (faceSize < 4 || (faceSize & (faceSize - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(faceSize), "Probe face size must be a power of two >= 4.");

        var mipCount = 0;
        for (var s = faceSize; s >= 4; s >>= 1) mipCount++;

        var prevLinearHdr = renderer.LinearHdrOutput;
        var prevJitter = renderer.UseJitter;
        var prevSamples = renderer.Samples;
        var prevScale = renderer.RenderScale;
        var prevUpscaler = renderer.Upscaler;
        var prevAutoExp = renderer.AutoExposure;
        var prevExposure = renderer.Exposure;
        var prevBloom = renderer.BloomIntensity;
        var prevShading = renderer.ShadingView;

        using var faceTarget = new GPUTexture
        {
            Width = faceSize,
            Height = faceSize,
            Format = TextureFormat.Rgba16Float,
            Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };

        var facePixels = faceSize * faceSize;
        var rawFacesBytes = 6 * facePixels * 16;
        using var rawFacesBuf = new GpuOnlyBuffer(BufferUsage.Storage, rawFacesBytes);
        var mipBuffers = new GpuOnlyBuffer[mipCount];
        var readbacks = new ReadbackBuffer[mipCount];
        var mipSizes = new int[mipCount];

        try
        {
            renderer.LinearHdrOutput = true;
            renderer.UseJitter = false;
            renderer.Samples = 1;
            renderer.RenderScale = 1f;
            renderer.Upscaler = Upscaler.Off;
            renderer.AutoExposure = false;
            renderer.Exposure = 1f;
            renderer.BloomIntensity = 0f;
            renderer.ShadingView = ShadingView.Lit;

            var cam = new PerspectiveCamera(position, new Vector2i(faceSize, faceSize), MathHelper.PiOver2, nearPlane);

            // 1. Capture all 6 linear-HDR cubemap faces.
            for (var face = 0; face < 6; face++)
            {
                cam.Front = FaceAxes[face].Front;
                cam.Up = FaceAxes[face].Up;
                cam.UpdateMatrix();

                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, cam, faceSize, faceSize, 1f / 60f, faceTarget);
                cmd.SetComputePipeline(_copyPipeline);
                cmd.SetTexture(2, faceTarget, Sampler.NearestClamp);
                cmd.SetStorageBuffer(3, rawFacesBuf, writable: true);
                cmd.PushConstants(new CopyPush { Face = (uint)face, Size = (uint)faceSize });
                cmd.Dispatch((faceSize + 7) / 8, (faceSize + 7) / 8, 1);
                device.EndFrame();
            }

            // 2. Run GGX specular prefilter for each mip level and schedule readback.
            var prefilterCmd = device.BeginFrame();
            for (var mip = 0; mip < mipCount; mip++)
            {
                var size = Math.Max(4, faceSize >> mip);
                mipSizes[mip] = size;
                var bytes = 6 * size * size * 16;
                mipBuffers[mip] = new GpuOnlyBuffer(BufferUsage.Storage, bytes);
                readbacks[mip] = new ReadbackBuffer(bytes);

                var roughness = mipCount > 1 ? (float)mip / (mipCount - 1) : 0f;
                prefilterCmd.SetComputePipeline(_prefilterPipeline);
                prefilterCmd.SetStorageBuffer(2, rawFacesBuf, writable: false);
                prefilterCmd.SetStorageBuffer(3, mipBuffers[mip], writable: true);
                prefilterCmd.PushConstants(new PrefilterPush
                {
                    SrcSize = (uint)faceSize,
                    DstSize = (uint)size,
                    Roughness = roughness,
                    SampleCount = (uint)Math.Max(16, ggxSamples)
                });
                prefilterCmd.Dispatch((size + 7) / 8, (size + 7) / 8, 6);
                prefilterCmd.CopyToReadback(mipBuffers[mip], 0, readbacks[mip], bytes);
            }
            device.EndFrame();

            // 3. Read back prefiltered mips (waiting briefly for the GPU timeline semaphore), project L2 SH, and pack KTX2.
            var mipRgba = new Vector4[mipCount][];
            for (var mip = 0; mip < mipCount; mip++)
            {
                var size = mipSizes[mip];
                var arr = new Vector4[6 * size * size];
                var dstBytes = MemoryMarshal.AsBytes(arr.AsSpan());
                var sw = Stopwatch.StartNew();
                var ok = false;
                while (sw.ElapsedMilliseconds < 5000)
                {
                    if (readbacks[mip].TryRead(dstBytes, out _)) { ok = true; break; }
                    Thread.Sleep(1);
                }
                if (!ok)
                    throw new InvalidOperationException($"ProbeBaker readback timed out for mip {mip}.");
                mipRgba[mip] = arr;
            }

            var sh = ProjectSphericalHarmonics(mipRgba[0], faceSize);
            var ktx2 = PackCubemapKtx2(mipRgba, faceSize, compressBc6h);
            return new BakedProbeResult(ktx2, sh, faceSize, mipCount);
        }
        finally
        {
            for (var i = 0; i < mipCount; i++)
            {
                mipBuffers[i]?.Dispose();
                readbacks[i]?.Dispose();
            }
            renderer.LinearHdrOutput = prevLinearHdr;
            renderer.UseJitter = prevJitter;
            renderer.Samples = prevSamples;
            renderer.RenderScale = prevScale;
            renderer.Upscaler = prevUpscaler;
            renderer.AutoExposure = prevAutoExp;
            renderer.Exposure = prevExposure;
            renderer.BloomIntensity = prevBloom;
            renderer.ShadingView = prevShading;
        }
    }

    /// <summary>
    ///     Projects 6 cubemap faces (linear RGB in XYZ) onto cosine-convolved L2 Spherical Harmonics (irradiance / pi).
    /// </summary>
    public static SphericalHarmonicsL2 ProjectSphericalHarmonics(ReadOnlySpan<Vector4> faces, int faceSize)
    {
        Span<Vector3> sh = stackalloc Vector3[9];
        double totalWeight = 0.0;
        var invSize = 1.0f / faceSize;

        for (var face = 0; face < 6; face++)
        {
            var faceOffset = face * faceSize * faceSize;
            for (var y = 0; y < faceSize; y++)
            {
                var v = ((y + 0.5f) * invSize) * 2f - 1f;
                for (var x = 0; x < faceSize; x++)
                {
                    var u = ((x + 0.5f) * invSize) * 2f - 1f;
                    var rawDir = FaceUvToUnnormalizedDir(face, u, v);
                    var lenSq = rawDir.LengthSquared;
                    // Exact differential solid angle on unit cube face: dOmega = 4 / (N^2 * (1 + u^2 + v^2)^(3/2)).
                    var dOmega = 4f / (faceSize * faceSize * lenSq * MathF.Sqrt(lenSq));
                    var dir = rawDir / MathF.Sqrt(lenSq);

                    var c = faces[faceOffset + y * faceSize + x].Xyz;
                    c = new Vector3(
                        float.IsFinite(c.X) ? MathF.Max(0f, c.X) : 0f,
                        float.IsFinite(c.Y) ? MathF.Max(0f, c.Y) : 0f,
                        float.IsFinite(c.Z) ? MathF.Max(0f, c.Z) : 0f);
                    var wCol = c * dOmega;
                    totalWeight += dOmega;

                    sh[0] += wCol * 0.282095f;
                    sh[1] += wCol * (0.488603f * dir.Y);
                    sh[2] += wCol * (0.488603f * dir.Z);
                    sh[3] += wCol * (0.488603f * dir.X);
                    sh[4] += wCol * (1.092548f * dir.X * dir.Y);
                    sh[5] += wCol * (1.092548f * dir.Y * dir.Z);
                    sh[6] += wCol * (0.315392f * (3f * dir.Z * dir.Z - 1f));
                    sh[7] += wCol * (1.092548f * dir.X * dir.Z);
                    sh[8] += wCol * (0.546274f * (dir.X * dir.X - dir.Y * dir.Y));
                }
            }
        }

        // Normalize solid-angle sum to exact 4*pi and apply cosine-lobe irradiance/pi weights:
        // A0/pi = 1.0, A1/pi = 2/3, A2/pi = 1/4.
        var norm = totalWeight > 1e-6 ? (float)(4.0 * Math.PI / totalWeight) : 1f;
        const float b0 = 1.0f;
        const float b1 = 2.0f / 3.0f;
        const float b2 = 0.25f;

        return new SphericalHarmonicsL2(
            sh[0] * (norm * b0),
            sh[1] * (norm * b1),
            sh[2] * (norm * b1),
            sh[3] * (norm * b1),
            sh[4] * (norm * b2),
            sh[5] * (norm * b2),
            sh[6] * (norm * b2),
            sh[7] * (norm * b2),
            sh[8] * (norm * b2));
    }

    /// <summary>Packs prefiltered float4 cubemap mips into a 6-face <see cref="Ktx2Image" />.</summary>
    public static Ktx2Image PackCubemapKtx2(Vector4[][] mipFaces, int faceSize, bool compressBc6h = true)
    {
        var mipBytes = new byte[mipFaces.Length][];
        for (var mip = 0; mip < mipFaces.Length; mip++)
        {
            var size = Math.Max(4, faceSize >> mip);
            var src = mipFaces[mip];
            if (compressBc6h)
            {
                var faceBlocksX = Math.Max(1, (size + 3) >> 2);
                var faceBlocksY = Math.Max(1, (size + 3) >> 2);
                var faceByteLen = faceBlocksX * faceBlocksY * 16;
                var all = new byte[6 * faceByteLen];
                for (var f = 0; f < 6; f++)
                {
                    var faceSpan = src.AsSpan(f * size * size, size * size);
                    var encoded = CompressBc6hUfloat(faceSpan, size, size);
                    encoded.CopyTo(all, f * faceByteLen);
                }
                mipBytes[mip] = all;
            }
            else
            {
                var halfs = new Half[src.Length * 4];
                for (var i = 0; i < src.Length; i++)
                {
                    halfs[i * 4 + 0] = (Half)Math.Clamp(src[i].X, 0f, 65504f);
                    halfs[i * 4 + 1] = (Half)Math.Clamp(src[i].Y, 0f, 65504f);
                    halfs[i * 4 + 2] = (Half)Math.Clamp(src[i].Z, 0f, 65504f);
                    halfs[i * 4 + 3] = Half.One;
                }
                mipBytes[mip] = MemoryMarshal.AsBytes(halfs.AsSpan()).ToArray();
            }
        }

        return new Ktx2Image
        {
            Format = compressBc6h ? TextureFormat.Bc6hUfloat : TextureFormat.Rgba16Float,
            Width = faceSize,
            Height = faceSize,
            Depth = 1,
            LayerCount = 1,
            FaceCount = 6,
            MipLevels = mipBytes
        };
    }

    /// <summary>
    ///     Encodes a linear-HDR float4 image into <see cref="TextureFormat.Bc6hUfloat" /> using BC6H Mode 11
    ///     (1-region, 10-bit unsigned untransformed endpoints, 4-bit per-texel weights; Khronos Data Format Spec §20).
    /// </summary>
    public static byte[] CompressBc6hUfloat(ReadOnlySpan<Vector4> rgba, int width, int height)
    {
        var blocksX = Math.Max(1, (width + 3) >> 2);
        var blocksY = Math.Max(1, (height + 3) >> 2);
        var output = new byte[blocksX * blocksY * 16];
        Span<Vector3> block = stackalloc Vector3[16];

        var dst = 0;
        for (var by = 0; by < blocksY; by++)
        for (var bx = 0; bx < blocksX; bx++)
        {
            for (var py = 0; py < 4; py++)
            {
                var sy = Math.Min(height - 1, by * 4 + py);
                for (var px = 0; px < 4; px++)
                {
                    var sx = Math.Min(width - 1, bx * 4 + px);
                    var p = rgba[sy * width + sx];
                    block[py * 4 + px] = new Vector3(
                        float.IsFinite(p.X) ? Math.Clamp(p.X, 0f, 65504f) : 0f,
                        float.IsFinite(p.Y) ? Math.Clamp(p.Y, 0f, 65504f) : 0f,
                        float.IsFinite(p.Z) ? Math.Clamp(p.Z, 0f, 65504f) : 0f);
                }
            }
            EncodeBc6hMode11Block(block, output.AsSpan(dst, 16));
            dst += 16;
        }
        return output;
    }

    private static void EncodeBc6hMode11Block(ReadOnlySpan<Vector3> pixels, Span<byte> dst)
    {
        // Work in positive half-float bit-integer space [0..31744], which is monotonic and quasi-logarithmic for HDR.
        Span<Vector3> h = stackalloc Vector3[16];
        var minH = new Vector3(float.MaxValue);
        var maxH = new Vector3(float.MinValue);
        for (var i = 0; i < 16; i++)
        {
            var v = new Vector3(FloatToHalfBitsU(pixels[i].X), FloatToHalfBitsU(pixels[i].Y), FloatToHalfBitsU(pixels[i].Z));
            h[i] = v;
            minH = Vector3.ComponentMin(minH, v);
            maxH = Vector3.ComponentMax(maxH, v);
        }

        // Quantize endpoints to 10-bit unsigned BC6H Mode 11 endpoints [0..1023].
        var e0 = new Vector3i(Quantize10(minH.X), Quantize10(minH.Y), Quantize10(minH.Z));
        var e1 = new Vector3i(Quantize10(maxH.X), Quantize10(maxH.Y), Quantize10(maxH.Z));

        var u0 = new Vector3(Unquantize10(e0.X), Unquantize10(e0.Y), Unquantize10(e0.Z));
        var u1 = new Vector3(Unquantize10(e1.X), Unquantize10(e1.Y), Unquantize10(e1.Z));
        var axis = u1 - u0;
        var axisLenSq = axis.LengthSquared;

        Span<int> indices = stackalloc int[16];
        if (axisLenSq > 1e-4f)
        {
            for (var i = 0; i < 16; i++)
            {
                var t = Math.Clamp(Vector3.Dot(h[i] - u0, axis) / axisLenSq, 0f, 1f);
                indices[i] = Math.Clamp((int)MathF.Round(t * 15f), 0, 15);
            }
        }

        // BC6H Mode 11 anchor index 0 omits its MSB (must be 0..7); swap endpoints if >= 8.
        if (indices[0] >= 8)
        {
            (e0, e1) = (e1, e0);
            for (var i = 0; i < 16; i++) indices[i] = 15 - indices[i];
        }

        // Pack 128-bit BC6H Mode 11 block:
        // bits 0..4   = 0b00011 (mode 11)
        // bits 5..14  = rw[9:0]  (e0.X)
        // bits 15..24 = gw[9:0]  (e0.Y)
        // bits 25..34 = bw[9:0]  (e0.Z)
        // bits 35..44 = rx[9:0]  (e1.X)
        // bits 45..54 = gx[9:0]  (e1.Y)
        // bits 55..64 = bx[9:0]  (e1.Z)  (spans lo bit 55..63 + hi bit 0)
        // bits 65..127 = 3-bit index[0] + 15 x 4-bit index[1..15]
        ulong lo = 0b00011UL;
        ulong hi = 0UL;
        var bitPos = 5;

        WriteBits(ref lo, ref hi, ref bitPos, (uint)e0.X, 10);
        WriteBits(ref lo, ref hi, ref bitPos, (uint)e0.Y, 10);
        WriteBits(ref lo, ref hi, ref bitPos, (uint)e0.Z, 10);
        WriteBits(ref lo, ref hi, ref bitPos, (uint)e1.X, 10);
        WriteBits(ref lo, ref hi, ref bitPos, (uint)e1.Y, 10);
        WriteBits(ref lo, ref hi, ref bitPos, (uint)e1.Z, 10);

        WriteBits(ref lo, ref hi, ref bitPos, (uint)indices[0] & 0x7u, 3);
        for (var i = 1; i < 16; i++)
            WriteBits(ref lo, ref hi, ref bitPos, (uint)indices[i] & 0xFu, 4);

        MemoryMarshal.Write(dst[..8], in lo);
        MemoryMarshal.Write(dst[8..16], in hi);
    }

    private static void WriteBits(ref ulong lo, ref ulong hi, ref int bitPos, uint value, int count)
    {
        for (var b = 0; b < count; b++)
        {
            if (((value >> b) & 1u) != 0)
            {
                if (bitPos < 64) lo |= 1UL << bitPos;
                else hi |= 1UL << (bitPos - 64);
            }
            bitPos++;
        }
    }

    private static ushort FloatToHalfBitsU(float f)
    {
        var h = (Half)Math.Clamp(f, 0f, 65504f);
        var bits = BitConverter.HalfToUInt16Bits(h);
        return (ushort)Math.Min((int)bits, 0x7BFF);
    }

    private static int Quantize10(float halfBits)
    {
        // Inverse of Khronos BC6H UFLOAT finish_unquantize + unquantize for 10-bit endpoints.
        var scaled = (int)MathF.Round(halfBits * (1023f / 31743f));
        return Math.Clamp(scaled, 0, 1023);
    }

    private static float Unquantize10(int q)
    {
        if (q <= 0) return 0f;
        if (q >= 1023) return 31743f;
        var u = (q << 6) + 32;
        return (u * 31) >> 6;
    }

    private static Vector3 FaceUvToUnnormalizedDir(int face, float u, float v) => face switch
    {
        0 => new Vector3( 1f, -v, -u),
        1 => new Vector3(-1f, -v,  u),
        2 => new Vector3( u,  1f,  v),
        3 => new Vector3( u, -1f, -v),
        4 => new Vector3( u, -v,  1f),
        _ => new Vector3(-u, -v, -1f)
    };

    public void Dispose()
    {
        _copyShader.Dispose();
        _prefilterShader.Dispose();
    }
}
