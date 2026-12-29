using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D;
using static Sundex.Engine.Tests.Render3DVisBufferPrerequisitesGpuTests;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Tests;

/// <summary>The same with 4 samples per pixel, and alpha-masked geometry seen from behind.</summary>
public partial class Render3DVisBufferGpuTests
{
    private static readonly Vector2[] SampleOffsets = [new(-0.125f, -0.375f), new(0.375f, -0.125f), new(-0.375f, 0.125f), new(0.125f, 0.375f)];

    /// <summary>Triangles of one color, motion and depth each, given in normalized device coordinates.</summary>
    /// <remarks>Where the renderer wants normals, they have <see cref="FlatNormal" /> and the roughness 0.4, as if the wind moved them.</remarks>
    private sealed class FlatTriangles : ICustomGeometry3D
    {
        /// <param name="Late">Drawn only in the late depth prepass, as if occlusion culling had hidden it wrongly.</param>
        public readonly record struct Triangle(Vector2 A, Vector2 B, Vector2 C, float Depth, Vector4 Color, Vector2 Motion, bool Late);

        private struct Push
        {
            public Vector2 A, B, C, Motion;
            public Vector4 Color;
            public float Depth;
        }

        private static readonly Lazy<ShaderBundle[]> Bundles = new(() =>
        [
            Compile("void fragmentMain() {}"),
            Compile("Output fragmentMain() { Output o; o.Color = Push.Color; o.Motion = Push.Motion; return o; }"),
            Compile($"float4 fragmentMain() : SV_Target0 {{ return float4({FlatNormal.X}, {FlatNormal.Y}, {FlatNormal.Z}, 2.4); }}"),
            Compile($"uint2 fragmentMain(float4 at : SV_Position) : SV_Target0 {{ return VisForwardPixel(float3({FlatNormal.X}, {FlatNormal.Y}, {FlatNormal.Z}), 0.4, true, at.z); }}", "import vis_forward;")
        ]);
        private readonly Pipeline _depth = DepthPipeline(0), _normals = DepthPipeline(2), _visFallback = DepthPipeline(3);

        private static Pipeline DepthPipeline(int bundle) => new(new PipelineDescription(new Shader(null, "flat-depth", Bundles.Value[bundle]), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual), Raster = new RasterState(CullMode.None)
        });
        private readonly Pipeline _forward = new(new PipelineDescription(new Shader(null, "flat-forward", Bundles.Value[1]), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.GreaterOrEqual), Raster = new RasterState(CullMode.None)
        });

        public required Triangle[] Triangles { get; init; }
        public bool HasVisFallbackDepth { get; init; }

        private static readonly string[] EngineShaders =
        [
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../Engine/Sundex.Engine/buildTransitive")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../Engine/Sundex.Render3D/Assets/Shaders"))
        ];

        private static ShaderBundle Compile(string fragment, string import = "")
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("sundex-vis-flat-").FullName, "flat.slang");
            File.WriteAllText(path, $$"""
                {{import}}
                struct FlatPush { float2 Corners[3]; float2 Motion; float4 Color; float Depth; };
                [[vk::push_constant]] ConstantBuffer<FlatPush> Push;

                [shader("vertex")]
                float4 vertexMain(uint id : SV_VertexID) : SV_Position { return float4(Push.Corners[id], Push.Depth, 1.0); }

                struct Output { float4 Color : SV_Target0; float2 Motion : SV_Target1; };

                [shader("fragment")]
                {{fragment}}
                """);
            return ShaderBundleCompiler.Compile(path, new ShaderCompileOptions { IncludeDirectories = EngineShaders });
        }

        private void Draw(ICommandList commands, Pipeline pipeline, bool? late)
        {
            commands.SetPipeline(pipeline);
            foreach (var t in Triangles)
            {
                if (late is not null && t.Late != late) continue;
                commands.PushConstants(new Push { A = t.A, B = t.B, C = t.C, Motion = t.Motion, Color = t.Color, Depth = t.Depth });
                commands.Draw(3);
            }
        }

        public void DrawDepth(ICommandList commands, in Render3DContext context) => Draw(commands, context.WritesNormalRoughness ? _normals : _depth, late: false);
        public void DrawVisFallbackDepth(ICommandList commands, in Render3DContext context) => Draw(commands, _visFallback, late: false);
        public void DrawDepthLate(ICommandList commands, in Render3DContext context) => Draw(commands, context.WritesNormalRoughness ? _normals : _depth, late: true);
        public void DrawForward(ICommandList commands, in Render3DContext context) => Draw(commands, _forward, late: null);
    }

    private static readonly Vector3 FlatNormal = new(0.6f, 0.48f, 0.64f);
    private const float BehindDepth = 0.1f / 3.6f, LateDepth = 0.1f / 1.1f;

    // One through the meshes, and one in front of them that only the late prepass draws.
    private static FlatTriangles CustomTriangles(bool visFallback = false) => new()
    {
        HasVisFallbackDepth = visFallback,
        Triangles =
        [
            new(new(-0.9f, -0.35f), new(0.85f, 0.1f), new(-0.2f, 0.95f), BehindDepth, new(0.2f, 0.9f, 0.4f, 1f), new(0.25f, 0.125f), false),
            new(new(0.05f, -0.8f), new(0.7f, -0.55f), new(0.25f, 0.33f), LateDepth, new(0.9f, 0.1f, 0.6f, 1f), new(-0.125f, 0.25f), true)
        ]
    };

    private static Action<ReferenceRenderer3D> Msaa(Action<ReferenceRenderer3D>? more = null) => renderer =>
    {
        renderer.Samples = 4;
        more?.Invoke(renderer);
    };

    /// <summary>What vis_classify_msaa has to make of a frame's samples.</summary>
    private sealed class Expected
    {
        public readonly uint[] Classes = new uint[Width * Height];
        public readonly int[] Interior = new int[8], Edges = new int[8];
        public int EdgePixels, Forward, Sky, Seams;
        public int Surfaces => Edges.Sum();
        // Per pixel, the sample of the largest surface, or -1 on the sky.
        public readonly int[] Main = new int[Width * Height];
        public readonly bool[] ForwardMain = new bool[Width * Height];

        public bool IsForward(Frame frame, int sample) =>
            frame.Samples.Depth[sample] > 0f && (frame.Vis[sample * 2] >> 28 is 0u or 15u || MathF.Abs(frame.Samples.Depth[sample] - LateDepth) < 1e-6f);

        public Expected(Frame frame)
        {
            for (var p = 0; p < Width * Height; p++)
            {
                var groups = new List<(uint Kind, (uint, uint) Id, uint Mask, float Nearest)>();
                for (var s = 0; s < 4; s++)
                {
                    var i = p * 4 + s;
                    var id = IsForward(frame, i) ? (15u << 28, 0u) : (frame.Vis[i * 2], frame.Vis[i * 2 + 1]);
                    if (id.Item1 == 0u) continue;
                    var at = groups.FindIndex(g => g.Id == id);
                    if (at < 0) groups.Add((id.Item1 >> 28, id, 1u << s, frame.Samples.Depth[i]));
                    else groups[at] = groups[at] with { Mask = groups[at].Mask | 1u << s, Nearest = MathF.Max(groups[at].Nearest, frame.Samples.Depth[i]) };
                }
                Main[p] = -1;
                if (groups.Count == 0)
                {
                    Sky++;
                    continue;
                }
                var main = groups.MaxBy(g => uint.PopCount(g.Mask) * 2f + g.Nearest);
                Main[p] = int.CreateChecked(uint.TrailingZeroCount(main.Mask));
                ForwardMain[p] = main.Kind == 15u;
                // Depth tells the surfaces of custom geometry apart.
                if (ForwardMain[p])
                {
                    var depths = frame.Samples.Depth.AsMemory(p * 4, 4);
                    var of = Enumerable.Range(0, 4).Where(s => (main.Mask & 1u << s) != 0u).ToList();
                    Main[p] = of.MaxBy(s => depths.Span[s] + 2f * of.Count(other => MathF.Abs(depths.Span[other] - depths.Span[s]) <= 0.02f * depths.Span[s]));
                }
                var special = ForwardMain[p] ? 1u << 6 : 0u;
                var shaded = groups.Where(g => g.Kind != 15u).ToList();
                Classes[p] = (uint)Main[p] << 4 | special;
                if (shaded.Count == 0) Forward++;
                else if (shaded.Count == 1 && shaded[0].Mask == 0xFu)
                {
                    Interior[shaded[0].Kind]++;
                    Classes[p] |= shaded[0].Kind;
                }
                else
                {
                    EdgePixels++;
                    foreach (var g in shaded) Edges[g.Kind]++;
                    var mask = shaded.Aggregate(0u, (m, g) => m | g.Mask);
                    if (mask == 0xFu && shaded.All(g => g.Id.Item1 == shaded[0].Id.Item1)) Seams++;
                    Classes[p] |= 1u << 7 | mask;
                }
            }
        }
    }

    /// <summary>The classes, dispatches and statistics are what the samples say, and nothing overflowed.</summary>
    private static Expected AssertClassified(Frame frame)
    {
        Assert.True(frame.Active);
        var expected = new Expected(frame);
        for (var p = 0; p < Width * Height; p++)
            if (expected.Classes[p] != frame.Samples.Classes[p])
                Assert.Fail($"Pixel ({p % Width}, {p / Width}) has class {frame.Samples.Classes[p]:x}, not {expected.Classes[p]:x}: " +
                            string.Join(", ", Enumerable.Range(p * 4, 4).Select(i => $"{frame.Vis[i * 2]:x} {frame.Vis[i * 2 + 1]:x} at {frame.Samples.Depth[i]}")));
        for (var kind = 1; kind < 8; kind++)
        {
            var d = frame.Dispatches.AsSpan(kind * 10, 10);
            Assert.Equal(((uint)expected.Interior[kind], (uint)expected.Edges[kind]), (d[7], d[9]));
            Assert.Equal(((d[7] + 63u) / 64u, (d[9] + 63u) / 64u), (d[0], d[3]));
            Assert.Equal(((uint)expected.Interior.AsSpan(0, kind).ToArray().Sum(), (uint)expected.Edges.AsSpan(0, kind).ToArray().Sum()), (d[6], d[8]));
        }
        var stats = new VisBufferStats
        {
            InteriorPixels = (uint)expected.Interior.Sum(), EdgePixels = (uint)expected.EdgePixels, PeakEdgePoolUsed = (uint)expected.Surfaces,
            ForwardFallbackPixels = (uint)expected.Forward, SkyPixels = (uint)expected.Sky, SeamPixels = (uint)expected.Seams
        };
        Assert.Equal(stats, frame.Stats);
        Log($"{100.0 * stats.EdgePixels / (Width * Height):f2} % edge pixels, {100.0 * stats.SeamPixels / (Width * Height):f2} % within one mesh, {(double)stats.PeakEdgePoolUsed / stats.EdgePixels:f2} surfaces each");
        return expected;
    }

    private static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    /// <summary>
    ///     Every sample has the color that Forward+ gives it: exactly on the sky and custom geometry, and as close as
    ///     <see cref="Compare" /> says elsewhere. Returns the differences on pixels of one surface and on edges.
    /// </summary>
    private static ((int Samples, float Max) Interior, (int Samples, float Max, double Mean) Edges) CompareSamples(Frame forward, Frame vis, Expected expected)
    {
        var back = ShowsBack(vis.Vis);
        var (interior, interiorMax, edges, edgeMax, edgeSum, edgeCount) = (0, 0f, 0, 0f, 0.0, 0);
        for (var p = 0; p < Width * Height; p++)
        for (var s = 0; s < 4; s++)
        {
            var i = p * 4 + s;
            var a = forward.Samples.Hdr.AsSpan(i * 4, 3);
            var b = vis.Samples.Hdr.AsSpan(i * 4, 3);
            if (vis.Samples.Depth[i] == 0f || expected.IsForward(vis, i))
            {
                if (!a.SequenceEqual(b))
                    Assert.Fail($"Sample {s} of ({p % Width}, {p / Width}), {(vis.Samples.Depth[i] == 0f ? "sky" : "custom geometry")}: {string.Join(' ', a.ToArray())} became {string.Join(' ', b.ToArray())}.");
                continue;
            }
            for (var c = 0; c < 3; c++) Assert.True(float.IsFinite(b[c]), $"({p % Width}, {p / Width}) holds {b[c]}.");
            if (back(p)) continue;
            var d = MathF.Max(MathF.Abs(a[0] - b[0]), MathF.Max(MathF.Abs(a[1] - b[1]), MathF.Abs(a[2] - b[2])));
            if ((vis.Samples.Classes[p] & 1u << 7) == 0u)
            {
                Assert.True(b.SequenceEqual(vis.Samples.Hdr.AsSpan(p * 16, 3)), $"The samples of ({p % Width}, {p / Width}) differ.");
                interiorMax = MathF.Max(interiorMax, d);
                if (d > MaxDifference) interior++;
            }
            else
            {
                edgeMax = MathF.Max(edgeMax, d);
                edgeSum += d;
                edgeCount++;
                if (d > MaxDifference) edges++;
            }
        }
        return ((interior, interiorMax), (edges, edgeMax, edgeSum / edgeCount));
    }

    /// <summary>Samples lie where vis_common places them, which is where Vulkan's standard positions are.</summary>
    [Fact]
    public void SamplePositions_AreTheStandardOnes() => RunOnGpu(8, device =>
    {
        Assert.SkipUnless(device.Capabilities is { SupportsMultisampledIds: true, SupportsSampleShading: true }, "No multisampled ids.");
        var path = Path.Combine(Directory.CreateTempSubdirectory("sundex-vis-positions-").FullName, "positions.slang");
        File.WriteAllText(path, """
            [shader("vertex")]
            float4 vertexMain(uint id : SV_VertexID) : SV_Position
            {
                return float4(float2((id << 1) & 2, id & 2) * 2.0 - 1.0, 0.0, 1.0);
            }

            [shader("fragment")]
            uint2 fragmentMain(float4 position : SV_Position, uint index : SV_SampleIndex) : SV_Target0
            {
                return uint2(asuint(position.x), asuint(position.y) + index);
            }
            """);
        using var shader = new Shader(null, "positions", ShaderBundleCompiler.Compile(path));
        using var copy = new Shader(null, "copy", Copies.Value[4]);
        using var target = new GPUTexture
        {
            Width = 8, Height = 8, Format = TextureFormat.Rg32Uint, Samples = 4,
            Usage = TextureUsage.RenderTarget | TextureUsage.Sampled, MipLevels = 1, MipmapMode = MipmapMode.Disabled
        };
        var colors = new ColorAttachments();
        colors[0] = new ColorAttachment(target, Vector4.Zero);
        var commands = device.BeginFrame();
        commands.BeginPass(new PassDescription { Colors = colors, ColorCount = 1 });
        commands.SetPipeline(new Pipeline(new PipelineDescription(shader, [], BlendMode.Opaque)));
        commands.Draw(3);
        commands.EndPass();
        using var readback = Copy(commands, target, copy, 2);
        device.EndFrame();
        for (var i = 0; i < 3; i++)
        {
            device.BeginFrame();
            device.EndFrame();
        }
        var words = Read(readback);
        for (var i = 0; i < 8 * 8 * 4; i++)
        {
            var position = new Vector2(BitConverter.UInt32BitsToSingle(words[i * 2]), BitConverter.UInt32BitsToSingle(words[i * 2 + 1] - (uint)(i % 4)));
            Assert.Equal(new Vector2(i / 4 % 8 + 0.5f, i / 32 + 0.5f) + SampleOffsets[i % 4], position);
        }
    });

    /// <summary>
    ///     Boxes a quarter of a pixel off the grid: each sample's id is known, so are the edges, and all samples of a textured face
    ///     have the color and motion of its pixels in Forward+.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MsaaFacingBoxes_HaveTheirEdges(bool disableMeshShaders) => WithoutMeshShaders(disableMeshShaders, () => RunOnGpu(64, device =>
    {
        const float shift = 0.25f;
        var faces = new List<Box2i>();
        TestScene Build(IGraphicsDevice d)
        {
            var scene = FacingScene(d, faces.Count == 0 ? faces : null);
            // 8 m away, as FacingScene has them.
            var perPixel = 16f * MathF.Tan(MathHelper.DegreesToRadians(30f)) / Height;
            return scene with { Step = f => scene.Camera.Position = new Vector3(((f - 5) * 4 - shift) * perPixel, shift * perPixel, 0f) };
        }
        var vis = Render(device, Build, OpaquePipelineMode.VisibilityBuffer, Msaa(r => r.UseJitter = false));
        var expected = AssertClassified(vis);
        var ring = 0;
        for (var p = 0; p < Width * Height; p++)
        {
            var covered = 0;
            for (var s = 0; s < 4; s++)
            {
                var at = new Vector2(p % Width + 0.5f, p / Width + 0.5f) + SampleOffsets[s] - new Vector2(shift);
                var face = faces.FindIndex(f => at.X > f.Min.X && at.X < f.Max.X && at.Y > f.Min.Y && at.Y < f.Max.Y);
                var id = vis.Vis[(p * 4 + s) * 2];
                Assert.Equal((face < 0 ? 0u : face == 2 ? 2u : 1u, face < 0 ? 0u : (uint)face), (id >> 28, id & 0xFFFFFFu));
                covered += face < 0 ? 0 : 1;
            }
            if (covered is > 0 and < 4)
            {
                ring++;
                Assert.Equal(1u << 7, vis.Samples.Classes[p] & 1u << 7);
            }
        }
        // Four faces of 128x96, each of which touches one more column and row, all around in part, but no sample of one corner.
        Assert.Equal(4 * (2 * (129 + 97 - 2) - 1), ring);
        Assert.True(expected.Seams > 4 * 90, "Expected the diagonals of the faces.");

        var forward = Render(device, Build, OpaquePipelineMode.ForwardPlus, Msaa(r => r.UseJitter = false));
        var ((interior, interiorMax), (edges, edgeMax, edgeMean)) = CompareSamples(forward, vis, expected);
        Log($"Samples above {MaxDifference}: {interior} inside, max {interiorMax:g3}; {edges} on edges, max {edgeMax:g3}, mean {edgeMean:g3}");
        Assert.True(interior == 0, $"{interior} samples differ by up to {interiorMax}.");
        // A surface that covers a part of a pixel is shaded in the middle of that part. Forward+ does it in the middle of the
        // pixel, though the surface may not be there.
        Assert.True(edgeMean < 0.02 && edgeMax < 0.2f);

        // All faces move the same. An edge pixel has their motion in full, and in Forward+ the share of its covered samples.
        var motion = forward.Velocity.AsSpan((60 * Width + 60) * 4, 2).ToArray();
        Assert.True(MathF.Abs(motion[0]) > 0.01f);
        for (var p = 0; p < Width * Height; p++)
        {
            var covered = Enumerable.Range(p * 4, 4).Count(i => vis.Vis[i * 2] != 0u);
            Assert.Equal(covered > 0 ? motion[0] : 0f, vis.Velocity[p * 4], 1e-5f);
            Assert.Equal(motion[0] * covered / 4f, forward.Velocity[p * 4], 1e-4f);
        }
    }));

    /// <summary>
    ///     Turned, curved, masked, skinned and LOD-changing meshes with custom geometry through them and in front, some of it from
    ///     the late depth prepass: classes and counts are exact, the sky and custom geometry are Forward+'s bit by bit, so are pixels
    ///     of one surface but for rounding, and the picture is close on edges.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void MsaaMixedScene_MatchesForward(bool disableMeshShaders, bool custom) => WithoutMeshShaders(disableMeshShaders, () => RunOnGpu(64, device =>
    {
        foreach (var detail in Enum.GetValues<Detail>())
        {
            TestScene Build(IGraphicsDevice d)
            {
                var scene = MixedScene(d, detail, withLods: true);
                if (custom) scene.Data.CustomGeometry.Add(CustomTriangles());
                return scene;
            }
            var configure = Msaa(r => r.CustomOcclusionCulling = custom ? CustomOcclusion.TwoPhase : CustomOcclusion.Off);
            var forward = Render(device, Build, OpaquePipelineMode.ForwardPlus, configure);
            var vis = Render(device, Build, OpaquePipelineMode.VisibilityBuffer, configure);
            var expected = AssertClassified(vis);
            Assert.True(expected.Interior[1] > 10000 && expected.Interior[2] > 300 && expected.Edges[1] > 1000 && expected.Edges[2] > 50 && expected.Sky > 500);
            Assert.True(custom == expected.Forward > 3000 && custom == expected.ForwardMain.Any(m => m));
            if (custom) // Ids that late geometry hides, on whole pixels and parts of them.
                Assert.True(Enumerable.Range(0, Width * Height * 4).Count(i => vis.Vis[i * 2] != 0u && expected.IsForward(vis, i)) > 1000);

            var ((interior, interiorMax), (edges, edgeMax, edgeMean)) = CompareSamples(forward, vis, expected);
            Log($"{detail}, samples above {MaxDifference}: {interior} inside, max {interiorMax:g3}; {edges} on edges, max {edgeMax:g3}, mean {edgeMean:g3}");
            var (pixels, max, mean, where) = Compare(forward.Hdr, vis.Hdr, skip: ShowsBack(vis.Vis));
            Log($"{detail}, resolved: {pixels} pixels above {MaxDifference}, max {max:g3}, mean {mean:g3}. {where}");
            var (insideShare, edgeLimit, pixelShare, meanLimit) = detail switch
            {
                Detail.None => (0.0, 5e-4, 0.005, 5e-5), Detail.Smooth => (0.002, 5e-3, 0.04, 3e-4), _ => (0.04, 0.015, 0.1, 6e-4)
            };
            Assert.True(interior <= Width * Height * 4 * insideShare && edgeMean < edgeLimit && pixels < Width * Height * pixelShare && mean < meanLimit, "The picture is too far from Forward+'s.");
            CompareMotion(forward, vis, expected);
        }

        static void CompareMotion(Frame forward, Frame vis, Expected expected)
        {
            var (worst, at) = (0f, 0);
            for (var p = 0; p < Width * Height; p++)
            {
                var (x, y) = (vis.Velocity[p * 4], vis.Velocity[p * 4 + 1]);
                if (expected.ForwardMain[p])
                {
                    var late = MathF.Abs(vis.Samples.Depth[p * 4 + expected.Main[p]] - LateDepth) < 1e-6f;
                    Assert.Equal(late ? (-0.125f, 0.25f) : (0.25f, 0.125f), (x, y));
                }
                else if (expected.Main[p] < 0) Assert.Equal((0f, 0f), (x, y));
                else if ((vis.Samples.Classes[p] & 1u << 7) == 0u)
                {
                    var d = MathF.Max(MathF.Abs(x - forward.Velocity[p * 4]), MathF.Abs(y - forward.Velocity[p * 4 + 1]));
                    if (d > worst) (worst, at) = (d, p);
                }
            }
            Assert.True(worst < 1e-4f, $"Motion differs by {worst} at ({at % Width}, {at / Width}).");
        }
    }));

    /// <summary>
    ///     Pixels that find no room are shaded once, as the largest of their surfaces that compute shades, and show the very color
    ///     that this surface has when there is room. The next frames have room for all.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(1000, false)]
    [InlineData(1000, true)]
    public void EdgesWithoutRoom_AreShadedOnce_AndGetRoomLater(int room, bool custom) => RunOnGpu(64, device =>
    {
        TestScene Build(IGraphicsDevice d)
        {
            var scene = MixedScene(d, Detail.All, withLods: true);
            if (custom) scene.Data.CustomGeometry.Add(CustomTriangles());
            return scene;
        }
        Action<ReferenceRenderer3D> Configure(int samples) => Msaa(r =>
        {
            r.VisInitialEdgeSamples = samples;
            r.CustomOcclusionCulling = custom ? CustomOcclusion.TwoPhase : CustomOcclusion.Off;
        });
        var full = Render(device, Build, OpaquePipelineMode.VisibilityBuffer, Configure(0), frames: 1);
        var expected = AssertClassified(full);
        var small = Render(device, Build, OpaquePipelineMode.VisibilityBuffer, Configure(room), frames: 1);
        Assert.Equal(full.Vis, small.Vis);
        Assert.Equal((uint)expected.Surfaces, small.Stats.PeakEdgePoolUsed);
        Assert.Equal((uint)expected.EdgePixels, small.Stats.EdgePixels + small.Stats.EdgePoolOverflowPixels);
        Assert.Equal(full.Stats.InteriorPixels + small.Stats.EdgePoolOverflowPixels, small.Stats.InteriorPixels);
        var placed = Enumerable.Range(1, 7).Sum(kind => (int)small.Dispatches[kind * 10 + 9]);
        // A pixel needs at most 4 places, and only the one at the end can be left out for less than that.
        Assert.InRange(placed, Math.Max(room - 3, 0), room);
        Assert.True(small.Stats.EdgePoolOverflowPixels > expected.EdgePixels / 2);

        // Forward+ has some on the outlines of far spheres. Which pixels find room changes from run to run.
        var forward = Render(device, Build, OpaquePipelineMode.ForwardPlus, Configure(0), frames: 1);
        var blackBefore = 0;
        for (var i = 0; i < Width * Height * 4; i++)
            if (forward.Samples.Hdr[i * 4] + forward.Samples.Hdr[i * 4 + 1] + forward.Samples.Hdr[i * 4 + 2] <= 1e-4f) blackBefore++;
        var (overflowed, black) = (0, 0);
        for (var p = 0; p < Width * Height; p++)
        {
            var pixelClass = small.Samples.Classes[p];
            var lost = (expected.Classes[p] & 1u << 7) != 0u && (pixelClass & 1u << 7) == 0u;
            if (!lost) Assert.Equal(expected.Classes[p], pixelClass);
            var shown = (int)(pixelClass >> 4 & 3u);
            if (lost)
            {
                overflowed++;
                Assert.Equal((1u << 6, full.Vis[(p * 4 + shown) * 2] >> 28), (pixelClass & 1u << 6, pixelClass & 0xFu));
                if (!expected.ForwardMain[p]) Assert.Equal(expected.Main[p], shown);
            }
            for (var i = p * 4; i < p * 4 + 4; i++)
            {
                var shadedHere = full.Samples.Depth[i] > 0f && !expected.IsForward(full, i);
                // Of a lost pixel, the sky and the forward pass still draw their own samples.
                var from = lost && shadedHere ? p * 4 + shown : i;
                var a = full.Samples.Hdr.AsSpan(from * 4, 3);
                var b = small.Samples.Hdr.AsSpan(i * 4, 3);
                // The pool and the picture round to halves in their own ways.
                for (var c = 0; c < 3; c++) Assert.True(MathF.Abs(a[c] - b[c]) <= a[c] * (lost ? 1f / 1024f : 0f), $"Sample {i % 4} of ({p % Width}, {p / Width}): {string.Join(' ', b.ToArray())} instead of {string.Join(' ', a.ToArray())}.");
                if (!shadedHere) continue;
                Assert.True(float.IsFinite(b[0] + b[1] + b[2]), $"({p % Width}, {p / Width}) isn't finite.");
                if (b[0] + b[1] + b[2] <= 1e-4f) black++;
            }
        }
        Assert.Equal(small.Stats.EdgePoolOverflowPixels, (uint)overflowed);
        Assert.True(black <= blackBefore, $"{black} samples are black, and {blackBefore} in Forward+.");
        Log($"Black samples: {black}, Forward+ {blackBefore}");
        Log($"Room for {room} of {expected.Surfaces}: {overflowed} of {expected.EdgePixels} edge pixels without");

        // The CPU hears of frame 0 in frame 2.
        var grown = Render(device, Build, OpaquePipelineMode.VisibilityBuffer, Configure(room), frames: 3);
        var never = Render(device, Build, OpaquePipelineMode.VisibilityBuffer, Configure(0), frames: 3);
        Assert.Equal(0u, grown.Stats.EdgePoolOverflowPixels);
        Assert.Equal(never.Stats, grown.Stats);
        Assert.Equal(never.Samples.Hdr, grown.Samples.Hdr);
        Assert.Equal(never.Velocity, grown.Velocity);
    });

    /// <summary>
    ///     A masked sheet seen from behind looks like the same sheet made to face the camera. Forward+ doesn't turn the normal: its
    ///     back is lit as its front is. The sheet fades, so it has holes.
    /// </summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 4)]
    [InlineData(true, 1)]
    [InlineData(true, 4)]
    public void BackOfMaskedSheet_IsLitAsATurnedSheet(bool disableMeshShaders, int samples) => WithoutMeshShaders(disableMeshShaders, () => RunOnGpu(64, device =>
    {
        TestScene Build(IGraphicsDevice d, bool facing)
        {
            // Only the box's back, which points away from the camera.
            var mesh = ProceduralSceneBuilder.CreateBoxMesh(2f, 1.5f, 1f);
            mesh.Indices = facing ? [4, 6, 5, 4, 7, 6] : [4, 5, 6, 4, 6, 7];
            mesh.Submeshes = [mesh.Submeshes[0] with { IndexCount = 6 }];
            if (facing) mesh.Normals.AsSpan(4, 4).Fill(CookedMesh.EncodeOctahedral(Vector3.UnitZ));
            mesh.BuildMeshlets();
            // Else the mesh path leaves out a meshlet that shows its back only, masked or not, in Forward+ too.
            mesh.Meshlets[0].ConeCutoff = 1f;
            var materials = new MaterialTable();
            var sheet = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.6f, 0.4f, 0.3f, 1f), AlphaMode = MaterialAlphaMode.Mask, AlphaCutoff = 0.5f, EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f),
                DitherFade = 0.3f
            });
            var data = new Scene3DData
            {
                MeshPool = new MeshPool(), OpaqueScene = new GpuScene(16), TransparentScene = new GpuScene(16), Materials = materials, Lights = Lights(), Textures = []
            };
            data.Lights.AddPointLight(new Vector3(0.5f, 0.3f, -2f), 5f, new Vector3(1f, 0.6f, 0.3f), 0.8f);
            // The mirrored one shows its other side.
            for (var i = 0; i < 2; i++)
                data.OpaqueScene.AddInstance(Matrix4.CreateScale(1 - i * 2, 1f, 1f) * Matrix4.CreateRotationY(0.3f) * Matrix4.CreateTranslation(i * 2.2f - 1.1f, 0f, -3f), data.MeshPool.Add(mesh), sheet);
            var camera = new PerspectiveCamera(Vector3.Zero, new Vector2i(Width, Height)) { NearPlane = 0.1f, FieldOfViewY = MathHelper.DegreesToRadians(60f) };
            camera.LookAt(-Vector3.UnitZ);
            return new TestScene(data, camera);
        }
        Frame Draw(bool facing, OpaquePipelineMode mode) => Render(device, d => Build(d, facing), mode, r => (r.Samples, r.AmbientOcclusion) = (samples, false));
        var (back, front) = (Draw(false, OpaquePipelineMode.VisibilityBuffer), Draw(true, OpaquePipelineMode.VisibilityBuffer));
        Assert.True(back.Active && back.Stats.InteriorPixels > 10000);
        Assert.Equal(back.Stats, front.Stats);
        for (var i = 0; i < back.Vis.Length; i += 2)
        {
            Assert.Equal(back.Vis[i], back.Vis[i] == 0u ? front.Vis[i] : front.Vis[i] ^ 1u << 26);
            if (back.Vis[i] != 0u) Assert.Equal(back.Vis[i] & 0xFFFFFFu, back.Vis[i] >> 26 & 1u);
        }
        AssertSame(front.Hdr, back.Hdr, "Back and turned sheet");
        var turned = ShowsBack(front.Vis);
        var forwardFront = Draw(true, OpaquePipelineMode.ForwardPlus);
        // Each sample, as the resolve mixes neighboring pixels.
        if (samples == 1) AssertSame(forwardFront.Hdr, front.Hdr, "Front and Forward+", skip: turned);
        else AssertSame(forwardFront.Samples.Hdr, front.Samples.Hdr, "Front and Forward+", skip: i => turned(i / 4) || (front.Samples.Classes[i / 4] & 1u << 7) != 0u);
        var forward = Compare(Draw(false, OpaquePipelineMode.ForwardPlus).Hdr, back.Hdr);
        Log($"Back and Forward+: {forward.Pixels} pixels above {MaxDifference}, max {forward.Max:g3}");
        Assert.True(forward.Pixels > 5000, "Forward+ turns the normals now: compare the backs too (ShowsBack).");
    }));

    /// <summary>What the upscaler gets and makes, from half as many pixels, with glass for the reactive mask.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Upscaler_GetsTheSameInputs(bool withMips) => RunOnGpu(64, device =>
    {
        var detail = withMips ? Detail.All : Detail.None;
        TestScene Build(IGraphicsDevice d)
        {
            var scene = MixedScene(d, detail, withLods: true);
            var glass = scene.Data.Materials.Add(new MaterialRecord { BaseColorFactor = new Vector4(0.3f, 0.8f, 0.9f, 0.5f), AlphaMode = MaterialAlphaMode.Blend, EmissiveAndRoughness = new Vector4(2f, 0.5f, 0f, 0.3f) });
            scene.Data.TransparentScene.AddInstance(Matrix4.CreateTranslation(0.3f, 1.2f, -2.5f), scene.Data.MeshPool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 0.1f)), glass);
            return scene;
        }
        // What samples are asked for doesn't count: the upscaler wants one.
        var configure = Msaa(r => (r.Upscaler, r.RenderScale) = (Upscaler.Fsr3, 0.5f));
        var forward = Render(device, Build, OpaquePipelineMode.ForwardPlus, configure, frames: 12);
        Assert.SkipWhen(forward.Reactive.Length == 0, "No FSR 3.");
        var vis = Render(device, Build, OpaquePipelineMode.VisibilityBuffer, configure, frames: 12);
        Assert.True(vis.Active);
        Assert.True(vis.Vis.Length < Width * Height);
        Assert.True(forward.Reactive.Where((_, i) => i % 4 == 0).Count(v => v > 0.05f) > 500, "Expected a reactive mask.");
        // The masked box, whose back differs, and what the upscaler spreads it to.
        var (w, h) = (Width / 2, vis.Vis.Length / 2 / (Width / 2));
        var masked = new bool[w * h];
        for (var i = 0; i < w * h; i++)
            if (vis.Vis[i * 2] >> 28 == 2u)
                for (var y = Math.Max(i / w - 10, 0); y <= Math.Min(i / w + 10, h - 1); y++)
                for (var x = Math.Max(i % w - 10, 0); x <= Math.Min(i % w + 10, w - 1); x++)
                    masked[y * w + x] = true;
        foreach (var (what, a, b, share) in new[]
                 {
                     ("Motion", forward.Velocity, vis.Velocity, 0.0), ("Reactive mask", forward.Reactive, vis.Reactive, detail == Detail.None ? 0.0 : 0.04),
                     ("Upscaled", forward.Hdr, vis.Hdr, detail == Detail.None ? 0.0 : 0.1)
                 })
        {
            var (pixels, max, mean, _) = Compare(a, b, skip: p => a.Length / 4 == Width * Height && masked[Math.Min(p / Width / 2, h - 1) * w + Math.Min(p % Width / 2, w - 1)]);
            var report = $"{what}, {detail}: {pixels} of {a.Length / 4} pixels above {MaxDifference}, max {max:g3}, mean {mean:g3}";
            Log(report);
            Assert.True(pixels <= a.Length / 4 * share, report);
        }
    });

    /// <summary>Sizes, sample counts and modes change while running, and give the memory back that they no longer need.</summary>
    [Fact]
    public void ResizingAndSwitching_KeepsNoMemory() => RunOnGpu(64, device =>
    {
        var scene = MixedScene(device, Detail.All, withLods: true);
        using var data = scene.Data;
        data.CustomGeometry.Add(CustomTriangles());
        using var renderer = new ReferenceRenderer3D(device) { RtGiQuality = RtGiQuality.Off, LinearHdrOutput = true };
        var first = new Dictionary<(int, int, OpaquePipelineMode), long>();
        for (var round = 0; round < 3; round++)
            foreach (var (width, height) in new[] { (1920, 1080), (317, 243), (1283, 721) })
                foreach (var samples in new[] { 4, 1, 2 })
                    foreach (var mode in Enum.GetValues<OpaquePipelineMode>())
                    {
                        (renderer.Samples, renderer.OpaquePipeline) = (samples, mode);
                        scene.Camera.Viewport = new Vector2i(width, height);
                        using var target = new GPUTexture
                        {
                            Width = width, Height = height, Format = TextureFormat.Rgba16Float, Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                            MipLevels = 1, MipmapMode = MipmapMode.Disabled
                        };
                        for (var f = 0; f < 6; f++)
                        {
                            scene.Step!(f);
                            renderer.RenderFrame(device.BeginFrame(), data, scene.Camera, width, height, 1f / 60f, target);
                            device.EndFrame();
                        }
                        var active = mode == OpaquePipelineMode.VisibilityBuffer && samples != 2;
                        Assert.Equal(active, renderer.VisBufferActive);
                        var stats = renderer.LastVisBufferStats;
                        Assert.Equal(active ? (uint)(width * height) : 0u, stats.InteriorPixels + stats.EdgePixels + stats.ForwardFallbackPixels + stats.SkyPixels);
                        Assert.Equal((active && samples == 4, 0u), (stats.EdgePixels > 0u, stats.EdgePoolOverflowPixels));
                        var used = 0L;
                        foreach (var heap in device.MemoryStats) used += heap.DeviceLocal ? heap.SundexUsage : 0L;
                        if (round == 0) Log($"{width}x{height}, {samples} samples, {mode}: {used / 1048576.0:f1} MB");
                        // Round 0 still creates caches and shadow maps.
                        if (round == 1) first[(width, samples, mode)] = used;
                        if (round == 2) Assert.Equal(first[(width, samples, mode)], used);
                    }
    });
}
