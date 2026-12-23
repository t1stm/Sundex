using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Buildings;

/// <summary>The shape of the buildings on a level's plots: a plain block each, with a flat roof.</summary>
public static class BuildingMesh
{
    private const float Sunk = 2f; // how far walls go into the ground
    private const float LeastAbove = 2.5f; // how far a roof is over the highest ground at its walls

    /// <summary>How low the walls of a building start, and how high its roof is.</summary>
    // ponytail: a building stands on the ground without what's stamped along splines, and stays put when that's sculpted
    // until it's shaped again.
    public static (float Bottom, float Top) Stand(World world, in LevelPlots.Plot plot)
    {
        var (low, high) = (float.MaxValue, float.MinValue);
        foreach (var point in plot.Outline.Span)
        {
            var height = world.HeightWithoutSplines(point.X, point.Y);
            (low, high) = (MathF.Min(low, height), MathF.Max(high, height));
        }
        return (low - Sunk, MathF.Max(low + plot.Height, high + LeastAbove));
    }

    /// <summary>Adds the walls and the roof of a building. They face outwards, and the tint is the root of the colour.</summary>
    public static void Add(World world, in LevelPlots.Plot plot, List<RtVertex> vertices, List<uint> indices)
    {
        var (bottom, top) = Stand(world, plot);
        var outline = plot.Outline.ToArray();
        if (Area(outline) < 0f) Array.Reverse(outline);
        var (wall, roof) = TintsOf(plot);
        var (wallTint, roofTint) = (RtVertex.PackTintAo(wall, wall, (byte)(wall - 6), 255), RtVertex.PackTintAo(roof, roof, roof, 255));

        for (var i = 0; i < outline.Length; i++)
        {
            var (a, b) = (outline[i], outline[(i + 1) % outline.Length]);
            var along = b - a;
            if (along.LengthSquared < 1e-6f) continue;
            along.Normalize();
            var normal = RtVertex.PackOctNormal(new Vector3(along.Y, 0f, -along.X));
            var first = (uint)vertices.Count;
            for (var k = 0; k < 4; k++)
            {
                var at = (k & 1) == 0 ? a : b;
                vertices.Add(new RtVertex { Position = new Vector3(at.X, k < 2 ? bottom : top, at.Y), PackedOctNormal = normal, PackedTintAo = wallTint });
            }
            indices.AddRange([first, first + 2, first + 1, first + 1, first + 2, first + 3]);
        }

        var start = (uint)vertices.Count;
        var up = RtVertex.PackOctNormal(Vector3.UnitY);
        foreach (var at in outline) vertices.Add(new RtVertex { Position = new Vector3(at.X, top, at.Y), PackedOctNormal = up, PackedTintAo = roofTint });
        foreach (var (a, b, c) in Triangulate(outline)) indices.AddRange([start + (uint)a, start + (uint)c, start + (uint)b]);
    }

    /// <summary>The greys of a building's walls and roof, which vary a little from one to the next.</summary>
    internal static (byte Wall, byte Roof) TintsOf(in LevelPlots.Plot plot)
    {
        var at = plot.Outline.Span[0];
        var hash = (uint)((int)MathF.Round(at.X * 10f) * 73856093 ^ (int)MathF.Round(at.Y * 10f) * 19349663);
        hash = (hash ^ (hash >> 15)) * 2246822519u;
        hash ^= hash >> 13;
        return ((byte)(168 + (hash & 0xFF) * 45 / 255), (byte)(120 + ((hash >> 8) & 0xFF) * 40 / 255));
    }

    /// <summary>
    ///     The box around a building with the least area, made as much smaller as it takes to cover as much ground as the
    ///     building does. The first of its half sides runs along the angle.
    /// </summary>
    internal static (Vector2 Middle, Vector2 Half, float Angle) BoxOf(ReadOnlySpan<Vector2> outline)
    {
        var (best, middle, half, angle) = (float.MaxValue, Vector2.Zero, Vector2.Zero, 0f);
        for (var i = 0; i < outline.Length; i++)
        {
            var along = outline[(i + 1) % outline.Length] - outline[i];
            if (along.LengthSquared < 1e-6f) continue;
            along.Normalize();
            var across = new Vector2(-along.Y, along.X);
            var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
            foreach (var point in outline)
            {
                // Relative to one of the points, which keeps the products small.
                var at = new Vector2(Vector2.Dot(point - outline[0], along), Vector2.Dot(point - outline[0], across));
                (min, max) = (Vector2.ComponentMin(min, at), Vector2.ComponentMax(max, at));
            }
            var size = max - min;
            if (size.X * size.Y >= best) continue;
            best = size.X * size.Y;
            var centre = (min + max) * 0.5f;
            (middle, half, angle) = (outline[0] + along * centre.X + across * centre.Y, size * 0.5f, MathF.Atan2(along.Y, along.X));
        }
        return (middle, half * MathF.Sqrt(Math.Clamp(MathF.Abs(Area(outline)) / MathF.Max(best, 1e-3f), 0.05f, 1f)), angle);
    }

    internal static float Area(ReadOnlySpan<Vector2> outline)
    {
        var sum = 0f;
        for (var i = 2; i < outline.Length; i++) sum += Vector2.PerpDot(outline[i - 1] - outline[0], outline[i] - outline[0]);
        return sum * 0.5f;
    }

    /// <summary>
    ///     Cuts an outline with a positive area into triangles that go around the same way, by cutting off its corners. An
    ///     outline that crosses itself gets a roof too, if not a tidy one.
    /// </summary>
    internal static List<(int A, int B, int C)> Triangulate(ReadOnlySpan<Vector2> outline)
    {
        var left = new List<int>(outline.Length);
        for (var i = 0; i < outline.Length; i++) left.Add(i);
        var triangles = new List<(int, int, int)>(outline.Length - 2);
        while (left.Count > 3)
        {
            var (cut, fallback) = (-1, 0);
            for (var i = 0; i < left.Count && cut < 0; i++)
            {
                var (a, b, c) = (outline[left[(i + left.Count - 1) % left.Count]], outline[left[i]], outline[left[(i + 1) % left.Count]]);
                var turn = Vector2.PerpDot(b - a, c - b);
                if (turn <= 0f) continue;
                fallback = i;
                var isFree = true;
                foreach (var k in left)
                {
                    var p = outline[k];
                    // Outlines with a courtyard pass some places twice.
                    if (p == a || p == b || p == c) continue;
                    if (Vector2.PerpDot(b - a, p - a) >= 0f && Vector2.PerpDot(c - b, p - b) >= 0f && Vector2.PerpDot(a - c, p - c) >= 0f)
                    {
                        isFree = false;
                        break;
                    }
                }
                if (isFree) cut = i;
            }
            if (cut < 0) cut = fallback;
            Take(cut);
            left.RemoveAt(cut);
        }
        Take(1);
        return triangles;

        void Take(int i) => triangles.Add((left[(i + left.Count - 1) % left.Count], left[i], left[(i + 1) % left.Count]));
    }
}
