using OpenTK.Mathematics;
using Sundex.Cook;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using Sundex.Render3D;
using Sundex.Render3D.Animation;
using static Sundex.Engine.Tests.Render3DVisBufferPrerequisitesGpuTests;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Tests;

/// <summary>glTF shaded in compute from the visibility buffer, against the same frames from Forward+.</summary>
[Collection("VulkanGpu")]
public partial class Render3DVisBufferGpuTests
{
    private const int Width = 317, Height = 243;
    private const float MaxDifference = 1e-3f;

    /// <summary>What to draw. <paramref name="Step" /> runs before each frame, with its number.</summary>
    private sealed record TestScene(Scene3DData Data, PerspectiveCamera Camera, Action<int>? Step = null);

    /// <summary>A frame read back: linear color and motion, and with the visibility buffer what is in that and in the dispatches.</summary>
    /// <param name="Samples">Multisampled, the color of each sample, and with the visibility buffer their depth and the pixels' classes.</param>
    /// <param name="Normals">With indirect light, the normals and roughness it is found for, and multisampled the depth they are at.</param>
    private sealed record Frame(float[] Hdr, float[] Velocity, uint[] Vis, uint[] Dispatches, VisBufferStats Stats, bool Active,
        (float[] Hdr, float[] Depth, uint[] Classes) Samples, float[] Reactive, float[] Normals, float[] DominantDepth);

    private static readonly Lazy<ShaderBundle[]> Copies = new(() => [CopyShader("float4"), CopyShader("uint2"), CopyShader("uint"),
        CopyShader("float4", 4), CopyShader("uint2", 4), CopyShader("float", 4)]);

    private static ShaderBundle CopyShader(string type, int samples = 1)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("sundex-vis-copy-").FullName, "copy.slang");
        File.WriteAllText(path, $$"""
            [[vk::binding(2, 0)]] {{(type == "uint" ? "[[vk::image_format(\"r8ui\")]] " : "")}}{{(samples == 1 ? "Texture2D" : "Sampler2DMS")}}<{{type}}> Source;
            [[vk::binding(3, 0)]] RWStructuredBuffer<{{type}}> Values;

            [shader("compute")]
            [numthreads(8, 8, 1)]
            void computeMain(uint2 id : SV_DispatchThreadID)
            {
                uint2 size;
                {{(samples == 1
                    ? "Source.GetDimensions(size.x, size.y); if (all(id < size)) Values[id.y * size.x + id.x] = Source.Load(int3(int2(id), 0));"
                    : "uint n; Source.GetDimensions(size.x, size.y, n); if (all(id < size)) for (uint s = 0; s < n; s++) Values[(id.y * size.x + id.x) * n + s] = Source.Load(int2(id), int(s));")}}
            }
            """);
        return ShaderBundleCompiler.Compile(path, new ShaderCompileOptions { VulkanOnly = true });
    }

    private static ReadbackBuffer Copy(ICommandList commands, GPUTexture texture, Shader shader, int words)
    {
        using var values = new GpuOnlyBuffer(BufferUsage.Storage, texture.Width * texture.Height * texture.Samples * words * sizeof(uint));
        var readback = new ReadbackBuffer(values.Capacity);
        commands.SetComputePipeline(new ComputePipeline(shader));
        commands.SetTexture(2, texture, Sampler.NearestClamp);
        commands.SetStorageBuffer(3, values, writable: true);
        commands.Dispatch((texture.Width + 7) / 8, (texture.Height + 7) / 8);
        commands.CopyToReadback(values, 0, readback, readback.ByteSize);
        return readback;
    }

    /// <summary>Draws the same frames of the scene in one mode and reads the last one back.</summary>
    private static Frame Render(IGraphicsDevice device, Func<IGraphicsDevice, TestScene> build, OpaquePipelineMode mode,
        Action<ReferenceRenderer3D>? configure = null, int frames = 6, Func<ICommandList, ICommandList>? wrap = null)
    {
        var scene = build(device);
        using var data = scene.Data;
        using var renderer = new ReferenceRenderer3D(device)
        {
            OpaquePipeline = mode, LinearHdrOutput = true, UseJitter = true, Samples = 1, RtGiQuality = RtGiQuality.Off,
            AmbientOcclusion = true, BentNormals = true,
            // Two runs of Forward+ don't agree on them either: their dispatches overlap.
            ContactShadows = false
        };
        configure?.Invoke(renderer);
        var copies = Copies.Value.Select((bundle, i) => new Shader(null, $"copy{i}", bundle)).ToArray();
        var (width, height) = scene.Camera.Viewport;
        using var target = new GPUTexture
        {
            Width = width, Height = height, Format = TextureFormat.Rgba16Float,
            Usage = TextureUsage.RenderTarget | TextureUsage.Sampled, MipLevels = 1, MipmapMode = MipmapMode.Disabled
        };
        VisBufferStats stats = default;
        ReadbackBuffer? hdr = null, velocity = null, vis = null, dispatches = null, sampleColor = null, sampleDepth = null, classes = null, reactive = null, normals = null, dominant = null;
        for (var f = 0; f < frames + 4; f++)
        {
            if (f < frames) scene.Step?.Invoke(f);
            var commands = device.BeginFrame();
            // The later ones only wait for the readbacks.
            renderer.RenderFrame(wrap?.Invoke(commands) ?? commands, data, scene.Camera, width, height, 1f / 60f, target);
            if (f == frames - 1)
            {
                hdr = Copy(commands, target, copies[0], 4);
                velocity = Copy(commands, renderer.LastVelocityTexture!, copies[0], 4);
                if (renderer.ScreenSpaceGi || renderer.RtGiQuality > RtGiQuality.CacheOnly) normals = Copy(commands, renderer.RtFinalGather!.NormalRoughnessResolved, copies[0], 4);
                if (renderer.DominantDepthTexture is { } depth) dominant = Copy(commands, depth, copies[0], 4);
                var multisampled = renderer.Samples > 1 && renderer.ActiveUpscaler == Upscaler.Off;
                if (renderer.ActiveUpscaler != Upscaler.Off) reactive = Copy(commands, renderer.ReactiveTexture!, copies[0], 4);
                if (multisampled) sampleColor = Copy(commands, renderer.MultisampledColor!, copies[3], 4);
                if (renderer.VisBufferActive)
                {
                    vis = Copy(commands, renderer.VisBufferTexture!, copies[multisampled ? 4 : 1], 2);
                    if (multisampled)
                    {
                        sampleDepth = Copy(commands, renderer.VisDepthTexture!, copies[5], 1);
                        classes = Copy(commands, renderer.VisPixelClasses!, copies[2], 1);
                    }
                    dispatches = new ReadbackBuffer(renderer.VisDispatches!.Capacity);
                    commands.CopyToReadback(renderer.VisDispatches!, 0, dispatches, dispatches.ByteSize);
                }
            }
            device.EndFrame();
            if (f == frames + 1) stats = renderer.LastVisBufferStats;
        }

        foreach (var copy in copies) copy.Dispose();
        return new Frame(Floats(hdr), Floats(velocity), Words(vis), Words(dispatches), stats, renderer.VisBufferActive,
            (Floats(sampleColor), Floats(sampleDepth), Words(classes)), Floats(reactive), Floats(normals), Floats(dominant));

        static uint[] Words(ReadbackBuffer? buffer)
        {
            using (buffer) return buffer is null ? [] : Read(buffer);
        }

        static float[] Floats(ReadbackBuffer? buffer) => Array.ConvertAll(Words(buffer), BitConverter.UInt32BitsToSingle);
    }

    /// <summary>How many pixels have a channel more than <see cref="MaxDifference" /> apart, and the largest and mean difference.</summary>
    /// <param name="skip">Leaves out pixels, by their place in the picture.</param>
    private static (int Pixels, float Max, double Mean, string Where) Compare(float[] a, float[] b, uint[]? vis = null, Predicate<int>? skip = null)
    {
        var (pixels, max, sum) = (0, 0f, 0.0);
        var byInstance = new SortedDictionary<int, (int Count, float Max, int At)>();
        for (var p = 0; p < a.Length / 4; p++)
        {
            if (skip?.Invoke(p) == true) continue;
            var d = 0f;
            for (var c = 0; c < 3; c++)
            {
                var difference = MathF.Abs(a[p * 4 + c] - b[p * 4 + c]);
                d = MathF.Max(d, float.IsNaN(difference) ? float.PositiveInfinity : difference);
            }
            sum += d;
            max = MathF.Max(max, d);
            if (d <= MaxDifference) continue;
            pixels++;
            if (vis is null) continue;
            var instance = vis[p * 2] >> 28 is 1u or 2u ? (int)(vis[p * 2] & 0xFFFFFFu) : -1;
            var old = byInstance.GetValueOrDefault(instance);
            byInstance[instance] = (old.Count + 1, MathF.Max(old.Max, d), d > old.Max ? p : old.At);
        }
        return (pixels, max, sum / (a.Length / 4),
            string.Join(", ", byInstance.Select(i => $"instance {i.Key}: {i.Value.Count} px, max {i.Value.Max:g3} at ({i.Value.At % Width}, {i.Value.At / Width})")));
    }

    // The visibility buffer turns the normals of masked triangles seen from behind, as the ray tracing and the normals before
    // the lighting do. Forward+ lights them like their front (BackOfMaskedSheet_IsLitAsATurnedSheet).
    private static Predicate<int> ShowsBack(uint[] vis) => p =>
    {
        var samples = vis.Length / (Width * Height * 2);
        for (var s = p * samples; s < (p + 1) * samples; s++)
            if (vis[s * 2] >> 26 == 2u << 2 || vis[s * 2] >> 26 == (2u << 2 | 2u)) return true;
        return false;
    };

    private static void AssertSame(float[] expected, float[] actual, string what, uint[]? vis = null, Predicate<int>? skip = null)
    {
        var (pixels, max, _, where) = Compare(expected, actual, vis, skip);
        TestContext.Current.TestOutputHelper?.WriteLine($"{what}: {pixels} pixels above {MaxDifference}, max {max:g3}. {where}");
        Assert.True(pixels == 0, $"{what}: {pixels} pixels differ by more than {MaxDifference}, by up to {max:g3}. {where}");
    }

    /// <summary>The counts in the dispatches and statistics are those of the visibility buffer's pixels.</summary>
    private static void AssertCounts(Frame frame)
    {
        Assert.True(frame.Active);
        var kinds = new int[16];
        for (var p = 0; p < Width * Height; p++) kinds[frame.Vis[p * 2] >> 28]++;
        for (var kind = 1; kind <= 2; kind++)
        {
            var gltf = frame.Dispatches.AsSpan(kind * 10, 10);
            Assert.Equal((uint)kinds[kind], gltf[7]);
            Assert.Equal(((uint)kinds[kind] + 63u) / 64u, gltf[0]);
            Assert.Equal((kinds[kind] == 0 ? 0u : 1u, 1u, kind == 1 ? 0u : (uint)kinds[1]), (gltf[1], gltf[2], gltf[6]));
        }
        Assert.Equal((uint)(kinds[1] + kinds[2]), frame.Stats.InteriorPixels);
        Assert.Equal((0u, 0), (frame.Stats.ForwardFallbackPixels, kinds[15]));
        Assert.Equal((uint)kinds[0], frame.Stats.SkyPixels);
        for (var p = 0; p < Width * Height; p++)
            if (frame.Vis[p * 2] >> 28 == 0u) Assert.Equal((0u, 0u), (frame.Vis[p * 2], frame.Vis[p * 2 + 1]));
    }

    private static GPUTexture Texture(IGraphicsDevice device, List<GPUTexture> textures, int size, bool mips, bool srgb, Func<int, int, Vector4> color)
    {
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var c = color(x, y);
            for (var i = 0; i < 4; i++) pixels[(y * size + x) * 4 + i] = (byte)Math.Clamp(c[i] * 255f + 0.5f, 0f, 255f);
        }
        var texture = new GPUTexture
        {
            Width = size, Height = size, Format = srgb ? TextureFormat.Rgba8Srgb : TextureFormat.Rgba8Unorm,
            MipmapMode = mips ? MipmapMode.Enabled : MipmapMode.Disabled
        };
        texture.QueueUpload(0, 0, pixels);
        device.RegisterBindless(texture);
        textures.Add(texture);
        return texture;
    }

    /// <summary>
    ///     Boxes whose front faces are squares of whole pixels: hardware derivatives are exact on them, so textures with mips,
    ///     decals, shadows and lamps have to match everywhere. Returns also the pixel rectangle of each.
    /// </summary>
    private static TestScene FacingScene(IGraphicsDevice device, List<Box2i>? faces)
    {
        const float distance = 8f;
        var textures = new List<GPUTexture>();
        var materials = new MaterialTable();
        var pool = new MeshPool();
        var opaque = new GpuScene(16);
        var checker = Texture(device, textures, 256, true, true, (x, y) => ((x >> 1 ^ y >> 1) & 1) == 0 ? new Vector4(0.9f, 0.5f, 0.3f, 1f) : new Vector4(0.2f, 0.4f, 0.7f, 1f));
        // Leans one way everywhere, so the geometric specular antialiasing has nothing to do.
        var tilt = Texture(device, textures, 64, true, false, (_, _) => new Vector4(0.65f, 0.4f, 0.95f, 1f));
        var rough = Texture(device, textures, 128, true, false, (x, y) => new Vector4(0f, 0.4f + 0.5f * (x % 16) / 16f, (y >> 3 & 1) * 0.5f, 1f));
        var cutout = Texture(device, textures, 64, true, true, (x, y) => new Vector4(0.3f, 0.6f, 0.2f, ((x >> 4 ^ y >> 4) & 1) == 0 ? 1f : 0f));
        uint[] ids =
        [
            materials.Add(new MaterialRecord { BaseColorFactor = Vector4.One, BaseColorTex = MaterialRecord.Texture(checker), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f) }),
            materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.6f, 0.6f, 0.6f, 1f), NormalTex = MaterialRecord.Texture(tilt), MrTex = MaterialRecord.Texture(rough),
                MetallicFactor = 1f, EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            }),
            materials.Add(new MaterialRecord
            {
                BaseColorFactor = Vector4.One, BaseColorTex = MaterialRecord.Texture(cutout), AlphaMode = MaterialAlphaMode.Mask, AlphaCutoff = 0.5f,
                EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.8f)
            }),
            materials.Add(new MaterialRecord { BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, 1f), EmissiveAndRoughness = new Vector4(0.1f, 0.2f, 0.05f, 0.5f) })
        ];
        var camera = new PerspectiveCamera(Vector3.Zero, new Vector2i(Width, Height)) { NearPlane = 0.1f, FieldOfViewY = MathHelper.DegreesToRadians(60f) };
        camera.LookAt(new Vector3(0f, 0f, -1f));
        var perPixel = 2f * distance * MathF.Tan(MathHelper.DegreesToRadians(30f)) / Height;
        for (var i = 0; i < 4; i++)
        {
            var face = Box2i.FromSize(new Vector2i(20 + i % 2 * 145, 15 + i / 2 * 113), new Vector2i(128, 96));
            faces?.Add(face);
            var middle = (face.Min + face.Max).ToVector2() * 0.5f;
            var center = new Vector3((middle.X - Width * 0.5f) * perPixel, (Height * 0.5f - middle.Y) * perPixel, -distance);
            opaque.AddInstance(Matrix4.CreateTranslation(center), pool.Add(ProceduralSceneBuilder.CreateBoxMesh(128 * perPixel, 96 * perPixel, 1e-4f)), ids[i]);
        }

        var lights = Lights();
        lights.AddPointLight(new Vector3(0.5f, 0.3f, -6f), 5f, new Vector3(1f, 0.6f, 0.3f), 0.8f);
        var data = new Scene3DData
        {
            MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(16), Materials = materials, Lights = lights, Textures = textures
        };
        // Its box points along Y. It lies on a rough box only: the visibility buffer leaves the change of decals' normals out of
        // the specular antialiasing.
        data.Decals.AddDecal(Matrix4.CreateScale(3f, 2f, 3f) * Matrix4.CreateRotationX(MathHelper.PiOver2) * Matrix4.CreateTranslation(-2f, 1.5f, -distance),
            Vector4.One, checker.BindlessIndex, tilt.BindlessIndex);
        // Sideways, so the front faces stay on whole pixels but move.
        return new TestScene(data, camera, f => camera.Position = new Vector3((f - 5) * 4 * perPixel, 0f, 0f));
    }

    private static LightTable Lights() => new()
    {
        SunDirection = Vector3.Normalize(new Vector3(-0.4f, -0.6f, -0.5f)), SunIntensity = 1.2f, AmbientIntensity = 0.3f
    };

    /// <summary>How much a scene shows of the derivatives, which Forward+ has from the hardware for 2x2 pixels at a time and the visibility buffer for each.</summary>
    private enum Detail
    {
        /// <summary>
        ///     Nothing: rough surfaces of one color, with normal maps that lean one way, and no sun, whose shadow map can tell two
        ///     nearly equal places apart. <see cref="FacingScene" /> has these.
        /// </summary>
        None,

        /// <summary>
        ///     A little: rough surfaces with even color ramps without mips. The anisotropic filter averages over a pixel's footprint,
        ///     which depends on the derivatives, but the average of an even slope is its middle.
        /// </summary>
        Smooth,

        /// <summary>Mips and specular antialiasing too.</summary>
        All
    }

    /// <summary>
    ///     A floor under and behind the camera, so its triangles cross the near plane, curved and turned meshes, some of them moving,
    ///     levels of detail that change into each other, a skinned arm, decals and alpha-masked boxes.
    /// </summary>
    private static TestScene MixedScene(IGraphicsDevice device, Detail detail, bool withLods, bool particles = false)
    {
        var mips = detail == Detail.All;
        float Rough(float roughness) => detail == Detail.All ? roughness : 1f;
        var textures = new List<GPUTexture>();
        var materials = new MaterialTable();
        var pool = new MeshPool();
        var opaque = new GpuScene(256);
        var size = mips ? 256 : 8;
        float Wave(int at) => detail switch
        {
            Detail.None => 0.7f, Detail.Smooth => MathF.Abs(at - 4) / 4f, _ => 0.5f + 0.5f * MathF.Sin(at * MathF.Tau / size * 2f)
        };
        var checker = Texture(device, textures, size, mips, true, (x, y) => mips && ((x >> 3 ^ y >> 3) & 1) == 0
            ? new Vector4(0.8f, 0.7f, 0.6f, 1f) : new Vector4(0.3f + 0.4f * Wave(x), 0.5f, 0.6f - 0.3f * Wave(y), 1f));
        var bumps = Texture(device, textures, size, mips, false, (x, y) => new Vector4(0.3f + 0.4f * Wave(x), 0.3f + 0.4f * Wave(y), 0.95f, 1f));
        var cutout = Texture(device, textures, size, mips, true, (x, y) => new Vector4(0.3f, 0.6f, 0.2f, ((x * 8 / size ^ y * 8 / size) & 1) == 0 ? 1f : 0f));
        var floor = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.7f, 0.7f, 0.7f, 1f), BaseColorTex = MaterialRecord.Texture(checker), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, Rough(0.8f))
        });
        var bumpy = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.6f, 0.5f, 0.4f, 1f), BaseColorTex = MaterialRecord.Texture(checker), NormalTex = MaterialRecord.Texture(bumps),
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, Rough(0.4f))
        });
        var metal = materials.Add(new MaterialRecord { BaseColorFactor = new Vector4(0.7f, 0.6f, 0.3f, 1f), MetallicFactor = 1f, EmissiveAndRoughness = new Vector4(0f, 0f, 0f, Rough(0.3f)) });
        var masked = materials.Add(new MaterialRecord
        {
            BaseColorFactor = Vector4.One, BaseColorTex = MaterialRecord.Texture(cutout), AlphaMode = MaterialAlphaMode.Mask, AlphaCutoff = 0.5f,
            EmissiveAndRoughness = new Vector4(0f, 0f, 0f, Rough(0.7f))
        });

        var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
        var sphere = pool.Add(ProceduralSceneBuilder.CreateSphereMesh(0.6f, 24, 16));
        opaque.AddInstance(Matrix4.CreateTranslation(0f, -0.25f, 0f), pool.Add(ProceduralSceneBuilder.CreateBoxMesh(60f, 0.5f, 60f)), floor);
        var moving = opaque.AddInstance(Matrix4.CreateRotationY(0.6f) * Matrix4.CreateTranslation(-1.6f, 0.9f, -3f), box, bumpy);
        opaque.AddInstance(Matrix4.CreateTranslation(0.2f, 0.7f, -4f), sphere, metal);
        opaque.AddInstance(Matrix4.CreateScale(1f, 1.6f, 0.7f) * Matrix4.CreateRotationZ(0.3f) * Matrix4.CreateTranslation(1.7f, 1.2f, -4.2f), sphere, bumpy);
        // Mirrored.
        opaque.AddInstance(Matrix4.CreateScale(-1f, 1f, 1f) * Matrix4.CreateRotationY(0.4f) * Matrix4.CreateTranslation(-0.4f, 0.5f, -2.2f), box, bumpy);
        opaque.AddInstance(Matrix4.CreateRotationY(0.9f) * Matrix4.CreateTranslation(1.3f, 0.5f, -2.4f), box, masked);
        for (var i = 0; i < 40; i++)
            opaque.AddInstance(Matrix4.CreateScale(0.4f) * Matrix4.CreateRotationY(i) * Matrix4.CreateTranslation((i % 10 - 4.5f) * 1.1f, 0.2f + i / 10, -7f), i % 2 == 0 ? box : sphere, i % 3 == 0 ? metal : bumpy);

        var data = new Scene3DData
        {
            MeshPool = pool, OpaqueScene = opaque, TransparentScene = new GpuScene(16), Materials = materials, Lights = Lights(), Textures = textures,
            Particles = particles ? new ParticleSystem3D(256) : null
        };
        if (detail == Detail.None) data.Lights.SunIntensity = 0f;
        data.Lights.AddPointLight(new Vector3(0.3f, 1.6f, -2.6f), 6f, new Vector3(1f, 0.6f, 0.3f), 0.8f);
        // A pixel at the edge of a decal can fall on either side of it.
        for (var i = 0; i < 3 && detail != Detail.None; i++)
            data.Decals.AddDecal(Matrix4.CreateScale(1.2f, 0.6f, 1.2f) * Matrix4.CreateRotationY(i) * Matrix4.CreateTranslation(i - 1f, 0f, -1.8f), new Vector4(1f, 0.6f, 0.6f, 0.8f), checker.BindlessIndex);

        if (withLods && !device.Capabilities.SupportsMeshShaders)
        {
            // Two submeshes joined into one draw. Half of the faces have the next material.
            var parts = ProceduralSceneBuilder.CreateBoxMesh(0.8f, 0.8f, 0.8f);
            var whole = parts.Submeshes[0];
            parts.Submeshes = [whole with { IndexCount = 18 }, whole with { IndexOffset = 18, IndexCount = 18, MaterialIndex = 1 }];
            parts.Lods = [new LodDescriptor { SubmeshCount = 2 }];
            parts.Materials = [new CookedMaterial(), new CookedMaterial()];
            var merged = parts.MergeSubmeshes();
            Assert.Contains((ushort)1, merged.MaterialSlots);
            opaque.AddInstance(Matrix4.CreateRotationY(0.7f) * Matrix4.CreateTranslation(2.2f, 0.4f, -3f), pool.Add(merged), floor);
        }

        if (withLods)
        {
            var mesh = ProceduralSceneBuilder.CreateSphereMesh(0.5f, 48, 32);
            MeshOptimizer.Optimize(mesh);
            Assert.True(mesh.MeshletMorphs.Length > 0 && mesh.Lods.Length > 2, "Expected levels that change into each other.");
            var (first, extra) = pool.AddSubmeshesWithLods(mesh);
            var previous = first[0].Mesh;
            var shown = float.MaxValue;
            for (var l = 0; l < extra.Length; l++)
            {
                shown = MeshLods.ScreenSize(extra[l].ScreenError, l, shown);
                data.Lods.Link(previous, extra[l].Submeshes[0], shown);
                previous = extra[l].Submeshes[0];
            }
            // One each 1.5 m, and a level takes 5 m to become the next.
            for (var i = 0; i < 16; i++)
                opaque.AddInstance(Matrix4.CreateTranslation(-3.5f - i * 0.5f, 0.5f, -5f - i * 1.4f), first[0].Mesh, bumpy);
        }

        var glb = Path.Combine(Path.GetTempPath(), $"sundex_vis_skin_{Guid.NewGuid():N}.glb");
        CookedMesh cooked;
        try
        {
            Render3DSkinningAndAnimationTests.WriteSkinnedArmGlb(glb);
            cooked = GltfCooker.Cook(glb, quantizePositions: true);
        }
        finally
        {
            File.Delete(glb);
        }
        var arm = data.AddSkinnedInstance(new SkinnedAssetBuffers(cooked), Matrix4.CreateTranslation(3f, 0f, -5f), [metal]);
        var pose = new SkeletonPose(cooked.Skeleton!);
        var sampler = new ClipSampler(cooked.AnimationClips[0], loop: true);

        var camera = new PerspectiveCamera(new Vector3(0f, 1.6f, 0f), new Vector2i(Width, Height)) { NearPlane = 0.1f, FieldOfViewY = MathHelper.DegreesToRadians(75f) };
        return new TestScene(data, camera, f =>
        {
            camera.Position = new Vector3(f * 0.02f, 1.6f, f * -0.03f);
            camera.LookAt(new Vector3(f * 0.03f, 0.7f, -4f));
            opaque.UpdateTransform(moving, Matrix4.CreateRotationY(0.6f + f * 0.05f) * Matrix4.CreateTranslation(-1.6f + f * 0.04f, 0.9f, -3f));
            sampler.SampleAt(f * 0.05f, pose);
            pose.ApplyTo(arm, opaque);
        });
    }

    private static void WithoutMeshShaders(bool off, Action body)
    {
        var previous = SundexEnvironment.DisabledFeatures;
        if (off) SundexEnvironment.DisabledFeatures = new HashSet<string>(previous) { "mesh-shader" };
        try
        {
            body();
        }
        finally
        {
            SundexEnvironment.DisabledFeatures = previous;
        }
    }

    /// <summary>
    ///     On faces of whole pixels, the buffer holds the right instances and no others, the counts are exact, and color and motion
    ///     are those of Forward+, with mips, decals, normal maps and masked geometry.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FacingBoxes_HaveTheirIdsAndMatchForward(bool disableMeshShaders) => WithoutMeshShaders(disableMeshShaders, () => RunOnGpu(64, device =>
    {
        var faces = new List<Box2i>();
        var vis = Render(device, d => FacingScene(d, faces), OpaquePipelineMode.VisibilityBuffer, r => r.UseJitter = false);
        AssertCounts(vis);
        for (var i = 0; i < faces.Count; i++)
        for (var y = faces[i].Min.Y; y < faces[i].Max.Y; y++)
        for (var x = faces[i].Min.X; x < faces[i].Max.X; x++)
        {
            var id = vis.Vis[(y * Width + x) * 2];
            var expected = (disableMeshShaders || !device.Capabilities.SupportsMeshShaders ? 0u : 1u << 27) | (uint)i;
            if (i == 2 && (id & 1u << 26) != 0u) expected |= 1u << 26;
            // The masked box's holes show the inside of its back.
            if (i == 2) Assert.True(id == (2u << 28 | expected), $"({x}, {y}) holds {id:x}.");
            else Assert.Equal(1u << 28 | expected, id);
        }
        // Three opaque faces of 128x96, of boxes too thin to show their sides, and the masked one.
        Assert.True(vis.Stats.InteriorPixels >= 3u * 128u * 96u + 1000u, $"{vis.Stats.InteriorPixels} pixels.");

        foreach (var jitter in (bool[])[false, true])
        {
            var forward = Render(device, d => FacingScene(d, null), OpaquePipelineMode.ForwardPlus, r => r.UseJitter = jitter);
            if (jitter) vis = Render(device, d => FacingScene(d, null), OpaquePipelineMode.VisibilityBuffer);
            Assert.False(forward.Active);
            Assert.Equal(default, forward.Stats);
            Assert.True(forward.Hdr.Distinct().Count() > 1000, "Expected a rendered picture.");
            AssertSame(forward.Hdr, vis.Hdr, $"Color, jitter {jitter}", vis.Vis, ShowsBack(vis.Vis));
            AssertSame(forward.Velocity, vis.Velocity, $"Motion, jitter {jitter}", vis.Vis);
        }
    }));

    /// <summary>
    ///     Color and motion match on turned, curved, moving, skinned and LOD-changing meshes and through the near plane, on every
    ///     pixel where nothing shows the derivatives, and on nearly all where something does.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedScene_MatchesForward(bool disableMeshShaders) => WithoutMeshShaders(disableMeshShaders, () => RunOnGpu(64, device =>
    {
        foreach (var detail in Enum.GetValues<Detail>())
        {
            TestScene Build(IGraphicsDevice d) => MixedScene(d, detail, withLods: true);
            var forward = Render(device, Build, OpaquePipelineMode.ForwardPlus);
            var vis = Render(device, Build, OpaquePipelineMode.VisibilityBuffer);
            AssertCounts(vis);
            Assert.True(vis.Stats.InteriorPixels > Width * Height / 2 && vis.Dispatches[27] > 500 && vis.Stats.SkyPixels > 500);
            AssertSame(forward.Velocity, vis.Velocity, $"Motion, {detail}", vis.Vis);
            if (detail == Detail.None)
            {
                AssertSame(forward.Hdr, vis.Hdr, "Color", vis.Vis, ShowsBack(vis.Vis));
                continue;
            }
            var (pixels, max, mean, where) = Compare(forward.Hdr, vis.Hdr, vis.Vis, ShowsBack(vis.Vis));
            var report = $"Color, {detail}: {pixels} pixels above {MaxDifference}, max {max:g3}, mean {mean:g3}. {where}";
            TestContext.Current.TestOutputHelper?.WriteLine(report);
            var share = detail == Detail.Smooth ? 0.002 : 0.04;
            Assert.True(pixels < Width * Height * share && mean < share * 0.01, report);
        }
    }));

    /// <summary>Mesh shaders and indexed draws put the same surfaces in the buffer, and shade them the same.</summary>
    [Fact]
    public void MeshAndVertexPaths_ShowTheSameSurfaces()
    {
        var frames = new Frame[2];
        var meshShaders = false;
        for (var i = 0; i < 2; i++)
        {
            var path = i;
            WithoutMeshShaders(path == 1, () => RunOnGpu(64, device =>
            {
                if (path == 0) meshShaders = device.Capabilities.SupportsMeshShaders;
                // Only mesh shaders morph levels of detail.
                frames[path] = Render(device, d => MixedScene(d, Detail.None, withLods: false), OpaquePipelineMode.VisibilityBuffer);
            }));
        }
        Assert.SkipUnless(meshShaders, "No mesh shaders.");
        var (others, where) = (0, "");
        for (var p = 0; p < Width * Height; p++)
        {
            var (mesh, vertex) = (frames[0].Vis[p * 2], frames[1].Vis[p * 2]);
            if (vertex != 0u ? mesh != (vertex | 1u << 27) : mesh != 0u)
            {
                others++;
                where = $"({p % Width}, {p / Width}) holds {mesh:x} and {vertex:x}";
            }
        }
        Assert.True(others == 0, $"{others} pixels differ. {where}.");
        AssertSame(frames[0].Velocity, frames[1].Velocity, "Motion", frames[0].Vis);
        AssertSame(frames[0].Hdr, frames[1].Hdr, "Color", frames[0].Vis);
    }

    /// <summary>More pixels than 65535 groups shade, which is as many as a dispatch can have along one axis.</summary>
    [Fact]
    public void MorePixelsThanOneRowOfGroups_AreAllShaded() => RunOnGpu(64, device =>
    {
        var size = new Vector2i(2400, 1800);
        TestScene Build(IGraphicsDevice d)
        {
            var textures = new List<GPUTexture>();
            var ramp = Texture(d, textures, 256, true, true, (x, y) => new Vector4(x / 256f, y / 256f, 0.5f, 1f));
            var materials = new MaterialTable();
            var wall = materials.Add(new MaterialRecord
            {
                BaseColorFactor = Vector4.One, BaseColorTex = MaterialRecord.Texture(ramp), EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 1f)
            });
            var data = new Scene3DData
            {
                MeshPool = new MeshPool(), OpaqueScene = new GpuScene(16), TransparentScene = new GpuScene(16), Materials = materials, Lights = Lights(), Textures = textures
            };
            data.OpaqueScene.AddInstance(Matrix4.CreateTranslation(0f, 0f, -5f), data.MeshPool.Add(ProceduralSceneBuilder.CreateBoxMesh(20f, 20f, 1f)), wall);
            var camera = new PerspectiveCamera(Vector3.Zero, size) { NearPlane = 0.1f, FieldOfViewY = MathHelper.DegreesToRadians(60f) };
            camera.LookAt(-Vector3.UnitZ);
            return new TestScene(data, camera);
        }
        var forward = Render(device, Build, OpaquePipelineMode.ForwardPlus, r => r.UseJitter = false);
        var vis = Render(device, Build, OpaquePipelineMode.VisibilityBuffer, r => r.UseJitter = false);
        Assert.Equal((uint)(size.X * size.Y), vis.Stats.InteriorPixels);
        Assert.Equal((65535u, 2u, 1u), (vis.Dispatches[10], vis.Dispatches[11], vis.Dispatches[12]));
        AssertSame(forward.Hdr, vis.Hdr, "Color", vis.Vis);
    });
}
