using System.Text.Json;
using OpenTK.Mathematics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class EditorPhase4Tests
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
        var tempDir = Path.Combine(Path.GetTempPath(), "sundex-phase4-lib-" + Guid.NewGuid().ToString("N"));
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
    public void ChunkStoreV2_RandomAccess_And_RadiusStreaming()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        for (var cz = -2; cz <= 2; cz++)
        for (var cx = -2; cx <= 2; cx++)
        {
            var heights = new float[LevelChunk.SampleCount];
            Array.Fill(heights, cx * 10f + cz + 100f);
            level.TrySetChunk(new Vector2i(cx, cz), new LevelChunk(new Vector2i(cx, cz), heights, new uint[LevelChunk.SampleCount], 1));
        }

        using var ms = new MemoryStream();
        LevelChunkStore.WriteV2(ms, level.Chunks.ToList());
        ms.Position = 0;

        using var store = LevelChunkStore.TryOpenV2(ms, ownsStream: false);
        Assert.NotNull(store);
        Assert.Equal(25, store!.TotalChunkCount);

        // Random-access single chunk read.
        var target = new Level { Generator = LevelGenerator.Flat };
        var single = store.TryReadChunk(new Vector2i(2, -1), target);
        Assert.NotNull(single);
        Assert.Equal(119f, single!.GetHeightDelta(0, 0), 3);

        // Radius streaming: load around origin (radius 25m -> only near chunks), then move far away to unload.
        var loadedNear = store.StreamInto(target, Vector2.Zero, loadRadiusMeters: 25f, unloadRadiusMeters: 80f);
        Assert.InRange(loadedNear, 1, 9);
        Assert.NotNull(target.TryGetChunk(new Vector2i(0, 0)));
        Assert.Null(target.TryGetChunk(new Vector2i(2, 2)));

        // Move far outside unload radius -> previous chunks unload cleanly.
        store.StreamInto(target, new Vector2(1000f, 1000f), loadRadiusMeters: 25f, unloadRadiusMeters: 80f);
        Assert.Equal(0, target.ChunkCount);
    }

    [Fact]
    public void LevelValidator_ReportsErrorsAndWarnings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sundex-phase4-val-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempDir, LevelFile.AssetsDirName));
        try
        {
            // Orphaned file in Assets/
            File.WriteAllBytes(Path.Combine(tempDir, LevelFile.AssetsDirName, "unused.snx.mesh"), [1, 2, 3]);

            var level = new Level
            {
                Bounds = new LevelBounds(new Vector2i(0, 0), new Vector2i(2, 2)),
                Outside = LevelOutside.Void,
                Generator = LevelGenerator.Forest,
                Spawn = new LevelSpawn(new Vector2(500f, 500f)) // outside void bounds!
            };
            level.Imports.Add(new LevelImport("../missing.snx.lib", "missing"));
            level.Objects.Add(new LevelObject { Name = "Ghost", Mesh = "Assets/does_not_exist.snx.mesh" });

            var report = LevelValidator.Validate(level, tempDir);
            Assert.True(report.HasErrors);
            Assert.Contains(report.Issues, i => i.Severity == ValidationSeverity.Error && i.Category == "Imports");
            Assert.Contains(report.Issues, i => i.Severity == ValidationSeverity.Error && i.Category == "Asset");
            Assert.Contains(report.Issues, i => i.Severity == ValidationSeverity.Error && i.Category == "Spawn");
            Assert.Contains(report.Issues, i => i.Severity == ValidationSeverity.Warning && i.Category == "Assets");
            Assert.Contains(report.Issues, i => i.Severity == ValidationSeverity.Warning && i.Category == "Terrain");
            Assert.Single(report.OrphanedAssets);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ThumbnailRenderer_Caches128x128Png_And_LiveCameraLink_RoundtripsPose()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sundex-phase4-thumb-" + Guid.NewGuid().ToString("N"));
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

            // Live Camera Link loopback UDP roundtrip.
            using var receiver = LiveCameraLink.CreateReceiver(port: 0);
            using var sender = LiveCameraLink.CreateSender(receiver.LocalPort);
            var expected = new LiveCameraPose(new Vector3(12.5f, 34.25f, -56.75f), 135f, -22.5f, 65f);
            sender.Send(expected);

            LiveCameraPose got = default;
            var ok = false;
            for (var i = 0; i < 40 && !ok; i++)
            {
                ok = receiver.TryReceiveLatest(out got);
                if (!ok) Thread.Sleep(5);
            }
            Assert.True(ok, "Expected LiveCameraLink UDP packet on loopback.");
            Assert.Equal(expected, got);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PhysicsPolish_HeightRange_FastSetTransform_And_TriggerVolumeEvents()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sundex-polish-phys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var glbPath = Path.Combine(tempDir, "box.glb");
            TestModels.WriteBoxGlb(glbPath);
            var meshPath = Path.Combine(tempDir, "box.snx.mesh");
            GltfCooker.Cook(glbPath).Save(meshPath);

            // 1. Custom tall HeightRange (-200..500 m) with terrain sculpted to +420 m must NOT clamp at 384 m.
            var level = new Level
            {
                Generator = LevelGenerator.Flat,
                HeightRange = new LevelHeightRange(-200f, 500f)
            };
            var tallH = new float[LevelChunk.SampleCount];
            Array.Fill(tallH, 420f);
            level.TrySetChunk(new Vector2i(0, 0), new LevelChunk(new Vector2i(0, 0), tallH, new uint[LevelChunk.SampleCount], 1));

            var world = new World(level, VistaFeatures.None);
            using var physics = new LevelPhysics(world, _ => meshPath);
            physics.Update(LevelPhysics.TimeStep, [new Vector3(16f, 420f, 16f)]);

            Assert.True(physics.Physics.CastRay(new Vector3d(16, 450, 16), new Vector3(0, -100, 0), out var hit),
                "Expected raycast to hit +420 m terrain heightfield.");
            Assert.Equal(420.0, hit.Point.Y, 0.05);

            // 2. Fast SetTransform on UpdateObject preserves BodyId when only Position/Rotation changes,
            //    and rebuilds when Scale changes.
            var obj = new LevelObject
            {
                Name = "Crate",
                Mesh = "box.snx.mesh",
                Position = new Vector3(5f, 421f, 5f),
                Collider = ColliderMode.Box
            };
            physics.AddObject(obj);
            var bodyBefore = physics.GetObjectBody(obj.Id);
            Assert.False(bodyBefore.IsNull);

            var moved = obj with { Position = new Vector3(12f, 421f, 5f), Rotation = new Vector3(0f, 45f, 0f) };
            physics.UpdateObject(moved);
            var bodyAfterMove = physics.GetObjectBody(obj.Id);
            Assert.Equal(bodyBefore, bodyAfterMove);
            Assert.Equal(12.0, physics.Physics.GetPosition(bodyAfterMove).X, 0.01);

            var scaled = moved with { Scale = new Vector3(2f, 2f, 2f) };
            physics.UpdateObject(scaled);
            var bodyAfterScale = physics.GetObjectBody(obj.Id);
            Assert.NotEqual(bodyBefore, bodyAfterScale);

            // 3. KinematicCharacterController with EnableSensorVisitor walking through a Trigger volume emits Enter + Exit.
            var trigger = new LevelVolume
            {
                Name = "QuestZone",
                Kind = LevelVolumeKind.Trigger,
                Shape = LevelVolumeShape.Box,
                Position = new Vector3(18f, 421f, 16f),
                Extents = new Vector3(1.5f, 2f, 3f)
            };
            physics.AddVolume(trigger);

            using var walker = new Sundex.Physics.KinematicCharacterController(physics.Physics, new Vector3d(14.0, 420.1, 16.0));
            walker.EnableSensorVisitor(userData: 777UL);

            var entered = false;
            var exited = false;
            Span<Vector3> focus = stackalloc Vector3[1];
            for (var step = 0; step < 180; step++)
            {
                walker.Move(new Vector3(4f, 0f, 0f), LevelPhysics.TimeStep);
                focus[0] = (Vector3)walker.Position;
                physics.Update(LevelPhysics.TimeStep, focus);
                foreach (var ev in physics.TriggerEvents)
                {
                    if (ev.VolumeId != trigger.Id || ev.VisitorUserData != 777UL) continue;
                    if (ev.Entered) entered = true;
                    else exited = true;
                }
            }

            Assert.True(entered, "Walking character never triggered Enter on Trigger volume.");
            Assert.True(exited, "Walking character never triggered Exit on Trigger volume.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
