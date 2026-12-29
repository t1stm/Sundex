using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Render3D.Landscape.Levels;
using static Sundex.Render3D.Landscape.Tests.VisBufferLandscape;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>The trees' stems shaded in compute from the visibility buffer, against the same frames from Forward+.</summary>
[Collection("VulkanGpu")]
public sealed class VisBufferTreesGpuTests(ITestOutputHelper output)
{
    /// <summary>
    ///     Stems look the same in both modes, down to the normals, roughness, depth and motion that the passes before the shading
    ///     get, and the leaves, which the visibility buffer doesn't take, are still drawn around them.
    /// </summary>
    [Theory]
    [InlineData("Oak", 1)]
    [InlineData("Oak", 4)]
    [InlineData("Birch", 1)]
    [InlineData("Birch", 4)]
    [InlineData("Root", 1)]
    [InlineData("Root", 4)]
    [InlineData("Snow", 1)]
    [InlineData("Snow", 4)]
    [InlineData("Wind", 1)]
    [InlineData("Wind", 4)]
    [InlineData("Forest", 1)]
    [InlineData("Forest", 4)]
    [InlineData("Oak", 4, "task-shader")]
    [InlineData("Forest", 1, "task-shader")]
    [InlineData("Oak", 4, "mesh-shader")]
    [InlineData("Forest", 1, "mesh-shader")]
    [InlineData("Wind", 1, null, CustomOcclusion.TwoPhase)]
    [InlineData("Forest", 4, null, CustomOcclusion.TwoPhase)]
    public void Stems_MatchForward(string place, int samples, string? without = null, CustomOcclusion occlusion = CustomOcclusion.Forward) => RunOnGpu((device, assets) =>
    {
        var forward = Render(device, samples, OpaquePipelineMode.ForwardPlus, occlusion, r => Build(device, assets, r, place));
        var vis = Render(device, samples, OpaquePipelineMode.VisibilityBuffer, occlusion, r => Build(device, assets, r, place));
        Assert.True(vis.Active && !forward.Active);

        // The depth is the raster's, of the same triangles, leaves included.
        Assert.Equal(forward.Depth, vis.Depth);
        var (relief, brightness, frameBrightness, worst) = (0, 0.0, 0.0, 0f);
        var (colors, all, normals, rough, motion) = (new List<float>(), new List<float>(), new List<float>(), new List<float>(), new List<float>());
        for (var p = 0; p < Width * Height; p++)
        {
            all.Add(ColorDifference(p));
            frameBrightness += forward.Color[p * 4] + forward.Color[p * 4 + 1] + forward.Color[p * 4 + 2];
            var ids = vis.Ids.AsSpan(p * samples, samples);
            if ((uint)ids[0] >> 28 != (uint)VisKind.TreeStem || ids.ContainsAnyExcept(ids[0])) continue;
            if (((uint)ids[0] & 1u << 27) != 0) relief++;
            brightness += forward.Color[p * 4] + forward.Color[p * 4 + 1] + forward.Color[p * 4 + 2];
            colors.Add(ColorDifference(p));
            normals.Add(new Vector3(forward.Normals[p * 4] - vis.Normals[p * 4], forward.Normals[p * 4 + 1] - vis.Normals[p * 4 + 1],
                forward.Normals[p * 4 + 2] - vis.Normals[p * 4 + 2]).Length);
            rough.Add(MathF.Abs(forward.Normals[p * 4 + 3] - vis.Normals[p * 4 + 3]));
            motion.Add(MathF.Max(MathF.Abs(forward.Velocity[p * 4] - vis.Velocity[p * 4]) * Width,
                MathF.Abs(forward.Velocity[p * 4 + 1] - vis.Velocity[p * 4 + 1]) * Height));
            if (samples > 1) worst = MathF.Max(worst, MathF.Abs(vis.DominantDepth[p * 4] / vis.Depth[p * 4] - 1f));
        }
        Assert.True(colors.Count > (place == "Forest" ? 300 : 3000), $"Only {colors.Count} pixels of stems.");
        brightness /= colors.Count * 3.0;
        frameBrightness /= all.Count * 3.0;
        foreach (var list in (List<float>[])[colors, all, normals, rough, motion]) list.Sort();
        output.WriteLine($"{place} {samples}x {without}: {colors.Count} pixels of stems, {relief} with relief, brightness {brightness:g3}. Mean / 99 % / most: " +
                         $"color {Of(colors)}, whole frame {Of(all)} of {frameBrightness:g3}, normal {Of(normals)}, roughness {Of(rough)}, motion {Of(motion)} pixels, depth {worst:g3}");
        // What the views are there for. Only the task stage draws relief.
        if (place is "Oak" or "Root" or "Snow") Assert.Equal(device.Capabilities.SupportsTaskShaders, relief > 1000);
        if (place == "Wind") Assert.True(Enumerable.Range(0, Width * Height).Max(p => MathF.Abs(forward.Velocity[p * 4]) * Width) > 0.5f, "The wind moves nothing.");
        // Forward+ shades the triangles of an edge in the middle of the pixel, and the visibility buffer where they are. A forest
        // is mostly edges.
        var allowed = samples > 1 ? 0.035 : 0.006;
        Assert.True(colors.Average() < brightness * allowed && colors[colors.Count * 99 / 100] < brightness * allowed * 12, "The colors differ.");
        Assert.True(all.Average() < frameBrightness * allowed * 1.7, "The colors of the frame differ.");
        Assert.True(normals.Average() < 0.003f && normals[normals.Count * 99 / 100] < 0.02f, "The normals differ.");
        // Snow sets it by the normal, in steep steps.
        Assert.True(rough.Average() < 0.0001f && rough[^1] < 0.02f, "The roughness differs.");
        Assert.True(motion.Average() < 0.001f && motion[^1] < 0.03f, "The motion differs.");
        Assert.True(worst < 0.04f, "The depth that later passes get differs.");
        return;

        float ColorDifference(int p) => (MathF.Abs(forward.Color[p * 4] - vis.Color[p * 4]) + MathF.Abs(forward.Color[p * 4 + 1] - vis.Color[p * 4 + 1]) +
                                         MathF.Abs(forward.Color[p * 4 + 2] - vis.Color[p * 4 + 2])) / 3f;

        static string Of(List<float> v) => $"{v.Average():g3} / {v[v.Count * 99 / 100]:g3} / {v[^1]:g3}";
    }, without);

    private static View Build(IGraphicsDevice device, AssetProvider assets, ReferenceRenderer3D renderer, string place)
    {
        var level = new Level
        {
            Name = "VisBufferTrees", Generator = LevelGenerator.Forest, Seed = 1337, FolderPath = Directory.CreateTempSubdirectory("sundex-vis-trees-").FullName
        };
        level.Environment = level.Environment with { Season = place == "Snow" ? Seasons.Winter : 2f };
        var kind = place switch { "Birch" => TreeKind.Birch, "Snow" => TreeKind.Spruce, _ => TreeKind.Oak };
        var trees = new List<TreeTrunkInfo>();
        new World(level).QueryTreeTrunks(new Vector2(-200f), new Vector2(200f), trees);
        // The thickest one, so that it has no odd shape. The trees around the spawn are there from the first frame, others fade in.
        var tree = trees.Where(t => t.Species == kind).MaxBy(t => t.Radius);
        level.Spawn = level.Spawn with { Position = tree.Position.Xz };
        var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, level, new LevelRuntimeOptions { EnableGrass = false });
        runtime.Scene.CustomGeometry.RemoveAll(c => c is GpuDistantTrees or GpuPrecipitation or GpuFallingLeaves);
        runtime.World.GpuTrees!.WindStrength = place == "Wind" ? 2f : 0.3f;
        var camera = new PerspectiveCamera(Vector3.Zero, new Vector2i(Width, Height)) { FieldOfViewY = MathHelper.DegreesToRadians(60f), NearPlane = 0.1f };
        var sun = -runtime.Scene.Lights.SunDirection.Xz;
        var side = Vector2.Normalize(sun + sun.PerpendicularRight);
        switch (place)
        {
            case "Root":
                Look(1.8f, 1.1f, 0.15f);
                return new View(runtime, camera);
            case "Wind":
                // From below, along the trunk into the crown, whose branches move the most.
                return new View(runtime, camera, f => Look(3.5f + f * 0.02f, 1.7f, 7f));
            case "Forest":
                Look(30f, 3f, 3f);
                return new View(runtime, camera);
            default:
                Look(1.7f, 1.6f, 1.7f);
                return new View(runtime, camera);
        }

        // From a distance to the trunk's bark, both heights above its root.
        void Look(float away, float eyes, float at)
        {
            camera.Position = new Vector3(tree.Position.X + side.X * (tree.Radius + away), tree.Position.Y + eyes, tree.Position.Z + side.Y * (tree.Radius + away));
            camera.LookAt(tree.Position + new Vector3(0f, at, 0f));
        }
    }
}
