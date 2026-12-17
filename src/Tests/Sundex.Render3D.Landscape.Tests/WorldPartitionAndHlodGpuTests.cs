using System.Collections.Concurrent;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Cook;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public class WorldPartitionAndHlodGpuTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static void AssertNoValidationErrors(CaptureSink sink)
    {
        var problems = sink.Events
            .Where(e => e.Level >= LogEventLevel.Warning ||
                        (e.MessageTemplate.Text.Contains("[VK", StringComparison.Ordinal) &&
                         e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase)))
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected Vulkan sync/validation logs:\n" + string.Join('\n', problems));
    }

    private static CookedMesh CreateTaggedBoxMesh(float sx, float sy, float sz, Vector4 color)
    {
        var mesh = ProceduralSceneBuilder.CreateBoxMesh(sx, sy, sz);
        mesh.Materials =
        [
            new CookedMaterial
            {
                Name = "Mat",
                BaseColorFactor = color,
                RoughnessFactor = 0.8f,
                MetallicFactor = 0f
            }
        ];
        mesh.Submeshes =
        [
            new SubmeshDescriptor
            {
                IndexOffset = 0,
                IndexCount = (uint)mesh.Indices.Length,
                MaterialIndex = 0,
                BoundsMin = mesh.BoundsMin,
                BoundsMax = mesh.BoundsMax
            }
        ];
        mesh.Lods = [new LodDescriptor { SubmeshOffset = 0, SubmeshCount = 1, ScreenError = 0f }];
        mesh.BuildMeshlets();
        return mesh;
    }

    [Fact]
    public void MeshPool_FreeListReclaimsAndReusesSlabsWithoutLeaks()
    {
        using var pool = new MeshPool();
        var box = CreateTaggedBoxMesh(2f, 2f, 2f, new Vector4(0.8f, 0.5f, 0.3f, 1f));
        var boxVerts = (uint)box.VertexCount;

        var batchA = new List<MeshHandle>(32);
        for (var i = 0; i < 32; i++)
            batchA.Add(pool.Add(box));

        Assert.Equal(32, pool.LiveMeshCount);
        Assert.Equal(32u * boxVerts, pool.HighWaterVertices);
        Assert.Equal(32u * boxVerts, pool.LiveVertices);

        // Free all 32 meshes and flush retired allocations -> all vertex ranges return to free list.
        foreach (var h in batchA)
            Assert.True(pool.Free(h));
        pool.FlushRetiredImmediate();

        Assert.Equal(0, pool.LiveMeshCount);
        Assert.Equal(0u, pool.LiveVertices);
        Assert.Equal(32u * boxVerts, pool.FreeVertices);

        // Allocate 32 fresh meshes -> must reuse the freed slabs without growing HighWaterVertices!
        var batchB = new List<MeshHandle>(32);
        for (var i = 0; i < 32; i++)
            batchB.Add(pool.Add(box));

        Assert.Equal(32, pool.LiveMeshCount);
        Assert.Equal(32u * boxVerts, pool.HighWaterVertices);
        Assert.Equal(32u * boxVerts, pool.LiveVertices);
        Assert.Equal(0u, pool.FreeVertices);

        foreach (var h in batchB)
            Assert.True(pool.Free(h, immediate: true));

        Assert.Equal(0, pool.LiveMeshCount);
        Assert.Equal(0, pool.LiveAllocationCount);
        Assert.Equal(0u, pool.LiveVertices);
    }

    [Fact]
    public void HlodBaker_MergesStaticObjectsPerCellAndBakesBc7Atlas()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"sundex-hlod-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tmpDir, "Assets"));
            var house = CreateTaggedBoxMesh(6f, 5f, 6f, new Vector4(0.75f, 0.55f, 0.42f, 1f));
            var barn = CreateTaggedBoxMesh(10f, 6f, 8f, new Vector4(0.65f, 0.22f, 0.18f, 1f));
            house.Save(Path.Combine(tmpDir, "Assets", "house.snx.mesh"));
            barn.Save(Path.Combine(tmpDir, "Assets", "barn.snx.mesh"));

            var level = new Level
            {
                Name = "HlodTest",
                Generator = LevelGenerator.Flat,
                WorldPartition = new WorldPartitionConfig { CellSize = 128f, LoadRadius = 256f, HlodRadius = 1000f }
            };

            // Place 4 static buildings across 2 cells + 1 AlwaysLoaded landmark
            level.Objects.Add(new LevelObject { Name = "H1", Mesh = "Assets/house.snx.mesh", Position = new Vector3(40f, 0f, 40f), Static = true });
            level.Objects.Add(new LevelObject { Name = "B1", Mesh = "Assets/barn.snx.mesh", Position = new Vector3(80f, 0f, 70f), Static = true });
            level.Objects.Add(new LevelObject { Name = "H2", Mesh = "Assets/house.snx.mesh", Position = new Vector3(170f, 0f, 50f), Static = true });
            level.Objects.Add(new LevelObject { Name = "B2", Mesh = "Assets/barn.snx.mesh", Position = new Vector3(200f, 0f, 90f), Static = true });
            level.Objects.Add(new LevelObject { Name = "Tower", Mesh = "Assets/house.snx.mesh", Position = new Vector3(64f, 0f, 64f), Static = true, AlwaysLoaded = true });

            var partitioned = LevelCellFile.PartitionLevel(level, tmpDir);
            Assert.Equal(2, partitioned.Count);
            Assert.Single(level.Objects); // AlwaysLoaded landmark stays inline in level.snx.json
            LevelFile.Save(level, tmpDir);

            var summary = HlodBaker.BakeLevel(tmpDir, new HlodBakeOptions
            {
                CellSize = 128f,
                MaxTrianglesPerCell = 2500,
                AtlasSize = 128,
                CompressAtlasBc7 = true
            });

            Assert.Equal(2, summary.CellsBaked);
            Assert.Equal(2, summary.AtlasFilesWritten);
            Assert.True(summary.TotalHlodTriangles > 0 && summary.TotalHlodTriangles <= 5000);

            var reloadedCell = LevelCellFile.Load(Path.Combine(tmpDir, LevelCellFile.CellRelativePath(new Vector2i(0, 0))));
            Assert.Equal("Assets/HLOD/cell_0_0.snx.mesh", reloadedCell.HlodMesh);

            var atlasPath = Path.Combine(tmpDir, "Assets", "HLOD", "cell_0_0.ktx2");
            Assert.True(File.Exists(atlasPath));
            var ktx = Ktx2Image.Load(atlasPath);
            Assert.Equal(TextureFormat.Bc7Srgb, ktx.Format);
            Assert.Equal(128, ktx.Width);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void WorldPartition_2x2Km_256Cells_AsyncFlythrough_SteadyVramZeroLeaks_SyncValidationClean()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

        var tmpDir = Path.Combine(Path.GetTempPath(), $"sundex-wp-2km-{Guid.NewGuid():N}");
        var prevVal = SundexEnvironment.VulkanValidation;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        try
        {
            Directory.CreateDirectory(Path.Combine(tmpDir, "Assets"));
            Directory.CreateDirectory(Path.Combine(tmpDir, "Assets", "HLOD"));

            // Create 4 shared village meshes + 1 compact template HLOD mesh + 16x16=256 cells covering 2048x2048 m (2x2 km).
            var sharedMeshes = new string[4];
            Vector4[] palette =
            [
                new(0.75f, 0.55f, 0.40f, 1f),
                new(0.55f, 0.65f, 0.45f, 1f),
                new(0.65f, 0.35f, 0.30f, 1f),
                new(0.50f, 0.52f, 0.58f, 1f)
            ];
            for (var m = 0; m < 4; m++)
            {
                sharedMeshes[m] = $"Assets/prop_{m}.snx.mesh";
                CreateTaggedBoxMesh(4f + m, 4f + m * 0.5f, 4f + m, palette[m])
                    .Save(Path.Combine(tmpDir, sharedMeshes[m]));
            }

            // Build an atlas + HLOD mesh per cell along the 2 km flythrough so HLOD proxy alloc/free is heavily stressed!
            var hlodTemplate = CreateTaggedBoxMesh(18f, 6f, 18f, new Vector4(0.68f, 0.62f, 0.52f, 1f));
            var hlodAtlasBytes = new byte[16 * 16 * 4];
            for (var i = 0; i < hlodAtlasBytes.Length; i += 4)
            {
                hlodAtlasBytes[i] = 175; hlodAtlasBytes[i + 1] = 158; hlodAtlasBytes[i + 2] = 132; hlodAtlasBytes[i + 3] = 255;
            }
            var hlodAtlasKtx = TextureCooker.CookRgba8(hlodAtlasBytes, 16, 16, srgb: true, compression: TextureCompression.Auto);
            hlodAtlasKtx.Save(Path.Combine(tmpDir, "Assets", "HLOD", "shared_atlas.ktx2"));

            var level = new Level
            {
                Name = "OpenWorld2Km",
                Generator = LevelGenerator.Flat,
                Outside = LevelOutside.Base,
                WorldPartition = new WorldPartitionConfig
                {
                    CellSize = 128f,
                    LoadRadius = 220f,
                    HlodRadius = 560f,
                    CrossFadeWidth = 20f
                },
                Spawn = new LevelSpawn(new Vector2(128f, 128f))
            };

            // Add edited terrain chunks along the 2 km corridor (64 chunks = 2048 m).
            var editedChunks = new List<LevelChunk>(64);
            for (var i = 0; i < 64; i++)
            {
                var heights = new float[LevelChunk.SampleCount];
                Array.Fill(heights, (i % 5) * 0.4f);
                editedChunks.Add(new LevelChunk(new Vector2i(i, i), heights, new uint[LevelChunk.SampleCount], 1));
            }
            level.LoadChunks(editedChunks);

            // AlwaysLoaded landmark stays inline in level.snx.json
            level.Objects.Add(new LevelObject
            {
                Name = "CentralSpire",
                Mesh = sharedMeshes[0],
                Position = new Vector3(1024f, 0f, 1024f),
                Scale = new Vector3(2f, 6f, 2f),
                AlwaysLoaded = true
            });

            // Save level manifest + v2 chunks.snx.bin, then write all 256 partitioned cells (16x16 grid = 2048x2048 m).
            LevelFile.Save(level, tmpDir);
            for (var cz = 0; cz < 16; cz++)
            for (var cx = 0; cx < 16; cx++)
            {
                var cell = new LevelCell { Coord = new Vector2i(cx, cz) };
                var baseX = cx * 128f;
                var baseZ = cz * 128f;
                cell.Objects.Add(new LevelObject
                {
                    Name = $"House_{cx}_{cz}_A",
                    Mesh = sharedMeshes[(cx + cz) & 3],
                    Position = new Vector3(baseX + 44f, 0f, baseZ + 44f),
                    Static = true
                });
                cell.Objects.Add(new LevelObject
                {
                    Name = $"House_{cx}_{cz}_B",
                    Mesh = sharedMeshes[(cx * 3 + cz) & 3],
                    Position = new Vector3(baseX + 84f, 0f, baseZ + 84f),
                    Static = true
                });

                // Give diagonal corridor cells unique HLOD proxy files so MeshPool.Free is exercised on every swap!
                var hlodRel = $"Assets/HLOD/cell_{cx}_{cz}.snx.mesh";
                if (Math.Abs(cx - cz) <= 3)
                {
                    hlodTemplate.Materials =
                    [
                        new CookedMaterial
                        {
                            Name = $"hlod_{cx}_{cz}",
                            BaseColorFactor = Vector4.One,
                            RoughnessFactor = 0.85f,
                            BaseColorTexture = "shared_atlas.ktx2",
                            AlphaMode = CookedAlphaMode.Mask,
                            AlphaCutoff = 0.5f
                        }
                    ];
                    hlodTemplate.Save(Path.Combine(tmpDir, hlodRel));
                    cell.HlodMesh = hlodRel;
                }
                LevelCellFile.Save(cell, tmpDir);
            }

            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "WorldPartition2Km", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly]);
            using var renderer = LandscapeRenderer.Create(device);
            renderer.UseJitter = false;
            renderer.Samples = 1;
            renderer.Logger = logger;
            using var runtime = LevelRuntime.Open(device, assets.ShaderPool, renderer, tmpDir, new LevelRuntimeOptions
            {
                EnableGrass = false,
                EnablePhysics = false,
                EnableAudio = false,
                StreamChunksRadius = 220f
            });

            Assert.NotNull(runtime.WorldPartition);
            var streamer = runtime.WorldPartition!;
            Assert.Equal(256, streamer.GetStats().DiscoveredCells);

            var camera = new PerspectiveCamera(new Vector3(128f, 45f, 128f), new Vector2i(256, 256))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(60f),
                NearPlane = 0.25f
            };

            var sawHlod = false;
            var sawDetailed = false;
            uint midFlightHighWater = 0;
            uint endFlightHighWater = 0;

            // Fly 2 km across the diagonal from (128, 128) to (1920, 1920), rendering every frame with sync validation!
            const int totalFrames = 96;
            for (var frame = 0; frame < totalFrames; frame++)
            {
                var t = frame / (float)(totalFrames - 1);
                var pos = Vector3.Lerp(new Vector3(128f, 45f, 128f), new Vector3(1920f, 45f, 1920f), t);
                camera.Position = pos;
                camera.LookAt(pos + new Vector3(120f, -20f, 120f));

                runtime.PrepareFrame(pos);
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, runtime.Scene, camera, 256, 256);
                device.EndFrame();

                var st = streamer.GetStats();
                if (st.ActiveHlodCells > 0) sawHlod = true;
                if (st.ActiveDetailedCells > 0) sawDetailed = true;
                if (frame == totalFrames / 2) midFlightHighWater = runtime.Scene.MeshPool.HighWaterVertices;
                if (frame == totalFrames - 1) endFlightHighWater = runtime.Scene.MeshPool.HighWaterVertices;

                // Small pause every few frames so background IO thread keeps pace with the simulated 2 km sprint.
                if ((frame & 3) == 0) Thread.Sleep(2);
            }

            var flyStats = streamer.GetStats();
            Assert.True(sawDetailed, "Expected detailed cells to stream in during 2 km flythrough.");
            Assert.True(sawHlod, "Expected distant HLOD proxies to stream in during 2 km flythrough.");
            Assert.True(flyStats.TotalCellsStreamedIn >= 12, $"Expected >=12 cells streamed in, got {flyStats.TotalCellsStreamedIn}.");
            Assert.True(flyStats.TotalCellsStreamedOut >= 6, $"Expected >=6 cells streamed out behind camera, got {flyStats.TotalCellsStreamedOut}.");
            Assert.True(flyStats.TotalChunksStreamedIn >= 4, $"Expected async terrain chunks streamed in, got {flyStats.TotalChunksStreamedIn}.");

            // Steady VRAM check: second half of flythrough should reuse freed slabs rather than growing unboundedly!
            Assert.True(midFlightHighWater > 0 && endFlightHighWater <= midFlightHighWater * 2u + 512u,
                $"Expected steady MeshPool high-water across 2 km flythrough: mid={midFlightHighWater}, end={endFlightHighWater}.");

            // Fly far outside the 2x2 km world and verify every streamed cell, HLOD, mesh, and texture unloads with ZERO leaks!
            var farPos = new Vector3(5000f, 60f, 5000f);
            camera.Position = farPos;
            camera.LookAt(farPos + Vector3.UnitZ * 50f);
            for (var f = 0; f < 10; f++)
            {
                runtime.PrepareFrame(farPos);
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, runtime.Scene, camera, 256, 256);
                device.EndFrame();
                Thread.Sleep(2);
            }

            var finalStats = streamer.GetStats();
            Assert.Equal(0, finalStats.ActiveDetailedCells);
            Assert.Equal(0, finalStats.ActiveHlodCells);
            Assert.Equal(0, finalStats.LoadedUniqueMeshes);
            Assert.Equal(0, finalStats.LoadedUniqueTextures);
            AssertNoValidationErrors(sink);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
