using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Import;

/// <summary>Measured heights on a square grid and the land cover between them, before they become a <see cref="RealGround" />.</summary>
/// <param name="cover">WorldCover classes, <see cref="CoverCells" /> times as many each way.</param>
/// <param name="origin">World XZ of the first height.</param>
internal sealed class GroundGrid(float[] heights, byte[] cover, int side, Vector2 origin)
{
    /// <summary>Metres between heights, as in the source.</summary>
    public const int Spacing = 30;

    public const int CoverCells = RealGround.ForestCells;

    private const byte TreeCover = 10;
    private const byte BuiltUp = 50;

    private float[]? _builtUp;

    public float[] Heights { get; } = heights;
    public int Side { get; } = side;

    public Vector2 At(int x, int z) => origin + new Vector2(x, z) * Spacing;

    /// <summary>The heights between two corners, at least one each way as long as they're on the grid.</summary>
    public (int X0, int Z0, int X1, int Z1) CellsBetween(Vector2 min, Vector2 max)
    {
        var (from, to) = ((min - origin) / Spacing, (max - origin) / Spacing);
        return (Math.Clamp((int)MathF.Floor(from.X), 0, Side - 1), Math.Clamp((int)MathF.Floor(from.Y), 0, Side - 1),
            Math.Clamp((int)MathF.Ceiling(to.X), 0, Side - 1), Math.Clamp((int)MathF.Ceiling(to.Y), 0, Side - 1));
    }

    public float HeightNear(Vector2 at)
    {
        var p = (at - origin) / Spacing;
        var x = Math.Clamp((int)p.X, 0, Side - 2);
        var z = Math.Clamp((int)p.Y, 0, Side - 2);
        var (fx, fz) = (Math.Clamp(p.X - x, 0f, 1f), Math.Clamp(p.Y - z, 0f, 1f));
        var i = z * Side + x;
        return float.Lerp(float.Lerp(Heights[i], Heights[i + 1], fx), float.Lerp(Heights[i + Side], Heights[i + Side + 1], fx), fz);
    }

    /// <summary>Whether a place is in a village or a town.</summary>
    public bool IsBuiltUp(Vector2 at)
    {
        var p = (at - origin) / Spacing;
        var i = Math.Clamp((int)MathF.Round(p.Y), 0, Side - 1) * Side + Math.Clamp((int)MathF.Round(p.X), 0, Side - 1);
        return (_builtUp ??= FindBuiltUp())[i] > 0.5f;
    }

    /// <summary>
    ///     Takes the bumps out of towns: the heights were measured from above, over roofs and trees. What's left is the low
    ///     ground between them.
    /// </summary>
    // ponytail: forests stay as high as their tops, which shows only as a step at their edge. A canopy height map would take
    // that off too.
    public void LowerBuiltUpAreas()
    {
        const int houses = 2; // heights to each side that a block of houses covers
        var weight = _builtUp ??= FindBuiltUp();
        var slope = Blur(Blur(Heights, 8), 8);
        var bumps = new float[Heights.Length];
        for (var i = 0; i < bumps.Length; i++) bumps[i] = Heights[i] - slope[i];
        var low = Blur(Pick(Pick(bumps, houses, lowest: true), houses, lowest: false), houses);
        for (var i = 0; i < bumps.Length; i++) Heights[i] = float.Lerp(Heights[i], slope[i] + low[i], weight[i]);
    }

    /// <summary>Takes the forest away inside an outline and up to <paramref name="reach" /> metres around it.</summary>
    public void ClearForest(List<Vector2> outline, float reach)
    {
        const float cell = (float)Spacing / CoverCells;
        // Trees fray out of a cell's edge.
        reach += cell * 0.5f;
        var (min, max) = Lines.Bounds(outline);
        var (from, to) = ((min - origin - new Vector2(reach)) / cell, (max - origin + new Vector2(reach)) / cell);
        for (var z = Math.Max((int)from.Y, 0); z <= Math.Min((int)to.Y, Side * CoverCells - 1); z++)
        for (var x = Math.Max((int)from.X, 0); x <= Math.Min((int)to.X, Side * CoverCells - 1); x++)
        {
            ref var here = ref cover[z * Side * CoverCells + x];
            var at = origin + new Vector2(x + 0.5f, z + 0.5f) * cell;
            if (here == TreeCover && (Lines.DistanceTo(outline, at) < reach || Lines.Contains(outline, at))) here = 0;
        }
    }

    public RealGround Build()
    {
        var forest = new byte[cover.Length];
        for (var i = 0; i < forest.Length; i++) forest[i] = cover[i] == TreeCover ? (byte)1 : (byte)0;
        return RealGround.Create(Heights, forest, Side, Side, origin, Spacing);
    }

    // 1 in the middle of towns, falling to 0 outside them.
    private float[] FindBuiltUp()
    {
        var share = new float[Side * Side];
        const float cell = 1f / (CoverCells * CoverCells);
        for (var z = 0; z < Side * CoverCells; z++)
        for (var x = 0; x < Side * CoverCells; x++)
            if (cover[z * Side * CoverCells + x] == BuiltUp) share[z / CoverCells * Side + x / CoverCells] += cell;
        share = Blur(Blur(share, 5), 5);
        for (var i = 0; i < share.Length; i++)
        {
            var t = Math.Clamp(share[i] * 2.5f - 0.25f, 0f, 1f);
            share[i] = t * t * (3f - 2f * t);
        }
        return share;
    }

    private float[] Blur(float[] values, int reach) => Gather(values, reach, static window =>
    {
        var sum = 0f;
        foreach (var value in window) sum += value;
        return sum / window.Length;
    });

    private float[] Pick(float[] values, int reach, bool lowest) => Gather(values, reach, lowest
        ? static window =>
        {
            var least = float.MaxValue;
            foreach (var value in window) least = MathF.Min(least, value);
            return least;
        }
        : static window =>
        {
            var most = float.MinValue;
            foreach (var value in window) most = MathF.Max(most, value);
            return most;
        });

    // What a function makes of the values up to so many places away, along X and then along Z.
    private float[] Gather(float[] values, int reach, Func<ReadOnlySpan<float>, float> of)
    {
        foreach (var (step, line) in ((int, int)[])[(1, Side), (Side, 1)])
        {
            var from = values;
            var result = new float[values.Length];
            Parallel.For(0, Side, row =>
            {
                var padded = new float[Side + 2 * reach];
                for (var i = 0; i < padded.Length; i++) padded[i] = from[row * line + Math.Clamp(i - reach, 0, Side - 1) * step];
                for (var i = 0; i < Side; i++) result[row * line + i * step] = of(padded.AsSpan(i, 2 * reach + 1));
            });
            values = result;
        }
        return values;
    }
}
