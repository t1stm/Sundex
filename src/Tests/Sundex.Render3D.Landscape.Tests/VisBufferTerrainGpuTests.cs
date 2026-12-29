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
using Sundex.Editor;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using Sundex.Render3D.Landscape.Levels;
using static Sundex.Render3D.Landscape.Tests.VisBufferLandscape;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>The terrain shaded in compute from the visibility buffer, against the same frames from Forward+.</summary>
[Collection("VulkanGpu")]
public sealed class VisBufferTerrainGpuTests(ITestOutputHelper output)
{
    /// <summary>
    ///     Each place looks the same in both modes, down to the normals, roughness, depth and motion that the passes before the
    ///     shading get, and no pixel is left out along the tiles and the borders of the levels.
    /// </summary>
    [Theory]
    [InlineData("Flat", 1)]
    [InlineData("Flat", 4)]
    [InlineData("Cliff", 1)]
    [InlineData("Cliff", 4)]
    [InlineData("Border", 1)]
    [InlineData("Border", 4)]
    [InlineData("Paint", 1)]
    [InlineData("Paint", 4)]
    [InlineData("Snow", 1)]
    [InlineData("Snow", 4)]
    [InlineData("Horizon", 1)]
    [InlineData("Horizon", 4)]
    [InlineData("Border", 1, true)]
    [InlineData("Border", 4, true)]
    [InlineData("Border", 1, false, CustomOcclusion.TwoPhase)]
    [InlineData("Border", 4, false, CustomOcclusion.TwoPhase)]
    public void Terrain_MatchesForward(string place, int samples, bool withoutMeshShaders = false, CustomOcclusion occlusion = CustomOcclusion.Forward) => RunOnGpu((device, assets) =>
    {
        var forward = Render(device, samples, OpaquePipelineMode.ForwardPlus, occlusion, r => Build(device, assets, r, place));
        var vis = Render(device, samples, OpaquePipelineMode.VisibilityBuffer, occlusion, r => Build(device, assets, r, place));
        Assert.True(vis.Active && !forward.Active);

        // The depth is the raster's, of the same triangles.
        Assert.Equal(forward.Depth, vis.Depth);
        var (ground, brightness, worst) = (0, 0.0, 0f);
        var (colors, normals, rough, motion) = (new List<float>(), new List<float>(), new List<float>(), new List<float>());
        for (var p = 0; p < Width * Height; p++)
        {
            var ids = vis.Ids.AsSpan(p * samples, samples);
            if (vis.Depth[p * 4] > 0f) Assert.True(ids.ContainsAnyExcept(0ul), $"({p % Width}, {p / Width}) has depth and no triangle.");
            if (ids.ContainsAnyExcept(ids[0]) && samples > 1)
            {
                // An edge. Some are shaded per surface, so only their color can be told.
                colors.Add(ColorDifference(p));
                continue;
            }
            if (ids[0] == 0ul) continue;
            Assert.Equal((uint)VisKind.Terrain, (uint)ids[0] >> 28);
            ground++;
            brightness += Color(forward.Color, p).X + Color(forward.Color, p).Y + Color(forward.Color, p).Z;
            colors.Add(ColorDifference(p));
            normals.Add((Color(forward.Normals, p) - Color(vis.Normals, p)).Length);
            rough.Add(MathF.Abs(forward.Normals[p * 4 + 3] - vis.Normals[p * 4 + 3]));
            motion.Add(MathF.Max(MathF.Abs(forward.Velocity[p * 4] - vis.Velocity[p * 4]) * Width,
                MathF.Abs(forward.Velocity[p * 4 + 1] - vis.Velocity[p * 4 + 1]) * Height));
            if (samples > 1) worst = MathF.Max(worst, MathF.Abs(vis.DominantDepth[p * 4] / vis.Depth[p * 4] - 1f));
        }
        brightness /= ground * 3.0;
        foreach (var list in (List<float>[])[colors, normals, rough, motion]) list.Sort();
        output.WriteLine($"{place} {samples}x: {ground} pixels of ground, brightness {brightness:g3}. Mean / 99 % / most: color {Of(colors)}, normal {Of(normals)}, " +
                         $"roughness {Of(rough)}, motion {Of(motion)} pixels, depth {worst:g3}");
        // The borders of small triangles leave few pixels with one of them.
        Assert.True(ground > Width * Height / (samples > 1 ? 50 : 2) && colors.Count > Width * Height / 2);
        // Forward+ shades the triangles of an edge in the middle of the pixel, and the visibility buffer where they are.
        var allowed = brightness * (samples > 1 ? 0.035 : 0.006);
        Assert.True(colors.Average() < allowed && colors[colors.Count * 99 / 100] < allowed * 10, "The colors differ.");
        // A hill's edge that was taken for its slope shows only in a few pixels. Forward+ has a stray bright one on the horizon.
        if (place != "Horizon") Assert.True(colors[^1] < brightness * 1.5, "The color of a pixel differs.");
        Assert.True(normals.Average() < 0.0005f && normals[normals.Count * 99 / 100] < 0.0015f && normals[^1] < 0.03f, "The normals differ.");
        Assert.True(rough[^1] < 0.004f, "The roughness differs.");
        Assert.True(motion.Average() < 0.001f && motion[^1] < 0.03f, "The motion differs.");
        Assert.True(worst < 0.04f, "The depth that later passes get differs.");
        return;

        float ColorDifference(int p)
        {
            var d = Color(forward.Color, p) - Color(vis.Color, p);
            return (MathF.Abs(d.X) + MathF.Abs(d.Y) + MathF.Abs(d.Z)) / 3f;
        }

        static Vector3 Color(float[] v, int p) => new(v[p * 4], v[p * 4 + 1], v[p * 4 + 2]);
        static string Of(List<float> v) => $"{v.Average():g3} / {v[v.Count * 99 / 100]:g3} / {v[^1]:g3}";
    }, withoutMeshShaders ? "mesh-shader" : null);

    private static View Build(IGraphicsDevice device, AssetProvider assets, ReferenceRenderer3D renderer, string place)
    {
        var folder = Directory.CreateTempSubdirectory("sundex-vis-terrain-").FullName;
        var level = new Level
        {
            Name = "VisBufferTerrain", Generator = place is "Flat" or "Paint" ? LevelGenerator.Flat : LevelGenerator.Forest, Seed = 1337, FolderPath = folder
        };
        if (place == "Snow") level.Environment = level.Environment with { Season = Seasons.Winter };
        if (place == "Paint") Paint(level, folder);
        var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, level, new LevelRuntimeOptions { EnableGrass = false });
        // Only the ground: what grows on it has tests of its own.
        runtime.Scene.CustomGeometry.RemoveAll(c => c is GpuTrees or GpuDistantTrees or GpuPrecipitation or GpuFallingLeaves);
        var world = runtime.World;
        var camera = new PerspectiveCamera(Vector3.Zero, new Vector2i(Width, Height)) { FieldOfViewY = MathHelper.DegreesToRadians(60f), NearPlane = 0.1f };
        switch (place)
        {
            case "Flat":
                Look(new Vector2(3.3f, 2.1f), 1.7f, new Vector3(0.3f, -0.25f, -1f));
                return new View(runtime, camera, f => Look(new Vector2(3.3f + f * 0.05f, 2.1f), 1.7f, new Vector3(0.3f, -0.25f, -1f)));
            case "Paint":
                world.GpuTerrain!.BrushParams = new Vector4(1f, -5f, 3f, 5f);
                world.GpuTerrain.BrushParams2 = new Vector4(1.5f, 0.1f, 0f, 1f);
                world.GpuTerrain.RampLine = new Vector4(-6f, -4f, 5f, -9f);
                Look(new Vector2(0f, 0f), 1.7f, new Vector3(0f, -0.35f, -1f));
                return new View(runtime, camera);
            case "Border":
                // Fast enough to take the rings along, and high enough to see several of them.
                return new View(runtime, camera, f => Look(new Vector2(40f + f * 7.3f, 25f + f * 3.1f), 35f, new Vector3(1f, -0.35f, 0.6f)));
            case "Horizon":
                Look(new Vector2(0f, 0f), 260f, new Vector3(-0.6f, -0.06f, -1f));
                return new View(runtime, camera);
            case "Snow":
                Look(new Vector2(20f, 10f), 2.5f, new Vector3(0.4f, -0.2f, -1f));
                return new View(runtime, camera);
            default:
                // The steepest bare rock that the sun shines on, whose strata show.
                var sun = -runtime.Scene.Lights.SunDirection;
                var (cliff, best) = (Vector2.Zero, 0f);
                for (var z = -900f; z <= 900f; z += 12f)
                for (var x = -900f; x <= 900f; x += 12f)
                    if (world.NormalAt(x, z) is var n && (1f - n.Y) * Vector3.Dot(n, sun) is > 0f and var lit &&
                        lit * world.VistaSurfaceAt(x, z, VistaFeatures.GeologicalMaterials).Y is var score && score > best) (cliff, best) = (new Vector2(x, z), score);
                var normal = world.NormalAt(cliff.X, cliff.Y);
                var from = cliff + Vector2.Normalize(normal.Xz) * 26f;
                var target = new Vector3(cliff.X, world.HeightAt(cliff.X, cliff.Y), cliff.Y);
                camera.Position = new Vector3(from.X, MathF.Max(world.HeightAt(from.X, from.Y) + 2f, target.Y), from.Y);
                camera.LookAt(target);
                return new View(runtime, camera);
        }

        void Look(Vector2 at, float above, Vector3 toward)
        {
            camera.Position = new Vector3(at.X, world.HeightAt(at.X, at.Y) + above, at.Y);
            camera.LookAt(camera.Position + toward);
        }
    }

    // Two textured materials, one of them with relief, next to bare ones, on hills, so that everything paint can do is in view.
    private static void Paint(Level level, string folder)
    {
        var files = Directory.CreateDirectory(Path.Combine(folder, LevelFile.AssetsDirName)).FullName;
        Write("albedo.png", (x, y) => new Rgba32((byte)(90 + x * 7 % 120), (byte)(80 + y * 5 % 120), (byte)(70 + (x ^ y) % 90)));
        Write("normal.png", (x, y) => new Rgba32((byte)(128 + 60 * MathF.Sin(x * 0.4f)), (byte)(128 + 60 * MathF.Cos(y * 0.4f)), 220));
        Write("orm.png", (x, y) => new Rgba32(230, (byte)(150 + (x + y) % 80), 0));
        Write("height.png", (x, y) => new Rgba32((byte)(128 + 100 * MathF.Sin(x * 0.2f) * MathF.Cos(y * 0.2f)), 0, 0));
        var stone = level.Materials[SurfaceMaterialTable.BuiltInStone]!;
        var cobble = level.Materials.AddVariant(stone, "Cobble") with
        {
            Variant = SurfaceMaterialVariant.Textured, High = Vector3.One, AlbedoTexture = "Assets/albedo.png", NormalTexture = "Assets/normal.png",
            OrmTexture = "Assets/orm.png", HeightTexture = "Assets/height.png", TileMeters = 1.5f, Grass = 0f, Trees = 0f
        };
        level.Materials.Set(cobble);
        var brush = new TerrainBrush();
        brush.BeginStroke("Paint", 0f);
        brush.ApplyPaint(level, new Vector2(-2f, -5f), 4f, 1f, cobble.Id, 1f);
        brush.ApplyPaint(level, new Vector2(4f, -6f), 3f, 1f, stone.Id, 1f);
        brush.ApplyPaint(level, new Vector2(0f, -14f), 5f, 1f, level.Materials.All.First(m => m.Variant == SurfaceMaterialVariant.Soil).Id, 1f);
        brush.EndStroke(level);

        void Write(string name, Func<int, int, Rgba32> color)
        {
            using var image = new Image<Rgba32>(64, 64);
            for (var y = 0; y < 64; y++)
            for (var x = 0; x < 64; x++)
                image[x, y] = color(x, y) with { A = 255 };
            image.SaveAsPng(Path.Combine(files, name));
        }
    }
}
