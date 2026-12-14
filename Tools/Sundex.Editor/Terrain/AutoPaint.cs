using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Terrain;

/// <summary>Procedural terrain material fill rule filtered by slope, altitude, curvature, and noise.</summary>
public sealed record AutoPaintRule
{
    public byte MaterialId { get; init; } = SurfaceMaterialTable.BuiltInStone;
    public float MinSlopeDeg { get; init; }
    public float MaxSlopeDeg { get; init; } = 90f;
    public float MinAltitude { get; init; } = -1000f;
    public float MaxAltitude { get; init; } = 1000f;
    public float MinCurvature { get; init; } = -1f;
    public float MaxCurvature { get; init; } = 1f;
    public float NoiseScale { get; init; }
    public float NoiseThreshold { get; init; }
    public float Strength { get; init; } = 1f;
    public float Feather { get; init; } = 0.15f;
}

/// <summary>Applies <see cref="AutoPaintRule" /> masks over a circular brush region or an entire fixed-bounds level.</summary>
public static class AutoPaint
{
    public static ChunkEditCommand? ApplyRules(
        World world,
        Level level,
        IReadOnlyList<AutoPaintRule> rules,
        Vector2? brushCenterXZ = null,
        float brushRadius = 0f,
        BrushFalloff falloff = BrushFalloff.Smooth,
        float hardness = 0.25f)
    {
        if (rules.Count == 0) return null;

        int minX, maxX, minZ, maxZ;
        var useBrush = brushCenterXZ.HasValue && brushRadius > 0.1f;
        if (useBrush)
        {
            var c = brushCenterXZ!.Value;
            minX = (int)MathF.Floor(c.X - brushRadius);
            maxX = (int)MathF.Ceiling(c.X + brushRadius);
            minZ = (int)MathF.Floor(c.Y - brushRadius);
            maxZ = (int)MathF.Ceiling(c.Y + brushRadius);
        }
        else if (level.Bounds is { } b)
        {
            minX = b.MinChunk.X * LevelChunk.Side;
            maxX = b.MaxChunk.X * LevelChunk.Side - 1;
            minZ = b.MinChunk.Y * LevelChunk.Side;
            maxZ = b.MaxChunk.Y * LevelChunk.Side - 1;
        }
        else
        {
            throw new InvalidOperationException("Whole-level auto-paint requires a fixed-bounds level (or pass a brush region).");
        }

        var brush = new TerrainBrush();
        brush.BeginStroke("Auto-paint terrain", 0f);
        var cXZ = brushCenterXZ.GetValueOrDefault();

        for (var gz = minZ; gz <= maxZ; gz++)
        for (var gx = minX; gx <= maxX; gx++)
        {
            var brushW = 1f;
            if (useBrush)
            {
                var d = MathF.Sqrt((gx - cXZ.X) * (gx - cXZ.X) + (gz - cXZ.Y) * (gz - cXZ.Y));
                if (d >= brushRadius) continue;
                brushW = BrushOptions.EvaluateFalloff(d, brushRadius, hardness, falloff);
                if (brushW <= 0.001f) continue;
            }

            var h = world.EvalHeight(gx, gz);
            var hL = world.EvalHeight(gx - 2f, gz);
            var hR = world.EvalHeight(gx + 2f, gz);
            var hD = world.EvalHeight(gx, gz - 2f);
            var hU = world.EvalHeight(gx, gz + 2f);
            var n = Vector3.Normalize(new Vector3(hL - hR, 4f, hD - hU));
            var slopeDeg = MathHelper.RadiansToDegrees(MathF.Acos(Math.Clamp(n.Y, -1f, 1f)));
            var curvature = -(hL + hR + hD + hU - 4f * h) * 0.25f;

            foreach (var rule in rules)
            {
                if (level.Materials[rule.MaterialId] is not { Paintable: true }) continue;
                var w = EvaluateRule(rule, gx, gz, h, slopeDeg, curvature, level.Seed) * brushW;
                if (w <= 0.002f) continue;
                brush.PaintSample(level, gx, gz, rule.MaterialId, w);
            }
        }

        return brush.EndStroke(level);
    }

    public static float EvaluateRule(AutoPaintRule rule, float x, float z, float altitude, float slopeDeg, float curvature, int seed)
    {
        var f = MathF.Max(0.001f, rule.Feather);
        var slopeF = f * 15f;
        var altF = f * 20f;
        var curvF = f * 0.1f;

        var wSlope = RangeWeight(slopeDeg, rule.MinSlopeDeg, rule.MaxSlopeDeg, slopeF);
        if (wSlope <= 0f) return 0f;

        var wAlt = RangeWeight(altitude, rule.MinAltitude, rule.MaxAltitude, altF);
        if (wAlt <= 0f) return 0f;

        var wCurv = RangeWeight(curvature, rule.MinCurvature, rule.MaxCurvature, curvF);
        if (wCurv <= 0f) return 0f;

        var wNoise = 1f;
        if (rule.NoiseScale > 1e-4f && rule.NoiseThreshold > 0f)
        {
            var n = ValueNoise(x * rule.NoiseScale, z * rule.NoiseScale, seed);
            wNoise = SmoothStep(rule.NoiseThreshold - f * 0.5f, rule.NoiseThreshold + f * 0.5f, n);
        }

        return Math.Clamp(wSlope * wAlt * wCurv * wNoise * rule.Strength, 0f, 1f);
    }

    private static float RangeWeight(float v, float min, float max, float feather) =>
        SmoothStep(min - feather, min + feather, v) * (1f - SmoothStep(max - feather, max + feather, v));

    private static float SmoothStep(float e0, float e1, float x)
    {
        if (e1 <= e0) return x >= e1 ? 1f : 0f;
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    internal static float ValueNoise(float x, float z, int seed)
    {
        var x0 = (int)MathF.Floor(x);
        var z0 = (int)MathF.Floor(z);
        var fx = x - x0;
        var fz = z - z0;
        fx = fx * fx * (3f - 2f * fx);
        fz = fz * fz * (3f - 2f * fz);
        var a = Hash(x0, z0, seed);
        var b = Hash(x0 + 1, z0, seed);
        var c = Hash(x0, z0 + 1, seed);
        var d = Hash(x0 + 1, z0 + 1, seed);
        return float.Lerp(float.Lerp(a, b, fx), float.Lerp(c, d, fx), fz);

        static float Hash(int ix, int iz, int s)
        {
            unchecked
            {
                var h = (uint)ix * 374761393u + (uint)iz * 668265263u + (uint)s * 1442695041u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return (h ^ (h >> 16)) * (1f / 4294967295f);
            }
        }
    }
}
