using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public sealed class ShadowCascades : IDisposable
{
    public const int CascadeCount = 4;
    public const int Resolution = 2048;

    /// <summary>The cascades move by multiples of this many texels.</summary>
    public const int SnapTexels = 4;

    public readonly Matrix4[] LightViewProjections = new Matrix4[CascadeCount];
    public const float MaxDistance = 130f;

    /// <summary>The sun's radius over its distance: how much wider a shadow's edge gets per meter below its caster.</summary>
    public const float SunRadius = 0.004625f;

    private static readonly float[] FullSplits = [8f, 22f, 55f, MaxDistance];
    public readonly float[] SplitDistances = [.. FullSplits];

    /// <summary>How far the last cascade reaches, with the others in proportion. At 0 the cascades cover nothing.</summary>
    public float Distance
    {
        get;
        set
        {
            field = Math.Clamp(value, 0f, MaxDistance);
            for (var i = 0; i < CascadeCount; i++)
                SplitDistances[i] = FullSplits[i] * (field > 0f ? field / MaxDistance : 1f);
        }
    } = MaxDistance;

    /// <summary>A cascade's size as a fraction of the last one's.</summary>
    public static float RelativeSize(int cascade) => FullSplits[cascade] / MaxDistance;

    /// <summary>Per-cascade depth bias for the shadow test, about 5 cm in each cascade's depth range.</summary>
    public Vector4 DepthBias { get; private set; }

    public GPUTexture ShadowMapArray { get; } = new()
    {
        Width = Resolution,
        Height = Resolution,
        Dimension = TextureDimension.Texture2DArray,
        DepthOrLayers = CascadeCount,
        Format = TextureFormat.Depth32Float,
        Usage = TextureUsage.DepthTarget | TextureUsage.Sampled,
        MipLevels = 1,
        MipmapMode = MipmapMode.Disabled
    };

    public void Update(
        Vector3 cameraPosition,
        Vector3 cameraForward,
        Vector3 sunDirection,
        uint drawnCascades)
    {
        Span<float> bias = stackalloc float[CascadeCount];
        for (var i = 0; i < CascadeCount; i++) bias[i] = DepthBias[i];
        var lightDir = Vector3.Normalize(sunDirection);
        var up = MathF.Abs(lightDir.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;

        for (var i = 0; i < CascadeCount; i++)
        {
            // One that isn't redrawn keeps the matrix its shadow map was drawn with.
            if ((drawnCascades & (1u << i)) == 0) continue;
            var radius = SplitDistances[i];
            // Most of a camera-centred cascade would lie behind the camera.
            var center = cameraPosition + cameraForward * (radius * 0.5f);
            // Far towards the sun, every receiver and caster is past the cascade's far plane.
            if (Distance <= 0f) center -= lightDir * 1e5f;

            // The texels stay in place in the world while the camera moves, or shadows would swim. Four at a time, as thin
            // leaves are dithered in a pattern of 4x4 texels (TwigCoverage in tree_twigs.slang).
            var lightView = Matrix4.LookAt(center - lightDir * (radius * 2f), center, up);
            var snapStep = radius * 2f / Resolution * SnapTexels;
            var snappedCenter = Vector3.TransformPosition(center, lightView);
            // Snap in the rotation-only light basis. The translated center is already at (0, 0).
            var anchored = Vector3.TransformVector(center, lightView);
            snappedCenter.X += MathF.Round(anchored.X / snapStep) * snapStep - anchored.X;
            snappedCenter.Y += MathF.Round(anchored.Y / snapStep) * snapStep - anchored.Y;
            var invView = lightView.Inverted();
            var worldSnapped = Vector3.TransformPosition(snappedCenter, invView);

            var view = Matrix4.LookAt(worldSnapped - lightDir * (radius * 2f), worldSnapped, up);
            // Reversed-Z ortho: near maps to 1, far maps to 0 (depth range 0..4*radius)
            const float near = 0.1f;
            var far = radius * 4f;
            var proj = Matrix4.CreateOrthographic(radius * 2f, radius * 2f, near, far);
            // Remap OpenTK GL-style [-1,1] Z to reversed-Z [1,0]
            var remap = Matrix4.Identity;
            remap.M33 = -0.5f;
            remap.M43 = 0.5f;
            LightViewProjections[i] = view * proj * remap;
            bias[i] = 0.04f / (far - near);
        }
        DepthBias = new Vector4(bias[0], bias[1], bias[2], bias[3]);
    }

    public void Dispose() => ShadowMapArray.Dispose();
}
