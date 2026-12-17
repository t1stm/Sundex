using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class SpawnTest(ITestOutputHelper output)
{
    private const int ForestSeed = 1337;
    private static readonly LevelBounds Spawn16x16Bounds = new(new Vector2i(-43, 23), new Vector2i(-27, 39));

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    [Fact]
    public void InfiniteLevel_ForestSeed1337_MatchesWorld1337Exactly()
    {
        var raw = new World(ForestSeed, VistaFeatures.All);
        var level = new Level
        {
            Name = "Forest spawn infinite",
            Generator = LevelGenerator.Forest,
            Seed = ForestSeed,
            Spawn = new LevelSpawn(raw.SpawnPosition)
        };
        var wrapped = new World(level, VistaFeatures.All);

        Assert.Equal(-1104f, raw.SpawnPosition.X);
        Assert.Equal(996f, raw.SpawnPosition.Y);
        Assert.InRange(raw.EvalHeight(-1104f, 996f), 22.0f, 22.6f);

        const VistaFeatures features = VistaFeatures.GeologicalMaterials | VistaFeatures.ForestEdges;
        for (var dz = -64; dz <= 64; dz += 7)
        for (var dx = -64; dx <= 64; dx += 7)
        {
            var x = raw.SpawnPosition.X + dx + 0.37f;
            var z = raw.SpawnPosition.Y + dz + 0.61f;
            Assert.Equal(raw.EvalHeight(x, z), wrapped.EvalHeight(x, z));
            Assert.Equal(raw.VistaSurfaceAt(x, z, features), wrapped.VistaSurfaceAt(x, z, features));
            Assert.Equal(raw.GrassDensityAt(x, z, features), wrapped.GrassDensityAt(x, z, features));
        }

        // Verify trees in chunks around spawn match bit-for-bit.
        var baseCx = (int)MathF.Floor(raw.SpawnPosition.X / World.ChunkSize);
        var baseCz = (int)MathF.Floor(raw.SpawnPosition.Y / World.ChunkSize);
        var totalTrees = 0;
        for (var cz = baseCz - 2; cz <= baseCz + 2; cz++)
        for (var cx = baseCx - 2; cx <= baseCx + 2; cx++)
        {
            var cRaw = raw.GetChunk(new Vector2i(cx, cz), features);
            var cLvl = wrapped.GetChunk(new Vector2i(cx, cz), features);
            Assert.Equal(cRaw.Trees.Count, cLvl.Trees.Count);
            for (var i = 0; i < cRaw.Trees.Count; i++)
                Assert.Equal(cRaw.Trees[i], cLvl.Trees[i]);
            totalTrees += cRaw.Trees.Count;
        }
        output.WriteLine($"Infinite Forest 1337 matched {totalTrees} trees and all sampled heights/materials identically.");
        Assert.True(totalTrees > 50);
    }

    [Fact]
    public void Fixed16x16BakedToFlat_PreservesHeightsMaterialsAndTrees()
    {
        var forest = new World(ForestSeed, VistaFeatures.All);
        var bakedLevel = Level.BakeFixedToFlat(forest, Spawn16x16Bounds, "Forest spawn baked", LevelOutside.Void);
        Assert.Equal(256, bakedLevel.ChunkCount);

        var dir = Path.Combine(Path.GetTempPath(), "sundex-baked-spawn-" + Guid.NewGuid().ToString("N"));
        try
        {
            LevelFile.Save(bakedLevel, dir);
            var reloaded = LevelFile.Load(dir);
            var bakedWorld = new World(reloaded, VistaFeatures.All);

            const VistaFeatures features = VistaFeatures.GeologicalMaterials | VistaFeatures.ForestEdges;
            var minX = Spawn16x16Bounds.MinChunk.X * LevelChunk.Side;
            var maxX = Spawn16x16Bounds.MaxChunk.X * LevelChunk.Side;
            var minZ = Spawn16x16Bounds.MinChunk.Y * LevelChunk.Side;
            var maxZ = Spawn16x16Bounds.MaxChunk.Y * LevelChunk.Side;

            float maxHeightErr = 0f;
            var totalSamples = 0;
            var matchingMainMaterial = 0;

            for (var z = minZ; z < maxZ; z++)
            for (var x = minX; x < maxX; x++)
            {
                var hForest = forest.EvalHeight(x, z);
                var hBaked = bakedWorld.EvalHeight(x, z);
                maxHeightErr = MathF.Max(maxHeightErr, MathF.Abs(hForest - hBaked));

                // Sample main material every 2 m (65,536 samples) for fast check.
                if (((x | z) & 1) == 0)
                {
                    var vForest = forest.VistaSurfaceAt(x, z, features);
                    var vBaked = bakedWorld.VistaSurfaceAt(x, z, features);
                    if (DominantMaterial(vForest) == DominantMaterial(vBaked))
                        matchingMainMaterial++;
                    totalSamples++;
                }
            }

            // Compare trees across interior 14x14 chunks (avoiding border clamping differences on the outer 1 m edge).
            var forestTreeCount = 0;
            var matchedTreeCount = 0;
            for (var cz = Spawn16x16Bounds.MinChunk.Y + 1; cz < Spawn16x16Bounds.MaxChunk.Y - 1; cz++)
            for (var cx = Spawn16x16Bounds.MinChunk.X + 1; cx < Spawn16x16Bounds.MaxChunk.X - 1; cx++)
            {
                var fTrees = forest.GetChunk(new Vector2i(cx, cz), features).Trees;
                var bTrees = bakedWorld.GetChunk(new Vector2i(cx, cz), features).Trees;
                var bakedSeeds = bTrees.Select(t => t.Seed).ToHashSet();
                forestTreeCount += fTrees.Count;
                foreach (var t in fTrees)
                    if (bakedSeeds.Contains(t.Seed)) matchedTreeCount++;
            }

            var matRatio = matchingMainMaterial / (double)totalSamples;
            var treeRatio = forestTreeCount > 0 ? matchedTreeCount / (double)forestTreeCount : 1.0;
            output.WriteLine($"Baked 16x16: maxHeightErr={maxHeightErr:F6}m, mainMaterial={matRatio:P2} ({matchingMainMaterial}/{totalSamples}), trees={treeRatio:P2} ({matchedTreeCount}/{forestTreeCount})");

            Assert.True(maxHeightErr < 0.001f, $"Height error {maxHeightErr} m >= 1 mm");
            Assert.True(matRatio >= 0.99, $"Main material match {matRatio:P2} < 99%");
            Assert.True(treeRatio >= 0.98, $"Tree match {treeRatio:P2} < 98%");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void GlbWithPackedBufferViewTexture_CooksMeshAndKtx2Texture()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sundex-glb-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var glbPath = Path.Combine(dir, "packed_quad.glb");
            TestModels.WriteMinimalGlb(glbPath);

            var outDir = Path.Combine(dir, "Assets");
            var sxmsPath = SceneCooker.CookModel(glbPath, outDir);
            Assert.True(File.Exists(sxmsPath));

            var mesh = CookedMesh.Load(sxmsPath);
            Assert.True(mesh.VertexCount >= 3);
            Assert.Single(mesh.Materials);
            Assert.False(string.IsNullOrWhiteSpace(mesh.Materials[0].BaseColorTexture));

            var ktxPath = Path.Combine(outDir, mesh.Materials[0].BaseColorTexture!);
            Assert.True(File.Exists(ktxPath), $"Expected cooked KTX2 texture at {ktxPath}");
            var ktx = Ktx2Image.Load(ktxPath);
            Assert.Equal(4, ktx.Width);
            Assert.Equal(4, ktx.Height);
            Assert.Equal(TextureFormat.Bc7Srgb, ktx.Format);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SpawnHouse_ImportMoveDelete_FlattenPaintDirt_SaveAndReopen_SameProcess()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");

        var repoRoot = FindRepoRoot();
        var kaykitGltf = Path.Combine(repoRoot, "Assets3D", "raw", "KayKit", "building_home_B_red.gltf");
        Assert.True(File.Exists(kaykitGltf), $"KayKit model not found at {kaykitGltf}. Run scripts/download-3d-scenes.sh.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var sink = new CaptureSink();
        var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        var nws = new NativeWindowSettings { ClientSize = new Vector2i(320, 180), Title = "SpawnHouseTest", StartVisible = false };
        backend.ConfigureWindow(nws);
        using var window = new NativeWindow(nws);
        using var device = backend.CreateDevice(window, logger);

        var customOut = Environment.GetEnvironmentVariable("SUNDEX_SPAWN_HOUSE_OUT");
        var tempLevelDir = string.IsNullOrWhiteSpace(customOut)
            ? Path.Combine(Path.GetTempPath(), "sundex-spawn-house-" + Guid.NewGuid().ToString("N"))
            : customOut;
        try
        {
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly]);
            var probe = new World(ForestSeed, VistaFeatures.All);
            var level = new Level
            {
                Name = "Forest spawn house",
                Generator = LevelGenerator.Forest,
                Seed = ForestSeed,
                Spawn = new LevelSpawn(probe.SpawnPosition, -90f, 0f),
                Environment = new LevelEnvironment(Seasons.Summer, 16.83f, 2027, WeatherMode.Clear)
            };

            using var renderer = LandscapeRenderer.Create(device);
            var stagingDir = tempLevelDir + "-staging";
            using var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, level,
                new LevelRuntimeOptions { StagingFolder = stagingDir });
            runtime.DayNight.DayLengthMinutes = 0f;
            var world = runtime.World;
            var sceneData = runtime.Scene;

            var camera = new PerspectiveCamera(
                new Vector3(probe.SpawnPosition.X, world.HeightAt(probe.SpawnPosition.X, probe.SpawnPosition.Y) + 1.75f, probe.SpawnPosition.Y),
                new Vector2i(320, 180));
            camera.Front = new Vector3(0f, 0f, -1f);
            camera.UpdateMatrix();

            using var target = new GPUTexture
            {
                Width = 320, Height = 180, Usage = TextureUsage.RenderTarget | TextureUsage.Sampled, MipLevels = 1, MipmapMode = MipmapMode.Disabled
            };

            void RenderFrames(int n)
            {
                for (var f = 0; f < n; f++)
                {
                    runtime.PrepareFrame(camera.Position);
                    var cmd = device.BeginFrame();
                    renderer.RenderFrame(cmd, sceneData, camera, 320, 180, 0.016f, target);
                    device.EndFrame();
                }
            }

            // 1. Render initial unedited spawn view.
            RenderFrames(3);

            // 2. Flatten 14 m around (-1108, 978) to 20.9 m and paint Dirt under it (clearing grass & any trees).
            var houseXZ = new Vector2(-1108f, 978f);
            TerrainBrush.FlattenAndPaintCircle(world, level, houseXZ, radius: 14f, targetHeight: 20.9f, SurfaceMaterialTable.BuiltInDirt);
            Assert.InRange(world.EvalHeight(houseXZ.X, houseXZ.Y), 20.7f, 21.1f);
            Assert.True(world.GrassDensityAt(houseXZ.X, houseXZ.Y, VistaFeatures.All) < 0.01f, "Dirt pad must stop grass.");

            // Also paint Dirt over a nearby tree chunk and verify trees leave where dirt is painted!
            var forestChunk = FindChunkWithTrees(world, probe.SpawnPosition);
            var treeBefore = world.GetChunk(forestChunk, VistaFeatures.All).Trees.Count;
            Assert.True(treeBefore > 0);
            TerrainBrush.FlattenAndPaintCircle(world, level,
                new Vector2(forestChunk.X * World.ChunkSize + 16f, forestChunk.Y * World.ChunkSize + 16f),
                radius: 24f, targetHeight: world.EvalHeight(forestChunk.X * World.ChunkSize + 16f, forestChunk.Y * World.ChunkSize + 16f),
                SurfaceMaterialTable.BuiltInDirt);
            var treeAfter = world.GetChunk(forestChunk, VistaFeatures.All).Trees.Count;
            output.WriteLine($"Painted dirt over chunk {forestChunk}: trees {treeBefore} -> {treeAfter}");
            Assert.True(treeAfter < treeBefore, "Trees must leave where dirt is painted.");

            // 3. Cook KayKit house live and place it in front of spawn.
            var meshFull = SceneCooker.CookModel(kaykitGltf, Path.Combine(stagingDir, LevelFile.AssetsDirName));
            Assert.EndsWith(CookedMesh.FileExtension, meshFull);
            var relMesh = Path.GetRelativePath(stagingDir, meshFull).Replace('\\', '/');
            var houseObj = new LevelObject
            {
                Name = "House",
                Mesh = relMesh,
                Position = new Vector3(-1108f, 20.9f, 978f),
                Rotation = new Vector3(0f, 20f, 0f),
                Scale = new Vector3(7f)
            };
            var house = runtime.AddObject(houseObj);
            Assert.NotNull(house.Asset);
            Assert.True(sceneData.OpaqueScene.InstanceCount > 0);
            var verAfterAdd = sceneData.OpaqueScene.ChangeVersion;
            RenderFrames(4);

            // 4. Move the house -> ChangeVersion increments, StructureVersion stays constant!
            var structVerBeforeMove = sceneData.OpaqueScene.StructureVersion;
            runtime.UpdateObject(houseObj with { Position = new Vector3(-1106f, 20.9f, 976f) });
            Assert.True(sceneData.OpaqueScene.ChangeVersion > verAfterAdd);
            Assert.Equal(structVerBeforeMove, sceneData.OpaqueScene.StructureVersion);
            RenderFrames(3);

            // 5. Remove the house -> InstanceCount returns to 0 and renders cleanly with no crashes/validation errors!
            runtime.RemoveObject(houseObj.Id, out _);
            Assert.Equal(0, sceneData.OpaqueScene.InstanceCount);
            Assert.Empty(level.Objects);
            RenderFrames(3);

            // 6. Re-place the house at the spawn-test coordinates, save level, switch away, and reopen in SAME process!
            runtime.AddObject(houseObj);
            Directory.CreateDirectory(tempLevelDir);
            ObjectManager.CopyAssets(stagingDir, tempLevelDir);
            LevelFile.Save(level, tempLevelDir);
            RenderFrames(3);

            // Switch to empty flat level in same process
            var emptyFlat = new Level { Name = "Temp empty", Generator = LevelGenerator.Flat };
            runtime.SwitchLevel(emptyFlat);
            Assert.Equal(0, sceneData.OpaqueScene.InstanceCount);
            Assert.Equal(0, runtime.TextureCount);
            RenderFrames(2);

            // Reopen the saved house level in SAME process
            var reopened = LevelFile.Load(tempLevelDir);
            runtime.SwitchLevel(reopened);
            Assert.Single(reopened.Objects);
            Assert.Equal(houseObj.Id, reopened.Objects[0].Id);
            Assert.True(sceneData.OpaqueScene.InstanceCount > 0);
            Assert.InRange(world.EvalHeight(houseXZ.X, houseXZ.Y), 20.7f, 21.1f);
            Assert.True(world.GrassDensityAt(houseXZ.X, houseXZ.Y, VistaFeatures.All) < 0.01f);
            RenderFrames(4);

            var problems = sink.Events
                .Where(e => e.Level >= LogEventLevel.Warning
                            || e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase)
                            || e.RenderMessage().Contains("Validation Warning", StringComparison.OrdinalIgnoreCase))
                .Select(e => $"[{e.Level}] {e.RenderMessage()}")
                .ToList();
            Assert.True(problems.Count == 0, "Unexpected Vulkan validation warnings/errors:\n" + string.Join('\n', problems));
        }
        finally
        {
            if (string.IsNullOrWhiteSpace(customOut) && Directory.Exists(tempLevelDir))
                Directory.Delete(tempLevelDir, recursive: true);
            if (Directory.Exists(tempLevelDir + "-staging"))
                Directory.Delete(tempLevelDir + "-staging", recursive: true);
        }
    }

    private static byte DominantMaterial(Vector4 vista)
    {
        var wStone = Math.Clamp(vista.Y, 0f, 1f);
        var wDirt = Math.Clamp(vista.X, 0f, 1f);
        var cov = Math.Clamp(vista.W, 0f, 1f);
        var veg = Math.Clamp(1f - wStone - wDirt, 0f, 1f);
        var wGrass = veg * (1f - cov);
        var wSoil = wDirt * (1f - cov);
        var wTree = (1f - wStone) * cov;

        if (wTree >= wGrass && wTree >= wSoil && wTree >= wStone) return SurfaceMaterialTable.BuiltInForestFloor;
        if (wStone >= wGrass && wStone >= wSoil) return SurfaceMaterialTable.BuiltInStone;
        if (wSoil >= wGrass) return SurfaceMaterialTable.BuiltInDirt;
        return SurfaceMaterialTable.BuiltInGrass;
    }

    private static Vector2i FindChunkWithTrees(World world, Vector2 around)
    {
        var baseCx = (int)MathF.Floor(around.X / World.ChunkSize);
        var baseCz = (int)MathF.Floor(around.Y / World.ChunkSize);
        for (var r = 1; r <= 6; r++)
        for (var dz = -r; dz <= r; dz++)
        for (var dx = -r; dx <= r; dx++)
        {
            var coord = new Vector2i(baseCx + dx, baseCz + dz);
            if (world.GetChunk(coord, VistaFeatures.All).Trees.Count >= 5)
                return coord;
        }
        throw new InvalidOperationException("No forested chunk found near spawn.");
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "Sundex.slnx")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not find Sundex.slnx above " + AppContext.BaseDirectory);
    }
}
