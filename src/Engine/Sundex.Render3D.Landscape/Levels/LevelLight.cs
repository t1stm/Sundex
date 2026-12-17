using System.Text.Json;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Kind of local light stored in a <see cref="Level" />.</summary>
public enum LevelLightType : byte
{
    Point = 0,
    Spot = 1
}

/// <summary>
///     Daily active window for a level light in hours [0, 24). When <see cref="StartHour" /> &gt; <see cref="EndHour" />,
///     the window wraps across midnight (e.g. 19.5 to 5.5 for night streetlamps).
/// </summary>
public readonly record struct LightTimeCurve(float StartHour, float EndHour, float FadeHours = 0.5f)
{
    /// <summary>Returns a smooth [0, 1] multiplier for <paramref name="timeOfDay" /> in [0, 24).</summary>
    public float Evaluate(float timeOfDay)
    {
        var t = Wrap24(timeOfDay);
        var start = Wrap24(StartHour);
        var end = Wrap24(EndHour);
        var span = Wrap24(end - start);
        if (span <= 1e-4f) return 1f;

        var fade = Math.Clamp(FadeHours, 0f, span * 0.5f);
        var elapsed = Wrap24(t - start);
        if (elapsed > span) return 0f;
        if (fade <= 1e-4f) return 1f;

        var fadeIn = SmoothStep(0f, fade, elapsed);
        var fadeOut = SmoothStep(0f, fade, span - elapsed);
        return MathF.Min(fadeIn, fadeOut);
    }

    private static float Wrap24(float hours) => hours - 24f * MathF.Floor(hours / 24f);

    private static float SmoothStep(float e0, float e1, float x)
    {
        var u = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return u * u * (3f - 2f * u);
    }
}

/// <summary>
///     A placed local point or spot light in a <see cref="Level" />, synced to <see cref="LightTable" /> by
///     <see cref="LevelRuntime" />.
/// </summary>
public sealed record LevelLight
{
    public const float CandleKelvin = 1900f;
    public const float SodiumKelvin = 2200f;
    public const float LanternKelvin = 2400f;
    public const float WarmWhiteKelvin = 3200f;
    public const float DaylightKelvin = 6500f;
    public const float DefaultIntensityCandela = 140f;

    private static readonly Dictionary<string, JsonElement> EmptyProperties = [];

    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? ParentId { get; init; }
    public Guid? PrefabInstanceId { get; init; }
    public string? PrefabMemberId { get; init; }
    public string Name { get; init; } = "Light";
    public LevelLightType Type { get; init; } = LevelLightType.Point;
    public Vector3 Position { get; init; }

    /// <summary>Euler degrees [X, Y, Z] applied Rx * Ry * Rz. At zero rotation a spot light points straight down (-Y).</summary>
    public Vector3 Rotation { get; init; }

    /// <summary>Linear RGB color.</summary>
    public Vector3 Color { get; init; } = KelvinToLinearRgb(LanternKelvin);

    /// <summary>Luminous intensity in candela (cd).</summary>
    public float Intensity { get; init; } = DefaultIntensityCandela;
    public float Radius { get; init; } = 16f;
    public float InnerConeDegrees { get; init; } = 22f;
    public float OuterConeDegrees { get; init; } = 38f;

    /// <summary>Automatically fades on at dusk and off at dawn based on sun altitude.</summary>
    public bool NightOnly { get; init; }

    /// <summary>Optional explicit active hour window; overrides <see cref="NightOnly" /> when present.</summary>
    public LightTimeCurve? TimeCurve { get; init; }

    public bool Enabled { get; init; } = true;
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyDictionary<string, JsonElement> Properties { get; init; } = EmptyProperties;

    /// <summary>Unit cone direction for spot lights (points along -Y when <see cref="Rotation" /> is zero).</summary>
    public Vector3 Direction
    {
        get
        {
            var rot = Matrix4.CreateRotationX(MathHelper.DegreesToRadians(Rotation.X))
                      * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(Rotation.Y))
                      * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(Rotation.Z));
            var d = Vector3.TransformNormal(-Vector3.UnitY, rot);
            return d.LengthSquared > 1e-12f ? Vector3.Normalize(d) : -Vector3.UnitY;
        }
    }

    /// <summary>Effective intensity for the current <paramref name="timeOfDay" /> and <paramref name="sunAltitudeDeg" />.</summary>
    public float EvaluateIntensity(float timeOfDay, float sunAltitudeDeg)
    {
        if (!Enabled || Intensity <= 0f || Radius <= 0f) return 0f;
        if (TimeCurve is { } curve)
            return Intensity * curve.Evaluate(timeOfDay);
        if (NightOnly)
            return Intensity * NightFactor(sunAltitudeDeg);
        return Intensity;
    }

    /// <summary>Smooth dusk-to-night multiplier: 0 above +4° sun altitude, 1 below -3.5° (moonlight swap).</summary>
    public static float NightFactor(float sunAltitudeDeg)
    {
        var t = Math.Clamp((4f - sunAltitudeDeg) / (4f - (-3.5f)), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>Converts a correlated color temperature in Kelvin (1000..40000 K) to linear RGB.</summary>
    public static Vector3 KelvinToLinearRgb(float kelvin)
    {
        var temp = Math.Clamp(kelvin, 1000f, 40000f) / 100f;
        float r, g, b;

        if (temp <= 66f)
        {
            r = 1f;
            g = Math.Clamp((99.4708025861f * MathF.Log(temp) - 161.1195681661f) / 255f, 0f, 1f);
            b = temp <= 19f
                ? 0f
                : Math.Clamp((138.5177312231f * MathF.Log(temp - 10f) - 305.0447927307f) / 255f, 0f, 1f);
        }
        else
        {
            r = Math.Clamp((329.698727446f * MathF.Pow(temp - 60f, -0.1332047592f)) / 255f, 0f, 1f);
            g = Math.Clamp((288.1221695283f * MathF.Pow(temp - 60f, -0.0755148492f)) / 255f, 0f, 1f);
            b = 1f;
        }

        // Convert sRGB approximation to linear RGB.
        return new Vector3(SrgbToLinear(r), SrgbToLinear(g), SrgbToLinear(b));
    }

    private static float SrgbToLinear(float c) =>
        c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
}
