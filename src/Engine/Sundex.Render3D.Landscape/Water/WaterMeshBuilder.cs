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
    public Vector2 Meta; // X = bodyIndex, Y = edgeFeather (1 interior, 0 outer horizon fade)
}

/// <summary>Generated water mesh slice for a single <see cref="LevelWaterBody" />.</summary>
public readonly record struct WaterMeshBatch(
    int BodyIndex,
    WaterBodyKind Kind,
    float Elevation,
    int FirstIndex,
    int IndexCount,
    Vector3 BoundsCenter,
    Vector3 BoundsExtent);

/// <summary>CPU mesh builders for adaptive lakes/polygons, spline-extruded river ribbons, and radial ocean grids.</summary>
public static class WaterMeshBuilder
{
    public static void AppendLakeMesh(
        LevelWaterBody body,
        int bodyIndex,
        List<WaterVertex> vertices,
        List<uint> indices,
        out int firstIndex,
        out int indexCount)
    {
        firstIndex = indices.Count;
        var boundsOpt = body.ComputeLakeBoundsXZ();
        if (boundsOpt is not { } bounds)
        {
            indexCount = 0;
            return;
        }

        var (minXZ, maxXZ) = bounds;
        var sizeX = maxXZ.X - minXZ.X;
        var sizeZ = maxXZ.Y - minXZ.Y;
        if (sizeX < 0.05f || sizeZ < 0.05f)
        {
            indexCount = 0;
            return;
        }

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
                    Meta = new Vector2(bodyIndex, 1f)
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
                Meta = new Vector2(bodyIndex, 1f)
            });
            for (var i = 0; i < worldPoly.Length; i++)
            {
                vertices.Add(new WaterVertex
                {
                    Position = new Vector3(worldPoly[i].X, body.Elevation, worldPoly[i].Y),
                    FlowDir = Vector2.Zero,
                    RiverUV = Vector2.Zero,
                    Meta = new Vector2(bodyIndex, 1f)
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

        indexCount = indices.Count - firstIndex;
    }

    public static void AppendRiverMesh(
        LevelWaterBody body,
        LevelSpline spline,
        int bodyIndex,
        List<WaterVertex> vertices,
        List<uint> indices,
        out int firstIndex,
        out int indexCount,
        IReadOnlyList<LevelWaterBody>? bodies = null)
    {
        firstIndex = indices.Count;
        if (spline.Points.Count < 2)
        {
            indexCount = 0;
            return;
        }

        var width = MathF.Max(0.5f, spline.Width);
        var halfWidth = width * 0.5f + 0.45f; // Tuck bank edge slightly into carved terrain
        var alongSpacing = Math.Clamp(width * 0.35f, 1.0f, 3.0f);
        var samples = LevelSplineMath.SampleBySpacing(spline, alongSpacing);
        if (samples.Count < 2)
        {
            indexCount = 0;
            return;
        }

        var crossCols = Math.Clamp((int)MathF.Ceiling(width / 1.5f), 4, 12);
        var vertsPerRow = crossCols + 1;
        var baseVertex = (uint)vertices.Count;

        for (var r = 0; r < samples.Count; r++)
        {
            var s = samples[r];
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
                vertices.Add(new WaterVertex
                {
                    Position = new Vector3(xz.X, surfaceY, xz.Y),
                    FlowDir = tanXZ,
                    RiverUV = new Vector2(s.Distance, vNorm),
                    Meta = new Vector2(bodyIndex, IsWithinLake(xz) ? 0f : 1f)
                });

                // Tests both ways along the river too, so that it fades out over the lake and not before it.
                bool IsWithinLake(Vector2 at) =>
                    LakeCovers(bodies, at, surfaceY) && LakeCovers(bodies, at + tanXZ * alongSpacing, surfaceY)
                                                     && LakeCovers(bodies, at - tanXZ * alongSpacing, surfaceY);
            }
        }

        var stride = (uint)vertsPerRow;
        for (var r = 0; r < samples.Count - 1; r++)
        for (var c = 0; c < crossCols; c++)
        {
            var a = baseVertex + (uint)r * stride + (uint)c;
            var b = a + 1u;
            var cIdx = a + stride;
            var d = cIdx + 1u;
            // Choose winding so cross product faces +Y regardless of spline direction
            indices.Add(cIdx);
            indices.Add(b);
            indices.Add(d);
            indices.Add(cIdx);
            indices.Add(a);
            indices.Add(b);
        }

        indexCount = indices.Count - firstIndex;
    }

    private static bool LakeCovers(IReadOnlyList<LevelWaterBody>? bodies, Vector2 at, float surfaceY)
    {
        if (bodies is null) return false;
        for (var i = 0; i < bodies.Count; i++)
        {
            var lake = bodies[i];
            if (lake.Kind != WaterBodyKind.Lake || !lake.Enabled || MathF.Abs(lake.Elevation - surfaceY) > 0.3f) continue;
            var local = at - lake.Center;
            if (lake.Polygon.Count < 3 ? MathF.Abs(local.X) < lake.HalfExtents.X && MathF.Abs(local.Y) < lake.HalfExtents.Y
                    : PointInPolygon(local.X, local.Y, lake.Polygon)) return true;
        }
        return false;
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
