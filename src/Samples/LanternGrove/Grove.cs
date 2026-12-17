using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D;

namespace LanternGrove;

/// <summary>The grove's meshes, instances, materials and lights, and how they move.</summary>
internal sealed class Grove : IDisposable
{
    private const int LanternCount = 12;
    private const int BlockCount = 7;

    private readonly int[] _lanterns = new int[LanternCount];
    private readonly Vector3[] _lanternColors = new Vector3[LanternCount];
    private readonly int[] _blocks = new int[BlockCount];

    public Scene3DData Data { get; }

    public Grove(IGraphicsDevice device)
    {
        var pool = new MeshPool();
        var opaque = new GpuScene(256);
        var glass = new GpuScene(16);
        var materials = new MaterialTable();
        var stoneTexture = CreateTexture(128, StonePixel);
        var groundTexture = CreateTexture(128, GroundPixel);
        var whiteTexture = CreateTexture(4, static (_, _) => 1f);
        uint Bind(GPUTexture texture)
        {
            device.RegisterBindless(texture);
            return MaterialRecord.Texture(texture);
        }

        var stone = materials.Add(Material(new Vector4(0.62f, 0.60f, 0.56f, 1f), Bind(stoneTexture), 0.85f));
        var ground = materials.Add(Material(new Vector4(0.46f, 0.50f, 0.40f, 1f), Bind(groundTexture), 0.95f));
        var white = Bind(whiteTexture);
        var gold = materials.Add(Material(new Vector4(1f, 0.78f, 0.36f, 1f), white, 0.25f, metallic: 0.9f));
        var pane = materials.Add(Material(new Vector4(0.55f, 0.80f, 0.95f, 0.3f), white, 0.1f));

        var box = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(1f, 1f, 1f));
        var sphere = pool.Add(ProceduralSceneBuilder.CreateSphereMesh(0.5f, 24, 16));
        // The ground at full size, with its texture repeating every 4 m.
        var groundMesh = ProceduralSceneBuilder.CreateBoxMesh(120f, 1f, 120f);
        for (var i = 0; i < groundMesh.UVs.Length; i++)
            groundMesh.UVs[i] = new CookedHalf2 { U = groundMesh.UVs[i].U * (Half)30, V = groundMesh.UVs[i].V * (Half)30 };
        var groundSlab = pool.Add(groundMesh);

        opaque.AddInstance(Matrix4.CreateTranslation(0f, -0.5f, 0f), groundSlab, ground);
        opaque.AddInstance(Matrix4.CreateScale(3.2f, 1.2f, 3.2f) * Matrix4.CreateTranslation(0f, 0.6f, 0f), box, stone);
        for (var i = 0; i < BlockCount; i++)
            _blocks[i] = opaque.AddInstance(Matrix4.Identity, box, gold);

        // Inner ring: pairs of uprights capped by a lintel.
        const int arches = 8;
        for (var i = 0; i < arches; i++)
        {
            var angle = i * MathHelper.TwoPi / arches;
            var height = 3.8f + Hash(i, 1) * 0.8f;
            var facing = Matrix4.CreateRotationY(MathHelper.PiOver2 - angle);
            var centre = new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * 9f;
            var tangent = new Vector3(MathF.Sin(angle), 0f, -MathF.Cos(angle));
            foreach (var side in (ReadOnlySpan<float>)[-1.1f, 1.1f])
                opaque.AddInstance(Matrix4.CreateScale(1f, height, 0.8f) * facing *
                                   Matrix4.CreateTranslation(centre + tangent * side + Vector3.UnitY * (height * 0.5f)), box, stone);
            opaque.AddInstance(Matrix4.CreateScale(3.4f, 0.7f, 0.9f) * facing *
                               Matrix4.CreateTranslation(centre + Vector3.UnitY * (height + 0.35f)), box, stone);
        }

        // Outer ring: single leaning stones.
        const int monoliths = 20;
        for (var i = 0; i < monoliths; i++)
        {
            var angle = (i + 0.5f) * MathHelper.TwoPi / monoliths;
            var height = 2.4f + Hash(i, 2) * 2.6f;
            var lean = (Hash(i, 3) - 0.5f) * 0.25f;
            var position = new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * 20f + Vector3.UnitY * (height * 0.5f - 0.2f);
            opaque.AddInstance(Matrix4.CreateScale(1.2f, height, 0.7f) * Matrix4.CreateRotationZ(lean) *
                               Matrix4.CreateRotationY(MathHelper.PiOver2 - angle) * Matrix4.CreateTranslation(position), box, stone);
        }

        // Boulders scattered outside the rings.
        for (var i = 0; i < 40; i++)
        {
            var angle = Hash(i, 4) * MathHelper.TwoPi;
            var distance = 24f + Hash(i, 5) * 26f;
            var size = 0.8f + Hash(i, 6) * 1.8f;
            var position = new Vector3(MathF.Cos(angle) * distance, size * 0.25f, MathF.Sin(angle) * distance);
            opaque.AddInstance(Matrix4.CreateScale(size, size * 0.6f, size * 0.9f) * Matrix4.CreateRotationY(angle) *
                               Matrix4.CreateTranslation(position), sphere, stone);
        }

        for (var i = 0; i < LanternCount; i++)
        {
            _lanternColors[i] = Vector3.Lerp(Vector3.One, Hue(i / (float)LanternCount), 0.8f);
            var glow = materials.Add(Material(new Vector4(_lanternColors[i], 1f), white, 0.5f, emissive: _lanternColors[i] * 4f));
            _lanterns[i] = opaque.AddInstance(Matrix4.Identity, sphere, glow);
        }

        // Glass panes around the plinth.
        for (var i = 0; i < 4; i++)
        {
            var angle = i * MathHelper.PiOver2 + MathHelper.PiOver4;
            glass.AddInstance(Matrix4.CreateScale(2.4f, 2.6f, 0.08f) * Matrix4.CreateRotationY(MathHelper.PiOver2 - angle) *
                              Matrix4.CreateTranslation(MathF.Cos(angle) * 5.5f, 1.3f, MathF.Sin(angle) * 5.5f), box, pane);
        }

        Data = new Scene3DData
        {
            MeshPool = pool,
            OpaqueScene = opaque,
            TransparentScene = glass,
            Materials = materials,
            Lights = new LightTable { SunIntensity = 3.5f },
            Textures = [stoneTexture, groundTexture, whiteTexture],
            // Fireflies drifting through the rings.
            Particles = new ParticleSystem3D(3072)
            {
                EmitterCenter = new Vector3(0f, 2.5f, 0f),
                EmitterRadius = 14f,
                Velocity = Vector3.Zero,
                VelocitySpread = 0.25f,
                Turbulence = 0.5f,
                TurbulenceFrequency = 0.4f,
                Lifetime = 7f,
                Size = 0.04f,
                Color = new Vector3(1f, 0.9f, 0.45f),
                Intensity = 4f
            }
        };
    }

    /// <summary>Spins the gold blocks, flies the lanterns and moves the sun to where they are at <paramref name="time" />.</summary>
    public void Animate(float time)
    {
        for (var i = 0; i < BlockCount; i++)
        {
            var spin = time * (0.3f + i * 0.15f) * (i % 2 == 0 ? 1f : -1f);
            var size = 2.2f - i * 0.25f;
            Data.OpaqueScene.UpdateTransform(_blocks[i], Matrix4.CreateScale(size, 0.45f, size) *
                Matrix4.CreateRotationY(spin) * Matrix4.CreateTranslation(0f, 1.45f + i * 0.5f, 0f));
        }

        var lights = Data.Lights;
        lights.Clear();
        for (var i = 0; i < LanternCount; i++)
        {
            var orbit = i % 3;
            var phase = i * MathHelper.TwoPi / LanternCount;
            var angle = phase + time * (0.35f - orbit * 0.08f) * (orbit == 1 ? -1f : 1f);
            var radius = orbit switch { 0 => 4.5f, 1 => 13f, _ => 16f };
            var position = new Vector3(
                MathF.Cos(angle) * radius,
                2f + orbit * 0.6f + MathF.Sin(time * 1.3f + phase * 2f) * 0.5f,
                MathF.Sin(angle) * radius);
            Data.OpaqueScene.UpdateTransform(_lanterns[i], Matrix4.CreateScale(0.5f) * Matrix4.CreateTranslation(position));
            lights.AddPointLight(position, 10f, _lanternColors[i], 180f);
        }

        const float elevation = 0.45f;
        var azimuth = 0.9f + time * 0.05f;
        lights.SunDirection = -new Vector3(
            MathF.Cos(elevation) * MathF.Cos(azimuth),
            MathF.Sin(elevation),
            MathF.Cos(elevation) * MathF.Sin(azimuth));
    }

    public void Dispose() => Data.Dispose();

    private static MaterialRecord Material(Vector4 baseColor, uint texture, float roughness, float metallic = 0f,
        Vector3 emissive = default) => new()
    {
        BaseColorFactor = baseColor,
        EmissiveAndRoughness = new Vector4(emissive, roughness),
        BaseColorTex = texture,
        MetallicFactor = metallic,
        AlphaCutoff = 0.5f,
        AlphaMode = baseColor.W < 1f ? MaterialAlphaMode.Blend : MaterialAlphaMode.Opaque
    };

    /// <summary>A tiling grayscale sRGB texture with a full mip chain.</summary>
    private static GPUTexture CreateTexture(int size, Func<int, int, float> pixel)
    {
        var rgba = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var value = (byte)(Math.Clamp(pixel(x, y), 0f, 1f) * 255f);
            var i = (y * size + x) * 4;
            rgba[i] = rgba[i + 1] = rgba[i + 2] = value;
            rgba[i + 3] = 255;
        }

        var texture = new GPUTexture { Width = size, Height = size, Format = TextureFormat.Rgba8Srgb };
        texture.QueueUpload(0, 0, rgba);
        return texture;
    }

    private static float StonePixel(int x, int y) =>
        0.72f + Noise(x / 16f, y / 16f, 8) * 0.18f + Noise(x / 4f, y / 4f, 32) * 0.08f + Hash(x, y) * 0.04f;

    // Flagstones a quarter of the texture wide, with dark joints and a tint per stone.
    private static float GroundPixel(int x, int y)
    {
        var row = y / 32;
        var shifted = x + (row % 2) * 16;
        var column = shifted / 32 % 4;
        if (y % 32 < 2 || shifted % 32 < 2) return 0.35f;
        return 0.7f + Hash(column, row) * 0.2f + Noise(x / 8f, y / 8f, 16) * 0.1f;
    }

    private static Vector3 Hue(float hue) => new(
        Math.Clamp(MathF.Abs(hue * 6f - 3f) - 1f, 0f, 1f),
        Math.Clamp(2f - MathF.Abs(hue * 6f - 2f), 0f, 1f),
        Math.Clamp(2f - MathF.Abs(hue * 6f - 4f), 0f, 1f));

    private static float Hash(int x, int y)
    {
        var h = (uint)(x * 374761393 + y * 668265263);
        h = (h ^ (h >> 13)) * 1274126177u;
        return (h ^ (h >> 16)) / (float)uint.MaxValue;
    }

    // Value noise that wraps every `period` cells, so the textures tile.
    private static float Noise(float x, float y, int period)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;
        fx = fx * fx * (3f - 2f * fx);
        fy = fy * fy * (3f - 2f * fy);
        float Corner(int cx, int cy) => Hash(((cx % period) + period) % period, ((cy % period) + period) % period);
        var top = float.Lerp(Corner(x0, y0), Corner(x0 + 1, y0), fx);
        var bottom = float.Lerp(Corner(x0, y0 + 1), Corner(x0 + 1, y0 + 1), fx);
        return float.Lerp(top, bottom, fy);
    }
}
