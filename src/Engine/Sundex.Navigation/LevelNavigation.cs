using System.Collections.Concurrent;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Crowd;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Navigation;

/// <summary>
///     Runtime navigation manager aligned 1:1 with <see cref="LevelChunk" /> (32×32 m Detour tiles).
///     Supports full and incremental 3×3 dirty-tile baking, <c>NavMesh/&lt;cx&gt;_&lt;cz&gt;.snx.nav</c>
///     persistence and streaming, pathfinding, raycasting, dynamic obstacles, off-mesh links, and RVO crowds.
/// </summary>
public sealed class LevelNavigation : IDisposable
{
    private const int DefaultMaxTiles = 4096;
    private const int DefaultMaxPolysPerTile = 4096;

    private readonly World _world;
    private readonly Level _level;
    private readonly Func<string, CookedMesh?>? _meshLoader;
    private readonly ConcurrentDictionary<string, CookedMesh?> _meshCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Vector2i, (long TileRef, DtMeshData Data)> _tiles = new();
    private readonly Dictionary<int, NavDynamicObstacle> _obstacles = new();
    private readonly Dictionary<int, DtCrowdAgent> _crowdAgents = new();
    private readonly object _navLock = new();

    private DtNavMesh _navMesh;
    private DtNavMeshQuery _query;
    private DtCrowd? _crowd;
    private int _nextObstacleId = 1;
    private int _nextAgentId = 1;

    public LevelNavigation(
        World world,
        Level level,
        NavBakeSettings? settings = null,
        Func<string, CookedMesh?>? meshLoader = null,
        int maxTiles = DefaultMaxTiles,
        int maxPolysPerTile = DefaultMaxPolysPerTile)
    {
        _world = world;
        _level = level;
        Settings = settings ?? new NavBakeSettings();
        _meshLoader = meshLoader;
        _navMesh = CreateEmptyNavMesh(maxTiles, maxPolysPerTile, Settings.MaxVertsPerPoly);
        _query = new DtNavMeshQuery(_navMesh);
    }

    public NavBakeSettings Settings { get; }

    public int LoadedTileCount
    {
        get { lock (_navLock) return _tiles.Count; }
    }

    public bool HasTile(Vector2i coord)
    {
        lock (_navLock) return _tiles.ContainsKey(coord);
    }

    public IReadOnlyList<Vector2i> GetLoadedTileCoords()
    {
        lock (_navLock) return _tiles.Keys.ToArray();
    }

    private static DtNavMesh CreateEmptyNavMesh(int maxTiles, int maxPolysPerTile, int maxVertsPerPoly)
    {
        var nav = new DtNavMesh();
        var navParams = new DtNavMeshParams
        {
            orig = RcVec3f.Zero,
            tileWidth = LevelChunk.Side,
            tileHeight = LevelChunk.Side,
            maxTiles = Math.Max(64, maxTiles),
            maxPolys = Math.Max(256, maxPolysPerTile)
        };
        var status = nav.Init(in navParams, maxVertsPerPoly);
        if (status.Failed())
            throw new InvalidOperationException($"Failed to initialize Detour navmesh: {status}");
        return nav;
    }

    private CookedMesh? LoadMeshCached(string assetPath)
    {
        if (_meshLoader is null || string.IsNullOrWhiteSpace(assetPath)) return null;
        return _meshCache.GetOrAdd(assetPath, _meshLoader);
    }

    /// <summary>Bakes (or rebakes) a single 32×32 m navmesh tile and installs it into the live navmesh.</summary>
    public bool BakeTile(Vector2i coord)
    {
        NavDynamicObstacle[] activeObstacles;
        lock (_navLock)
            activeObstacles = _obstacles.Count > 0 ? _obstacles.Values.ToArray() : [];

        var data = NavTileBaker.BakeTile(_world, _level, coord, Settings, LoadMeshCached, activeObstacles);
        InstallTile(coord, data);
        return data is not null;
    }

    /// <summary>
    ///     Rebakes only the 3×3 tile neighborhood around every dirty chunk coordinate (clamped to level bounds
    ///     when <see cref="LevelOutside.Void" />), running tile builds in parallel.
    /// </summary>
    public int BakeDirtyTiles(IEnumerable<Vector2i> dirtyChunks, IProgress<float>? progress = null, CancellationToken ct = default)
    {
        var targets = new HashSet<Vector2i>();
        var bounds = _level.Outside == LevelOutside.Void ? _level.Bounds : null;
        foreach (var dirty in dirtyChunks)
        {
            for (var dz = -1; dz <= 1; dz++)
            for (var dx = -1; dx <= 1; dx++)
            {
                var c = new Vector2i(dirty.X + dx, dirty.Y + dz);
                if (bounds is { } b && !b.ContainsChunk(c)) continue;
                targets.Add(c);
            }
        }
        return BakeTiles(targets, progress, ct);
    }

    /// <summary>Bakes every tile in <c>[minChunk, maxChunkExclusive)</c> in parallel.</summary>
    public int BakeRegion(Vector2i minChunk, Vector2i maxChunkExclusive, IProgress<float>? progress = null, CancellationToken ct = default)
    {
        var targets = new List<Vector2i>();
        var bounds = _level.Outside == LevelOutside.Void ? _level.Bounds : null;
        for (var cz = minChunk.Y; cz < maxChunkExclusive.Y; cz++)
        for (var cx = minChunk.X; cx < maxChunkExclusive.X; cx++)
        {
            var c = new Vector2i(cx, cz);
            if (bounds is { } b && !b.ContainsChunk(c)) continue;
            targets.Add(c);
        }
        return BakeTiles(targets, progress, ct);
    }

    /// <summary>Bakes all chunks covered by <see cref="Level.Bounds" />, or all edited chunks (expanded by 1) for unbounded levels.</summary>
    public int BakeAll(IProgress<float>? progress = null, CancellationToken ct = default)
    {
        if (_level.Bounds is { } b)
            return BakeRegion(b.MinChunk, b.MaxChunk, progress, ct);

        var edited = _level.EditedCoords.ToList();
        if (edited.Count > 0) return BakeDirtyTiles(edited, progress, ct);

        // Fallback: bake 3x3 around primary spawn.
        var spawnChunk = new Vector2i(
            NavGeometryCollector.FloorDiv((int)MathF.Floor(_level.Spawn.Position.X), LevelChunk.Side),
            NavGeometryCollector.FloorDiv((int)MathF.Floor(_level.Spawn.Position.Y), LevelChunk.Side));
        return BakeDirtyTiles([spawnChunk], progress, ct);
    }

    private int BakeTiles(IEnumerable<Vector2i> coords, IProgress<float>? progress, CancellationToken ct)
    {
        var list = coords as IList<Vector2i> ?? coords.ToList();
        if (list.Count == 0) return 0;

        NavDynamicObstacle[] activeObstacles;
        lock (_navLock)
            activeObstacles = _obstacles.Count > 0 ? _obstacles.Values.ToArray() : [];

        var results = new ConcurrentBag<(Vector2i Coord, DtMeshData? Data)>();
        var completed = 0;

        Parallel.ForEach(list, new ParallelOptions { CancellationToken = ct }, coord =>
        {
            var data = NavTileBaker.BakeTile(_world, _level, coord, Settings, LoadMeshCached, activeObstacles);
            results.Add((coord, data));
            var done = Interlocked.Increment(ref completed);
            progress?.Report((float)done / list.Count);
        });

        var built = 0;
        foreach (var (coord, data) in results)
        {
            InstallTile(coord, data);
            if (data is not null) built++;
        }
        return built;
    }

    private void InstallTile(Vector2i coord, DtMeshData? data)
    {
        lock (_navLock)
        {
            if (_tiles.Remove(coord, out var prev))
                _navMesh.RemoveTile(prev.TileRef);

            if (data is null) return;

            var status = _navMesh.AddTile(data, 0, 0, out var tileRef);
            if (status.Succeeded())
                _tiles[coord] = (tileRef, data);
        }
    }

    public void UnloadTile(Vector2i coord)
    {
        lock (_navLock)
        {
            if (_tiles.Remove(coord, out var prev))
                _navMesh.RemoveTile(prev.TileRef);
        }
    }

    /// <summary>Writes all currently loaded navmesh tiles to <c>&lt;levelFolder&gt;/NavMesh/&lt;cx&gt;_&lt;cz&gt;.snx.nav</c>.</summary>
    public int SaveToFolder(string levelFolder)
    {
        var navDir = Path.Combine(levelFolder, "NavMesh");
        Directory.CreateDirectory(navDir);

        (Vector2i Coord, DtMeshData Data)[] snapshot;
        lock (_navLock)
            snapshot = _tiles.Select(kv => (kv.Key, kv.Value.Data)).ToArray();

        foreach (var (coord, data) in snapshot)
        {
            var bytes = NavTileBaker.SerializeTile(coord, data, Settings.MaxVertsPerPoly);
            File.WriteAllBytes(Path.Combine(levelFolder, NavTileBaker.TileRelativePath(coord)), bytes);
        }
        return snapshot.Length;
    }

    /// <summary>Loads all <c>NavMesh/*.snx.nav</c> tiles present in <paramref name="levelFolder" />.</summary>
    public int LoadFromFolder(string levelFolder)
    {
        var navDir = Path.Combine(levelFolder, "NavMesh");
        if (!Directory.Exists(navDir)) return 0;

        var count = 0;
        foreach (var file in Directory.EnumerateFiles(navDir, "*.snx.nav", SearchOption.TopDirectoryOnly))
        {
            var bytes = File.ReadAllBytes(file);
            var data = NavTileBaker.DeserializeTile(bytes, out var coord);
            InstallTile(coord, data);
            count++;
        }
        return count;
    }

    /// <summary>Loads all <c>NavMesh/*.snx.nav</c> tiles packed inside a <c>.snx.lvl</c> <see cref="SnxArchive" />.</summary>
    public int LoadFromArchive(SnxArchive archive)
    {
        var count = 0;
        foreach (var entry in archive.Entries)
        {
            if (!entry.Path.StartsWith("NavMesh/", StringComparison.OrdinalIgnoreCase) ||
                !entry.Path.EndsWith(".snx.nav", StringComparison.OrdinalIgnoreCase))
                continue;
            var bytes = archive.ReadBytes(entry.Path);
            var data = NavTileBaker.DeserializeTile(bytes, out var coord);
            InstallTile(coord, data);
            count++;
        }
        return count;
    }

    /// <summary>
    ///     Streams navmesh tiles around <paramref name="centerXZ" /> from a folder or <see cref="SnxArchive" />
    ///     using the same chunk radius semantics as <see cref="LevelChunkStore" />.
    /// </summary>
    public (int Loaded, int Unloaded) UpdateStreaming(
        Vector2 centerXZ,
        float loadRadius,
        float unloadRadius,
        string? levelFolder = null,
        SnxArchive? archive = null)
    {
        var side = LevelChunk.Side;
        var loadSq = loadRadius * loadRadius;
        var unloadSq = MathF.Max(unloadRadius, loadRadius + side) * MathF.Max(unloadRadius, loadRadius + side);

        var unloaded = 0;
        var current = GetLoadedTileCoords();
        foreach (var c in current)
        {
            var tileCenter = new Vector2((c.X + 0.5f) * side, (c.Y + 0.5f) * side);
            if ((tileCenter - centerXZ).LengthSquared > unloadSq)
            {
                UnloadTile(c);
                unloaded++;
            }
        }

        var loaded = 0;
        var minCx = NavGeometryCollector.FloorDiv((int)MathF.Floor(centerXZ.X - loadRadius), side);
        var maxCx = NavGeometryCollector.FloorDiv((int)MathF.Floor(centerXZ.X + loadRadius), side);
        var minCz = NavGeometryCollector.FloorDiv((int)MathF.Floor(centerXZ.Y - loadRadius), side);
        var maxCz = NavGeometryCollector.FloorDiv((int)MathF.Floor(centerXZ.Y + loadRadius), side);

        for (var cz = minCz; cz <= maxCz; cz++)
        for (var cx = minCx; cx <= maxCx; cx++)
        {
            var c = new Vector2i(cx, cz);
            if (HasTile(c)) continue;
            var tileCenter = new Vector2((cx + 0.5f) * side, (cz + 0.5f) * side);
            if ((tileCenter - centerXZ).LengthSquared > loadSq) continue;

            var rel = NavTileBaker.TileRelativePath(c);
            byte[]? bytes = null;
            if (archive is not null && archive.Contains(rel))
                bytes = archive.ReadBytes(rel);
            else if (levelFolder is not null)
            {
                var full = Path.Combine(levelFolder, rel);
                if (File.Exists(full)) bytes = File.ReadAllBytes(full);
            }

            if (bytes is not null)
            {
                var data = NavTileBaker.DeserializeTile(bytes, out var parsedCoord);
                InstallTile(parsedCoord, data);
                loaded++;
            }
        }

        return (loaded, unloaded);
    }

    /// <summary>Finds the nearest point on the navmesh within <paramref name="extents" />.</summary>
    public bool SampleNearestPoint(
        Vector3 pos,
        Vector3 extents,
        out Vector3 navPoint,
        NavQueryFilter? filter = null)
    {
        lock (_navLock)
        {
            var f = (filter ?? NavQueryFilter.Default).Inner;
            var status = _query.FindNearestPoly(ToRc(pos), ToRc(extents), f, out var polyRef, out var pt, out _);
            if (status.Succeeded() && polyRef != 0)
            {
                navPoint = FromRc(pt);
                return true;
            }
        }
        navPoint = pos;
        return false;
    }

    /// <summary>Computes a smooth corridor waypoint path from <paramref name="start" /> to <paramref name="end" />.</summary>
    public bool FindPath(
        Vector3 start,
        Vector3 end,
        List<Vector3> waypoints,
        NavQueryFilter? filter = null,
        Vector3? searchExtents = null)
    {
        waypoints.Clear();
        var ext = ToRc(searchExtents ?? new Vector3(4f, 8f, 4f));
        var f = (filter ?? NavQueryFilter.Default).Inner;

        lock (_navLock)
        {
            var sStatus = _query.FindNearestPoly(ToRc(start), ext, f, out var startRef, out var startPt, out _);
            var eStatus = _query.FindNearestPoly(ToRc(end), ext, f, out var endRef, out var endPt, out _);
            if (sStatus.Failed() || eStatus.Failed() || startRef == 0 || endRef == 0)
                return false;

            Span<long> polys = stackalloc long[256];
            var pStatus = _query.FindPath(startRef, endRef, startPt, endPt, f, polys, out var polyCount, polys.Length);
            if (pStatus.Failed() || polyCount <= 0)
                return false;

            // Clamp endPt if path is partial so straight path terminates cleanly on the last reached polygon.
            var finalEnd = endPt;
            if (polys[polyCount - 1] != endRef)
                _query.ClosestPointOnPoly(polys[polyCount - 1], endPt, out finalEnd, out _);

            Span<DtStraightPath> straight = stackalloc DtStraightPath[256];
            var stStatus = _query.FindStraightPath(startPt, finalEnd, polys, polyCount, straight, out var straightCount,
                straight.Length, 0);
            if (stStatus.Failed() || straightCount <= 0)
                return false;

            for (var i = 0; i < straightCount; i++)
                waypoints.Add(FromRc(straight[i].pos));
            return true;
        }
    }

    /// <summary>Casts a navmesh surface ray from <paramref name="start" /> toward <paramref name="end" />.</summary>
    public bool Raycast(
        Vector3 start,
        Vector3 end,
        out Vector3 hitPoint,
        NavQueryFilter? filter = null,
        Vector3? searchExtents = null)
    {
        var ext = ToRc(searchExtents ?? new Vector3(2f, 6f, 2f));
        var f = (filter ?? NavQueryFilter.Default).Inner;

        lock (_navLock)
        {
            var sStatus = _query.FindNearestPoly(ToRc(start), ext, f, out var startRef, out var startPt, out _);
            if (sStatus.Failed() || startRef == 0)
            {
                hitPoint = start;
                return false;
            }

            Span<long> path = stackalloc long[64];
            var rStatus = _query.Raycast(startRef, startPt, ToRc(end), f, out var t, out _, path, out _, path.Length);
            if (rStatus.Failed())
            {
                hitPoint = start;
                return false;
            }

            if (t >= 1f)
            {
                hitPoint = end;
                return false;
            }

            hitPoint = Vector3.Lerp(FromRc(startPt), end, Math.Clamp(t, 0f, 1f));
            return true;
        }
    }

    /// <summary>Adds a cylindrical dynamic obstacle (barricade, crate, column) and updates overlapping navmesh tiles.</summary>
    public int AddObstacle(Vector3 center, float radius, float height)
    {
        var id = Interlocked.Increment(ref _nextObstacleId);
        var ob = new NavDynamicObstacle(id, IsBox: false, center, Vector3.Zero, MathF.Max(0.1f, radius), MathF.Max(0.5f, height), 0f);
        lock (_navLock)
            _obstacles[id] = ob;
        RebuildTilesOverlapping(ob);
        return id;
    }

    /// <summary>Adds an oriented box dynamic obstacle (door, crate, wall) and updates overlapping navmesh tiles.</summary>
    public int AddBoxObstacle(Vector3 center, Vector3 halfExtents, float yawRadians = 0f)
    {
        var id = Interlocked.Increment(ref _nextObstacleId);
        var ob = new NavDynamicObstacle(id, IsBox: true, center, Vector3.ComponentMax(halfExtents, new Vector3(0.1f)), 0f, 0f, yawRadians);
        lock (_navLock)
            _obstacles[id] = ob;
        RebuildTilesOverlapping(ob);
        return id;
    }

    /// <summary>Removes a dynamic obstacle and restores walkable navmesh polygons beneath it.</summary>
    public bool RemoveObstacle(int obstacleId)
    {
        NavDynamicObstacle removed;
        lock (_navLock)
        {
            if (!_obstacles.Remove(obstacleId, out removed)) return false;
        }
        RebuildTilesOverlapping(removed);
        return true;
    }

    private void RebuildTilesOverlapping(NavDynamicObstacle ob)
    {
        var (min, max) = ob.WorldBoundsXZ();
        var pad = Settings.TotalBorderVoxels * Settings.CellSize + 1f;
        var minCx = NavGeometryCollector.FloorDiv((int)MathF.Floor(min.X - pad), LevelChunk.Side);
        var maxCx = NavGeometryCollector.FloorDiv((int)MathF.Floor(max.X + pad), LevelChunk.Side);
        var minCz = NavGeometryCollector.FloorDiv((int)MathF.Floor(min.Y - pad), LevelChunk.Side);
        var maxCz = NavGeometryCollector.FloorDiv((int)MathF.Floor(max.Y + pad), LevelChunk.Side);

        var targets = new List<Vector2i>();
        for (var cz = minCz; cz <= maxCz; cz++)
        for (var cx = minCx; cx <= maxCx; cx++)
        {
            var c = new Vector2i(cx, cz);
            if (HasTile(c)) targets.Add(c);
        }
        if (targets.Count > 0)
            BakeTiles(targets, null, CancellationToken.None);
    }

    /// <summary>Adds an RVO local-avoidance crowd agent at <paramref name="position" />.</summary>
    public int AddCrowdAgent(
        Vector3 position,
        float radius = 0.4f,
        float height = 1.8f,
        float maxSpeed = 4.5f,
        float maxAcceleration = 12f)
    {
        lock (_navLock)
        {
            _crowd ??= new DtCrowd(new DtCrowdConfig(MathF.Max(Settings.AgentRadius, radius)), _navMesh);
            var agentParams = new DtCrowdAgentParams
            {
                radius = radius,
                height = height,
                maxAcceleration = maxAcceleration,
                maxSpeed = maxSpeed,
                collisionQueryRange = radius * 12f,
                pathOptimizationRange = radius * 30f,
                separationWeight = 2f,
                updateFlags = DtCrowdAgentUpdateFlags.DT_CROWD_ANTICIPATE_TURNS |
                              DtCrowdAgentUpdateFlags.DT_CROWD_OPTIMIZE_VIS |
                              DtCrowdAgentUpdateFlags.DT_CROWD_OPTIMIZE_TOPO |
                              DtCrowdAgentUpdateFlags.DT_CROWD_OBSTACLE_AVOIDANCE |
                              DtCrowdAgentUpdateFlags.DT_CROWD_SEPARATION,
                obstacleAvoidanceType = 3
            };
            var agent = _crowd.AddAgent(ToRc(position), agentParams);
            if (agent is null) return -1;
            var id = _nextAgentId++;
            _crowdAgents[id] = agent;
            return id;
        }
    }

    public bool SetCrowdAgentTarget(int agentId, Vector3 target)
    {
        lock (_navLock)
        {
            if (_crowd is null || !_crowdAgents.TryGetValue(agentId, out var agent)) return false;
            var ext = new RcVec3f(4f, 8f, 4f);
            var filter = _crowd.GetFilter(agent.option.queryFilterType);
            var status = _query.FindNearestPoly(ToRc(target), ext, filter, out var targetRef, out var targetPt, out _);
            if (status.Failed() || targetRef == 0) return false;
            return _crowd.RequestMoveTarget(agent, targetRef, targetPt);
        }
    }

    public bool RemoveCrowdAgent(int agentId)
    {
        lock (_navLock)
        {
            if (_crowd is null || !_crowdAgents.Remove(agentId, out var agent)) return false;
            _crowd.RemoveAgent(agent);
            return true;
        }
    }

    public void UpdateCrowd(float dt)
    {
        if (dt <= 0f) return;
        lock (_navLock)
            _crowd?.Update(dt, null);
    }

    public bool TryGetCrowdAgentState(int agentId, out Vector3 position, out Vector3 velocity)
    {
        lock (_navLock)
        {
            if (_crowdAgents.TryGetValue(agentId, out var agent))
            {
                position = FromRc(agent.npos);
                velocity = FromRc(agent.vel);
                return true;
            }
        }
        position = Vector3.Zero;
        velocity = Vector3.Zero;
        return false;
    }

    /// <summary>Extracts walkable polygon triangles, edges, and off-mesh links near <paramref name="center" /> for <c>DebugDraw3D</c>.</summary>
    public void BuildDebugGeometry(Vector3 center, float maxDistance, NavDebugGeometry output)
    {
        output.Clear();
        var maxDistSq = maxDistance * maxDistance;

        lock (_navLock)
        {
            foreach (var (coord, (_, data)) in _tiles)
            {
                var tileCenter = new Vector3((coord.X + 0.5f) * LevelChunk.Side, center.Y, (coord.Y + 0.5f) * LevelChunk.Side);
                if ((tileCenter - center).Xz.LengthSquared > maxDistSq + LevelChunk.Side * LevelChunk.Side)
                    continue;

                var verts = data.verts;
                var polys = data.polys;
                if (verts is null || polys is null) continue;

                for (var pi = 0; pi < polys.Length; pi++)
                {
                    var poly = polys[pi];
                    if (poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
                    {
                        if (poly.vertCount >= 2)
                        {
                            var a = ReadVert(verts, poly.verts[0]);
                            var b = ReadVert(verts, poly.verts[1]);
                            output.OffMeshLinks.Add((a, b, true));
                        }
                        continue;
                    }

                    var area = (NavArea)poly.GetArea();
                    if (poly.vertCount < 3) continue;
                    var v0 = ReadVert(verts, poly.verts[0]);
                    for (var vi = 1; vi + 1 < poly.vertCount; vi++)
                    {
                        var v1 = ReadVert(verts, poly.verts[vi]);
                        var v2 = ReadVert(verts, poly.verts[vi + 1]);
                        output.Triangles.Add((v0, v1, v2, area));
                    }
                    for (var vi = 0; vi < poly.vertCount; vi++)
                    {
                        var a = ReadVert(verts, poly.verts[vi]);
                        var b = ReadVert(verts, poly.verts[(vi + 1) % poly.vertCount]);
                        output.Edges.Add((a, b));
                    }
                }
            }
        }

        foreach (var link in _level.OffMeshLinks)
        {
            if ((link.Start - center).LengthSquared <= maxDistSq || (link.End - center).LengthSquared <= maxDistSq)
                output.OffMeshLinks.Add((link.Start, link.End, link.Bidirectional));
        }
    }

    private static Vector3 ReadVert(float[] verts, int idx) =>
        new(verts[idx * 3 + 0], verts[idx * 3 + 1] + 0.08f, verts[idx * 3 + 2]);

    private static RcVec3f ToRc(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 FromRc(RcVec3f v) => new(v.X, v.Y, v.Z);

    public void Dispose()
    {
        lock (_navLock)
        {
            _crowdAgents.Clear();
            _crowd = null;
            _tiles.Clear();
            _obstacles.Clear();
            _meshCache.Clear();
        }
    }
}
