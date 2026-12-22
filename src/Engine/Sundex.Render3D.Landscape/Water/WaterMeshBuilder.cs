using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Water;

/// <summary>Per-vertex water surface data (36 bytes), matching <c>water_forward.slang</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct WaterVertex
{
    public Vector3 Position;
    public Vector2 FlowDir;
    public Vector2 RiverUV;
    public Vector2 Meta; // Y = edgeFeather (1 interior, 0 outer horizon fade)
}

/// <summary>CPU mesh builders for adaptive lakes/polygons, spline-extruded river ribbons, and radial ocean grids.</summary>
public static class WaterMeshBuilder
{
    public static void AppendLakeMesh(LevelWaterBody body, List<WaterVertex> vertices, List<uint> indices)
    {
        var firstIndex = indices.Count;
        var boundsOpt = body.ComputeLakeBoundsXZ();
        if (boundsOpt is not { } bounds) return;

        var (minXZ, maxXZ) = bounds;
        var sizeX = maxXZ.X - minXZ.X;
        var sizeZ = maxXZ.Y - minXZ.Y;
        if (sizeX < 0.05f || sizeZ < 0.05f) return;

        var hasPoly = body.Polygon.Count >= 3;
        Vector2[]? worldPoly = null;
        if (hasPoly)
        {
            worldPoly = new Vector2[body.Polygon.Count];
            for (var i = 0; i < worldPoly.Length; i++)
                worldPoly[i] = body.Center + body.Polygon[i];
        }

        var maxDim = MathF.Max(sizeX, sizeZ);
        var targetStep = Math.Clamp(maxDim / 48f, 0.75f, 4.0f);
        var cellsX = Math.Clamp((int)MathF.Ceiling(sizeX / targetStep), 2, 96);
        var cellsZ = Math.Clamp((int)MathF.Ceiling(sizeZ / targetStep), 2, 96);
        var stepX = sizeX / cellsX;
        var stepZ = sizeZ / cellsZ;

        var baseVertex = (uint)vertices.Count;
        var stride = (uint)(cellsX + 1);
        for (var iz = 0; iz <= cellsZ; iz++)
        {
            var z = minXZ.Y + iz * stepZ;
            var vNorm = (float)iz / cellsZ;
            for (var ix = 0; ix <= cellsX; ix++)
            {
                var x = minXZ.X + ix * stepX;
                var uNorm = (float)ix / cellsX;
                vertices.Add(new WaterVertex
                {
                    Position = new Vector3(x, body.Elevation, z),
                    FlowDir = Vector2.Zero,
                    RiverUV = new Vector2(uNorm, vNorm),
                    Meta = new Vector2(0f, 1f)
                });
            }
        }

        for (var iz = 0; iz < cellsZ; iz++)
        for (var ix = 0; ix < cellsX; ix++)
        {
            if (worldPoly is not null)
            {
                var x0 = minXZ.X + ix * stepX;
                var z0 = minXZ.Y + iz * stepZ;
                var x1 = x0 + stepX;
                var z1 = z0 + stepZ;
                var cx = (x0 + x1) * 0.5f;
                var cz = (z0 + z1) * 0.5f;
                if (!PointInPolygon(cx, cz, worldPoly)
                    && !PointInPolygon(x0, z0, worldPoly)
                    && !PointInPolygon(x1, z0, worldPoly)
                    && !PointInPolygon(x0, z1, worldPoly)
                    && !PointInPolygon(x1, z1, worldPoly))
                {
                    continue;
                }
            }

            var a = baseVertex + (uint)iz * stride + (uint)ix;
            var b = a + 1u;
            var c = a + stride;
            var d = c + 1u;
            // Winding (+Y front face, matching terrain_forward.slang)
            indices.Add(c);
            indices.Add(d);
            indices.Add(b);
            indices.Add(c);
            indices.Add(b);
            indices.Add(a);
        }

        // Tiny polygon fallback: if grid missed a sliver polygon, emit a fan from its centroid.
        if (worldPoly is not null && indices.Count == firstIndex)
        {
            var centroid = Vector2.Zero;
            for (var i = 0; i < worldPoly.Length; i++) centroid += worldPoly[i];
            centroid /= worldPoly.Length;

            var centerIdx = (uint)vertices.Count;
            vertices.Add(new WaterVertex
            {
                Position = new Vector3(centroid.X, body.Elevation, centroid.Y),
                FlowDir = Vector2.Zero,
                RiverUV = new Vector2(0.5f, 0.5f),
                Meta = new Vector2(0f, 1f)
            });
            for (var i = 0; i < worldPoly.Length; i++)
            {
                vertices.Add(new WaterVertex
                {
                    Position = new Vector3(worldPoly[i].X, body.Elevation, worldPoly[i].Y),
                    FlowDir = Vector2.Zero,
                    RiverUV = Vector2.Zero,
                    Meta = new Vector2(0f, 1f)
                });
            }
            for (var i = 0; i < worldPoly.Length; i++)
            {
                var next = (i + 1) % worldPoly.Length;
                indices.Add(centerIdx);
                indices.Add(centerIdx + 1u + (uint)next);
                indices.Add(centerIdx + 1u + (uint)i);
            }
        }
    }

    /// <summary>
    ///     Adds the part of a lake within a square, split into cells. The corners of cells that reach over the shore are pulled
    ///     back to just past it.
    /// </summary>
    internal static void AppendLakeTile(WaterSpatialIndex.Lake lake, Vector2 min, float size, int cells, List<WaterVertex> vertices,
        List<uint> indices)
    {
        const float over = 1f;
        ReadOnlySpan<Vector2> polygon = lake.WorldPolygon ??
            [lake.MinXZ, new Vector2(lake.MaxXZ.X, lake.MinXZ.Y), lake.MaxXZ, new Vector2(lake.MinXZ.X, lake.MaxXZ.Y)];
        var step = size / cells;
        var side = cells + 1;
        var inside = new bool[side * side];
        for (var z = 0; z < side; z++)
        for (var x = 0; x < side; x++)
            inside[z * side + x] = lake.Contains(min.X + x * step, min.Y + z * step);

        // Cells that the shore runs through, in steps of half a cell.
        var used = new bool[cells * cells];
        for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
        {
            var (a, b) = ((polygon[j] - min) / step, (polygon[i] - min) / step);
            var steps = (int)((b - a).Length * 2f) + 1;
            for (var s = 0; s <= steps; s++)
            {
                var at = Vector2.Lerp(a, b, (float)s / steps);
                if (at.X >= 0f && at.Y >= 0f && at.X < cells && at.Y < cells) used[(int)at.Y * cells + (int)at.X] = true;
            }
        }

        var numbers = new uint[side * side];
        for (var z = 0; z < cells; z++)
        for (var x = 0; x < cells; x++)
        {
            var at = z * side + x;
            if (!used[z * cells + x] && !inside[at] && !inside[at + 1] && !inside[at + side] && !inside[at + side + 1]) continue;
            var (a, b, c, d) = (Vertex(x, z), Vertex(x + 1, z), Vertex(x, z + 1), Vertex(x + 1, z + 1));
            indices.AddRange([c, d, b, c, b, a]);
        }

        // As a number: its place in the list plus one, once it's there.
        uint Vertex(int x, int z)
        {
            ref var number = ref numbers[z * side + x];
            if (number != 0) return number - 1;
            var at = min + new Vector2(x, z) * step;
            if (!inside[z * side + x]) at = PullIn(lake, at, over);
            vertices.Add(new WaterVertex
            {
                Position = new Vector3(at.X, lake.Body.Elevation, at.Y),
                RiverUV = new Vector2((at.X - lake.MinXZ.X) / (lake.MaxXZ.X - lake.MinXZ.X), (at.Y - lake.MinXZ.Y) / (lake.MaxXZ.Y - lake.MinXZ.Y)),
                Meta = new Vector2(0f, 1f)
            });
            number = (uint)vertices.Count;
            return number - 1;
        }
    }

    // The place closest to one outside of a lake that's no further than that from its shore.
    private static Vector2 PullIn(WaterSpatialIndex.Lake lake, Vector2 at, float over)
    {
        if (lake.WorldPolygon is not { } polygon)
            return Vector2.Clamp(at, lake.MinXZ - new Vector2(over), lake.MaxXZ + new Vector2(over));
        var (best, bestSq) = (at, float.MaxValue);
        for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
        {
            var ab = polygon[i] - polygon[j];
            var on = polygon[j] + ab * Math.Clamp(Vector2.Dot(at - polygon[j], ab) / MathF.Max(1e-6f, ab.LengthSquared), 0f, 1f);
            if ((on - at).LengthSquared < bestSq) (best, bestSq) = (on, (on - at).LengthSquared);
        }
        return bestSq <= over * over ? at : best + (at - best) * (over / MathF.Sqrt(bestSq));
    }

    /// <summary>How far the rows of a river are apart up close.</summary>
    internal static float RiverSpacing(LevelSpline spline) => Math.Clamp(MathF.Max(0.5f, spline.Width) * 0.35f, 1.0f, 3.0f);

    /// <summary>
    ///     Adds a river from one of its rows to another, using every <paramref name="step" />th. With <paramref name="uncut" />
    ///     it lies on that world's ground as it is without splines.
    /// </summary>
    internal static void AppendRiverRows(LevelWaterBody body, LevelSpline spline, List<SplineSample> samples, float spacing, int first, int last,
        int step, WaterSpatialIndex index, World? uncut, List<WaterVertex> vertices, List<uint> indices)
    {
        var width = MathF.Max(0.5f, spline.Width);
        var halfWidth = width * 0.5f + 0.45f; // Tuck bank edge slightly into carved terrain
        var crossCols = step switch { 1 => Math.Clamp((int)MathF.Ceiling(width / 1.5f), 4, 12), < 32 => 2, _ => 1 };
        var stride = (uint)crossCols + 1;
        for (var row = first;; row = Math.Min(last, row + step))
        {
            var s = samples[row];
            var tanXZ = s.Tangent.Xz;
            if (tanXZ.LengthSquared > 1e-8f) tanXZ.Normalize();
            else tanXZ = Vector2.UnitY;
            // Right perpendicular in XZ (so +v goes from left bank to right bank)
            var rightXZ = new Vector2(-tanXZ.Y, tanXZ.X);
            var surfaceY = s.Position.Y + body.Elevation;

            for (var c = 0; c <= crossCols; c++)
            {
                var vNorm = (float)c / crossCols * 2f - 1f; // [-1..1]
                var xz = s.Position.Xz + rightXZ * (vNorm * halfWidth);
                var y = uncut is null ? surfaceY : MathF.Max(surfaceY, uncut.HeightWithoutSplines(xz.X, xz.Y) + 0.25f);
                vertices.Add(new WaterVertex
                {
                    Position = new Vector3(xz.X, y, xz.Y),
                    FlowDir = tanXZ,
                    RiverUV = new Vector2(s.Distance, vNorm),
                    Meta = new Vector2(0f, IsWithinLake(xz) ? 0f : 1f)
                });

                // Tests both ways along the river too, so that it fades out over the lake and not before it.
                bool IsWithinLake(Vector2 at) =>
                    index.LakeCovers(at, surfaceY) && index.LakeCovers(at + tanXZ * spacing, surfaceY)
                                                   && index.LakeCovers(at - tanXZ * spacing, surfaceY);
            }
            if (row == last) break;

            var a = (uint)vertices.Count - stride;
            for (var c = 0u; c < crossCols; c++, a++)
            {
                // Choose winding so cross product faces +Y regardless of spline direction
                var (b, next, d) = (a + 1, a + stride, a + stride + 1);
                indices.AddRange([next, b, d, next, a, b]);
            }
        }
    }

    /// <summary>Builds a reusable camera-centered radial ocean grid extending to ~2.4 km with horizon feathering.</summary>
    public static (WaterVertex[] Vertices, uint[] Indices) BuildOceanGrid(int radialRings = 56, int angularSegments = 64)
    {
        var vertices = new List<WaterVertex>((radialRings + 1) * (angularSegments + 1));
        var indices = new List<uint>(radialRings * angularSegments * 6);

        // Exponential radial spacing: fine 2 m near camera -> ~2400 m near horizon.
        const float maxRadius = 2400f;
        for (var r = 0; r <= radialRings; r++)
        {
            var t = (float)r / radialRings;
            var radius = t == 0f ? 0f : 2.0f * (MathF.Pow(1f + maxRadius * 0.5f, t) - 1f);
            var feather = 1f - SmoothStep(0.86f, 1.0f, t);

            for (var a = 0; a <= angularSegments; a++)
            {
                var angle = (float)a / angularSegments * MathF.Tau;
                var x = MathF.Cos(angle) * radius;
                var z = MathF.Sin(angle) * radius;
                vertices.Add(new WaterVertex
                {
                    Position = new Vector3(x, 0f, z),
                    FlowDir = Vector2.Zero,
                    RiverUV = new Vector2((float)a / angularSegments, t),
                    Meta = new Vector2(0f, feather)
                });
            }
        }

        var stride = (uint)(angularSegments + 1);
        for (var r = 0; r < radialRings; r++)
        for (var a = 0; a < angularSegments; a++)
        {
            var v0 = (uint)r * stride + (uint)a;
            var v1 = v0 + 1u;
            var v2 = v0 + stride;
            var v3 = v2 + 1u;
            indices.Add(v0);
            indices.Add(v2);
            indices.Add(v1);
            indices.Add(v1);
            indices.Add(v2);
            indices.Add(v3);
        }

        return ([.. vertices], [.. indices]);
    }

    private static bool PointInPolygon(float px, float pz, IReadOnlyList<Vector2> poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var a = poly[i];
            var b = poly[j];
            if ((a.Y > pz) != (b.Y > pz) && px < (b.X - a.X) * (pz - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
