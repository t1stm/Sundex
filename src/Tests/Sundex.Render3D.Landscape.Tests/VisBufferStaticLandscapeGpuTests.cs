using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D.Landscape.Buildings;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Render3D.Landscape.Tests;

[Collection("VulkanGpu")]
public sealed class VisBufferStaticLandscapeGpuTests(ITestOutputHelper output)
{
    /// <summary>
    ///     Phase 5E: <see cref="GpuRoads" />, <see cref="GpuBuildings" />, and <see cref="GpuWallRelief" /> stay on
    ///     ForwardFallback in visibility-buffer frames and must match Forward+ in color, normals, and motion with clean sync validation.
    /// </summary>
    [Theory]
    [InlineData(1, CustomOcclusion.Forward)]
    [InlineData(4, CustomOcclusion.Forward)]
    [InlineData(1, CustomOcclusion.TwoPhase)]
    [InlineData(4, CustomOcclusion.TwoPhase)]
    public void RoadsBuildingsAndWallRelief_MatchForward(int samples, CustomOcclusion occlusion) =>
        VisBufferLandscape.RunOnGpu((device, assets) =>
        {
            var heightPixels = new byte[64 * 64 * 4];
            for (var y = 0; y < 64; y++)
            for (var x = 0; x < 64; x++)
            {
                var v = (x % 16 < 2 || y % 8 < 2) ? (byte)30 : (byte)(180 + ((x * 7 + y * 13) & 63));
                var idx = (y * 64 + x) * 4;
                heightPixels[idx] = v;
                heightPixels[idx + 1] = v;
                heightPixels[idx + 2] = v;
                heightPixels[idx + 3] = 255;
            }
            using var heightTex = new GPUTexture
            {
                Width = 64, Height = 64, Format = TextureFormat.Rgba8Unorm,
                Usage = TextureUsage.Sampled, MipLevels = 1, MipmapMode = MipmapMode.Disabled
            };
            heightTex.QueueUpload(0, 0, heightPixels);
            device.RegisterBindless(heightTex);

            var fwd = VisBufferLandscape.Render(device, samples, OpaquePipelineMode.ForwardPlus, occlusion, Build);
            var vis = VisBufferLandscape.Render(device, samples, OpaquePipelineMode.VisibilityBuffer, occlusion, Build);
            Assert.True(vis.Active, "Visibility buffer did not activate.");

            var fallbackSamples = 0;
            for (var i = 0; i < vis.Ids.Length; i++)
                if (vis.Ids[i] == 0UL && vis.Depth[i / samples * 4] > 0f) fallbackSamples++;
            Assert.True(fallbackSamples > 5000 * samples, $"Too few ForwardFallback samples for roads/buildings/wall relief: {fallbackSamples}");

            var (colorSum, velSum, count) = (0.0, 0.0, 0);
            var pixels = VisBufferLandscape.Width * VisBufferLandscape.Height;
            for (var p = 0; p < pixels; p++)
            {
                if (vis.Depth[p * 4] <= 0f) continue;
                var allFallback = true;
                for (var s = 0; s < samples; s++)
                    if (vis.Ids[p * samples + s] != 0UL) allFallback = false;
                if (!allFallback) continue;
                for (var c = 0; c < 3; c++)
                    colorSum += Math.Abs(vis.Color[p * 4 + c] - fwd.Color[p * 4 + c]);
                velSum += Math.Abs(vis.Velocity[p * 4] - fwd.Velocity[p * 4]) + Math.Abs(vis.Velocity[p * 4 + 1] - fwd.Velocity[p * 4 + 1]);
                count++;
            }
            var meanColor = colorSum / Math.Max(count * 3, 1);
            var meanVel = velSum / Math.Max(count * 2, 1);
            output.WriteLine($"{samples}x {occlusion}: fallbackSamples={fallbackSamples}, fallbackPx={count}, meanColorDiff={meanColor:F5}, meanVelDiff={meanVel:F5}");
            Assert.True(meanColor < (samples == 1 ? 0.005 : 0.015), $"Color mismatch: {meanColor:F5}");
            Assert.True(meanVel < 0.002, $"Velocity mismatch: {meanVel:F5}");

            VisBufferLandscape.View Build(ReferenceRenderer3D renderer)
            {
                var level = new Level { Name = "VisStatic5ETest", Generator = LevelGenerator.Flat, Seed = 42 };
                var profile = new RoadProfile
                {
                    Surface = new RoadSurface(RoadTexture.Asphalt),
                    SidewalkSurface = new RoadSurface(RoadTexture.Slabs),
                    CurbSurface = new RoadSurface(RoadTexture.Concrete),
                    LeftSidewalk = 1.5f,
                    RightSidewalk = 1.5f,
                    EdgeLines = true,
                    LaneLines = true
                };
                level.Splines.Add(new LevelSpline
                {
                    Name = "MainRoad", Kind = SplineKind.Road, Width = 7f, Road = profile, Stamp = 1,
                    Points = [new(new Vector3(0f, 0f, 10f)), new(new Vector3(0f, 0f, -60f)), new(new Vector3(0f, 0f, -150f))]
                });
                Vector2[] box = [new(-5f, -5f), new(5f, -5f), new(5f, 5f), new(-5f, 5f)];
                level.Plots = LevelPlots.Create([
                    new LevelPlots.Plot(Array.ConvertAll(box, p => p + new Vector2(-12f, -24f)), SurfaceMaterialTable.BuiltInDirt, 10f),
                    new LevelPlots.Plot(Array.ConvertAll(box, p => p + new Vector2(12f, -24f)), SurfaceMaterialTable.BuiltInDirt, 12f),
                    new LevelPlots.Plot(Array.ConvertAll(box, p => p + new Vector2(0f, -45f)), SurfaceMaterialTable.BuiltInDirt, 14f)
                ]);

                var runtime = new LevelRuntime(device, assets.ShaderPool, renderer, level,
                    new LevelRuntimeOptions { EnableGrass = false, EnablePhysics = false });
                runtime.Scene.CustomGeometry.RemoveAll(c => c is GpuTrees or GpuDistantTrees or GpuFallingLeaves or GpuPrecipitation);

                var wall = ProceduralSceneBuilder.CreateBoxMesh(5f, 3.5f, 0.5f);
                wall.Materials = [new CookedMaterial { BaseColorFactor = new Vector4(0.55f, 0.35f, 0.25f, 1f), RoughnessFactor = 0.85f }];
                wall.Submeshes = [new SubmeshDescriptor { IndexCount = (uint)wall.Indices.Length, BoundsMin = wall.BoundsMin, BoundsMax = wall.BoundsMax }];
                wall.Lods = [new LodDescriptor { SubmeshCount = 1 }];
                wall.BuildMeshlets();
                var wallHandle = runtime.Scene.MeshPool.Add(wall);
                var wallMat = runtime.Scene.Materials.Add(new MaterialRecord
                {
                    BaseColorFactor = new Vector4(0.55f, 0.35f, 0.25f, 1f),
                    EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.85f)
                });
                runtime.Scene.Reliefs.Add(wallHandle, wall, 0, MaterialRecord.Texture(heightTex), 0.06f);
                runtime.Scene.OpaqueScene.AddInstance(Matrix4.CreateRotationY(0.3f) * Matrix4.CreateTranslation(-4.5f, 1.8f, -7f), wallHandle, wallMat);
                runtime.Scene.OpaqueScene.AddInstance(Matrix4.CreateRotationY(-0.3f) * Matrix4.CreateTranslation(4.5f, 1.8f, -7f), wallHandle, wallMat);

                var camera = new PerspectiveCamera(new Vector3(0f, 2.2f, 2f), new Vector2i(VisBufferLandscape.Width, VisBufferLandscape.Height))
                {
                    FieldOfViewY = MathHelper.DegreesToRadians(60f), NearPlane = 0.1f
                };
                camera.LookAt(new Vector3(0f, 1.8f, -30f));
                return new VisBufferLandscape.View(runtime, camera);
            }
        });
}
