using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class LevelGpuParityTests(ITestOutputHelper output)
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

    private static (NativeWindow Window, IGraphicsDevice Device, CaptureSink Sink, ILogger Logger) CreateVulkanDevice(string title)
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var sink = new CaptureSink();
        var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        var nws = new NativeWindowSettings
        {
            ClientSize = new Vector2i(64, 64),
            Title = title,
            StartVisible = false
        };
        backend.ConfigureWindow(nws);
        var window = new NativeWindow(nws);
        var device = backend.CreateDevice(window, logger);
        return (window, device, sink, logger);
    }

    private static byte[] ReadbackBlocking(IGraphicsDevice dev, ReadbackBuffer readback, int byteCount)
    {
        var bytes = new byte[byteCount];
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (readback.TryRead(bytes, out _))
                return bytes;
            _ = dev.BeginFrame();
            dev.EndFrame();
        }
        Assert.Fail("Timed out waiting for GPU readback buffer.");
        return bytes;
    }

    private static void AssertNoValidationWarningsOrErrors(CaptureSink sink)
    {
        var problems = sink.Events
            .Where(e =>
            {
                if (e.Level >= LogEventLevel.Warning) return true;
                var msg = e.RenderMessage();
                return msg.Contains("Validation Error", StringComparison.OrdinalIgnoreCase)
                       || msg.Contains("Validation Warning", StringComparison.OrdinalIgnoreCase);
            })
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected Vulkan validation warnings/errors:\n" + string.Join('\n', problems));
    }

    [Fact]
    public void CSharpAndSlang_AgreeOnHeightAndVistaSurface_WithAndWithoutEdits()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");

        var (window, device, sink, logger) = CreateVulkanDevice("LevelParityProbe");
        try
        {
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);
            var shader = assets.ShaderPool.GetOrLoad("Assets/Shaders/level_parity_probe");
            var pipeline = new ComputePipeline(shader);
            var dummyAtlas = new GPUTexture
            {
                Width = 4, Height = 4, Dimension = TextureDimension.Texture2DArray, DepthOrLayers = 1,
                Format = TextureFormat.R32Float, Usage = TextureUsage.Sampled, MipLevels = 1, MipmapMode = MipmapMode.Disabled
            };

            const int count = 256;
            var rng = new Random(4242);
            var points = new Vector2[count];
            for (var i = 0; i < count; i++)
            {
                points[i] = new Vector2(
                    -1136f + (float)rng.NextDouble() * 96f,
                    960f + (float)rng.NextDouble() * 96f);
            }

            var pointsBuf = new GpuBuffer<Vector2>(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
            pointsBuf.SetData(points);
            var byteLen = count * Marshal.SizeOf<ProbeResult>();
            var resultsBuf = new GpuOnlyBuffer(BufferUsage.Storage, byteLen);
            var readback = new ReadbackBuffer(byteLen);
            using var levelGpu = new LevelGpu();

            // Case 1: Unedited Forest level
            var uneditedLevel = new Level { Generator = LevelGenerator.Forest, Seed = 1337 };
            VerifyCase("Unedited Forest", uneditedLevel);

            // Case 2: Edited Forest level with sculpted heights & painted materials (including custom material)
            var editedLevel = new Level { Generator = LevelGenerator.Forest, Seed = 1337 };
            var customMat = editedLevel.Materials.AddVariant(editedLevel.Materials[SurfaceMaterialTable.BuiltInDirt]!, "Test soil") with
            {
                Grass = 0.25f,
                Trees = 0.60f
            };
            editedLevel.Materials.Set(customMat);

            for (var cz = 30; cz <= 32; cz++)
            for (var cx = -36; cx <= -34; cx++)
            {
                var (hd, surf) = LevelChunk.CreateEmptyBuffers();
                for (var lz = 0; lz < 32; lz++)
                for (var lx = 0; lx < 32; lx++)
                {
                    var idx = (lz << 5) | lx;
                    hd[idx] = MathF.Sin((cx * 32 + lx) * 0.13f) * 6.5f + MathF.Cos((cz * 32 + lz) * 0.17f) * 4.2f;
                    var matA = (lx + lz) % 3 == 0 ? customMat.Id
                        : (lx & 4) != 0 ? SurfaceMaterialTable.BuiltInStone : SurfaceMaterialTable.BuiltInForestFloor;
                    var matB = SurfaceMaterialTable.BuiltInGrass;
                    var blendB = (byte)((lx * 7 + lz * 11) & 255);
                    var cover = (byte)(lx < 6 ? 0 : (lx < 14 ? 128 : 255));
                    surf[idx] = LevelChunk.PackSurface(matA, matB, blendB, cover);
                }
                Assert.True(editedLevel.TrySetChunk(new Vector2i(cx, cz), new LevelChunk(new Vector2i(cx, cz), hd, surf, 1)));
            }
            VerifyCase("Edited Forest", editedLevel);

            // Water keeps trees away from the same places, in lakes of any shape and along rivers.
            var wetLevel = new Level { Generator = LevelGenerator.Forest, Seed = 1337 };
            var middle = new World(wetLevel).EvalHeight(-1088f, 1008f);
            wetLevel.WaterBodies.Add(new LevelWaterBody
            {
                Kind = WaterBodyKind.Lake, Center = new Vector2(-1088f, 1008f), Elevation = middle,
                Polygon = [new(-60f, -60f), new(20f, -60f), new(20f, 60f), new(-60f, 60f)]
            });
            var river = new LevelSpline
            {
                Kind = SplineKind.River, Width = 12f,
                Points = [new(new Vector3(-1050f, middle, 950f)), new(new Vector3(-1055f, middle, 1060f))]
            };
            wetLevel.Splines.Add(river);
            wetLevel.WaterBodies.Add(new LevelWaterBody { Kind = WaterBodyKind.River, SplineId = river.Id, Elevation = 0f });
            wetLevel.NotifyWaterBodiesChanged();
            VerifyCase("Forest with water", wetLevel);

            // Measured ground, in its middle and across the margin around it, with a chunk edited on top.
            var realLevel = new Level { Seed = 1337, Ground = RealGroundTests.Mountain(new Vector2(-3600f, 540f)), TreeLine = 1900f, SnowLine = 2300f };
            Assert.InRange(new World(realLevel).EvalHeight(-1088f, 1008f), 900f, 2500f);
            VerifyCase("Real ground", realLevel);
            var (rh, rs) = LevelChunk.CreateEmptyBuffers();
            Array.Fill(rh, -3.5f);
            Assert.True(realLevel.TrySetChunk(new Vector2i(-34, 31), new LevelChunk(new Vector2i(-34, 31), rh, rs, 1)));
            VerifyCase("Real ground, edited", realLevel);
            VerifyCase("Real ground, margin",
                new Level { Seed = 1337, Ground = RealGroundTests.Mountain(new Vector2(-6100f, 540f)), TreeLine = 1900f });

            // Case 3: Fixed Flat base with Void exterior
            var voidLevel = new Level
            {
                Generator = LevelGenerator.Flat,
                Bounds = new LevelBounds(new Vector2i(-35, 30), new Vector2i(-33, 32)),
                Outside = LevelOutside.Void,
                Seed = 1337
            };
            var (vh, vs) = LevelChunk.CreateEmptyBuffers();
            Array.Fill(vh, 12.345f);
            Array.Fill(vs, LevelChunk.PackSurface(SurfaceMaterialTable.BuiltInDirt, 0, 0, 255));
            Assert.True(voidLevel.TrySetChunk(new Vector2i(-35, 30), new LevelChunk(new Vector2i(-35, 30), vh, vs, 1)));
            VerifyCase("Fixed Flat Void", voidLevel);

            pointsBuf.Dispose();
            resultsBuf.Dispose();
            readback.Dispose();
            dummyAtlas.Dispose();
            AssertNoValidationWarningsOrErrors(sink);

            void VerifyCase(string label, Level level)
            {
                var world = new World(level, VistaFeatures.All);
                const VistaFeatures features = VistaFeatures.GeologicalMaterials | VistaFeatures.ForestEdges;

                var cmd = device.BeginFrame();
                levelGpu.Sync(cmd, level, level.Seed);
                cmd.SetComputePipeline(pipeline);
                cmd.SetStorageBuffer(0, pointsBuf, writable: false);
                cmd.SetStorageBuffer(1, resultsBuf, writable: true);
                cmd.SetTexture(16, dummyAtlas, Sampler.LinearClamp);
                levelGpu.Bind(cmd);
                cmd.PushConstants(new ProbePush
                {
                    Count = count,
                    Seed = level.Seed,
                    Features = (uint)features,
                    Mode = 0u
                });
                cmd.Dispatch((count + 63) / 64, 1, 1);
                cmd.CopyToReadback(resultsBuf, 0, readback, byteLen);
                device.EndFrame();

                var gpuBytes = ReadbackBlocking(device, readback, byteLen);
                var gpuResults = MemoryMarshal.Cast<byte, ProbeResult>(gpuBytes);
                float maxHeightErr = 0f, maxSoilErr = 0f, maxRockErr = 0f, maxCovErr = 0f;
                for (var i = 0; i < count; i++)
                {
                    var p = points[i];
                    var cpuH = world.EvalHeight(p.X, p.Y);
                    var cpuVista = world.VistaSurfaceAt(p.X, p.Y, features);
                    maxHeightErr = MathF.Max(maxHeightErr, MathF.Abs(cpuH - gpuResults[i].Height));
                    maxSoilErr = MathF.Max(maxSoilErr, MathF.Abs(cpuVista.X - gpuResults[i].Soil));
                    maxRockErr = MathF.Max(maxRockErr, MathF.Abs(cpuVista.Y - gpuResults[i].Rock));
                    maxCovErr = MathF.Max(maxCovErr, MathF.Abs(cpuVista.W - gpuResults[i].Coverage));
                }

                output.WriteLine($"{label}: maxHeightErr={maxHeightErr:F6}m, maxSoilErr={maxSoilErr:F6}, maxRockErr={maxRockErr:F6}, maxCovErr={maxCovErr:F6}");
                Assert.True(maxHeightErr < 0.001f, $"{label}: height error {maxHeightErr}m >= 1mm");
                Assert.True(maxSoilErr < 1f / 255f, $"{label}: soil error {maxSoilErr} >= 1/255");
                Assert.True(maxRockErr < 1f / 255f, $"{label}: rock error {maxRockErr} >= 1/255");
                Assert.True(maxCovErr < 1f / 255f, $"{label}: coverage error {maxCovErr} >= 1/255");
            }
        }
        finally
        {
            device.Dispose();
            window.Dispose();
        }
    }

    [Fact]
    public void TerrainEdit_ReachesHeightAtlas_InNextRenderedFrame()
    {
        Assert.SkipUnless(HasDisplay(), "No display server available for Vulkan GPU test.");

        var (window, device, sink, logger) = CreateVulkanDevice("HeightAtlasEditTest");
        try
        {
            var level = new Level { Generator = LevelGenerator.Flat, Seed = 1337, Spawn = new LevelSpawn(new Vector2(16f, 16f)) };
            var world = new World(level, VistaFeatures.All);
            var assets = new AssetProvider(logger, [typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, Assembly.GetExecutingAssembly()]);
            var sceneData = world.CreateSceneData(device, assets.ShaderPool, grass: false);
            var terrain = world.GpuTerrain;
            if (terrain is null)
            {
                sceneData.Dispose();
                return;
            }

            var probeShader = assets.ShaderPool.GetOrLoad("Assets/Shaders/level_parity_probe");
            var probePipeline = new ComputePipeline(probeShader);
            var probePt = new Vector2(16f, 16f);
            var ptBuf = new GpuBuffer<Vector2>(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
            ptBuf.SetData([probePt]);
            var byteLen = Marshal.SizeOf<ProbeResult>();
            var resBuf = new GpuOnlyBuffer(BufferUsage.Storage, byteLen);
            var readback = new ReadbackBuffer(byteLen);

            var camera = new PerspectiveCamera(new Vector3(16f, 20f, 16f), new Vector2i(64, 64));
            camera.UpdateMatrix();
            var renderer = LandscapeRenderer.Create(device);
            var target = new GPUTexture
            {
                Width = 64, Height = 64, Usage = TextureUsage.RenderTarget | TextureUsage.Sampled, MipLevels = 1, MipmapMode = MipmapMode.Disabled
            };

            // Frame 1: flat base (height = 0 at (16, 16))
            RenderAndProbe(out var heightBefore);
            Assert.InRange(heightBefore, -0.01f, 0.01f);

            // Edit chunk (0, 0) to raise terrain to +15.0 m!
            var (hd, surf) = LevelChunk.CreateEmptyBuffers();
            Array.Fill(hd, 15.0f);
            Assert.True(level.TrySetChunk(new Vector2i(0, 0), new LevelChunk(new Vector2i(0, 0), hd, surf, 1), heightChanged: true, surfaceChanged: false));

            // Frame 2 (immediately next frame): HeightAtlas MUST already hold +15.0 m!
            RenderAndProbe(out var heightAfter);
            output.WriteLine($"HeightAtlas L0 at (16,16): before={heightBefore:F3}m, after={heightAfter:F3}m");
            Assert.InRange(heightAfter, 14.99f, 15.01f);

            ptBuf.Dispose();
            resBuf.Dispose();
            readback.Dispose();
            target.Dispose();
            renderer.Dispose();
            sceneData.Dispose();
            AssertNoValidationWarningsOrErrors(sink);

            void RenderAndProbe(out float sampledHeight)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, sceneData, camera, 64, 64, 0.016f, target);

                cmd.SetComputePipeline(probePipeline);
                cmd.SetStorageBuffer(0, ptBuf, writable: false);
                cmd.SetStorageBuffer(1, resBuf, writable: true);
                cmd.SetTexture(16, terrain.HeightAtlas, Sampler.LinearMipmapRepeat);
                terrain.LevelGpu.Bind(cmd);
                cmd.PushConstants(new ProbePush { Count = 1, Seed = level.Seed, Features = (uint)VistaFeatures.All, Mode = 1u });
                cmd.Dispatch(1, 1, 1);
                cmd.CopyToReadback(resBuf, 0, readback, byteLen);
                device.EndFrame();

                var bytes = ReadbackBlocking(device, readback, byteLen);
                sampledHeight = MemoryMarshal.Cast<byte, ProbeResult>(bytes)[0].Height;
            }
        }
        finally
        {
            device.Dispose();
            window.Dispose();
        }
    }
}
