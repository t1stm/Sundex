using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D;
using static Sundex.Engine.Tests.Render3DVisBufferPrerequisitesGpuTests;

namespace Sundex.Engine.Tests;

/// <summary>What indirect light gets of the visibility buffer before the shading: normals, roughness, depth and motion.</summary>
public partial class Render3DVisBufferGpuTests
{
    // Screen-space light needs no ray tracing, and two runs of it agree.
    private static Action<ReferenceRenderer3D> WithGi(int samples, Action<ReferenceRenderer3D>? more = null) => renderer =>
    {
        (renderer.Samples, renderer.ScreenSpaceGi) = (samples, true);
        more?.Invoke(renderer);
    };

    private static float Length(float[] v, int at) => new Vector3(v[at], v[at + 1], v[at + 2]).Length;

    /// <summary>
    ///     Each pixel has the normal, roughness, depth and motion of its largest surface: all of one, of length 1, and 0 on the sky.
    ///     Custom geometry hands its own over, in the visibility buffer or not, with the roughness that marks foliage.
    /// </summary>
    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(4, false, false)]
    [InlineData(4, true, false)]
    [InlineData(4, false, true)]
    [InlineData(1, false, true)]
    public void Normals_AreOfTheLargestSurface(int samples, bool visFallback, bool disableMeshShaders) => WithoutMeshShaders(disableMeshShaders, () => RunOnGpu(64, device =>
    {
        TestScene Build(IGraphicsDevice d)
        {
            var scene = MixedScene(d, Detail.All, withLods: true);
            scene.Data.CustomGeometry.Add(CustomTriangles(visFallback));
            return scene;
        }
        var configure = WithGi(samples, r => r.CustomOcclusionCulling = CustomOcclusion.TwoPhase);
        var forward = Render(device, Build, OpaquePipelineMode.ForwardPlus, configure);
        var vis = Render(device, Build, OpaquePipelineMode.VisibilityBuffer, configure);
        Assert.True(vis.Active && !forward.Active);
        var expected = samples == 4 ? AssertClassified(vis) : null;
        var (custom, late, edges, sky, far, turned, worst, worstNormal) = (0, 0, 0, 0, 0, 0, 0f, 0f);
        for (var p = 0; p < Width * Height; p++)
        {
            var normal = new Vector3(vis.Normals[p * 4], vis.Normals[p * 4 + 1], vis.Normals[p * 4 + 2]);
            var roughness = vis.Normals[p * 4 + 3];
            var isSky = samples == 4 ? expected!.Main[p] < 0 : forward.Normals[p * 4 + 3] == 0f;
            if (isSky)
            {
                sky++;
                Assert.Equal((Vector3.Zero, 0f), (normal, roughness));
                if (samples == 4) Assert.Equal(0f, vis.DominantDepth[p * 4]);
                Assert.Equal((0f, 0f), (vis.Velocity[p * 4], vis.Velocity[p * 4 + 1]));
                continue;
            }
            Assert.True(MathF.Abs(normal.Length - 1f) < 2e-3f, $"({p % Width}, {p / Width}) has a normal of length {normal.Length}.");
            var isCustom = samples == 4 ? expected!.ForwardMain[p] : forward.Normals[p * 4 + 3] > 2f;
            Assert.Equal(isCustom, roughness > 1.1f);
            if (isCustom)
            {
                custom++;
                Assert.True((normal - FlatNormal).Length < 2e-3f && MathF.Abs(roughness - 2.4f) < 3e-3f, $"({p % Width}, {p / Width}) has {normal} and {roughness}.");
            }
            if (samples == 1)
            {
                // Forward+'s are of the same point.
                var apart = (normal - new Vector3(forward.Normals[p * 4], forward.Normals[p * 4 + 1], forward.Normals[p * 4 + 2])).Length;
                worstNormal = MathF.Max(worstNormal, apart);
                // The derivatives choose another mip of the normal map.
                if (apart > 0.02f) turned++;
                Assert.Equal(forward.Normals[p * 4 + 3], roughness, 3e-3f);
                continue;
            }
            var main = p * 4 + expected!.Main[p];
            var depth = vis.DominantDepth[p * 4];
            if (isCustom)
            {
                Assert.Equal(vis.Samples.Depth[main], depth);
                if (depth == LateDepth) late++;
                continue;
            }
            // It is at the middle of the surface's samples.
            var difference = MathF.Abs(depth - vis.Samples.Depth[main]) / depth;
            worst = MathF.Max(worst, difference);
            if (difference > 0.05f) far++;
            if ((vis.Samples.Classes[p] & 1u << 7) != 0u) edges++;
        }
        Log($"{custom} custom pixels, {late} of them late, {edges} edges, {sky} sky. Depth differs from a sample's by up to {worst:p2}, {far} pixels by more than 5 %. Normals differ from Forward+'s by up to {worstNormal:g3}, {turned} pixels by more than 0.02.");
        Assert.True(custom > 3000 && sky > 500 && (samples == 1 || edges > 1000 && late > 300));
        Assert.True(far <= 20 && turned < Width * Height / 200);
    }));

    /// <summary>On flat faces off the pixel grid, an edge pixel has the very normal, roughness and depth of the face that it shows.</summary>
    [Fact]
    public void EdgeNormals_AreTheFaces() => RunOnGpu(64, device =>
    {
        var vis = Render(device, d =>
        {
            var scene = FacingScene(d, null);
            var perPixel = 16f * MathF.Tan(MathHelper.DegreesToRadians(30f)) / Height;
            return scene with { Step = f => scene.Camera.Position = new Vector3(((f - 5) * 4 - 0.25f) * perPixel, 0.25f * perPixel, 0f) };
        }, OpaquePipelineMode.VisibilityBuffer, WithGi(4, r => r.UseJitter = false));
        var expected = AssertClassified(vis);
        // The last face has one material without textures, and the second one a normal map that leans one way.
        var checkedEdges = 0;
        foreach (var instance in (uint[])[1u, 3u])
        {
            var inside = Enumerable.Range(0, Width * Height).First(p => (vis.Samples.Classes[p] & 0xCFu) == 1u && (vis.Vis[p * 8] & 0xFFFFFFu) == instance);
            for (var p = 0; p < Width * Height; p++)
            {
                if (expected.Main[p] < 0 || (vis.Vis[(p * 4 + expected.Main[p]) * 2] & 0xFFFFFFu) != instance) continue;
                for (var c = 0; c < 3; c++) Assert.Equal(vis.Normals[inside * 4 + c], vis.Normals[p * 4 + c], 2e-3f);
                Assert.Equal(vis.DominantDepth[inside * 4], vis.DominantDepth[p * 4], 1e-6f);
                if ((vis.Samples.Classes[p] & 0x80u) != 0u) checkedEdges++;
            }
        }
        Assert.True(checkedEdges > 600);
    });

    /// <summary>The shading takes the normals and shows what it does when it works them out again.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ReusedNormals_ShadeTheSame(int samples) => RunOnGpu(64, device =>
    {
        foreach (var (name, build, share) in new (string, Func<IGraphicsDevice, TestScene>, double)[]
                 {
                     ("Facing", d => FacingScene(d, null), 0.0), ("Mixed", d => MixedScene(d, Detail.All, withLods: true), 0.01)
                 })
        {
            var again = Render(device, build, OpaquePipelineMode.VisibilityBuffer, WithGi(samples, r => r.VisReusesNormals = false));
            var reused = Render(device, build, OpaquePipelineMode.VisibilityBuffer, WithGi(samples));
            Assert.True(again.Active && reused.Active);
            Assert.Equal(again.Normals, reused.Normals);
            Assert.Equal(again.Velocity, reused.Velocity);
            var (pixels, max, mean, where) = Compare(again.Hdr, reused.Hdr);
            var report = $"{name}: {pixels} pixels above {MaxDifference}, max {max:g3}, mean {mean:g3}. {where}";
            Log(report);
            Assert.True(pixels <= Width * Height * share && mean < 2e-4, report);
        }
    });

    /// <summary>
    ///     Screen-space light as in Forward+: the same where each pixel has one surface. Multisampled, it is found for one surface
    ///     of a pixel instead of a mix of them, so the edges differ.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public void ScreenSpaceLight_MatchesForward(int samples, bool custom) => RunOnGpu(64, device =>
    {
        TestScene Build(IGraphicsDevice d)
        {
            var scene = MixedScene(d, Detail.None, withLods: true);
            if (custom) scene.Data.CustomGeometry.Add(CustomTriangles());
            return scene;
        }
        var configure = WithGi(samples, r => r.CustomOcclusionCulling = custom ? CustomOcclusion.TwoPhase : CustomOcclusion.Off);
        var forward = Render(device, Build, OpaquePipelineMode.ForwardPlus, configure);
        var again = Render(device, Build, OpaquePipelineMode.ForwardPlus, configure);
        var vis = Render(device, Build, OpaquePipelineMode.VisibilityBuffer, configure);
        Assert.True(vis.Active);
        var noise = Compare(forward.Hdr, again.Hdr);
        var back = ShowsBack(vis.Vis);
        var all = Compare(forward.Hdr, vis.Hdr, skip: back);
        var inside = Compare(forward.Hdr, vis.Hdr, skip: p => back(p) || samples == 4 && (vis.Samples.Classes[p] & 1u << 7) != 0u);
        Log($"Forward+ twice: {noise.Pixels} pixels, max {noise.Max:g3}. Visibility buffer: {all.Pixels}, max {all.Max:g3}, mean {all.Mean:g3}; off the edges {inside.Pixels}, max {inside.Max:g3}, mean {inside.Mean:g3}");
        Assert.True(all.Mean < 3e-3);
    });

    private static readonly (string Name, Action<ReferenceRenderer3D> Set)[] RayTraced =
    [
        // Paths averaged without a denoiser have next to no noise.
        ("Averaged paths", r => (r.RtGiQuality, r.RtDebugMode) = (RtGiQuality.PathTraced, RtDebugMode.AveragedPaths)),
        ("Final gather", r => r.RtGiQuality = RtGiQuality.FinalGatherHalfRes),
        ("Full gather, reuse", r => (r.RtGiQuality, r.RtGatherMode) = (RtGiQuality.FinalGatherFullRes, RtGatherMode.Reuse)),
        ("Paths, soft lamps, glossy", r => (r.RtGiQuality, r.RtLightShadowSoftness, r.RtGlossyReflections) = (RtGiQuality.PathTraced, 1f, true))
    ];

    /// <summary>
    ///     Ray-traced light is as far from Forward+'s as Forward+ is from itself, but for the edges of multisampled frames, and no
    ///     pixel is black or not a number.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void RayTracedLight_MatchesForward(int samples) => RunOnGpu(64, device =>
    {
        Assert.SkipUnless(device.Capabilities.SupportsRayQuery, "No ray tracing.");
        TestScene Build(IGraphicsDevice d)
        {
            var scene = MixedScene(d, Detail.All, withLods: false);
            return scene with { Step = f => scene.Step!(Math.Min(f, 5)) };
        }
        foreach (var (name, set) in RayTraced)
        {
            Action<ReferenceRenderer3D> configure = r =>
            {
                (r.Samples, r.UseJitter) = (samples, false);
                set(r);
            };
            const int frames = 90;
            var forward = Render(device, Build, OpaquePipelineMode.ForwardPlus, configure, frames);
            var again = Render(device, Build, OpaquePipelineMode.ForwardPlus, configure, frames);
            var vis = Render(device, Build, OpaquePipelineMode.VisibilityBuffer, configure, frames);
            Assert.True(vis.Active && !forward.Active);
            Assert.True(vis.Hdr.All(float.IsFinite));
            var back = ShowsBack(vis.Vis);
            bool Edge(int p) => samples == 4 && (vis.Samples.Classes[p] & 1u << 7) != 0u;
            var line = name;
            foreach (var (part, skip) in new (string, Predicate<int>)[] { ("inside", p => back(p) || Edge(p)), ("edges", p => back(p) || !Edge(p)) })
            {
                var shown = Enumerable.Range(0, Width * Height).Count(p => !skip(p));
                if (shown == 0) continue;
                var (noise, noiseBias) = Difference(forward.Hdr, again.Hdr, skip);
                var (difference, bias) = Difference(forward.Hdr, vis.Hdr, skip);
                line += $"; {part}: mean difference {difference:g3} (bias {bias:g3}), Forward+ twice {noise:g3} ({noiseBias:g3})";
                if (part == "inside") Assert.True(difference < noise * 1.5 + 1e-3 && Math.Abs(bias) < 1e-3, line);
                else Assert.True(Math.Abs(bias) < 5e-3, line);
            }
            if (samples == 4)
            {
                // The same picture from 16 pixels for each. Its filter isn't the resolve's, so neither mode gets to 0.
                var fine = Render(device, d =>
                {
                    var scene = Build(d);
                    scene.Camera.Viewport = new Vector2i(Width, Height) * 4;
                    return scene;
                }, OpaquePipelineMode.ForwardPlus, r =>
                {
                    configure(r);
                    r.Samples = 1;
                }, frames);
                var truth = new float[Width * Height * 4];
                for (var i = 0; i < fine.Hdr.Length; i++)
                {
                    var (x, y) = (i / 4 % (Width * 4) / 4, i / 4 / (Width * 4) / 4);
                    truth[(y * Width + x) * 4 + i % 4] += fine.Hdr[i] / 16f;
                }
                Predicate<int> skip = p => back(p) || !Edge(p);
                var (forwardError, _) = Difference(truth, forward.Hdr, skip);
                var (visError, _) = Difference(truth, vis.Hdr, skip);
                line += $"; edges against 16 times the pixels: {visError:g4}, Forward+ {forwardError:g4}";
                Assert.True(visError <= forwardError * 1.02, line);
            }
            Log(line);
        }

        // Per pixel, of the mean of the channels.
        static (double Mean, double Bias) Difference(float[] a, float[] b, Predicate<int> skip)
        {
            var (sum, signed, count) = (0.0, 0.0, 0);
            for (var p = 0; p < Width * Height; p++)
            {
                if (skip(p)) continue;
                var d = (b[p * 4] + b[p * 4 + 1] + b[p * 4 + 2] - a[p * 4] - a[p * 4 + 1] - a[p * 4 + 2]) / 3.0;
                sum += Math.Abs(d);
                signed += d;
                count++;
            }
            return (sum / count, signed / count);
        }
    });

    /// <summary>
    ///     Modes, sample counts and sizes change while indirect light runs. The light's history comes along without a flash or a
    ///     number that isn't one, and the memory is the same each time around.
    /// </summary>
    [Fact]
    public void SwitchingWithIndirectLight_KeepsThePictureAndNoMemory() => RunOnGpu(64, device =>
    {
        Assert.SkipUnless(device.Capabilities.SupportsRayQuery, "No ray tracing.");
        var scene = MixedScene(device, Detail.All, withLods: true);
        using var data = scene.Data;
        data.CustomGeometry.Add(CustomTriangles(visFallback: true));
        using var copy = new Shader(null, "copy", Copies.Value[0]);
        using var renderer = new ReferenceRenderer3D(device)
        {
            LinearHdrOutput = true, AmbientOcclusion = true, BentNormals = true, CustomOcclusionCulling = CustomOcclusion.TwoPhase, RtLightShadowSoftness = 1f, RtGlossyReflections = true
        };
        var memory = new Dictionary<int, long>();
        for (var round = 0; round < 3; round++)
        {
            var step = 0;
            foreach (var quality in new[] { RtGiQuality.PathTraced, RtGiQuality.FinalGatherHalfRes, RtGiQuality.Off })
                foreach (var (width, height) in new[] { (Width, Height), (Height, Width) })
                {
                    float? before = null;
                    foreach (var (samples, mode) in new[]
                             {
                                 (4, OpaquePipelineMode.ForwardPlus), (4, OpaquePipelineMode.VisibilityBuffer), (1, OpaquePipelineMode.VisibilityBuffer),
                                 (1, OpaquePipelineMode.ForwardPlus), (4, OpaquePipelineMode.VisibilityBuffer), (4, OpaquePipelineMode.ForwardPlus)
                             })
                    {
                        (renderer.RtGiQuality, renderer.ScreenSpaceGi) = (quality, quality == RtGiQuality.Off);
                        (renderer.Samples, renderer.OpaquePipeline) = (samples, mode);
                        scene.Camera.Viewport = new Vector2i(width, height);
                        scene.Step!(5);
                        using var target = new GPUTexture
                        {
                            Width = width, Height = height, Format = TextureFormat.Rgba16Float, Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                            MipLevels = 1, MipmapMode = MipmapMode.Disabled
                        };
                        var readbacks = new List<ReadbackBuffer>();
                        // The first ones after a change are the ones that would flash. A new size starts over.
                        for (var f = 0; f < (before is null ? 60 : 12); f++)
                        {
                            var commands = device.BeginFrame();
                            renderer.RenderFrame(commands, data, scene.Camera, width, height, 1f / 60f, target);
                            if (f == 59 || before is not null && f < 4) readbacks.Add(Copy(commands, target, copy, 4));
                            device.EndFrame();
                        }
                        Assert.Equal(mode == OpaquePipelineMode.VisibilityBuffer, renderer.VisBufferActive);
                        for (var f = 0; f < 4; f++)
                        {
                            renderer.RenderFrame(device.BeginFrame(), data, scene.Camera, width, height, 1f / 60f, target);
                            device.EndFrame();
                        }
                        foreach (var readback in readbacks)
                        {
                            using (readback)
                            {
                                var mean = 0.0;
                                var words = Read(readback);
                                for (var i = 0; i < words.Length; i++)
                                {
                                    var value = BitConverter.UInt32BitsToSingle(words[i]);
                                    Assert.True(float.IsFinite(value), $"{quality}, {samples}, {mode}: a pixel holds {value}.");
                                    if (i % 4 < 3) mean += value;
                                }
                                mean /= words.Length * 0.75;
                                before ??= (float)mean;
                                Assert.True(Math.Abs(mean / before.Value - 1.0) < 0.02, $"{quality}, {width}x{height}, {samples} samples, {mode}: mean {mean:g4} after {before:g4}.");
                            }
                        }
                        var used = 0L;
                        foreach (var heap in device.MemoryStats) used += heap.DeviceLocal ? heap.SundexUsage : 0L;
                        if (round == 1) memory[step] = used;
                        if (round == 2) Assert.Equal(memory[step], used);
                        step++;
                    }
                }
        }
    });
}
