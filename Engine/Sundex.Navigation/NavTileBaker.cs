using System.Buffers.Binary;
using System.Text;
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using DotRecast.Recast;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Navigation;

/// <summary>
///     Bakes 32×32 m Detour navmesh tiles aligned 1:1 with <see cref="LevelChunk" /> (with border overlap for
///     seamless cross-chunk polygon portals) and serializes them to/from <c>NavMesh/&lt;cx&gt;_&lt;cz&gt;.snx.nav</c>.
/// </summary>
public static class NavTileBaker
{
    private static ReadOnlySpan<byte> Magic => "SNXV"u8;
    private const ushort FormatVersion = 1;
    private const byte DefaultAreaSentinel = 0xFF;

    public static string TileRelativePath(Vector2i coord) => $"NavMesh/{coord.X}_{coord.Y}.snx.nav";

    public static bool TryParseTilePath(string relativePath, out Vector2i coord)
    {
        coord = default;
        var file = Path.GetFileName(relativePath);
        if (!file.EndsWith(".snx.nav", StringComparison.OrdinalIgnoreCase)) return false;
        var stem = file[..^".snx.nav".Length];
        var sep = stem.IndexOf('_');
        if (sep <= 0 || sep >= stem.Length - 1) return false;
        if (int.TryParse(stem[..sep], out var cx) && int.TryParse(stem[(sep + 1)..], out var cz))
        {
            coord = new Vector2i(cx, cz);
            return true;
        }
        return false;
    }

    public static DtMeshData? BakeTile(
        World world,
        Level level,
        Vector2i tileCoord,
        NavBakeSettings settings,
        Func<string, CookedMesh?>? meshLoader = null,
        IReadOnlyList<NavDynamicObstacle>? dynamicObstacles = null)
    {
        var geom = NavGeometryCollector.CollectTile(world, level, tileCoord, settings, meshLoader, dynamicObstacles);
        return BakeTileFromGeometry(geom, settings);
    }

    public static DtMeshData? BakeTileFromGeometry(NavTileGeometry geom, NavBakeSettings settings)
    {
        var numTris = geom.Indices.Length / 3;
        if (numTris == 0) return null;

        var cs = settings.CellSize;
        var ch = settings.CellHeight;
        var tileVoxels = settings.TileVoxels;
        var borderSize = settings.TotalBorderVoxels;
        var gridWidth = tileVoxels + borderSize * 2;
        var gridHeight = tileVoxels + borderSize * 2;

        var bmin = new RcVec3f(
            geom.BoundsMin.X - borderSize * cs,
            geom.BoundsMin.Y,
            geom.BoundsMin.Z - borderSize * cs);
        var bmax = new RcVec3f(
            geom.BoundsMax.X + borderSize * cs,
            geom.BoundsMax.Y,
            geom.BoundsMax.Z + borderSize * cs);

        var ctx = new RcContext();
        var solid = new RcHeightfield(gridWidth, gridHeight, bmin, bmax, cs, ch, borderSize);

        // 1. Mark walkable triangles by slope, then apply explicit per-triangle areas (Road/Wade/Swim/Unwalkable).
        var groundMod = new RcAreaModification((int)NavArea.Ground);
        var triAreas = RcRecast.MarkWalkableTriangles(ctx, settings.MaxSlopeDegrees, geom.Vertices, geom.Indices, numTris, groundMod);
        for (var i = 0; i < numTris; i++)
        {
            var explicitArea = geom.TriangleAreas[i];
            if (explicitArea == DefaultAreaSentinel) continue;
            if (explicitArea == (byte)NavArea.Unwalkable)
                triAreas[i] = 0; // RC_NULL_AREA
            else if (triAreas[i] != 0)
                triAreas[i] = explicitArea;
        }

        // 2. Rasterize triangles into solid heightfield.
        RcRasterizations.RasterizeTriangles(ctx, geom.Vertices, geom.Indices, triAreas, numTris, solid, settings.WalkableClimbVoxels);

        // 3. Filter unwalkable ledges, overhangs, and low ceilings.
        RcFilters.FilterLowHangingWalkableObstacles(ctx, settings.WalkableClimbVoxels, solid);
        RcFilters.FilterLedgeSpans(ctx, settings.WalkableHeightVoxels, settings.WalkableClimbVoxels, solid);
        RcFilters.FilterWalkableLowHeightSpans(ctx, settings.WalkableHeightVoxels, solid);

        // 4. Compact heightfield and erode by agent radius.
        var chf = RcCompacts.BuildCompactHeightfield(ctx, settings.WalkableHeightVoxels, settings.WalkableClimbVoxels, solid);
        RcAreas.ErodeWalkableArea(ctx, settings.WalkableRadiusVoxels, chf);

        // 5. Stamp blocker volumes and dynamic obstacles as unwalkable (or explicit area).
        foreach (var blocker in geom.BlockerVolumes)
        {
            var areaMod = new RcAreaModification((int)blocker.Area);
            RcAreas.MarkConvexPolyArea(ctx, blocker.VertsXyz, blocker.MinY, blocker.MaxY, areaMod, chf);
        }

        // 6. Distance field & watershed regions.
        RcRegions.BuildDistanceField(ctx, chf);
        var minRegionArea = (int)MathF.Round(settings.RegionMinArea * settings.RegionMinArea);
        var mergeRegionArea = (int)MathF.Round(settings.RegionMergeArea * settings.RegionMergeArea);
        RcRegions.BuildRegions(ctx, chf, minRegionArea, mergeRegionArea);

        // 7. Contours & polygon mesh.
        var maxEdgeLenVoxels = (int)MathF.Round(settings.EdgeMaxLen / cs);
        var cset = RcContours.BuildContours(ctx, chf, settings.EdgeMaxError, maxEdgeLenVoxels, RcBuildContoursFlags.RC_CONTOUR_TESS_WALL_EDGES);
        if (cset.conts.Count == 0) return null;

        var pmesh = RcMeshs.BuildPolyMesh(ctx, cset, settings.MaxVertsPerPoly);
        if (pmesh.npolys == 0) return null;

        // Assign polygon flags from area IDs.
        for (var i = 0; i < pmesh.npolys; i++)
        {
            var area = (NavArea)pmesh.areas[i];
            pmesh.flags[i] = area switch
            {
                NavArea.Unwalkable => 0,
                NavArea.Swim => (int)NavPolyFlags.Swim,
                NavArea.Jump or NavArea.Ladder => (int)(NavPolyFlags.Jump | NavPolyFlags.Walk),
                _ => (int)NavPolyFlags.Walk
            };
        }

        // 8. Detail mesh.
        var detailSampleDist = settings.DetailSampleDist < 0.9f ? 0f : cs * settings.DetailSampleDist;
        var detailSampleMaxError = ch * settings.DetailSampleMaxError;
        var dmesh = RcMeshDetails.BuildPolyMeshDetail(ctx, pmesh, chf, detailSampleDist, detailSampleMaxError);

        // 9. Populate Detour tile params (including off-mesh connections).
        var createParams = new DtNavMeshCreateParams
        {
            verts = pmesh.verts,
            vertCount = pmesh.nverts,
            polys = pmesh.polys,
            polyAreas = pmesh.areas,
            polyFlags = pmesh.flags,
            polyCount = pmesh.npolys,
            nvp = pmesh.nvp,
            detailMeshes = dmesh?.meshes ?? [],
            detailVerts = dmesh?.verts ?? [],
            detailVertsCount = dmesh?.nverts ?? 0,
            detailTris = dmesh?.tris ?? [],
            detailTriCount = dmesh?.ntris ?? 0,
            walkableHeight = settings.AgentHeight,
            walkableRadius = settings.AgentRadius,
            walkableClimb = settings.MaxClimb,
            bmin = pmesh.bmin,
            bmax = pmesh.bmax,
            cs = cs,
            ch = ch,
            tileX = geom.TileCoord.X,
            tileZ = geom.TileCoord.Y,
            tileLayer = 0,
            buildBvTree = true
        };

        if (geom.OffMeshLinks.Count > 0)
        {
            var n = geom.OffMeshLinks.Count;
            createParams.offMeshConCount = n;
            createParams.offMeshConVerts = new float[n * 6];
            createParams.offMeshConRad = new float[n];
            createParams.offMeshConDir = new int[n];
            createParams.offMeshConAreas = new int[n];
            createParams.offMeshConFlags = new int[n];
            createParams.offMeshConUserID = new int[n];

            for (var i = 0; i < n; i++)
            {
                var link = geom.OffMeshLinks[i];
                createParams.offMeshConVerts[i * 6 + 0] = link.Start.X;
                createParams.offMeshConVerts[i * 6 + 1] = link.Start.Y;
                createParams.offMeshConVerts[i * 6 + 2] = link.Start.Z;
                createParams.offMeshConVerts[i * 6 + 3] = link.End.X;
                createParams.offMeshConVerts[i * 6 + 4] = link.End.Y;
                createParams.offMeshConVerts[i * 6 + 5] = link.End.Z;
                createParams.offMeshConRad[i] = MathF.Max(0.2f, link.Radius);
                createParams.offMeshConDir[i] = link.Bidirectional ? 1 : 0; // DT_OFFMESH_CON_BIDIR = 1
                createParams.offMeshConAreas[i] = link.Area;
                createParams.offMeshConFlags[i] = link.Flags == 0 ? (int)(NavPolyFlags.Jump | NavPolyFlags.Walk) : link.Flags;
                createParams.offMeshConUserID[i] = i + 1;
            }
        }

        return DtNavMeshBuilder.CreateNavMeshData(createParams);
    }

    /// <summary>Serializes a baked Detour tile to a compact binary <c>.snx.nav</c> blob.</summary>
    public static byte[] SerializeTile(Vector2i coord, DtMeshData data, int maxVertsPerPoly = 6)
    {
        using var ms = new MemoryStream(8192);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(Magic);
        bw.Write(FormatVersion);
        bw.Write((ushort)maxVertsPerPoly);
        bw.Write(coord.X);
        bw.Write(coord.Y);
        var writer = new DtMeshDataWriter();
        writer.Write(bw, data, RcByteOrder.LITTLE_ENDIAN, false);
        bw.Flush();
        return ms.ToArray();
    }

    /// <summary>Deserializes a binary <c>.snx.nav</c> blob back into a <see cref="DtMeshData" /> tile.</summary>
    public static DtMeshData DeserializeTile(ReadOnlySpan<byte> bytes, out Vector2i coord)
    {
        if (bytes.Length < 16 || !bytes[..4].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid .snx.nav header.");
        var version = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..6]);
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported .snx.nav version {version}.");
        var maxVertsPerPoly = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..8]);
        var cx = BinaryPrimitives.ReadInt32LittleEndian(bytes[8..12]);
        var cz = BinaryPrimitives.ReadInt32LittleEndian(bytes[12..16]);
        coord = new Vector2i(cx, cz);

        using var ms = new MemoryStream(bytes[16..].ToArray(), writable: false);
        using var br = new BinaryReader(ms);
        var reader = new DtMeshDataReader();
        return reader.Read(br, maxVertsPerPoly);
    }
}
