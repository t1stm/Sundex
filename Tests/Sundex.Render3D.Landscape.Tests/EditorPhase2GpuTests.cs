using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.Editor.Terrain;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using Sundex.Render3D.Landscape.Levels;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class EditorPhase2GpuTests(ITestOutputHelper output)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ProbePush
    {
        public uint Count;
        public int Seed;
        public uint Features;
        public uint Mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProbeResult
    {
        public float Height;
        public float Soil;
        public float Rock;
        public float Coverage;
    }

    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    [Fact]
    public void CSharpAndSlang_AgreeOnTexturedMaterial_AndVegetationExclusion()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");

        var previous = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        var sink = new CaptureSink();
        try
        {
            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(128, 128), Title = "Phase2ParityTest", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);

            // Build a Forest level with a Textured material AND an explicit rotated VegetationExclusion OBB over a forested region.
            var level = new Level { Generator = LevelGenerator.Forest, Seed = 1337 };
            var cobble = level.Materials.AddVariant(level.Materials[SurfaceMaterialTable.BuiltInStone]!, "Cobble") with
            {
                Variant = SurfaceMaterialVariant.Textured,
                Grass = 0f,
                Trees = 0f,
                TileMeters = 2.0f
            };
            level.Materials.Set(cobble);

            // Paint textured courtyard around (-1100, 990) and place a rotated vegetation exclusion box at (-1080, 990).
            var brush = new TerrainBrush();
            brush.BeginStroke("Paint cobble", 0f);
            brush.ApplyPaint(level, new Vector2(-1100f, 990f), 8f, 1f, cobble.Id, 0.05f);
            brush.EndStroke(level);

            var exclCenter = new Vector2(-1080f, 990f);
            level.VegetationExclusions.Add(VegetationExclusion.FromCenterHalfExtentsYaw(exclCenter, new Vector2(8f, 6f), 0.35f));
            level.NotifyExclusionsChanged();

            var world = new World(level, VistaFeatures.All);
            using var sceneData = world.CreateSceneData(device, assets.ShaderPool, grass: false);
            using var renderer = LandscapeRenderer.Create(device);
            var terrain = world.GpuTerrain;
            if (terrain is null) return;

            var probePipeline = new ComputePipeline(assets.ShaderPool.GetOrLoad("Assets/Shaders/level_parity_probe"));
            var points = new List<Vector2>();
            for (var dz = -14; dz <= 14; dz += 2)
            for (var dx = -24; dx <= 24; dx += 2)
                points.Add(new Vector2(-1090f + dx, 990f + dz));

            var count = points.Count;
            using var ptsBuf = new GpuBuffer<Vector2>(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
            ptsBuf.SetData(points.ToArray());
            var byteLen = count * Marshal.SizeOf<ProbeResult>();
            using var resBuf = new GpuOnlyBuffer(BufferUsage.Storage, byteLen);
            using var readback = new ReadbackBuffer(byteLen);
            using var target = new GPUTexture
            {
                Width = 128, Height = 128, Usage = TextureUsage.RenderTarget | TextureUsage.Sampled, MipLevels = 1, MipmapMode = MipmapMode.Disabled
            };

            var camera = new PerspectiveCamera(new Vector3(-1090f, world.HeightAt(-1090f, 990f) + 25f, 990f), new Vector2i(128, 128));
            camera.UpdateMatrix();

            // Render 1 frame to populate HeightAtlas + SplatAtlas + LevelGpu (with exclusions + Textured material).
            var cmd = device.BeginFrame();
            renderer.RenderFrame(cmd, sceneData, camera, 128, 128, 0.016f, target);

            // Probe 1: analytic evalLevelHeight + evalLevelVistaSurface (Mode 0)
            cmd.SetComputePipeline(probePipeline);
            cmd.SetStorageBuffer(0, ptsBuf, writable: false);
            cmd.SetStorageBuffer(1, resBuf, writable: true);
            cmd.SetTexture(16, terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
            terrain.LevelGpu.Bind(cmd);
            const VistaFeatures features = VistaFeatures.GeologicalMaterials | VistaFeatures.ForestEdges;
            cmd.PushConstants(new ProbePush { Count = (uint)count, Seed = level.Seed, Features = (uint)features, Mode = 0u });
            cmd.Dispatch((count + 63) / 64, 1, 1);
            cmd.CopyToReadback(resBuf, 0, readback, byteLen);
            device.EndFrame();

            var gpuVista = ReadbackResults(device, readback, count);
            float maxHeightErr = 0f, maxSoilErr = 0f, maxRockErr = 0f, maxCovErr = 0f;
            var excludedChecked = 0;
            for (var i = 0; i < count; i++)
            {
                var p = points[i];
                var cpuH = world.EvalHeight(p.X, p.Y);
                var cpuV = world.VistaSurfaceAt(p.X, p.Y, features);
                maxHeightErr = MathF.Max(maxHeightErr, MathF.Abs(cpuH - gpuVista[i].Height));
                maxSoilErr = MathF.Max(maxSoilErr, MathF.Abs(cpuV.X - gpuVista[i].Soil));
                maxRockErr = MathF.Max(maxRockErr, MathF.Abs(cpuV.Y - gpuVista[i].Rock));
                maxCovErr = MathF.Max(maxCovErr, MathF.Abs(cpuV.W - gpuVista[i].Coverage));
                if (level.IsVegetationExcluded(p.X, p.Y))
                {
                    excludedChecked++;
                    Assert.Equal(0f, cpuV.W);
                    Assert.Equal(0f, gpuVista[i].Coverage);
                    Assert.Equal(0f, world.GrassDensityAt(p.X, p.Y, features));
                }
            }
            output.WriteLine($"Phase2 parity ({excludedChecked} excluded pts): hErr={maxHeightErr:F6}m soilErr={maxSoilErr:F6} rockErr={maxRockErr:F6} covErr={maxCovErr:F6}");
            Assert.True(excludedChecked > 10);
            Assert.True(maxHeightErr < 0.001f);
            Assert.True(maxSoilErr < 1f / 255f);
            Assert.True(maxRockErr < 1f / 255f);
            Assert.True(maxCovErr < 1f / 255f);

            // Probe 2: SplatAtlas L0 (Mode 2) confirms GPU wrote density=0 and heightMul=0 inside exclusion box!
            var cmd2 = device.BeginFrame();
            cmd2.SetComputePipeline(probePipeline);
            cmd2.SetStorageBuffer(0, ptsBuf, writable: false);
            cmd2.SetStorageBuffer(1, resBuf, writable: true);
            cmd2.SetTexture(16, terrain.SplatAtlas, Sampler.LinearMipmapRepeat);
            terrain.LevelGpu.Bind(cmd2);
            cmd2.PushConstants(new ProbePush { Count = (uint)count, Seed = level.Seed, Features = (uint)features, Mode = 2u });
            cmd2.Dispatch((count + 63) / 64, 1, 1);
            cmd2.CopyToReadback(resBuf, 0, readback, byteLen);
            device.EndFrame();

            var gpuSplat = ReadbackResults(device, readback, count);
            for (var i = 0; i < count; i++)
            {
                var p = points[i];
                // Interior of exclusion box (at least 1.5 m inside edges so bilinear filter doesn't blend border)
                if ((p - exclCenter).Length < 4f)
                {
                    Assert.True(gpuSplat[i].Height < 0.01f, $"Expected SplatAtlas density=0 inside exclusion at {p}, got {gpuSplat[i].Height}");
                    Assert.True(gpuSplat[i].Soil < 0.01f, $"Expected SplatAtlas heightMul=0 inside exclusion at {p}, got {gpuSplat[i].Soil}");
                }
            }
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previous;
        }
        AssertNoValidationIssues(sink);
    }

    [Fact]
    public void Phase2Scenario_RoadTexturedCourtyardScatterAndHouseExclusion_SyncValidationClean()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");

        var root = Path.Combine(Path.GetTempPath(), "sundex-p2-scene-" + Guid.NewGuid().ToString("N"));
        var previous = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        var sink = new CaptureSink();
        try
        {
            var levelDir = Path.Combine(root, "Map");
            var assetsDir = Path.Combine(levelDir, LevelFile.AssetsDirName);
            Directory.CreateDirectory(assetsDir);

            // Generate cobblestone Albedo + Normal + ORM PNG textures and a house + rock GLB.
            WriteTexturePng(Path.Combine(assetsDir, "cobble_albedo.png"), new Rgba32(150, 145, 138, 255));
            WriteTexturePng(Path.Combine(assetsDir, "cobble_normal.png"), new Rgba32(128, 128, 255, 255));
            WriteTexturePng(Path.Combine(assetsDir, "cobble_orm.png"), new Rgba32(255, 210, 0, 255));

            var houseGlb = Path.Combine(root, "house.glb");
            var rockGlb = Path.Combine(root, "rock.glb");
            TestModels.WriteMinimalGlb(houseGlb, new Rgba32(180, 120, 80, 255));
            TestModels.WriteMinimalGlb(rockGlb, new Rgba32(110, 110, 115, 255));
            var houseMesh = Path.GetRelativePath(levelDir, SceneCooker.CookModel(houseGlb, assetsDir)).Replace('\\', '/');
            var rockMesh = Path.GetRelativePath(levelDir, SceneCooker.CookModel(rockGlb, assetsDir)).Replace('\\', '/');

            var level = new Level
            {
                Name = "Phase2Showcase",
                Generator = LevelGenerator.Forest,
                Seed = 1337,
                HeightRange = new LevelHeightRange(-100f, 500f),
                FolderPath = levelDir
            };
            var cobble = level.Materials.AddVariant(level.Materials[SurfaceMaterialTable.BuiltInStone]!, "Cobblestone") with
            {
                Variant = SurfaceMaterialVariant.Textured,
                High = Vector3.One,
                AlbedoTexture = "Assets/cobble_albedo.png",
                NormalTexture = "Assets/cobble_normal.png",
                OrmTexture = "Assets/cobble_orm.png",
                TileMeters = 2.0f,
                Grass = 0f,
                Trees = 0f
            };
            level.Materials.Set(cobble);

            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 144), Title = "Phase2Showcase", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly]);
            using var renderer = LandscapeRenderer.Create(device);
            renderer.Logger = logger;
            using var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, level, new LevelRuntimeOptions { EnableGrass = true });

            var basePos = level.Spawn.Position;
            var h0 = runtime.World.HeightAt(basePos.X, basePos.Y);

            // 1. Sculpt road with Ramp + Spline
            TerrainBrush.ApplyRamp(runtime.World, level,
                new Vector3(basePos.X - 15f, h0, basePos.Y),
                new Vector3(basePos.X + 15f, h0 + 6f, basePos.Y - 12f), halfWidth: 4f);
            var road = new LevelSpline
            {
                Name = "Approach",
                Width = 4f,
                BlendWidth = 2f,
                MaterialId = cobble.Id,
                Points =
                [
                    new(new Vector3(basePos.X - 15f, h0, basePos.Y)),
                    new(new Vector3(basePos.X, h0 + 3f, basePos.Y - 6f)),
                    new(new Vector3(basePos.X + 15f, h0 + 6f, basePos.Y - 12f))
                ]
            };
            level.Splines.Add(road);
            SplineLayers.Stamp(runtime.World, level, road);

            // 2. Paint textured cobblestone courtyard
            var brush = new TerrainBrush();
            brush.BeginStroke("Courtyard", h0);
            brush.ApplyPaint(level, basePos + new Vector2(0f, -10f), 7f, 1f, cobble.Id, 0.05f);
            brush.EndStroke(level);

            // 3. Place a house with ClearVegetationPadding = 2.0 m and verify zero grass/trees inside footprint
            var houseXZ = basePos + new Vector2(10f, -14f);
            var house = new LevelObject
            {
                Name = "House",
                Mesh = houseMesh,
                Position = new Vector3(houseXZ.X, runtime.World.HeightAt(houseXZ.X, houseXZ.Y), houseXZ.Y),
                Scale = new Vector3(5f),
                ClearVegetationPadding = 2.0f
            };
            runtime.AddObject(house);
            Assert.True(level.IsVegetationExcluded(houseXZ.X + 1f, houseXZ.Y + 1f));
            Assert.Equal(0f, runtime.World.GrassDensityAt(houseXZ.X + 1f, houseXZ.Y + 1f, VistaFeatures.All));
            var trunks = new List<TreeTrunkInfo>();
            runtime.QueryTreesInRadius(houseXZ + new Vector2(1f, 1f), 1.5f, trunks);
            Assert.Empty(trunks);

            // 4. Scatter rocks with PropScatterBrush (Poisson spacing + single-step undo)
            var scatter = new PropScatterBrush();
            var settings = new ScatterBrushSettings
            {
                Entries = [new ScatterPaletteEntry { Mesh = rockMesh, MinScale = 0.8f, MaxScale = 1.4f }],
                MinSpacing = 3.0f,
                Density = 2.0f,
                MaxSlopeDeg = 60f
            };
            scatter.BeginStroke(erase: false, seed: 42);
            for (var s = 0; s < 5; s++)
                scatter.Apply(runtime, basePos + new Vector2(-10f, -10f), 12f, 0.05f, settings);
            var scatterCmd = scatter.EndStroke(runtime);
            Assert.NotNull(scatterCmd);
            var rockObjects = level.Objects.Where(o => o.Mesh == rockMesh).ToList();
            Assert.True(rockObjects.Count >= 3, $"Expected >= 3 scattered rocks, got {rockObjects.Count}");
            for (var i = 0; i < rockObjects.Count; i++)
            for (var j = i + 1; j < rockObjects.Count; j++)
                Assert.True((rockObjects[i].Position - rockObjects[j].Position).Xz.Length >= 2.99f);

            // Undo scatter removes all scattered rocks in one step; redo brings them back!
            var undo = new UndoStack();
            undo.Push(scatterCmd!);
            Assert.True(undo.Undo());
            Assert.DoesNotContain(level.Objects, o => o.Mesh == rockMesh);
            Assert.True(undo.Redo());
            Assert.Equal(rockObjects.Count, level.Objects.Count(o => o.Mesh == rockMesh));

            // 5. Render frames with dual-ring brush cursor, ramp corridor preview, contour lines, and textured terrain!
            if (runtime.World.GpuTerrain is { } gpuTerrain)
            {
                gpuTerrain.BrushParams = new Vector4(basePos.X, basePos.Y - 10f, 8f, 4f);
                gpuTerrain.BrushParams2 = new Vector4(3f, 5f, 0f, 0f);
                gpuTerrain.RampLine = new Vector4(basePos.X - 15f, basePos.Y, basePos.X + 15f, basePos.Y - 12f);
            }
            var camera = new PerspectiveCamera(new Vector3(basePos.X, h0 + 14f, basePos.Y + 12f), new Vector2i(256, 144));
            camera.LookAt(new Vector3(basePos.X, h0 + 2f, basePos.Y - 10f));
            camera.UpdateMatrix();

            for (var f = 0; f < 6; f++)
            {
                runtime.PrepareFrame(camera.Position);
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, runtime.Scene, camera, 256, 144, 0.016f);
                device.EndFrame();
            }
            Assert.True(runtime.TextureCount >= 3, $"Expected cobblestone textures registered bindless, got {runtime.TextureCount}.");
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previous;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        AssertNoValidationIssues(sink);
    }

    private static ProbeResult[] ReadbackResults(IGraphicsDevice dev, ReadbackBuffer readback, int count)
    {
        var bytes = new byte[count * Marshal.SizeOf<ProbeResult>()];
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (readback.TryRead(bytes, out _))
                return MemoryMarshal.Cast<byte, ProbeResult>(bytes).ToArray();
            _ = dev.BeginFrame();
            dev.EndFrame();
        }
        Assert.Fail("Timed out waiting for GPU readback.");
        return [];
    }

    private static void WriteTexturePng(string path, Rgba32 fill)
    {
        using var img = new Image<Rgba32>(16, 16, fill);
        img.SaveAsPng(path);
    }

    private static void AssertNoValidationIssues(CaptureSink sink)
    {
        var problems = sink.Events
            .Where(e => e.Level >= LogEventLevel.Warning
                        || e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase)
                        || e.RenderMessage().Contains("Validation Warning", StringComparison.OrdinalIgnoreCase))
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected warnings or Vulkan validation errors:\n" + string.Join('\n', problems));
    }
}
