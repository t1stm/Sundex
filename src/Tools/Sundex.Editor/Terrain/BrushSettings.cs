namespace Sundex.Editor.Terrain;

/// <summary>Radial falloff shape between the inner hardness plateau and the outer brush radius.</summary>
public enum BrushFalloff : byte
{
    Smooth = 0,
    Linear = 1,
    Sharp = 2,
    Plateau = 3
}

/// <summary>Which edited channels <see cref="SculptMode.Reset" /> restores back to the base generator.</summary>
public enum ResetTarget : byte
{
    Both = 0,
    HeightOnly = 1,
    SurfaceOnly = 2
}

/// <summary>Full shaping and mode-specific parameters for one <see cref="TerrainBrush" /> application.</summary>
public readonly record struct BrushOptions
{
    public BrushFalloff Falloff { get; init; } = BrushFalloff.Smooth;
    public float Hardness { get; init; } = 0.25f;
    public float Spacing { get; init; }
    public float Jitter { get; init; }
    public float TargetHeight { get; init; }
    public bool LockFlattenHeight { get; init; }
    public float TerraceStep { get; init; } = 3f;
    public float TerraceSoftness { get; init; } = 0.25f;
    public float NoiseScale { get; init; } = 0.12f;
    public bool NoiseRidged { get; init; }
    public float ErosionHydraulic { get; init; } = 0.5f;
    public float StampRotationDeg { get; init; }
    public bool StampInvert { get; init; }
    public AlphaStamp? Stamp { get; init; }
    public ResetTarget ResetTarget { get; init; } = ResetTarget.Both;

    public BrushOptions() { }

    /// <summary>Evaluates radial brush weight in [0..1] for distance <paramref name="dist" /> within <paramref name="radius" />.</summary>
    public static float EvaluateFalloff(float dist, float radius, float hardness, BrushFalloff curve)
    {
        if (radius <= 0f || dist >= radius) return 0f;
        var inner = Math.Clamp(hardness, 0f, 0.98f) * radius;
        if (dist <= inner) return 1f;
        var t = Math.Clamp((dist - inner) / MathF.Max(radius - inner, 1e-5f), 0f, 1f);
        var inv = 1f - t;
        return curve switch
        {
            BrushFalloff.Linear => inv,
            BrushFalloff.Sharp => inv * inv * inv,
            BrushFalloff.Plateau => 1f - t * t * t * t,
            _ => inv * inv * (3f - 2f * inv)
        };
    }
}
