using System.Text.Json;
using OpenTK.Mathematics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.Editor.Terrain;
using Sundex.Engine.Renderer.Assets;
using Sundex.Physics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

// Shares the UI's frame loop with the tests that run an editor.
[Collection("VulkanGpu")]
public sealed class EditorFinalPassTests
{
    [Fact]
    public void MeshOptimizer_MultiSubmeshLods_KeepOneToOneSubmeshIndicesAndReduceTris()
    {
        // Build a 2-submesh mesh: submesh 0 has 2 tiny triangles (cannot simplify further), submesh 1 is a 16x16 grid (512 tris).
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<CookedHalf2>();
        var indices = new List<uint>();

        // Submesh 0: tiny quad (2 tris)
        positions.AddRange([new(0, 0, 0), new(0.01f, 0, 0), new(0.01f, 0, 0.01f), new(0, 0, 0.01f)]);
        for (var i = 0; i < 4; i++) { normals.Add(Vector3.UnitY); uvs.Add(default); }
        indices.AddRange([0u, 1u, 2u, 0u, 2u, 3u]);
        var sub0Count = (uint)indices.Count;

        // Submesh 1: 16x16 subdivided plane (512 tris)
        var gridBase = (uint)positions.Count;
        const int n = 17;
        for (var z = 0; z < n; z++)
        for (var x = 0; x < n; x++)
        {
            positions.Add(new Vector3(x * 0.5f, MathF.Sin(x * 0.3f) * 0.1f, z * 0.5f));
            normals.Add(Vector3.UnitY);
            uvs.Add(new CookedHalf2 { U = (Half)(x / (float)(n - 1)), V = (Half)(z / (float)(n - 1)) });
        }
        var sub1Offset = (uint)indices.Count;
        for (var z = 0; z < n - 1; z++)
        for (var x = 0; x < n - 1; x++)
        {
            var i0 = gridBase + (uint)(z * n + x);
            var i1 = i0 + 1;
            var i2 = i0 + n;
            var i3 = i2 + 1;
            indices.AddRange([i0, i2, i1, i1, i2, i3]);
        }
        var sub1Count = (uint)indices.Count - sub1Offset;

        var mesh = new CookedMesh
        {
            PositionMode = MeshPositionMode.Float3,
            FloatPositions = [.. positions],
            Normals = new CookedOctahedral16x2[positions.Count],
            Tangents = new CookedOctahedral16x2[positions.Count],
            TangentSigns = Enumerable.Repeat((sbyte)1, positions.Count).ToArray(),
            UVs = [.. uvs],
            Indices = [.. indices],
            BoundsMin = new Vector3(0, -1, 0),
            BoundsMax = new Vector3(8, 1, 8),
            Materials = [new CookedMaterial { Name = "A" }, new CookedMaterial { Name = "B" }],
            Submeshes =
            [
                new SubmeshDescriptor { IndexOffset = 0, IndexCount = sub0Count, MaterialIndex = 0, BoundsMin = Vector3.Zero, BoundsMax = new(0.01f, 0.01f, 0.01f) },
                new SubmeshDescriptor { IndexOffset = sub1Offset, IndexCount = sub1Count, MaterialIndex = 1, BoundsMin = Vector3.Zero, BoundsMax = new(8, 1, 8) }
            ]
        };

        MeshOptimizer.Optimize(mesh);

        Assert.True(mesh.Lods.Length >= 2, "Expected at least LOD0 and LOD1.");
        for (var l = 0; l < mesh.Lods.Length; l++)
        {
            // Every LOD must preserve 1:1 submesh alignment with LOD0!
            Assert.Equal(2u, mesh.Lods[l].SubmeshCount);
            var s0 = mesh.Submeshes[mesh.Lods[l].SubmeshOffset];
            var s1 = mesh.Submeshes[mesh.Lods[l].SubmeshOffset + 1];
            Assert.Equal(0, s0.MaterialIndex);
            Assert.Equal(1, s1.MaterialIndex);
        }
        var lod0GridTris = mesh.Submeshes[mesh.Lods[0].SubmeshOffset + 1].IndexCount / 3;
        var lod1GridTris = mesh.Submeshes[mesh.Lods[1].SubmeshOffset + 1].IndexCount / 3;
        Assert.True(lod1GridTris < lod0GridTris, $"Expected QEM LOD1 ({lod1GridTris}) < LOD0 ({lod0GridTris}).");
    }

    [Fact]
    public void SplineStamp_UndoRestoresExclusionsAndRestampDoesNotDuplicate()
    {
        var level = new Level { Name = "SplineUndo", Generator = LevelGenerator.Flat };
        var world = new World(level);
        var spline = new LevelSpline
        {
            Name = "Road",
            Width = 4f,
            BlendWidth = 2f,
            MaterialId = SurfaceMaterialTable.BuiltInDirt,
            ClearVegetation = true,
            Points = [new(new Vector3(0, 2, 0)), new(new Vector3(20, 2, 0))]
        };

        var cmd1 = SplineLayers.Stamp(world, level, spline);
        Assert.NotNull(cmd1);
        var exclCount = level.VegetationExclusions.Count;
        Assert.True(exclCount > 0);

        // Re-stamping the same spline should not append duplicate exclusion boxes.
        SplineLayers.Stamp(world, level, spline);
        Assert.Equal(exclCount, level.VegetationExclusions.Count);

        // Undoing the stamp removes the added vegetation exclusions too.
        cmd1!.Undo();
        Assert.Empty(level.VegetationExclusions);
        cmd1.Redo();
        Assert.Equal(exclCount, level.VegetationExclusions.Count);
    }

    [Fact]
    public void SpawnEditCommand_UndoByIdSurvivesReordering()
    {
        var level = new Level { Name = "SpawnId", Generator = LevelGenerator.Flat };
        var s0 = level.Spawns[0];
        var s1 = new LevelSpawn(new Vector2(10, 20), 45f, 0f) { Id = "spawn_b", Name = "Second", Tags = ["player"] };
        level.Spawns.Add(s1);

        var editedS1 = s1 with { Name = "Renamed" };
        level.Spawns[1] = editedS1;
        var cmd = new SpawnEditCommand(level, s1, editedS1, 1, () => { });

        // Remove spawn 0 so spawn_b shifts from index 1 to index 0!
        level.Spawns.RemoveAt(0);
        Assert.Single(level.Spawns);

        cmd.Undo();
        Assert.Equal("Second", level.Spawns[0].Name);
        Assert.Equal("spawn_b", level.Spawns[0].Id);

        cmd.Redo();
        Assert.Equal("Renamed", level.Spawns[0].Name);
    }

    [Fact]
    public void SnxArchive_OpenEntryStream_StreamsChunksDirectlyFromSnxLvl()
    {
        var root = Path.Combine(Path.GetTempPath(), "sundex-stream-slice-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var level = new Level { Name = "StreamSlice", Generator = LevelGenerator.Flat };
            var brush = new TerrainBrush();
            var world = new World(level);
            brush.ApplySculpt(world, level, new Vector2(4, 4), 10f, 3f, SculptMode.Raise, 0.25f);
            brush.EndStroke(level);

            var outBundle = Path.Combine(root, "StreamSlice.snx.lvl");
            LevelExporter.Export(level, root, outBundle, new LevelExportOptions { PackSingleArchive = true });

            var loaded = LevelFile.Load(outBundle, loadChunks: false);
            Assert.Equal(0, loaded.ChunkCount);
            using var store = LevelFile.OpenChunkStore(loaded);
            Assert.NotNull(store);
            Assert.True(store!.TotalChunkCount > 0);
            var streamed = store.StreamInto(loaded, new Vector2(4, 4), 64f, 128f);
            Assert.True(streamed > 0);
            Assert.Equal(store.TotalChunkCount, loaded.ChunkCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LevelPhysics_PolygonVolumeTriggerAndBlocker_WorkInBox3D()
    {
        var level = new Level { Name = "PolyVol", Generator = LevelGenerator.Flat };
        var polyTrigger = new LevelVolume
        {
            Name = "Courtyard",
            Kind = LevelVolumeKind.Trigger,
            Shape = LevelVolumeShape.Polygon,
            Position = new Vector3(0f, 1.5f, 0f),
            Extents = new Vector3(5f, 2f, 5f),
            Polygon = [new(-4, -4), new(4, -4), new(4, 4), new(-4, 4)]
        };
        level.Volumes.Add(polyTrigger);

        var world = new World(level);
        using var phys = new LevelPhysics(world, p => p);
        phys.AddVolume(polyTrigger);

        var character = new KinematicCharacterController(phys.Physics, new Vector3d(10.0, 0.0, 0.0));
        character.EnableSensorVisitor();

        // Step outside, then teleport inside the polygon trigger volume.
        phys.Update(0.05f, [new Vector3(10, 0, 0)]);
        character.Teleport(new Vector3d(0.0, 0.5, 0.0));
        phys.Update(0.05f, [new Vector3(0, 0.5f, 0)]);

        Assert.Contains(phys.TriggerEvents, e => e.VolumeId == polyTrigger.Id && e.Entered);
    }

    [Fact]
    public void LevelObject_StaticAndPrefabTimeCurve_RoundTripCleanly()
    {
        var root = Path.Combine(Path.GetTempPath(), "sundex-static-prefab-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var level = new Level { Name = "StaticTest", Generator = LevelGenerator.Flat };
            var obj = new LevelObject { Name = "Crate", Static = false, CastShadows = false };
            var light = new LevelLight
            {
                Name = "Lamp",
                TimeCurve = new LightTimeCurve(18f, 6f, 1f)
            };
            var (prefab, _) = LevelPrefab.CreateFromSelection("Bundle", [obj], [light], []);
            var inst = prefab.Instantiate("Prefabs/bundle.snx.prefab", Vector3.Zero);
            level.PrefabInstances.Add(inst.Instance);
            level.Objects.AddRange(inst.Objects);
            level.Lights.AddRange(inst.Lights);

            // Override TimeCurve on the light instance and verify it persists.
            var editedLight = inst.Lights[0] with { TimeCurve = new LightTimeCurve(20f, 4f, 0.5f) };
            prefab.RecordLightOverride(inst.Instance, editedLight);
            Assert.Equal(new LightTimeCurve(20f, 4f, 0.5f), inst.Instance.Overrides[editedLight.PrefabMemberId!].TimeCurve);

            LevelFile.Save(level, root);
            var reloaded = LevelFile.Load(root);
            Assert.False(reloaded.Objects[0].Static);
            Assert.Equal(new LightTimeCurve(20f, 4f, 0.5f),
                reloaded.PrefabInstances[0].Overrides[editedLight.PrefabMemberId!].TimeCurve);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SceneCooker_CookTexture_ProducesHashedBc7AndBc5Ktx2()
    {
        var root = Path.Combine(Path.GetTempPath(), "sundex-cook-tex-" + Guid.NewGuid().ToString("N"));
        try
        {
            var srcDir = Path.Combine(root, "src");
            var outDir = Path.Combine(root, "assets");
            Directory.CreateDirectory(srcDir);
            var png = Path.Combine(srcDir, "cobble.png");
            using (var img = new Image<Rgba32>(16, 16, new Rgba32(180, 120, 90, 255)))
                img.SaveAsPng(png);

            var albedoPath = SceneCooker.CookTexture(png, outDir, srgb: true, isNormalMap: false);
            var normalPath = SceneCooker.CookTexture(png, outDir, srgb: false, isNormalMap: true);

            Assert.EndsWith(".ktx2", albedoPath);
            Assert.EndsWith(".ktx2", normalPath);
            Assert.NotEqual(albedoPath, normalPath);
            Assert.Equal(Sundex.Engine.Renderer.Textures.TextureFormat.Bc7Srgb, Ktx2Image.Load(albedoPath).Format);
            Assert.Equal(Sundex.Engine.Renderer.Textures.TextureFormat.Bc5Unorm, Ktx2Image.Load(normalPath).Format);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CharacterController_PerimeterProbe_HoldsOnLedgeOverhang()
    {
        using var phys = new PhysicsWorld(new Vector3(0f, -20f, 0f), workerCount: 1);
        var floor = phys.CreateBody(BodyType.Static, new Vector3d(0.0, -0.5, 0.0));
        phys.AddBox(floor, new Vector3(2f, 0.5f, 2f), Vector3.Zero, new ShapeOptions { Category = CollisionLayers.Terrain });

        // Place character so its center (X = 2.15) overhangs the ledge edge (X = 2.0), while its capsule radius (0.3) still overlaps the ledge!
        var controller = new KinematicCharacterController(phys, new Vector3d(2.15, 0.02, 0.0));
        controller.Move(Vector3.Zero, 1f / 60f);
        Assert.True(controller.Grounded, "Character whose footprint still overlaps a ledge should remain grounded.");
    }

    [Fact]
    public void ExportPreviewCamera_DefaultSpawnMode_TemporarilyFramesSpawnAndRestoresEditorCamera()
    {
        var state = new EditorState();
        Assert.False(state.ExportPreviewFromSpawn.Peek);
        state.ExportPreviewFromSpawn.Value = true;
        Assert.True(state.ExportPreviewFromSpawn.Peek);

        var level = new Level { Name = "PreviewCamTest", Generator = LevelGenerator.Flat };
        var h = new float[LevelChunk.SampleCount];
        Array.Fill(h, 12.5f);
        level.TrySetChunk(new Vector2i(0, -1), new LevelChunk(new Vector2i(0, -1), h, new uint[LevelChunk.SampleCount], 1));
        var spawn = new LevelSpawn(new Vector2(10f, -8f), Yaw: 35f, Pitch: -10f);
        level.Spawns[0] = spawn;
        var world = new World(level, VistaFeatures.None);

        var editorCam = new EditorCamera
        {
            Position = new Vector3(100f, 45f, -50f),
            Yaw = MathHelper.DegreesToRadians(120f),
            Pitch = MathHelper.DegreesToRadians(-25f)
        };
        editorCam.ToggleTopDown(world);
        Assert.True(editorCam.TopDown);

        var camera = new Sundex.Engine.Renderer.Cameras.PerspectiveCamera(Vector3.Zero, new Vector2i(320, 180));
        editorCam.ApplyTo(camera);
        var origBookmark = editorCam.Bookmark();
        var origPos = camera.Position;
        var origFront = camera.Front;
        var origUp = camera.Up;

        // Current View mode must not touch camera pose.
        Vector3 capturedCurrentPos = default;
        editorCam.WithExportPreviewCamera(fromSpawn: false, spawn, world, camera, () =>
        {
            capturedCurrentPos = camera.Position;
        });
        Assert.Equal(origPos, capturedCurrentPos);
        Assert.Equal(origBookmark, editorCam.Bookmark());
        Assert.Equal(origPos, camera.Position);

        // Default Spawn mode frames spawn during capture, then restores both EditorCamera (incl. TopDown) and PerspectiveCamera.
        Vector3 capturedSpawnPos = default;
        Vector3 capturedSpawnFront = default;
        bool capturedTopDown = true;
        editorCam.WithExportPreviewCamera(fromSpawn: true, spawn, world, camera, () =>
        {
            capturedSpawnPos = camera.Position;
            capturedSpawnFront = camera.Front;
            capturedTopDown = editorCam.TopDown;
        });

        var expectedGroundY = world.HeightAt(spawn.Position.X, spawn.Position.Y);
        Assert.False(capturedTopDown);
        Assert.Equal(spawn.Position.X, capturedSpawnPos.X, 3);
        Assert.Equal(expectedGroundY + EditorCamera.EyeHeight, capturedSpawnPos.Y, 3);
        Assert.Equal(spawn.Position.Y, capturedSpawnPos.Z, 3);
        Assert.True(Vector3.Dot(Vector3.Normalize(capturedSpawnFront), Vector3.Normalize(origFront)) < 0.99f);

        Assert.Equal(origBookmark, editorCam.Bookmark());
        Assert.True(editorCam.TopDown);
        Assert.Equal(origPos, camera.Position);
        Assert.Equal(origFront, camera.Front);
        Assert.Equal(origUp, camera.Up);

        // Restoration must still happen even if capture throws.
        Assert.Throws<InvalidOperationException>(() =>
            editorCam.WithExportPreviewCamera(fromSpawn: true, spawn, world, camera,
                () => throw new InvalidOperationException("simulated capture failure")));
        Assert.Equal(origBookmark, editorCam.Bookmark());
        Assert.Equal(origPos, camera.Position);
    }

    [Fact]
    public void SceneCooker_CookScene_GivesHashedGltfTexturesExactBc5AndLinearFormats()
    {
        var root = Path.Combine(Path.GetTempPath(), "sundex-scene-cook-fmt-" + Guid.NewGuid().ToString("N"));
        try
        {
            var rawDir = Path.Combine(root, "raw");
            var outDir = Path.Combine(root, "cooked");
            Directory.CreateDirectory(rawDir);

            // Use opaque numeric filenames (like Sponza) that have NO "normal"/"rough"/"metal" keywords.
            using (var img = new Image<Rgba32>(16, 16, new Rgba32(180, 120, 90, 255)))
                img.SaveAsPng(Path.Combine(rawDir, "1001.png"));
            using (var img = new Image<Rgba32>(16, 16, new Rgba32(128, 128, 255, 255)))
                img.SaveAsPng(Path.Combine(rawDir, "1002.png"));
            using (var img = new Image<Rgba32>(16, 16, new Rgba32(0, 200, 30, 255)))
                img.SaveAsPng(Path.Combine(rawDir, "1003.png"));

            // Minimal valid glTF referencing the 3 opaque-named textures in baseColor, normal, and metallicRoughness slots.
            var binBytes = new byte[3 * 12 + 3 * 2];
            var positions = new float[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f };
            Buffer.BlockCopy(positions, 0, binBytes, 0, 36);
            var indices = new ushort[] { 0, 1, 2 };
            Buffer.BlockCopy(indices, 0, binBytes, 36, 6);
            File.WriteAllBytes(Path.Combine(rawDir, "tri.bin"), binBytes);

            var gltf = """
            {
              "asset": { "version": "2.0" },
              "buffers": [{ "uri": "tri.bin", "byteLength": 42 }],
              "bufferViews": [
                { "buffer": 0, "byteOffset": 0, "byteLength": 36 },
                { "buffer": 0, "byteOffset": 36, "byteLength": 6 }
              ],
              "accessors": [
                { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0,0,0], "max": [1,1,0] },
                { "bufferView": 1, "componentType": 5123, "count": 3, "type": "SCALAR" }
              ],
              "images": [
                { "uri": "1001.png" },
                { "uri": "1002.png" },
                { "uri": "1003.png" }
              ],
              "textures": [
                { "source": 0 },
                { "source": 1 },
                { "source": 2 }
              ],
              "materials": [{
                "name": "HashedMat",
                "pbrMetallicRoughness": {
                  "baseColorTexture": { "index": 0 },
                  "metallicRoughnessTexture": { "index": 2 }
                },
                "normalTexture": { "index": 1 }
              }],
              "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1, "material": 0 }] }],
              "nodes": [{ "mesh": 0 }],
              "scenes": [{ "nodes": [0] }],
              "scene": 0
            }
            """;
            File.WriteAllText(Path.Combine(rawDir, "tri.gltf"), gltf);

            SceneCooker.CookScene(rawDir, outDir);

            Assert.Equal(Sundex.Engine.Renderer.Textures.TextureFormat.Bc7Srgb, Ktx2Image.Load(Path.Combine(outDir, "1001.ktx2")).Format);
            Assert.Equal(Sundex.Engine.Renderer.Textures.TextureFormat.Bc5Unorm, Ktx2Image.Load(Path.Combine(outDir, "1002.ktx2")).Format);
            Assert.Equal(Sundex.Engine.Renderer.Textures.TextureFormat.Bc7Unorm, Ktx2Image.Load(Path.Combine(outDir, "1003.ktx2")).Format);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
