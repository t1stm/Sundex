using DotRecast.Core.Numerics;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Buildings;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Navigation;

/// <summary>Extracted geometry and area volumes for a single 32×32 m navmesh tile (including border overlap).</summary>
public sealed class NavTileGeometry
{
    public Vector2i TileCoord { get; init; }
    public RcVec3f BoundsMin { get; init; }
    public RcVec3f BoundsMax { get; init; }
    public float[] Vertices { get; init; } = [];
    public int[] Indices { get; init; } = [];

    /// <summary>Per-triangle explicit area override (0xFF = let slope filter assign Ground; 0 = Unwalkable; else NavArea).</summary>
    public byte[] TriangleAreas { get; init; } = [];

    public List<NavBlockerVolume> BlockerVolumes { get; } = [];
    public List<LevelOffMeshLink> OffMeshLinks { get; } = [];
}

/// <summary>2D convex polygon + height band used to mark blocker volumes or dynamic obstacles unwalkable.</summary>
public readonly record struct NavBlockerVolume(float[] VertsXyz, float MinY, float MaxY, NavArea Area);

/// <summary>
///     Collects walkable and blocking geometry inside a 32×32 m tile + border from terrain heightfields,
///     tree trunks, buildings, static <see cref="LevelObject" /> colliders, blocker volumes, water hydrology, roads,
///     and dynamic obstacles.
/// </summary>
public static class NavGeometryCollector
{
    private const byte DefaultAreaSentinel = 0xFF;

    public static NavTileGeometry CollectTile(
        World world,
        Level level,
        Vector2i tileCoord,
        NavBakeSettings settings,
        Func<string, CookedMesh?>? meshLoader = null,
        IReadOnlyList<NavDynamicObstacle>? dynamicObstacles = null)
    {
        var side = LevelChunk.Side;
        var tileMinX = tileCoord.X * side;
        var tileMinZ = tileCoord.Y * side;
        var tileMaxX = tileMinX + side;
        var tileMaxZ = tileMinZ + side;

        var borderMeters = settings.TotalBorderVoxels * settings.CellSize;
        var collectPad = borderMeters + 2.0f;
        var minX = tileMinX - collectPad;
        var minZ = tileMinZ - collectPad;
        var maxX = tileMaxX + collectPad;
        var maxZ = tileMaxZ + collectPad;

        var verts = new List<float>(4096 * 3);
        var indices = new List<int>(4096 * 3);
        var triAreas = new List<byte>(4096);
        var blockers = new List<NavBlockerVolume>();
        var links = new List<LevelOffMeshLink>();

        var minY = float.PositiveInfinity;
        var maxY = float.NegativeInfinity;

        void ExpandY(float y)
        {
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        // Pre-sample road/trail splines overlapping this tile for fast corridor classification.
        var roadSegments = CollectRoadSegments(level, minX, minZ, maxX, maxZ);
        var hasWater = level.WaterBodies.Count > 0;

        // 1. Terrain heightfields (33×33 per chunk, omitting void-outside chunks).
        const int grid = LevelChunk.Side + 1;
        var minCx = FloorDiv((int)MathF.Floor(minX), side);
        var maxCx = FloorDiv((int)MathF.Floor(maxX), side);
        var minCz = FloorDiv((int)MathF.Floor(minZ), side);
        var maxCz = FloorDiv((int)MathF.Floor(maxZ), side);

        for (var cz = minCz; cz <= maxCz; cz++)
        for (var cx = minCx; cx <= maxCx; cx++)
        {
            var c = new Vector2i(cx, cz);
            if (level.Outside == LevelOutside.Void && level.Bounds is { } bounds && !bounds.ContainsChunk(c))
                continue;

            var baseVert = verts.Count / 3;
            var ox = cx * side;
            var oz = cz * side;
            for (var gz = 0; gz < grid; gz++)
            for (var gx = 0; gx < grid; gx++)
            {
                float wx = ox + gx;
                float wz = oz + gz;
                // ponytail: one height per place, so nobody walks over bridges. Add the meshes of their decks for that.
                var wy = world.Roads.Raise(wx, wz, world.EvalHeight(wx, wz));
                verts.Add(wx);
                verts.Add(wy);
                verts.Add(wz);
                ExpandY(wy);
            }

            for (var gz = 0; gz < side; gz++)
            for (var gx = 0; gx < side; gx++)
            {
                var v00 = baseVert + gz * grid + gx;
                var v10 = v00 + 1;
                var v01 = v00 + grid;
                var v11 = v01 + 1;

                var mx = ox + gx + 0.5f;
                var mz = oz + gz + 0.5f;
                var area = ClassifyTerrainCell(world, hasWater, roadSegments, mx, mz, settings);

                // CCW when viewed from +Y: (v00, v01, v10) and (v10, v01, v11) have +Y normals.
                indices.Add(v00); indices.Add(v01); indices.Add(v10);
                triAreas.Add(area);
                indices.Add(v10); indices.Add(v01); indices.Add(v11);
                triAreas.Add(area);
            }
        }

        // 2. Tree trunks with Radius > MinTrunkObstacleRadius -> solid cylindrical obstacles.
        var trunks = new List<TreeTrunkInfo>();
        world.QueryTreeTrunks(new Vector2(minX, minZ), new Vector2(maxX, maxZ), trunks);
        foreach (var trunk in trunks)
        {
            if (trunk.Radius <= settings.MinTrunkObstacleRadius) continue;
            var groundY = world.EvalHeight(trunk.Position.X, trunk.Position.Z);
            var h = MathF.Max(4.0f, settings.AgentHeight + 1.5f);
            AddCylinderObstacle(verts, indices, triAreas,
                new Vector3(trunk.Position.X, groundY - 0.5f, trunk.Position.Z),
                trunk.Radius, h + 0.5f, ExpandY);
        }

        // 3. Static LevelObjects with Collider != None (using cooked ColliderVertices/ColliderIndices when present).
        foreach (var obj in level.Objects)
        {
            if (!obj.Static || obj.Collider == ColliderMode.None) continue;
            var worldMat = obj.BuildWorldMatrix();
            CookedMesh? mesh = !string.IsNullOrWhiteSpace(obj.Mesh) && meshLoader is not null
                ? meshLoader(obj.Mesh)
                : null;

            if (obj.Collider == ColliderMode.Box || mesh is null)
            {
                var bMin = mesh is not null ? mesh.BoundsMin : new Vector3(-0.5f);
                var bMax = mesh is not null ? mesh.BoundsMax : new Vector3(0.5f);
                if (!OverlapsTileAabb(bMin, bMax, in worldMat, minX, minZ, maxX, maxZ)) continue;
                AddTransformedBox(verts, indices, triAreas, bMin, bMax, in worldMat, ExpandY);
            }
            else
            {
                if (!OverlapsTileAabb(mesh.BoundsMin, mesh.BoundsMax, in worldMat, minX, minZ, maxX, maxZ)) continue;
                AddCookedMeshCollider(verts, indices, triAreas, mesh, in worldMat, ExpandY);
            }
        }

        // The level's buildings, whose roofs nobody gets on.
        if (level.Plots is { HasBuildings: true } plots)
        {
            var found = new List<int>();
            plots.FindBuildings(new Vector2(minX, minZ), new Vector2(maxX, maxZ), found);
            var (corners, triangles) = (new List<RtVertex>(), new List<uint>());
            foreach (var i in found) BuildingMesh.Add(world, plots.All[i], corners, triangles);
            var first = verts.Count / 3;
            foreach (var corner in corners)
            {
                verts.Add(corner.Position.X); verts.Add(corner.Position.Y); verts.Add(corner.Position.Z);
                ExpandY(corner.Position.Y);
            }
            foreach (var index in triangles) indices.Add(first + (int)index);
            for (var i = 0; i < triangles.Count; i += 3) triAreas.Add((byte)NavArea.Unwalkable);
        }

        // 4. Blocker volumes -> unwalkable convex volumes.
        foreach (var vol in level.Volumes)
        {
            if (vol.Kind != LevelVolumeKind.Blocker) continue;
            var volFootprint = BuildVolumeFootprint(vol, out var vMinY, out var vMaxY);
            if (volFootprint is null) continue;
            if (!FootprintOverlaps(volFootprint, minX, minZ, maxX, maxZ)) continue;
            blockers.Add(new NavBlockerVolume(volFootprint, vMinY, vMaxY, NavArea.Unwalkable));
            ExpandY(vMinY);
            ExpandY(vMaxY);
        }

        // 5. Dynamic obstacles -> carved as solid obstacles / unwalkable volumes.
        if (dynamicObstacles is not null)
        {
            foreach (var ob in dynamicObstacles)
            {
                var (oMin, oMax) = ob.WorldBoundsXZ();
                if (oMax.X < minX || oMin.X > maxX || oMax.Y < minZ || oMin.Y > maxZ) continue;
                if (ob.IsBox)
                {
                    var fp = BuildOrientedRectFootprint(ob.Center, ob.HalfExtents.X, ob.HalfExtents.Z, ob.YawRadians);
                    var y0 = ob.Center.Y - ob.HalfExtents.Y;
                    var y1 = ob.Center.Y + ob.HalfExtents.Y;
                    blockers.Add(new NavBlockerVolume(fp, y0, y1, NavArea.Unwalkable));
                    ExpandY(y0);
                    ExpandY(y1);
                }
                else
                {
                    var fp = BuildCylinderFootprint(ob.Center, ob.Radius, 8);
                    var y0 = ob.Center.Y - 0.5f;
                    var y1 = ob.Center.Y + MathF.Max(ob.Height, settings.AgentHeight + 0.5f);
                    blockers.Add(new NavBlockerVolume(fp, y0, y1, NavArea.Unwalkable));
                    ExpandY(y0);
                    ExpandY(y1);
                }
            }
        }

        // 6. Off-mesh links whose start (or end if bidirectional) lies inside this tile.
        foreach (var link in level.OffMeshLinks)
        {
            var startIn = PointInTileXZ(link.Start, tileMinX, tileMinZ, tileMaxX, tileMaxZ);
            var endIn = PointInTileXZ(link.End, tileMinX, tileMinZ, tileMaxX, tileMaxZ);
            if (!startIn && !endIn) continue;
            links.Add(link);
            ExpandY(link.Start.Y);
            ExpandY(link.End.Y);
        }

        if (!float.IsFinite(minY) || !float.IsFinite(maxY))
        {
            minY = 0f;
            maxY = 10f;
        }
        else
        {
            minY -= 2f;
            maxY += settings.AgentHeight + 2f;
        }

        var result = new NavTileGeometry
        {
            TileCoord = tileCoord,
            BoundsMin = new RcVec3f(tileMinX, minY, tileMinZ),
            BoundsMax = new RcVec3f(tileMaxX, maxY, tileMaxZ),
            Vertices = verts.ToArray(),
            Indices = indices.ToArray(),
            TriangleAreas = triAreas.ToArray()
        };
        result.BlockerVolumes.AddRange(blockers);
        result.OffMeshLinks.AddRange(links);
        return result;
    }

    private static byte ClassifyTerrainCell(
        World world,
        bool hasWater,
        List<(Vector2 A, Vector2 B, float HalfWidthSq)> roadSegments,
        float x,
        float z,
        NavBakeSettings settings)
    {
        if (hasWater)
        {
            var ws = world.QueryWater(x, z);
            if (ws.InWater && ws.Depth > 0.02f)
            {
                if (ws.Depth <= settings.ShallowWaterDepth)
                    return (byte)NavArea.Wade;
                return settings.AllowSwimArea ? (byte)NavArea.Swim : (byte)NavArea.Unwalkable;
            }
        }

        if (roadSegments.Count > 0)
        {
            var p = new Vector2(x, z);
            for (var i = 0; i < roadSegments.Count; i++)
            {
                var seg = roadSegments[i];
                if (DistanceSqPointToSegment(p, seg.A, seg.B) <= seg.HalfWidthSq)
                    return (byte)NavArea.Road;
            }
        }

        return DefaultAreaSentinel;
    }

    private static List<(Vector2 A, Vector2 B, float HalfWidthSq)> CollectRoadSegments(
        Level level, float minX, float minZ, float maxX, float maxZ)
    {
        var segs = new List<(Vector2 A, Vector2 B, float HalfWidthSq)>();
        foreach (var spline in level.Splines)
        {
            if (spline.Kind is not (SplineKind.Road or SplineKind.Trail)) continue;
            if (spline.Points.Count < 2) continue;

            var halfW = MathF.Max(0.5f, spline.Width * 0.5f);
            if (spline.Road is { } road) halfW += MathF.Max(road.LeftSidewalk, road.RightSidewalk);
            var halfWSq = halfW * halfW;
            var samples = LevelSplineMath.SampleBySpacing(spline, 2.0f);
            if (samples.Count < 2) continue;

            for (var i = 1; i < samples.Count; i++)
            {
                var a = samples[i - 1].Position.Xz;
                var b = samples[i].Position.Xz;
                if (MathF.Max(a.X, b.X) + halfW < minX || MathF.Min(a.X, b.X) - halfW > maxX ||
                    MathF.Max(a.Y, b.Y) + halfW < minZ || MathF.Min(a.Y, b.Y) - halfW > maxZ)
                    continue;
                segs.Add((a, b, halfWSq));
            }
        }
        return segs;
    }

    private static float DistanceSqPointToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        var lenSq = ab.LengthSquared;
        if (lenSq <= 1e-8f) return (p - a).LengthSquared;
        var t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        var proj = a + ab * t;
        return (p - proj).LengthSquared;
    }

    private static void AddCylinderObstacle(
        List<float> verts, List<int> indices, List<byte> areas,
        Vector3 baseCenter, float radius, float height, Action<float> expandY)
    {
        const int sides = 8;
        var baseIdx = verts.Count / 3;
        expandY(baseCenter.Y);
        expandY(baseCenter.Y + height);
        for (var i = 0; i < sides; i++)
        {
            var ang = i * (MathHelper.TwoPi / sides);
            var x = baseCenter.X + MathF.Cos(ang) * radius;
            var z = baseCenter.Z + MathF.Sin(ang) * radius;
            verts.Add(x); verts.Add(baseCenter.Y); verts.Add(z);
            verts.Add(x); verts.Add(baseCenter.Y + height); verts.Add(z);
        }
        for (var i = 0; i < sides; i++)
        {
            var next = (i + 1) % sides;
            var b0 = baseIdx + i * 2;
            var t0 = b0 + 1;
            var b1 = baseIdx + next * 2;
            var t1 = b1 + 1;
            // Side quads marked unwalkable (0) so Recast carves a clean void around the trunk.
            indices.Add(b0); indices.Add(t0); indices.Add(b1); areas.Add((byte)NavArea.Unwalkable);
            indices.Add(b1); indices.Add(t0); indices.Add(t1); areas.Add((byte)NavArea.Unwalkable);
        }
    }

    private static void AddTransformedBox(
        List<float> verts, List<int> indices, List<byte> areas,
        Vector3 min, Vector3 max, in Matrix4 world, Action<float> expandY)
    {
        var baseIdx = verts.Count / 3;
        Span<Vector3> corners =
        [
            new(min.X, min.Y, min.Z), new(max.X, min.Y, min.Z),
            new(max.X, max.Y, min.Z), new(min.X, max.Y, min.Z),
            new(min.X, min.Y, max.Z), new(max.X, min.Y, max.Z),
            new(max.X, max.Y, max.Z), new(min.X, max.Y, max.Z)
        ];
        for (var i = 0; i < 8; i++)
        {
            var w = Vector3.TransformPosition(corners[i], world);
            verts.Add(w.X); verts.Add(w.Y); verts.Add(w.Z);
            expandY(w.Y);
        }

        ReadOnlySpan<int> boxTris =
        [
            // Top (+Y): 3, 7, 6 and 3, 6, 2
            3, 7, 6, 3, 6, 2,
            // Bottom (-Y): 0, 1, 5 and 0, 5, 4
            0, 1, 5, 0, 5, 4,
            // Front (+Z): 4, 5, 6 and 4, 6, 7
            4, 5, 6, 4, 6, 7,
            // Back (-Z): 1, 0, 3 and 1, 3, 2
            1, 0, 3, 1, 3, 2,
            // Right (+X): 5, 1, 2 and 5, 2, 6
            5, 1, 2, 5, 2, 6,
            // Left (-X): 0, 4, 7 and 0, 7, 3
            0, 4, 7, 0, 7, 3
        ];
        var flip = Determinant3x3(in world) < 0f;
        for (var i = 0; i < boxTris.Length; i += 3)
        {
            var a = baseIdx + boxTris[i];
            var b = baseIdx + boxTris[i + 1];
            var c = baseIdx + boxTris[i + 2];
            if (flip) (b, c) = (c, b);
            indices.Add(a); indices.Add(b); indices.Add(c);
            areas.Add(DefaultAreaSentinel);
        }
    }

    private static void AddCookedMeshCollider(
        List<float> verts, List<int> indices, List<byte> areas,
        CookedMesh mesh, in Matrix4 world, Action<float> expandY)
    {
        var baseIdx = verts.Count / 3;
        var flip = Determinant3x3(in world) < 0f;

        if (mesh.ColliderVertices is { Length: >= 3 } cVerts && mesh.ColliderIndices is { Length: >= 3 } cIdx)
        {
            for (var i = 0; i < cVerts.Length; i++)
            {
                var w = Vector3.TransformPosition(cVerts[i], world);
                verts.Add(w.X); verts.Add(w.Y); verts.Add(w.Z);
                expandY(w.Y);
            }
            for (var i = 0; i + 2 < cIdx.Length; i += 3)
            {
                var a = baseIdx + (int)cIdx[i];
                var b = baseIdx + (int)cIdx[i + 1];
                var c = baseIdx + (int)cIdx[i + 2];
                if (flip) (b, c) = (c, b);
                indices.Add(a); indices.Add(b); indices.Add(c);
                areas.Add(DefaultAreaSentinel);
            }
            return;
        }

        // Fallback to cooked mesh positions + indices (supports float3 and quantized positions).
        var vertCount = mesh.VertexCount;
        var mIdx = mesh.Indices;
        if (vertCount < 3 || mIdx.Length < 3) return;
        for (var i = 0; i < vertCount; i++)
        {
            var w = Vector3.TransformPosition(mesh.DequantizePosition(i), world);
            verts.Add(w.X); verts.Add(w.Y); verts.Add(w.Z);
            expandY(w.Y);
        }
        for (var i = 0; i + 2 < mIdx.Length; i += 3)
        {
            var a = baseIdx + (int)mIdx[i];
            var b = baseIdx + (int)mIdx[i + 1];
            var c = baseIdx + (int)mIdx[i + 2];
            if (flip) (b, c) = (c, b);
            indices.Add(a); indices.Add(b); indices.Add(c);
            areas.Add(DefaultAreaSentinel);
        }
    }

    private static bool OverlapsTileAabb(
        Vector3 min, Vector3 max, in Matrix4 world,
        float tileMinX, float tileMinZ, float tileMaxX, float tileMaxZ)
    {
        var wMinX = float.PositiveInfinity;
        var wMinZ = float.PositiveInfinity;
        var wMaxX = float.NegativeInfinity;
        var wMaxZ = float.NegativeInfinity;
        for (var i = 0; i < 8; i++)
        {
            var c = new Vector3(
                (i & 1) == 0 ? min.X : max.X,
                (i & 2) == 0 ? min.Y : max.Y,
                (i & 4) == 0 ? min.Z : max.Z);
            var w = Vector3.TransformPosition(c, world);
            if (w.X < wMinX) wMinX = w.X;
            if (w.X > wMaxX) wMaxX = w.X;
            if (w.Z < wMinZ) wMinZ = w.Z;
            if (w.Z > wMaxZ) wMaxZ = w.Z;
        }
        return wMaxX >= tileMinX && wMinX <= tileMaxX && wMaxZ >= tileMinZ && wMinZ <= tileMaxZ;
    }

    private static float[]? BuildVolumeFootprint(LevelVolume vol, out float minY, out float maxY)
    {
        if (vol.Shape == LevelVolumeShape.Sphere)
        {
            var r = MathF.Max(0.1f, vol.Extents.X);
            minY = vol.Position.Y - r;
            maxY = vol.Position.Y + r;
            return BuildCylinderFootprint(vol.Position, r, 8);
        }

        if (vol.Shape == LevelVolumeShape.Polygon && vol.Polygon.Count >= 3)
        {
            minY = vol.Position.Y - vol.Extents.Y;
            maxY = vol.Position.Y + vol.Extents.Y;
            var world = vol.BuildWorldMatrix();
            var fp = new float[vol.Polygon.Count * 3];
            for (var i = 0; i < vol.Polygon.Count; i++)
            {
                var p = Vector3.TransformPosition(new Vector3(vol.Polygon[i].X, 0f, vol.Polygon[i].Y), world);
                fp[i * 3 + 0] = p.X;
                fp[i * 3 + 1] = vol.Position.Y;
                fp[i * 3 + 2] = p.Z;
            }
            return fp;
        }

        // Oriented Box
        minY = vol.Position.Y - vol.Extents.Y;
        maxY = vol.Position.Y + vol.Extents.Y;
        return BuildOrientedRectFootprint(vol.Position, vol.Extents.X, vol.Extents.Z,
            MathHelper.DegreesToRadians(vol.Rotation.Y));
    }

    private static float[] BuildOrientedRectFootprint(Vector3 center, float hx, float hz, float yawRad)
    {
        var c = MathF.Cos(yawRad);
        var s = MathF.Sin(yawRad);
        Span<Vector2> local = [new(-hx, -hz), new(hx, -hz), new(hx, hz), new(-hx, hz)];
        var fp = new float[12];
        for (var i = 0; i < 4; i++)
        {
            var wx = center.X + local[i].X * c - local[i].Y * s;
            var wz = center.Z + local[i].X * s + local[i].Y * c;
            fp[i * 3 + 0] = wx;
            fp[i * 3 + 1] = center.Y;
            fp[i * 3 + 2] = wz;
        }
        return fp;
    }

    private static float[] BuildCylinderFootprint(Vector3 center, float radius, int sides)
    {
        var fp = new float[sides * 3];
        for (var i = 0; i < sides; i++)
        {
            var ang = i * (MathHelper.TwoPi / sides);
            fp[i * 3 + 0] = center.X + MathF.Cos(ang) * radius;
            fp[i * 3 + 1] = center.Y;
            fp[i * 3 + 2] = center.Z + MathF.Sin(ang) * radius;
        }
        return fp;
    }

    private static bool FootprintOverlaps(float[] fp, float minX, float minZ, float maxX, float maxZ)
    {
        float fMinX = float.PositiveInfinity, fMaxX = float.NegativeInfinity;
        float fMinZ = float.PositiveInfinity, fMaxZ = float.NegativeInfinity;
        for (var i = 0; i < fp.Length; i += 3)
        {
            var x = fp[i];
            var z = fp[i + 2];
            if (x < fMinX) fMinX = x;
            if (x > fMaxX) fMaxX = x;
            if (z < fMinZ) fMinZ = z;
            if (z > fMaxZ) fMaxZ = z;
        }
        return fMaxX >= minX && fMinX <= maxX && fMaxZ >= minZ && fMinZ <= maxZ;
    }

    internal static int FloorDiv(int a, int b) => (a >= 0) ? (a / b) : ((a - b + 1) / b);

    private static bool PointInTileXZ(Vector3 p, float minX, float minZ, float maxX, float maxZ) =>
        p.X >= minX && p.X <= maxX && p.Z >= minZ && p.Z <= maxZ;

    private static float Determinant3x3(in Matrix4 m) =>
        m.M11 * (m.M22 * m.M33 - m.M23 * m.M32) -
        m.M12 * (m.M21 * m.M33 - m.M23 * m.M31) +
        m.M13 * (m.M21 * m.M32 - m.M22 * m.M31);
}
