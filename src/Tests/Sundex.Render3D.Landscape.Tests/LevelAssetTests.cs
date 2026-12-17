using OpenTK.Mathematics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class LevelAssetTests
{
    [Fact]
    public void CookPipeline_MeshOptimizer_Lods_EmbeddedCollider_And_Bc7Bc5_Ktx2()
    {
        // Build a synthetic sphere-like mesh with 12x12 grid = 288 triangles so LOD0..LOD3 generate.
        const int rings = 12;
        const int slices = 12;
        var positions = new List<Vector3>();
        var indices = new List<uint>();
        for (var r = 0; r <= rings; r++)
        {
            var phi = MathF.PI * r / rings;
            for (var s = 0; s <= slices; s++)
            {
                var theta = MathHelper.TwoPi * s / slices;
                positions.Add(new Vector3(MathF.Sin(phi) * MathF.Cos(theta), MathF.Cos(phi), MathF.Sin(phi) * MathF.Sin(theta)) * 2f);
            }
        }
        var stride = slices + 1;
        for (var r = 0; r < rings; r++)
        for (var s = 0; s < slices; s++)
        {
            var a = (uint)(r * stride + s);
            var b = a + 1;
            var c = a + (uint)stride;
            var d = c + 1;
            indices.Add(a); indices.Add(c); indices.Add(b);
            indices.Add(b); indices.Add(c); indices.Add(d);
        }

        var mesh = new CookedMesh
        {
            PositionMode = MeshPositionMode.Float3,
            FloatPositions = [.. positions],
            Normals = new CookedOctahedral16x2[positions.Count],
            Tangents = new CookedOctahedral16x2[positions.Count],
            TangentSigns = new sbyte[positions.Count],
            UVs = new CookedHalf2[positions.Count],
            BoundsMin = new Vector3(-2f),
            BoundsMax = new Vector3(2f),
            BoundsCenter = Vector3.Zero,
            BoundsRadius = 2f,
            Indices = [.. indices],
            Submeshes = [new SubmeshDescriptor { IndexOffset = 0, IndexCount = (uint)indices.Count, MaterialIndex = 0, BoundsMin = new Vector3(-2f), BoundsMax = new Vector3(2f) }],
            Lods = [new LodDescriptor { SubmeshOffset = 0, SubmeshCount = 1, ScreenError = 0f }],
            Materials = [new CookedMaterial { Name = "Sphere" }]
        };

        MeshOptimizer.Optimize(mesh);
        MeshOptimizer.CookCollider(mesh);

        Assert.True(mesh.Lods.Length >= 2, $"Expected multiple LODs, got {mesh.Lods.Length}");
        Assert.True(mesh.Meshlets.Length > 0);
        Assert.True(mesh.HasCookedCollider);
        Assert.True(mesh.ColliderHullVertices.Length >= 6);
        Assert.True(mesh.ColliderIndices.Length >= 3);

        // Format v2 roundtrip preserves LODs and embedded collider.
        using var ms = new MemoryStream();
        mesh.Write(ms);
        ms.Position = 0;
        var loaded = CookedMesh.Read(ms);
        Assert.Equal(mesh.Lods.Length, loaded.Lods.Length);
        Assert.Equal(mesh.ColliderHullVertices.Length, loaded.ColliderHullVertices.Length);
        Assert.Equal(mesh.ColliderIndices.Length, loaded.ColliderIndices.Length);

        // BC7 & BC5 KTX2 compression (32x32 image = 4:1 smaller than RGBA8).
        var rgba = new byte[32 * 32 * 4];
        for (var i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = (byte)(i & 255);
            rgba[i + 1] = 128;
            rgba[i + 2] = 255;
            rgba[i + 3] = 255;
        }
        var bc7 = TextureCooker.CookRgba8(rgba, 32, 32, srgb: true, isNormalMap: false);
        var bc5 = TextureCooker.CookRgba8(rgba, 32, 32, srgb: false, isNormalMap: true);
        Assert.Equal(TextureFormat.Bc7Srgb, bc7.Format);
        Assert.Equal(TextureFormat.Bc5Unorm, bc5.Format);
        Assert.Equal(8 * 8 * 16, bc7.MipLevels[0].Length); // 32x32 -> 8x8 blocks * 16 bytes = 1024 bytes (vs 4096 RGBA8)
        Assert.Equal(8 * 8 * 16, bc5.MipLevels[0].Length);
        Assert.Equal(TextureFormat.Bc7Srgb, bc7.ResolveColorSpace(srgb: true));
        Assert.Equal(TextureFormat.Bc7Unorm, bc7.ResolveColorSpace(srgb: false));
        Assert.Equal(TextureFormat.Bc5Unorm, bc5.ResolveColorSpace(srgb: true));
    }

    [Fact]
    public void LibraryPacker_PacksSnxLib_And_LevelAssetResolver_ReadsDirectly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sundex-lib-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var srcDir = Path.Combine(tempDir, "RawPack");
            Directory.CreateDirectory(srcDir);
            TestModels.WriteMinimalGlb(Path.Combine(srcDir, "crate.glb"));

            // Also add a prefab inside the library.
            var (prefab, _) = LevelPrefab.CreateFromSelection("CratePrefab",
                [new LevelObject { Name = "Crate", Mesh = "$pack/crate.snx.mesh", Collider = ColliderMode.Convex }],
                [], []);
            LevelPrefab.Save(prefab, Path.Combine(srcDir, "crate.snx.prefab"));

            var libPath = Path.Combine(tempDir, "pack.snx.lib");
            var manifest = LibraryPacker.PackLibrary(srcDir, libPath);
            Assert.True(File.Exists(libPath));
            Assert.Contains(manifest.Assets, a => a.Path == "crate.snx.mesh");
            Assert.Contains(manifest.Assets, a => a.Path == "crate.snx.prefab");

            var levelDir = Path.Combine(tempDir, "MyLevel");
            Directory.CreateDirectory(levelDir);
            var imports = new List<LevelImport> { new("../pack.snx.lib", "pack") };
            using var resolver = new LevelAssetResolver(levelDir, imports);

            Assert.True(resolver.ImportExists(0));
            Assert.True(resolver.Exists("$pack/crate.snx.mesh"));
            Assert.True(resolver.Exists("$pack/crate.snx.prefab"));

            using (var s = resolver.OpenRead("$pack/crate.snx.mesh"))
            {
                var mesh = CookedMesh.Read(s);
                Assert.True(mesh.VertexCount > 0);
                Assert.True(mesh.HasCookedCollider);
            }

            var enumerated = resolver.EnumerateAssets(CookedMesh.FileExtension);
            Assert.Contains("$pack/crate.snx.mesh", enumerated);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ThumbnailRenderer_Caches128x128Png()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sundex-thumb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var glbPath = Path.Combine(tempDir, "box.glb");
            TestModels.WriteMinimalGlb(glbPath);
            var cooked = GltfCooker.Cook(glbPath);
            using var ms = new MemoryStream();
            cooked.Write(ms);
            var meshBytes = ms.ToArray();

            var pngPath = ThumbnailRenderer.EnsureThumbnail(tempDir, "Assets/box.snx.mesh", () => new MemoryStream(meshBytes, false));
            Assert.True(File.Exists(pngPath));
            using var img = Image.Load<Rgba32>(pngPath);
            Assert.Equal(ThumbnailRenderer.Size, img.Width);
            Assert.Equal(ThumbnailRenderer.Size, img.Height);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
