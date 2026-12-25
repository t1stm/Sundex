using System.IO.Compression;
using System.Text;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Renderer.Assets;

public sealed class Ktx2Image
{
    private static ReadOnlySpan<byte> Identifier =>
        [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];

    public TextureFormat Format { get; init; } = TextureFormat.Rgba8Unorm;
    public int Width { get; init; }
    public int Height { get; init; }
    public int Depth { get; init; } = 1;
    public int LayerCount { get; init; } = 1;
    public int FaceCount { get; init; } = 1;
    public byte[][] MipLevels { get; init; } = [];

    /// <summary>Picks the matching sRGB or linear variant of <see cref="Format" /> without altering block-compressed formats.</summary>
    public TextureFormat ResolveColorSpace(bool srgb) => Format switch
    {
        TextureFormat.Rgba8Unorm or TextureFormat.Rgba8Srgb => srgb ? TextureFormat.Rgba8Srgb : TextureFormat.Rgba8Unorm,
        TextureFormat.Bc7Unorm or TextureFormat.Bc7Srgb => srgb ? TextureFormat.Bc7Srgb : TextureFormat.Bc7Unorm,
        _ => Format
    };

    /// <summary>Creates a texture with every level queued for upload. <paramref name="format" /> reinterprets same-size texel data, such as sRGB as linear.</summary>
    public GPUTexture CreateTexture(TextureUsage usage = TextureUsage.Sampled, TextureFormat? format = null)
    {
        var tex = new GPUTexture
        {
            Width = Width,
            Height = Height,
            DepthOrLayers = FaceCount == 6 ? 6 : LayerCount,
            Dimension = FaceCount == 6 ? TextureDimension.Cube :
                        LayerCount > 1 ? TextureDimension.Texture2DArray :
                        Depth > 1 ? TextureDimension.Texture3D : TextureDimension.Texture2D,
            Format = format ?? Format,
            Usage = usage,
            MipLevels = MipLevels.Length,
            MipmapMode = MipmapMode.Disabled
        };

        // Queue each mip level and array/cubemap face slice explicitly
        var slices = FaceCount == 6 ? 6 : Math.Max(1, LayerCount);
        for (var mip = 0; mip < MipLevels.Length; mip++)
        {
            var data = MipLevels[mip];
            if (slices <= 1)
            {
                tex.QueueUpload(mip, 0, data);
            }
            else
            {
                var sliceBytes = data.Length / slices;
                for (var slice = 0; slice < slices; slice++)
                    tex.QueueUpload(mip, slice, data.AsSpan(slice * sliceBytes, sliceBytes));
            }
        }
        return tex;
    }

    /// <summary>The image without the mip levels larger than <paramref name="maxSize" />, or itself when it fits already.</summary>
    public Ktx2Image Shrink(int maxSize)
    {
        var skip = 0;
        while (skip < MipLevels.Length - 1 && Math.Max(Width, Height) >> skip > maxSize) skip++;
        return skip == 0 ? this : new Ktx2Image
        {
            Format = Format,
            Width = Math.Max(1, Width >> skip),
            Height = Math.Max(1, Height >> skip),
            Depth = Math.Max(1, Depth >> skip),
            LayerCount = LayerCount,
            FaceCount = FaceCount,
            MipLevels = MipLevels[skip..]
        };
    }

    public static Ktx2Image Load(string path)
    {
        using var fs = File.OpenRead(path);
        return Read(fs);
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var fs = File.Create(path);
        Write(fs);
    }

    public static Ktx2Image Read(Stream stream)
    {
        using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        Span<byte> id = stackalloc byte[12];
        stream.ReadExactly(id);
        if (!id.SequenceEqual(Identifier))
            throw new InvalidDataException("Invalid KTX2 identifier.");

        var vkFormat = br.ReadUInt32();
        var typeSize = br.ReadUInt32();
        _ = typeSize;
        var pixelWidth = (int)br.ReadUInt32();
        var pixelHeight = Math.Max(1, (int)br.ReadUInt32());
        var pixelDepth = Math.Max(1, (int)br.ReadUInt32());
        var layerCount = Math.Max(1, (int)br.ReadUInt32());
        var faceCount = Math.Max(1, (int)br.ReadUInt32());
        var levelCount = Math.Max(1, (int)br.ReadUInt32());
        var supercompression = br.ReadUInt32();

        // Data format descriptor + key-value + supercompression global data offsets/lengths (6 uint32/uint64 fields = 40 bytes)
        br.ReadUInt32(); br.ReadUInt32(); // dfdByteOffset, dfdByteLength
        br.ReadUInt32(); br.ReadUInt32(); // kvdByteOffset, kvdByteLength
        br.ReadUInt64(); br.ReadUInt64(); // sgdByteOffset, sgdByteLength

        var offsets = new ulong[levelCount];
        var lengths = new ulong[levelCount];
        var uncompressedLengths = new ulong[levelCount];
        for (var i = 0; i < levelCount; i++)
        {
            offsets[i] = br.ReadUInt64();
            lengths[i] = br.ReadUInt64();
            uncompressedLengths[i] = br.ReadUInt64();
        }

        var mips = new byte[levelCount][];
        for (var i = 0; i < levelCount; i++)
        {
            stream.Position = (long)offsets[i];
            var raw = br.ReadBytes((int)lengths[i]);
            switch (supercompression)
            {
                case 0:
                    mips[i] = raw;
                    break;
                case 3: // ZLIB (optional helper for compact test/tool assets)
                {
                    using var ms = new MemoryStream(raw);
                    using var zs = new ZLibStream(ms, CompressionMode.Decompress);
                    var dst = new byte[uncompressedLengths[i]];
                    zs.ReadExactly(dst);
                    mips[i] = dst;
                    break;
                }
                default:
                    throw new NotSupportedException($"Unsupported KTX2 supercompression scheme: {supercompression}");
            }
        }

        return new Ktx2Image
        {
            Format = FromVkFormat(vkFormat),
            Width = pixelWidth,
            Height = pixelHeight,
            Depth = pixelDepth,
            LayerCount = layerCount,
            FaceCount = faceCount,
            MipLevels = mips
        };
    }

    public void Write(Stream stream)
    {
        using var bw = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        bw.Write(Identifier);
        bw.Write(ToVkFormat(Format));
        bw.Write(1u); // typeSize
        bw.Write((uint)Width);
        bw.Write((uint)Height);
        bw.Write((uint)(Depth > 1 ? Depth : 0));
        bw.Write((uint)(LayerCount > 1 ? LayerCount : 0));
        bw.Write((uint)FaceCount);
        bw.Write((uint)MipLevels.Length);
        bw.Write(0u); // supercompressionScheme = None

        bw.Write(0u); bw.Write(0u); // DFD
        bw.Write(0u); bw.Write(0u); // KVD
        bw.Write(0UL); bw.Write(0UL); // SGD

        var headerAndIndexSize = 80UL + (ulong)MipLevels.Length * 24UL;
        var cursor = headerAndIndexSize;
        // Write mip index table (KTX2 stores level 0..N-1 index entries; we store offsets sequentially)
        foreach (var level in MipLevels)
        {
            var len = (ulong)level.Length;
            bw.Write(cursor);
            bw.Write(len);
            bw.Write(len);
            cursor += len;
        }
        foreach (var level in MipLevels)
            bw.Write(level);
    }

    public static uint ToVkFormat(TextureFormat format) => format switch
    {
        TextureFormat.Rgba8Unorm => 37,            // VK_FORMAT_R8G8B8A8_UNORM
        TextureFormat.Rgba8Srgb => 43,             // VK_FORMAT_R8G8B8A8_SRGB
        TextureFormat.R8Unorm => 9,                // VK_FORMAT_R8_UNORM
        TextureFormat.Rg8Unorm => 16,              // VK_FORMAT_R8G8_UNORM
        TextureFormat.Rgba16Float => 97,           // VK_FORMAT_R16G16B16A16_SFLOAT
        TextureFormat.Rg16Float => 83,             // VK_FORMAT_R16G16_SFLOAT
        TextureFormat.R16Float => 76,              // VK_FORMAT_R16_SFLOAT
        TextureFormat.R11G11B10Float => 122,       // VK_FORMAT_B10G11R11_UFLOAT_PACK32
        TextureFormat.Rgb10A2Unorm => 64,          // VK_FORMAT_A2B10G10R10_UNORM_PACK32
        TextureFormat.R32Float => 100,             // VK_FORMAT_R32_SFLOAT
        TextureFormat.Rgba32Float => 109,          // VK_FORMAT_R32G32B32A32_SFLOAT
        TextureFormat.R32Uint => 98,               // VK_FORMAT_R32_UINT
        TextureFormat.Rg32Uint => 101,             // VK_FORMAT_R32G32_UINT
        TextureFormat.Depth32Float => 126,         // VK_FORMAT_D32_SFLOAT
        TextureFormat.Depth32FloatStencil8 => 130, // VK_FORMAT_D32_SFLOAT_S8_UINT
        TextureFormat.Bc1Srgb => 134,              // VK_FORMAT_BC1_RGBA_SRGB_BLOCK
        TextureFormat.Bc4Unorm => 139,             // VK_FORMAT_BC4_UNORM_BLOCK
        TextureFormat.Bc5Unorm => 141,             // VK_FORMAT_BC5_UNORM_BLOCK
        TextureFormat.Bc6hUfloat => 143,           // VK_FORMAT_BC6H_UFLOAT_BLOCK
        TextureFormat.Bc7Unorm => 145,             // VK_FORMAT_BC7_UNORM_BLOCK
        TextureFormat.Bc7Srgb => 146,              // VK_FORMAT_BC7_SRGB_BLOCK
        _ => throw new NotSupportedException($"Unsupported KTX2 format: {format}")
    };

    public static TextureFormat FromVkFormat(uint vkFormat) => vkFormat switch
    {
        37 => TextureFormat.Rgba8Unorm,
        43 => TextureFormat.Rgba8Srgb,
        9 => TextureFormat.R8Unorm,
        16 => TextureFormat.Rg8Unorm,
        97 => TextureFormat.Rgba16Float,
        83 => TextureFormat.Rg16Float,
        76 => TextureFormat.R16Float,
        122 => TextureFormat.R11G11B10Float,
        64 => TextureFormat.Rgb10A2Unorm,
        100 => TextureFormat.R32Float,
        109 => TextureFormat.Rgba32Float,
        98 => TextureFormat.R32Uint,
        101 => TextureFormat.Rg32Uint,
        126 => TextureFormat.Depth32Float,
        130 => TextureFormat.Depth32FloatStencil8,
        134 => TextureFormat.Bc1Srgb,
        139 => TextureFormat.Bc4Unorm,
        141 => TextureFormat.Bc5Unorm,
        143 => TextureFormat.Bc6hUfloat,
        145 => TextureFormat.Bc7Unorm,
        146 => TextureFormat.Bc7Srgb,
        _ => throw new NotSupportedException($"Unsupported KTX2 VkFormat: {vkFormat}")
    };
}
