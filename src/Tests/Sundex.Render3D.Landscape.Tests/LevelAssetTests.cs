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
    // A level that has fully changed into the next one has to look like it, or it jumps when they trade places.
    [Fact]
    public void Levels_of_detail_change_into_each_other()
    {
        const int side = 24;
        var positions = new List<Vector3>();
        var indices = new List<uint>();
        for (var z = 0; z <= side; z++)
        for (var x = 0; x <= side; x++)
            positions.Add(new Vector3(x, 0.4f * MathF.Sin(x * 0.7f) * MathF.Cos(z * 0.5f), z));
        for (var z = 0u; z < side; z++)
        for (var x = 0u; x < side; x++)
        {
            var a = z * (side + 1) + x;
            indices.AddRange([a, a + side + 1, a + 1, a + 1, a + side + 1, a + side + 2]);
        }
        var mesh = new CookedMesh
        {
            PositionMode = MeshPositionMode.Float3,
            FloatPositions = [.. positions],
            Normals = new CookedOctahedral16x2[positions.Count],
            Tangents = new CookedOctahedral16x2[positions.Count],
            TangentSigns = new sbyte[positions.Count],
            UVs = new CookedHalf2[positions.Count],
            Indices = [.. indices],
            BoundsMax = new Vector3(side, 0.4f, side),
            Submeshes = [new SubmeshDescriptor { IndexCount = (uint)indices.Count, BoundsMax = new Vector3(side, 0.4f, side) }],
            Materials = [new CookedMaterial { HeightTexture = "h.ktx2", HeightDepth = 0.02f }]
        };
        MeshOptimizer.Optimize(mesh);
        using var stream = new MemoryStream();
        mesh.Write(stream);
        stream.Position = 0;
        mesh = CookedMesh.Read(stream);
        Assert.Equal(("h.ktx2", 0.02f), (mesh.Materials[0].HeightTexture, mesh.Materials[0].HeightDepth));
        Assert.True(mesh.Lods.Length >= 3);
        for (var lod = 0; lod + 1 < mesh.Lods.Length; lod++)
            Assert.Equal(Triangles(lod + 1, mesh.MeshletVertices), Triangles(lod, mesh.MeshletMorphs));

        HashSet<(uint, uint, uint)> Triangles(int lod, uint[] vertices)
        {
            var found = new HashSet<(uint, uint, uint)>();
            var sub = mesh.Submeshes[mesh.Lods[lod].SubmeshOffset];
            for (var m = sub.MeshletOffset; m < sub.MeshletOffset + sub.MeshletCount; m++)
            {
                var meshlet = mesh.Meshlets[m];
                for (var t = meshlet.TriangleOffset; t < meshlet.TriangleOffset + meshlet.TriangleCount * 3; t += 3)
                {
                    var corners = new uint[3];
                    for (var i = 0; i < 3; i++) corners[i] = vertices[meshlet.VertexOffset + mesh.MeshletTriangles[t + i]];
                    if (corners.Distinct().Count() < 3) continue;
                    var first = Array.IndexOf(corners, corners.Min());
                    found.Add((corners[first], corners[(first + 1) % 3], corners[(first + 2) % 3]));
                }
            }
            return found;
        }
    }

    // Relief stands out all over a surface but goes back to it at its edges. Where triangles meet on it isn't one.
    [Fact]
    public void Relief_ends_only_where_the_surface_does()
    {
        // Two walls side by side in one plane, and a third around the corner, each a quad of its own vertices.
        var (positions, normals, uvs, indices) = (new List<Vector3>(), new List<CookedOctahedral16x2>(), new List<CookedHalf2>(), new List<uint>());
        Quad(new Vector3(0f, 0f, 0f), new Vector3(0.5f, 0f, 0f), Vector3.UnitZ, 0f);
        Quad(new Vector3(0.5f, 0f, 0f), new Vector3(1f, 0f, 0f), Vector3.UnitZ, 0.5f);
        Quad(new Vector3(1f, 0f, 0f), new Vector3(1f, 0f, -0.5f), Vector3.UnitX, 1f);
        var patches = ReliefPatch.Of(new CookedMesh
        {
            PositionMode = MeshPositionMode.Float3,
            FloatPositions = [.. positions], Normals = [.. normals], UVs = [.. uvs], Indices = [.. indices],
            Submeshes = [new SubmeshDescriptor { IndexCount = (uint)indices.Count }]
        }, 0);

        Assert.Equal(6, patches.Length);
        foreach (var patch in patches)
        {
            Check(patch, 0, patch.B, patch.C);
            Check(patch, 1, patch.C, patch.A);
            Check(patch, 2, patch.A, patch.B);
        }

        void Check(ReliefPatch patch, int side, ReliefCorner from, ReliefCorner to)
        {
            var (a, b) = (from.Position, to.Position);
            var ends = a.Y == b.Y || (a.X == b.X && a.Z == b.Z && a.X != 0.5f);
            Assert.Equal(ends, (patch.Borders & (1u << side)) != 0);
        }

        void Quad(Vector3 from, Vector3 to, Vector3 normal, float u)
        {
            var first = (uint)positions.Count;
            positions.AddRange([from, to, to + Vector3.UnitY * 0.5f, from + Vector3.UnitY * 0.5f]);
            for (var i = 0; i < 4; i++) normals.Add(CookedMesh.EncodeOctahedral(normal));
            uvs.AddRange([new CookedHalf2 { U = (Half)u, V = (Half)0f }, new CookedHalf2 { U = (Half)(u + 0.5f), V = (Half)0f }, new CookedHalf2 { U = (Half)(u + 0.5f), V = (Half)0.5f }, new CookedHalf2 { U = (Half)u, V = (Half)0.5f }]);
            indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
        }
    }

    [Fact]
    public void Simplify_keeps_bars_that_are_thinner_than_the_error()
    {
        const int sides = 8;
        const int rings = 12;
        var (positions, indices) = (new List<Vector3>(), new List<uint>());
        for (var r = 0; r < rings; r++)
        for (var s = 0; s < sides; s++)
        {
            var (sin, cos) = MathF.SinCos(s * MathF.Tau / sides);
            positions.Add(new Vector3(cos * 0.01f, r * 0.05f, sin * 0.01f));
            if (r == 0) continue;
            var (a, b) = ((uint)((r - 1) * sides + s), (uint)((r - 1) * sides + (s + 1) % sides));
            indices.AddRange([a, a + sides, b, b, a + sides, b + sides]);
        }
        var vertices = positions.ToArray();
        var bar = indices.ToArray();
        var simplified = MeshOptimizer.SimplifySubmesh(vertices, bar, new Vector3(-0.01f, 0f, -0.01f), new Vector3(0.01f, 0.55f, 0.01f), 4, 0.03f, keptArea: 0.8f);
        Assert.InRange(simplified.Length, 3, bar.Length / 2);
        Assert.True(Area(simplified) > Area(bar) * 0.75f);

        float Area(uint[] of)
        {
            var area = 0f;
            for (var t = 0; t < of.Length; t += 3)
                area += Vector3.Cross(vertices[of[t + 1]] - vertices[of[t]], vertices[of[t + 2]] - vertices[of[t]]).Length * 0.5f;
            return area;
        }
    }

    [Fact]
    public void Simplify_KeepsSeparateFlatFaces_WhenLosingThemWouldShow()
    {
        // Window panes: quads of their own on one plane.
        var (positions, indices) = (new List<Vector3>(), new List<uint>());
        for (var i = 0; i < 100; i++)
        {
            var at = (uint)positions.Count;
            var corner = new Vector3(i % 10, i / 10, 0f);
            positions.AddRange([corner, corner + new Vector3(0.8f, 0f, 0f), corner + new Vector3(0.8f, 0.8f, 0f), corner + new Vector3(0f, 0.8f, 0f)]);
            indices.AddRange([at, at + 1, at + 2, at, at + 2, at + 3]);
        }
        uint[] Simplified(float maxError) => MeshOptimizer.SimplifySubmesh(positions.ToArray(), indices.ToArray(), Vector3.Zero, new Vector3(10f, 10f, 0f), 50, maxError);
        Assert.Equal(200, Simplified(0.1f).Length / 3);
        Assert.InRange(Simplified(2f).Length / 3, 1, 199);
    }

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
