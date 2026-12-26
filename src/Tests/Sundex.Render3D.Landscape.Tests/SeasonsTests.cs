namespace Sundex.Render3D.Landscape.Tests;

public class SeasonsTests
{
    /// <summary>
    ///     A crown switches to its bare stems for rays and lamp shadows where the drawn one, whose cards shrink with
    ///     seasonLeafScale (seasons.slang), has about a thousandth of its leaf area left.
    /// </summary>
    [Fact]
    public void IsDeciduousBare_SwitchesWhereTheDrawnCrownIsAllButGone()
    {
        const float step = 0.01f;
        for (var i = 0; i < 400; i++)
        {
            var season = i * step;
            var area = DrawnLeafArea(season);
            if (Seasons.IsDeciduousBare(season, 0u)) Assert.True(area < 0.002f, $"{season}: bare, but {area} is drawn");
            else Assert.True(area > 0.0008f, $"{season}: in leaf, but only {area} is drawn");
            Assert.False(Seasons.IsDeciduousBare(season, 2u));
        }
    }

    // The mean leaf card area next to summer's, over the 64 card variations of tree_level_n.
    private static float DrawnLeafArea(float season)
    {
        var area = 0f;
        for (var variation = 0; variation < 64; variation++)
        {
            var offset = (variation * (2f / 63f) - 1f) * 0.12f;
            var shedStart = 3.06f + offset * 1.15f;
            var scale = SmoothStep(0.56f + offset, 1.16f + offset, season)
                * (1f - SmoothStep(shedStart, shedStart + 0.34f, season));
            if (scale > 0.01f) area += scale * scale / 64f;
        }
        return area;
    }

    private static float SmoothStep(float from, float to, float x)
    {
        var t = Math.Clamp((x - from) / (to - from), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
