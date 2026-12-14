using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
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
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Reactive;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class EditorPhase4GpuTests(ITestOutputHelper output)
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    [Fact]
    public void EndToEnd_Author_Validate_ExportThinAndStandaloneSnxLvl_LoadInLevelRuntime_MatchesIdentically()
    {
        if (!HasDisplay()) return;

        var root = Path.Combine(Path.GetTempPath(), "sundex-phase4-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var previous = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        var sink = new CaptureSink();

        try
        {
            // 1. Build a shared .snx.lib library with a 3D box house model + cobblestone texture + house prefab.
            var rawLibDir = Path.Combine(root, "RawMedieval");
            Directory.CreateDirectory(rawLibDir);
            TestModels.WriteBoxGlb(Path.Combine(rawLibDir, "house.glb"));
            WriteTestPng(Path.Combine(rawLibDir, "cobble.png"), 32, 32);

            var (housePrefab, _) = LevelPrefab.CreateFromSelection("HousePrefab",
                [new LevelObject
                {
                    Name = "House",
                    Mesh = "$medieval/house.snx.mesh",
                    Position = Vector3.Zero,
                    Scale = new Vector3(4f, 4f, 4f),
                    Collider = ColliderMode.Convex,
                    ClearVegetationPadding = 1.5f
                }],
                [new LevelLight
                {
                    Name = "PorchLantern",
                    Type = LevelLightType.Point,
                    Position = new Vector3(0f, 3.5f, 3f),
                    Intensity = 18f,
                    Radius = 16f,
                    NightOnly = true
                }],
                [new LevelVolume
                {
                    Name = "HouseAudio",
                    Kind = LevelVolumeKind.Audio,
                    Shape = LevelVolumeShape.Box,
                    Position = new Vector3(0f, 2f, 0f),
                    Extents = new Vector3(3f, 2.5f, 3f),
                    Properties = new Dictionary<string, JsonElement>
                    {
                        ["reverbPreset"] = JsonSerializer.SerializeToElement("wood_room")
                    }
                }]);
            LevelPrefab.Save(housePrefab, Path.Combine(rawLibDir, "house.snx.prefab"));

            var sharedDir = Path.Combine(root, "SharedAssets");
            Directory.CreateDirectory(sharedDir);
            var libPath = Path.Combine(sharedDir, "medieval.snx.lib");
            LibraryPacker.PackLibrary(rawLibDir, libPath);

            // 2. Author a complete level: sculpted hills, custom heightRange, textured road spline,
            //    house prefab from .snx.lib with Box3D collider, night lights, audio zone, custom spawn, and preview.png.
            var authorDir = Path.Combine(root, "AuthorLevel");
            Directory.CreateDirectory(Path.Combine(authorDir, LevelFile.AssetsDirName));
            File.WriteAllBytes(Path.Combine(authorDir, LevelFile.AssetsDirName, "orphan.snx.mesh"), [0, 1, 2, 3]);

            var level = new Level
            {
                Name = "OutpostPhase4",
                Author = "SundexTest",
                Generator = LevelGenerator.Flat,
                Bounds = new LevelBounds(new Vector2i(-2, -2), new Vector2i(2, 2)),
                Outside = LevelOutside.Void,
                HeightRange = new LevelHeightRange(-120f, 420f),
                Environment = new LevelEnvironment(
                    Season: Seasons.Autumn,
                    Time: 0.5f, // midnight -> nightOnly porch lantern active
                    Year: 2027,
                    Weather: WeatherMode.Clear,
                    WindDirectionDeg: 60f,
                    WindStrength: 1.4f,
                    HazeDensity: 0.0006f,
                    HazeHeightFalloff: 0.02f,
                    CloudCoverage: 0.4f,
                    Tonemapper: Tonemapper.AgX)
            };
            level.Imports.Add(new LevelImport("../SharedAssets/medieval.snx.lib", "medieval"));
            level.Spawns.Clear();
            level.Spawns.Add(new LevelSpawn(new Vector2(-12f, 12f), -45f, 0f)
            {
                Id = "spawn_outpost",
                Name = "Outpost Gate",
                Tags = ["player"]
            });

            // Textured cobblestone material referencing BC7 texture inside medieval.snx.lib.
            var cobble = level.Materials.AddVariant(level.Materials[SurfaceMaterialTable.BuiltInStone]!, "Cobblestone") with
            {
                Variant = SurfaceMaterialVariant.Textured,
                AlbedoTexture = "$medieval/cobble.ktx2",
                TileMeters = 2.5f,
                Grass = 0f,
                Trees = 0f
            };
            level.Materials.Set(cobble);

            // Sculpt a hill at (18, -10) over 10 frames.
            var brush = new TerrainBrush();
            var authorWorld = new World(level, VistaFeatures.None);
            brush.BeginStroke("Hill", 0f);
            for (var s = 0; s < 10; s++)
                brush.ApplySculpt(authorWorld, level, new Vector2(18f, -10f), 10f, 1.0f, SculptMode.Raise, 0.05f);
            brush.EndStroke(level);
            var expectedHillHeight = authorWorld.HeightAt(18f, -10f);
            Assert.True(expectedHillHeight > 2.0f);

            // Stamp a textured cobblestone road spline.
            var road = new LevelSpline
            {
                Name = "ApproachRoad",
                Kind = SplineKind.Road,
                Width = 3.5f,
                BlendWidth = 1.5f,
                MaterialId = cobble.Id,
                Points =
                [
                    new LevelSplinePoint(new Vector3(-12f, 0f, 12f), Vector3.Zero, new Vector3(4f, 0f, -4f)),
                    new LevelSplinePoint(new Vector3(0f, 0f, 4f), new Vector3(-4f, 0f, 4f), Vector3.Zero)
                ]
            };
            level.Splines.Add(road);
            SplineTool.StampToTerrain(authorWorld, level, road);

            // Instantiate house prefab from shared .snx.lib at (0, 0, -4).
            using (var tmpRes = new LevelAssetResolver(authorDir, level.Imports))
            using (var ps = tmpRes.OpenRead("$medieval/house.snx.prefab"))
            {
                var p = LevelPrefab.Read(ps, "$medieval/house.snx.prefab");
                var inst = p.Instantiate("$medieval/house.snx.prefab", new Vector3(0f, 0f, -4f));
                level.PrefabInstances.Add(inst.Instance);
                level.Objects.AddRange(inst.Objects);
                level.Lights.AddRange(inst.Lights);
                level.Volumes.AddRange(inst.Volumes);
            }

            LevelFile.Save(level, authorDir);

            // 3. Run Preflight Validator -> 0 errors (and 1 orphan warning).
            var report = LevelValidator.Validate(level, authorDir);
            foreach (var issue in report.Issues)
                output.WriteLine($"[{issue.Severity}] {issue.Category}: {issue.Message}");
            Assert.False(report.HasErrors, $"Expected 0 preflight errors, got {report.ErrorCount}.");
            Assert.Contains(report.OrphanedAssets, a => a.EndsWith("orphan.snx.mesh"));

            // 4. Export both Thin and Standalone .snx.lvl archives with preview.png.
            byte[] previewBytes;
            using (var img = new Image<Rgba32>(64, 36, new Rgba32(40, 120, 200, 255)))
            using (var ms = new MemoryStream())
            {
                img.SaveAsPng(ms);
                previewBytes = ms.ToArray();
            }

            var thinPath = Path.Combine(root, "Exports", "outpost_thin.snx.lvl");
            var thinRes = LevelExporter.Export(level, authorDir, thinPath, new LevelExportOptions
            {
                Mode = LevelExportMode.Thin,
                PackSingleArchive = true,
                PruneOrphanedAssets = true,
                PreviewPngBytes = previewBytes
            });
            Assert.Equal(1, thinRes.PrunedOrphans);

            // Standalone exported to an isolated folder with NO SharedAssets anywhere near it.
            var isolatedDir = Path.Combine(root, "IsolatedShip");
            var standalonePath = Path.Combine(isolatedDir, "outpost_standalone.snx.lvl");
            var standaloneRes = LevelExporter.Export(level, authorDir, standalonePath, new LevelExportOptions
            {
                Mode = LevelExportMode.Standalone,
                PackSingleArchive = true,
                PruneOrphanedAssets = true,
                PreviewPngBytes = previewBytes
            });
            Assert.Equal(1, standaloneRes.PrunedOrphans);

            // Verify metadata & preview.png read directly from both .snx.lvl bundles.
            Assert.Equal("OutpostPhase4", LevelFile.ReadMetadata(thinPath).Name);
            Assert.Equal("OutpostPhase4", LevelFile.ReadMetadata(standalonePath).Name);
            Assert.Equal(previewBytes, LevelFile.ReadPreviewPng(thinPath));
            Assert.Equal(previewBytes, LevelFile.ReadPreviewPng(standalonePath));

            // 5. Load BOTH Thin and Standalone .snx.lvl in LevelRuntime with Physics & Vulkan sync validation.
            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(160, 160), Title = "Phase4E2E", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);
            using var renderer = LandscapeRenderer.Create(device);
            renderer.Logger = logger;

            foreach (var (label, bundlePath, searchPaths) in new (string, string, IReadOnlyList<string>)[]
                     {
                         ("Thin", thinPath, [sharedDir]),
                         ("Standalone", standalonePath, [])
                     })
            {
                using var rt = LevelRuntime.Open(device, assets.ShaderPool, renderer, bundlePath,
                    new LevelRuntimeOptions { EnableGrass = false, EnablePhysics = true, AssetSearchPaths = searchPaths });

                Assert.Equal(level.HeightRange, rt.Level.HeightRange);
                Assert.Equal(expectedHillHeight, rt.World.HeightAt(18f, -10f), 3);
                Assert.Single(rt.Objects);
                Assert.NotNull(rt.Objects[0].Asset);
                Assert.Null(rt.Objects[0].LoadError);
                Assert.Single(rt.Level.Lights);
                Assert.Equal(1, rt.Scene.Lights.Count); // nightOnly lantern active at midnight
                Assert.Equal("spawn_outpost", rt.GetSpawn("player").Id);

                // Audio volume containment check.
                var vols = new List<LevelVolume>();
                rt.QueryVolumesContaining(new Vector3(0f, 1.5f, -4f), vols, LevelVolumeKind.Audio);
                Assert.Single(vols);
                Assert.True(vols[0].TryGetString("reverbPreset", out var preset) && preset == "wood_room");

                // Box3D convex collider loaded from .snx.lib/.snx.lvl blocks a ray aimed at the house.
                Assert.NotNull(rt.Physics);
                Assert.Equal(1, rt.Physics!.ObjectCount);
                rt.Physics.Update(1f / 60f, [new Vector3(0f, 1f, -4f)]);
                var rayHit = rt.Physics.Physics.CastRay(new Vector3d(0, 1.5, 6), new Vector3(0f, 0f, -20f), out var hit);
                Assert.True(rayHit, $"{label}: Expected Box3D raycast to hit house collider from .snx.lvl.");
                Assert.Equal(rt.Objects[0].Id, rt.Physics.FindObject(hit.Shape));

                // Render 2 frames with sync validation clean.
                var cam = new PerspectiveCamera(new Vector3(-12f, 6f, 12f), new Vector2i(160, 160))
                {
                    Front = Vector3.Normalize(new Vector3(12f, -4f, -16f)),
                    Up = Vector3.UnitY
                };
                cam.UpdateMatrix();
                for (var f = 0; f < 2; f++)
                {
                    rt.Update(1f / 60f);
                    rt.PrepareFrame(cam.Position);
                    var cmd = device.BeginFrame();
                    renderer.RenderFrame(cmd, rt.Scene, cam, 160, 160, 1f / 60f);
                    device.EndFrame();
                }
            }

            var validationErrors = sink.Events
                .Where(e => e.Level >= LogEventLevel.Warning && e.RenderMessage().Contains("Vulkan", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.RenderMessage())
                .ToList();
            foreach (var err in validationErrors) output.WriteLine("VALIDATION: " + err);
            Assert.Empty(validationErrors);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previous;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void HotReload_LevelWatcher_UpdatesTerrainAndObjectInPlace_Within500ms_ZeroValidationWarnings()
    {
        if (!HasDisplay()) return;

        var root = Path.Combine(Path.GetTempPath(), "sundex-phase4-hotreload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var previous = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        var sink = new CaptureSink();

        try
        {
            var levelDir = Path.Combine(root, "LiveLevel");
            var assetsDir = Path.Combine(levelDir, LevelFile.AssetsDirName);
            Directory.CreateDirectory(assetsDir);
            var glb = Path.Combine(root, "prop.glb");
            TestModels.WriteMinimalGlb(glb);
            var cookedFull = SceneCooker.CookModel(glb, assetsDir);
            var relMesh = Path.GetRelativePath(levelDir, cookedFull).Replace('\\', '/');

            var objId = Guid.NewGuid();
            var level = new Level
            {
                Name = "HotReloadMap",
                Generator = LevelGenerator.Flat
            };
            level.Objects.Add(new LevelObject
            {
                Id = objId,
                Name = "MovingProp",
                Mesh = relMesh,
                Position = new Vector3(0f, 0f, -6f),
                Collider = ColliderMode.Box
            });
            LevelFile.Save(level, levelDir);

            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(128, 128), Title = "Phase4HotReload", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);
            using var renderer = LandscapeRenderer.Create(device);
            renderer.Logger = logger;

            using var watchingRuntime = LevelRuntime.Open(device, assets.ShaderPool, renderer, levelDir,
                new LevelRuntimeOptions { EnableGrass = false, EnablePhysics = true, EnableHotReload = true });

            var cam = new PerspectiveCamera(new Vector3(0f, 5f, 4f), new Vector2i(128, 128))
            {
                Front = Vector3.Normalize(new Vector3(0f, -0.35f, -1f)),
                Up = Vector3.UnitY
            };
            cam.UpdateMatrix();

            // Render initial state.
            watchingRuntime.PrepareFrame(cam.Position);
            var cmd0 = device.BeginFrame();
            renderer.RenderFrame(cmd0, watchingRuntime.Scene, cam, 128, 128, 1f / 60f);
            device.EndFrame();

            Assert.Equal(0f, watchingRuntime.World.HeightAt(4f, -4f), 2);
            Assert.Equal(new Vector3(0f, 0f, -6f), watchingRuntime.FindObject(objId)!.Data.Position);

            // Simulate Sundex.Editor modifying terrain + moving the object + pressing Ctrl+S.
            var editorCopy = LevelFile.Load(levelDir);
            var h = new float[LevelChunk.SampleCount];
            Array.Fill(h, 3.5f);
            editorCopy.TrySetChunk(new Vector2i(0, -1), new LevelChunk(new Vector2i(0, -1), h, new uint[LevelChunk.SampleCount], 1));
            editorCopy.Objects[0] = editorCopy.Objects[0] with { Position = new Vector3(4f, 3.5f, -8f) };

            var sw = Stopwatch.StartNew();
            LevelFile.Save(editorCopy, levelDir);

            // Poll watchingRuntime.Update until hot reload completes (must be < 500 ms).
            while (watchingRuntime.HotReloadCount == 0 && sw.ElapsedMilliseconds < 500)
            {
                Thread.Sleep(15);
                watchingRuntime.Update(1f / 60f);
            }
            sw.Stop();
            output.WriteLine($"Hot-reload applied in {sw.ElapsedMilliseconds} ms (count={watchingRuntime.HotReloadCount})");

            Assert.True(watchingRuntime.HotReloadCount >= 1, $"Expected live hot-reload within 500 ms (elapsed {sw.ElapsedMilliseconds} ms).");
            Assert.True(sw.ElapsedMilliseconds < 500, $"Hot-reload took {sw.ElapsedMilliseconds} ms (>= 500 ms).");
            Assert.Equal(3.5f, watchingRuntime.World.HeightAt(4f, -4f), 2);
            Assert.Equal(new Vector3(4f, 3.5f, -8f), watchingRuntime.FindObject(objId)!.Data.Position);

            // Render 2 post-reload frames to verify GPU sync validation stays completely clean.
            for (var f = 0; f < 2; f++)
            {
                watchingRuntime.Update(1f / 60f);
                watchingRuntime.PrepareFrame(cam.Position);
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, watchingRuntime.Scene, cam, 128, 128, 1f / 60f);
                device.EndFrame();
            }

            var validationErrors = sink.Events
                .Where(e => e.Level >= LogEventLevel.Warning && e.RenderMessage().Contains("Vulkan", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.RenderMessage())
                .ToList();
            foreach (var err in validationErrors) output.WriteLine("VALIDATION: " + err);
            Assert.Empty(validationErrors);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previous;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PolishHooks_Lods_CastShadows_And_ChunkStreaming_SyncValidationClean()
    {
        if (!HasDisplay()) return;
        var previous = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        var root = Path.Combine(Path.GetTempPath(), "sundex-polish-gpu-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var sink = new CaptureSink();
        try
        {
            var levelDir = Path.Combine(root, "StreamLevel");
            Directory.CreateDirectory(Path.Combine(levelDir, LevelFile.AssetsDirName));

            // 1. Build a multi-LOD cooked mesh (>120 triangles so MeshOptimizer generates LOD0..LOD3).
            var sphereMesh = BuildSubdividedGridMesh(12, 12);
            MeshOptimizer.Optimize(sphereMesh);
            MeshOptimizer.CookCollider(sphereMesh);
            Assert.True(sphereMesh.Lods.Length >= 2, $"Expected >=2 LODs, got {sphereMesh.Lods.Length}.");
            sphereMesh.Save(Path.Combine(levelDir, LevelFile.AssetsDirName, "rock_lod.snx.mesh"));

            // 2. Author a level with chunks spread across 5x5 grid + two objects (one CastShadows=true, one false).
            var level = new Level
            {
                Name = "PolishHooksLevel",
                Generator = LevelGenerator.Flat
            };
            for (var cz = -2; cz <= 2; cz++)
            for (var cx = -2; cx <= 2; cx++)
            {
                var h = new float[LevelChunk.SampleCount];
                Array.Fill(h, 4f + (cx + 2) + (cz + 2) * 0.5f);
                level.TrySetChunk(new Vector2i(cx, cz), new LevelChunk(new Vector2i(cx, cz), h, new uint[LevelChunk.SampleCount], 1));
            }

            var casterId = Guid.NewGuid();
            var noShadowId = Guid.NewGuid();
            level.Objects.Add(new LevelObject
            {
                Id = casterId,
                Name = "Caster",
                Mesh = "Assets/rock_lod.snx.mesh",
                Position = new Vector3(0f, 6f, -6f),
                CastShadows = true
            });
            level.Objects.Add(new LevelObject
            {
                Id = noShadowId,
                Name = "NoShadow",
                Mesh = "Assets/rock_lod.snx.mesh",
                Position = new Vector3(4f, 6f, -6f),
                CastShadows = false
            });
            LevelFile.Save(level, levelDir);

            // 3. Open with StreamChunksRadius enabled + Vulkan Sync Validation.
            GLFWProvider.CheckForMainThread = false;
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(128, 128), Title = "PolishHooksGpu", StartVisible = false };
            backend.ConfigureWindow(nws);
            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);
            using var renderer = LandscapeRenderer.Create(device);
            renderer.Logger = logger;

            using var rt = LevelRuntime.Open(device, assets.ShaderPool, renderer, levelDir, new LevelRuntimeOptions
            {
                EnableGrass = false,
                StreamChunksRadius = 30f,
                StreamChunksUnloadRadius = 70f
            });

            // Before first PrepareFrame, manifest-only open has 0 loaded chunks, while StreamedChunkTotal sees all 25.
            Assert.Equal(0, rt.Level.ChunkCount);
            Assert.Equal(25, rt.StreamedChunkTotal);
            Assert.Null(rt.FindObject(casterId)!.LoadError);
            Assert.NotNull(rt.FindObject(casterId)!.Asset);

            // LOD chain must be registered into Scene.Lods!
            Assert.True(rt.Scene.Lods.Count >= sphereMesh.Lods.Length - 1,
                $"Expected LOD links in Scene.Lods, got {rt.Scene.Lods.Count}.");

            // Verify CastShadows flag bit in GpuScene.Flags for both objects, and toggling via UpdateObject.
            var casterInst = rt.FindObject(casterId)!.Handles[0].InstanceIndex;
            var noShadowInst = rt.FindObject(noShadowId)!.Handles[0].InstanceIndex;
            Assert.True(GpuScene.UnpackCastShadows(rt.Scene.OpaqueScene.Flags[casterInst]));
            Assert.False(GpuScene.UnpackCastShadows(rt.Scene.OpaqueScene.Flags[noShadowInst]));

            rt.UpdateObject(rt.FindObject(noShadowId)!.Data with { CastShadows = true });
            Assert.True(GpuScene.UnpackCastShadows(rt.Scene.OpaqueScene.Flags[noShadowInst]));
            rt.UpdateObject(rt.FindObject(noShadowId)!.Data with { CastShadows = false });
            Assert.False(GpuScene.UnpackCastShadows(rt.Scene.OpaqueScene.Flags[noShadowInst]));

            // Render near (LOD0) -> streams chunks around origin; then move far (LOD2/3) -> unloads origin chunks!
            var cam = new PerspectiveCamera(new Vector3(0f, 8f, 4f), new Vector2i(128, 128));
            cam.LookAt(new Vector3(2f, 6f, -6f));
            cam.UpdateMatrix();

            rt.Update(1f / 60f);
            rt.PrepareFrame(cam.Position);
            Assert.InRange(rt.Level.ChunkCount, 1, 9);
            Assert.NotNull(rt.Level.TryGetChunk(new Vector2i(0, 0)));
            Assert.Null(rt.Level.TryGetChunk(new Vector2i(2, 2)));

            var cmd0 = device.BeginFrame();
            renderer.RenderFrame(cmd0, rt.Scene, cam, 128, 128, 1f / 60f);
            device.EndFrame();

            // Move camera far away: exercises coarse LOD selection in cull.slang AND chunk unload/load streaming.
            cam.Position = new Vector3(400f, 60f, 400f);
            cam.LookAt(new Vector3(0f, 6f, -6f));
            cam.UpdateMatrix();
            rt.Update(1f / 60f);
            rt.PrepareFrame(cam.Position);
            Assert.Equal(0, rt.Level.ChunkCount);

            var cmd1 = device.BeginFrame();
            renderer.RenderFrame(cmd1, rt.Scene, cam, 128, 128, 1f / 60f);
            device.EndFrame();

            var validationErrors = sink.Events
                .Where(e => e.Level >= LogEventLevel.Warning && e.RenderMessage().Contains("Vulkan", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.RenderMessage())
                .ToList();
            foreach (var err in validationErrors) output.WriteLine("VALIDATION: " + err);
            Assert.Empty(validationErrors);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = previous;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static CookedMesh BuildSubdividedGridMesh(int segX, int segZ)
    {
        var vertsX = segX + 1;
        var vertsZ = segZ + 1;
        var positions = new Vector3[vertsX * vertsZ];
        var normals = new CookedOctahedral16x2[positions.Length];
        var tangents = new CookedOctahedral16x2[positions.Length];
        var tangentSigns = new sbyte[positions.Length];
        var uvs = new CookedHalf2[positions.Length];
        for (var z = 0; z < vertsZ; z++)
        for (var x = 0; x < vertsX; x++)
        {
            var i = z * vertsX + x;
            var fx = (x / (float)segX - 0.5f) * 2f;
            var fz = (z / (float)segZ - 0.5f) * 2f;
            var fy = MathF.Sqrt(MathF.Max(0f, 1f - 0.25f * (fx * fx + fz * fz)));
            positions[i] = new Vector3(fx, fy, fz);
            normals[i] = CookedMesh.EncodeOctahedral(Vector3.UnitY);
            tangents[i] = CookedMesh.EncodeOctahedral(Vector3.UnitX);
            tangentSigns[i] = 1;
            uvs[i] = new CookedHalf2 { U = (Half)(x / (float)segX), V = (Half)(z / (float)segZ) };
        }

        var indices = new uint[segX * segZ * 6];
        var k = 0;
        for (var z = 0; z < segZ; z++)
        for (var x = 0; x < segX; x++)
        {
            var v00 = (uint)(z * vertsX + x);
            var v10 = v00 + 1;
            var v01 = v00 + (uint)vertsX;
            var v11 = v01 + 1;
            indices[k++] = v00; indices[k++] = v01; indices[k++] = v10;
            indices[k++] = v10; indices[k++] = v01; indices[k++] = v11;
        }

        return new CookedMesh
        {
            PositionMode = MeshPositionMode.Float3,
            FloatPositions = positions,
            Normals = normals,
            Tangents = tangents,
            TangentSigns = tangentSigns,
            UVs = uvs,
            Indices = indices,
            BoundsMin = new Vector3(-1f, 0f, -1f),
            BoundsMax = new Vector3(1f, 1f, 1f),
            BoundsCenter = new Vector3(0f, 0.5f, 0f),
            BoundsRadius = 1.5f,
            Materials = [new CookedMaterial { Name = "Rock", BaseColorFactor = new Vector4(0.6f, 0.55f, 0.5f, 1f), RoughnessFactor = 0.8f }],
            Submeshes =
            [
                new SubmeshDescriptor
                {
                    IndexOffset = 0,
                    IndexCount = (uint)indices.Length,
                    MaterialIndex = 0,
                    BoundsMin = new Vector3(-1f, 0f, -1f),
                    BoundsMax = new Vector3(1f, 1f, 1f)
                }
            ]
        };
    }

    private static void WriteTestPng(string path, int width, int height)
    {
        using var img = new Image<Rgba32>(width, height);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            img[x, y] = new Rgba32((byte)(120 + (x & 31) * 3), (byte)(110 + (y & 31) * 3), 100, 255);
        img.SaveAsPng(path);
    }
}
