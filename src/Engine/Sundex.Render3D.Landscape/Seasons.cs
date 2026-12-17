using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape;

/// <summary>
///     Shared continuous seasonal math (Season in [0, 4): 0 = Mid-winter, 1 = Spring, 2 = Summer, 3 = Autumn).
///     Mirrors <c>Assets/Shaders/seasons.slang</c> so CPU RT/scene code and GPU shaders stay in lockstep.
/// </summary>
public static class Seasons
{
    public const float Winter = 0.0f;
    public const float Spring = 1.0f;
    public const float Summer = 2.0f;
    public const float Autumn = 3.0f;

    public static readonly Vector3 SnowAlbedo = new(0.74f, 0.79f, 0.86f);

    public static float Wrap(float season) => season - 4f * MathF.Floor(season * 0.25f);

    public static float CircularDistance(float a, float b)
    {
        if (float.IsNaN(a) || float.IsNaN(b)) return float.PositiveInfinity;
        var d = MathF.Abs(Wrap(a) - Wrap(b));
        return MathF.Min(d, 4f - d);
    }

    public static float SnowWeight(float season) => SmoothStep(0.78f, 0.18f, CircularDistance(season, Winter));

    public static float FrostWeight(float season) => SmoothStep(0.88f, 0.20f, CircularDistance(season, Winter));

    public static float SpringWeight(float season) => SmoothStep(0.68f, 0.05f, CircularDistance(season, Spring));

    public static float AutumnWeight(float season)
    {
        var s = Wrap(season);
        return SmoothStep(2.25f, 2.95f, s) * (1f - SmoothStep(3.45f, 3.85f, s));
    }

    /// <summary>
    ///     Autumn falling-leaf activity weight in [0, 1]: ramps across 2.45..2.95, peaks through 2.95..3.35,
    ///     and tapers off by 3.65 as deciduous trees go bare. Exact 0.0 in Winter, Spring, and Summer.
    /// </summary>
    public static float LeafFallWeight(float season)
    {
        var s = Wrap(season);
        return SmoothStep(2.45f, 2.95f, s) * (1f - SmoothStep(3.35f, 3.65f, s));
    }

    public static float EffectiveSeason(float season, float speciesOffset, float treeJitter) =>
        Wrap(season - speciesOffset + treeJitter * 0.08f);

    public static float TreePhaseFromSeed(uint seed)
    {
        var h = unchecked(seed * 747796405u + 2891336453u);
        h = unchecked(((h >> (int)((h >> 28) + 4)) ^ h) * 277803737u);
        h ^= h >> 16;
        return (h & 0xFFFFu) * (2f / 65535f) - 1f;
    }

    /// <summary>True when a deciduous tree has shed its canopy for winter and should use its stem-only BLAS.</summary>
    public static bool IsDeciduousBare(float effSeason, uint species)
    {
        if (species == 2u) return false;
        var s = Wrap(effSeason);
        return s < 0.56f || s > 3.46f;
    }

    public static Vector3 FoliageColor(Vector3 summerLeaf, uint species, float effSeason, float variation)
    {
        var s = Wrap(effSeason);
        if (species == 2u)
        {
            var springW = SpringWeight(s);
            var autumnW = AutumnWeight(s);
            var frostW = FrostWeight(s);
            var col = Vector3.Lerp(summerLeaf, summerLeaf * new Vector3(1.16f, 1.30f, 0.86f), springW * 0.40f);
            col = Vector3.Lerp(col, summerLeaf * new Vector3(0.96f, 0.92f, 0.86f), autumnW * 0.22f);
            col = Vector3.Lerp(col, SnowAlbedo, frostW * 0.34f);
            return col;
        }

        var springFresh = SmoothStep(1.65f, 1.02f, s) * SmoothStep(0.45f, 0.84f, s);
        var youngCol = species == 1u
            ? new Vector3(0.185f, 0.285f, 0.042f)
            : new Vector3(0.140f, 0.228f, 0.036f);
        var result = Vector3.Lerp(summerLeaf, youngCol, springFresh * 0.82f);

        var autumnRaw = Math.Clamp((s - 2.35f) / 1.15f, 0f, 1f);
        if (autumnRaw > 0.001f)
        {
            var t = Math.Clamp(autumnRaw + variation * 0.16f * SmoothStep(0f, 0.25f, autumnRaw), 0f, 1f);
            if (species == 1u)
            {
                var gold = new Vector3(0.460f, 0.330f, 0.034f);
                var amber = new Vector3(0.390f, 0.205f, 0.026f);
                var ochre = new Vector3(0.195f, 0.105f, 0.034f);
                result = t < 0.45f
                    ? Vector3.Lerp(summerLeaf, gold, t / 0.45f)
                    : t < 0.80f
                        ? Vector3.Lerp(gold, amber, (t - 0.45f) / 0.35f)
                        : Vector3.Lerp(amber, ochre, (t - 0.80f) / 0.20f);
            }
            else
            {
                var gold = new Vector3(0.340f, 0.215f, 0.030f);
                var crimson = Vector3.Lerp(new Vector3(0.350f, 0.125f, 0.022f),
                    new Vector3(0.310f, 0.068f, 0.020f), Math.Clamp(0.5f + variation * 0.5f, 0f, 1f));
                var russet = new Vector3(0.165f, 0.066f, 0.026f);
                result = t < 0.40f
                    ? Vector3.Lerp(summerLeaf, gold, t / 0.40f)
                    : t < 0.72f
                        ? Vector3.Lerp(gold, crimson, (t - 0.40f) / 0.32f)
                        : Vector3.Lerp(crimson, russet, (t - 0.72f) / 0.28f);
            }
        }

        return result;
    }

    public static Vector3 LeafTransmissionTint(float season, uint species)
    {
        var springW = SpringWeight(season);
        var autumnW = AutumnWeight(season);
        var frostW = FrostWeight(season);
        var tint = new Vector3(1.45f, 1.25f, 0.50f);
        tint = Vector3.Lerp(tint, new Vector3(1.58f, 1.38f, 0.44f), springW * 0.85f);
        if (species != 2u)
            tint = Vector3.Lerp(tint, new Vector3(1.65f, 0.98f, 0.30f), autumnW);
        else
            tint = Vector3.Lerp(tint, new Vector3(1.05f, 1.12f, 1.08f), frostW * 0.75f);
        return tint;
    }

    /// <summary>Non-RT ambient ground bounce color matching seasonal ground cover (exact summer baseline at 2.0).</summary>
    public static Vector3 AmbientGroundColor(float season)
    {
        var springW = SpringWeight(season);
        var autumnW = AutumnWeight(season);
        var snowW = SnowWeight(season);
        var col = new Vector3(0.17f, 0.21f, 0.12f);
        col = Vector3.Lerp(col, new Vector3(0.19f, 0.24f, 0.12f), springW * 0.75f);
        col = Vector3.Lerp(col, new Vector3(0.22f, 0.16f, 0.08f), autumnW * 0.85f);
        col = Vector3.Lerp(col, new Vector3(0.35f, 0.40f, 0.47f), snowW * 0.92f);
        return col;
    }

    public static string Name(float season)
    {
        var s = Wrap(season);
        return s switch
        {
            < 0.5f or >= 3.5f => "Winter",
            < 1.5f => "Spring",
            < 2.5f => "Summer",
            _ => "Autumn"
        };
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
