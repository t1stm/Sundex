using Sundex.Cook;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Tests;

public class AssetPackingTests
{
    [Fact]
    public void AnArchiveInsideAnotherFile_OpensThroughItsLink()
    {
        var folder = Directory.CreateTempSubdirectory("sundex-mount-").FullName;
        try
        {
            var (archive, package, link) = (Path.Combine(folder, "a.snx.lvl"), Path.Combine(folder, "app.apk"), Path.Combine(folder, "Levels", "a.snx.lvl"));
            byte[] plain = [1, 2, 3, 4, 5], packed = [.. Enumerable.Repeat((byte)7, 1000)];
            SnxArchive.Create(archive, SnxArchiveKind.Level, [("plain.bin", plain, false), ("packed.bin", packed, true)]);
            File.WriteAllBytes(package, [.. new byte[1234], .. File.ReadAllBytes(archive), .. new byte[99]]);

            SnxArchive.Mount(link, package, 1234);
            using var mounted = SnxArchive.Open(link);
            Assert.Equal(plain, mounted.ReadBytes("plain.bin"));
            Assert.Equal(packed, mounted.ReadBytes("packed.bin"));
            using var stream = mounted.OpenEntryStream("plain.bin");
            stream.Position = 3;
            Assert.Equal(4, stream.ReadByte());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void ShrinkingATexture_LeavesOutItsLargestMips()
    {
        var levels = Enumerable.Range(0, 11).Select(i => new byte[] { (byte)i }).ToArray();
        var image = new Ktx2Image { Format = TextureFormat.Bc7Unorm, Width = 1024, Height = 256, MipLevels = levels };
        Assert.Same(image, image.Shrink(1024));

        var small = image.Shrink(300);
        Assert.Equal((256, 64, 9), (small.Width, small.Height, small.MipLevels.Length));
        Assert.Same(levels[2], small.MipLevels[0]);

        // The last level stays, whatever the limit.
        Assert.Equal((1, 1, 1), (image.Shrink(0).Width, image.Shrink(0).Height, image.Shrink(0).MipLevels.Length));
    }

    [Theory]
    [InlineData(TextureFormat.Bc5Unorm, 2, 64, 32)]
    [InlineData(TextureFormat.Bc7Srgb, 4, 64, 32)]
    [InlineData(TextureFormat.Bc7Unorm, 4, 10, 7)]
    [InlineData(TextureFormat.Bc5Unorm, 2, 1, 2)]
    public void UnpackedBlocks_LookLikeThePictureTheyCameFrom(TextureFormat format, int channels, int width, int height)
    {
        // Smooth along one color line, which one block can hold.
        var picture = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var v = 40 + x * 2 + y * 2;
            var at = (y * width + x) * 4;
            (picture[at], picture[at + 1], picture[at + 2], picture[at + 3]) = ((byte)v, (byte)(255 - v), (byte)(v / 2), 255);
        }

        var blocks = channels == 2
            ? BlockCompressor.CompressBc5(picture, width, height)
            : BlockCompressor.CompressBc7Mode6(picture, width, height);
        var texels = BlockDecoder.Decode(format, blocks, width, height);

        Assert.Equal(width * height * channels, texels.Length);
        for (var i = 0; i < width * height; i++)
        for (var c = 0; c < channels; c++)
            Assert.InRange(texels[i * channels + c] - picture[i * 4 + c], -4, 4);
    }
}
