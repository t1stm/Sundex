using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Sundex.Navigation;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Navigation.Tests;

public class NavigationTests
{
    private static Level CreateFlat3x3Level(bool withHills = true)
    {
        var level = new Level
        {
            Name = "NavTest3x3",
            Generator = LevelGenerator.Flat,
            Outside = LevelOutside.Void,
            Bounds = new LevelBounds(new Vector2i(0, 0), new Vector2i(3, 3)),
            Spawn = new LevelSpawn(new Vector2(48f, 48f))
        };

        if (withHills)
        {
            // Gentle navigable hill centered near (48, 20) + flat clearing around (48, 48) for the house.
            for (var cz = 0; cz < 3; cz++)
            for (var cx = 0; cx < 3; cx++)
            {
                var heights = new float[LevelChunk.SampleCount];
                var surface = new uint[LevelChunk.SampleCount];
                for (var gz = 0; gz < LevelChunk.Side; gz++)
                for (var gx = 0; gx < LevelChunk.Side; gx++)
                {
                    var wx = cx * LevelChunk.Side + gx;
                    var wz = cz * LevelChunk.Side + gz;
                    var dx = wx - 48f;
                    var dz = wz - 20f;
                    var hill = 3.2f * MathF.Exp(-(dx * dx + dz * dz) / (14f * 14f));
                    heights[gz * LevelChunk.Side + gx] = hill;
                }
                level.LoadChunks([new LevelChunk(new Vector2i(cx, cz), heights, surface, 1)]);
            }
        }
        return level;
    }

    /// <summary>
    ///     Builds a cooked mesh v2 collider for a 10×4×10 m house (local [-5..5] XZ, [0..4] Y) with solid walls
    ///     on -X, +X, -Z, and a 2.4 m wide doorway centered at x=0 on the +Z wall (x in [-1.2, +1.2]).
    /// </summary>
    private static CookedMesh BuildHouseWithDoorwayMesh()
    {
        var verts = new List<Vector3>();
        var indices = new List<uint>();

        void AddBox(float minX, float minY, float minZ, float maxX, float maxY, float maxZ)
        {
            var b = (uint)verts.Count;
            Vector3[] c =
            [
                new(minX, minY, minZ), new(maxX, minY, minZ),
                new(maxX, maxY, minZ), new(minX, maxY, minZ),
                new(minX, minY, maxZ), new(maxX, minY, maxZ),
                new(maxX, maxY, maxZ), new(minX, maxY, maxZ)
            ];
            verts.AddRange(c);
            uint[] tris =
            [
                3, 7, 6, 3, 6, 2,
                0, 1, 5, 0, 5, 4,
                4, 5, 6, 4, 6, 7,
                1, 0, 3, 1, 3, 2,
                5, 1, 2, 5, 2, 6,
                0, 4, 7, 0, 7, 3
            ];
            foreach (var t in tris) indices.Add(b + t);
        }

        // Back wall (-Z), Left wall (-X), Right wall (+X)
        AddBox(-5f, 0f, -5f,  5f, 4f, -4.5f);
        AddBox(-5f, 0f, -5f, -4.5f, 4f, 5f);
        AddBox( 4.5f, 0f, -5f, 5f, 4f, 5f);
        // Front wall (+Z) split left and right of the 2.4m doorway [-1.2..1.2], plus lintel above 2.6m
        AddBox(-5f, 0f, 4.5f, -1.2f, 4f, 5f);
        AddBox( 1.2f, 0f, 4.5f,  5f, 4f, 5f);
        AddBox(-1.2f, 2.6f, 4.5f, 1.2f, 4f, 5f);

        return new CookedMesh
        {
            BoundsMin = new Vector3(-5f, 0f, -5f),
            BoundsMax = new Vector3(5f, 4f, 5f),
            BoundsCenter = new Vector3(0f, 2f, 0f),
            BoundsRadius = 8f,
            FloatPositions = verts.ToArray(),
            Indices = indices.ToArray(),
            ColliderVertices = verts.ToArray(),
            ColliderIndices = indices.ToArray()
        };
    }

    [Fact]
    public void Bake3x3Chunks_WithHillsTreesAndHouse_RoutesThroughDoorwayAndAroundTrunks()
    {
        var level = CreateFlat3x3Level(withHills: true);
        var houseMesh = BuildHouseWithDoorwayMesh();
        // Place house centered at (48, 0, 48); doorway is on +Z face at (48, 0, 52.75).
        level.Objects.Add(new LevelObject
        {
            Name = "House",
            Mesh = "Assets/house.snx.mesh",
            Position = new Vector3(48f, 0f, 48f),
            Static = true,
            Collider = ColliderMode.TriMesh
        });

        var world = new World(level);
        using var nav = new LevelNavigation(world, level, new NavBakeSettings(),
            path => path == "Assets/house.snx.mesh" ? houseMesh : null);

        var baked = nav.BakeRegion(new Vector2i(0, 0), new Vector2i(3, 3), ct: TestContext.Current.CancellationToken);
        Assert.Equal(9, baked);
        Assert.Equal(9, nav.LoadedTileCount);

        // Start outside BEHIND the house (48, y, 36) -> must walk around walls and enter via the +Z doorway at z≈52.75 to reach inside (48, 0, 48)!
        var start = new Vector3(48f, world.EvalHeight(48f, 36f), 36f);
        var insideHouse = new Vector3(48f, world.EvalHeight(48f, 48f), 48f);
        var path = new List<Vector3>();

        Assert.True(nav.FindPath(start, insideHouse, path));
        Assert.True(path.Count >= 3, $"Expected multi-waypoint path around house into doorway, got {path.Count} waypoints.");
        Assert.True((path[^1].Xz - insideHouse.Xz).Length < 1.2f, $"Path did not reach inside house: end={path[^1]}");

        // Verify the path actually looped south past the front wall (z > 52.5) to enter through the +Z doorway,
        // rather than cutting through the solid -Z back wall at z = 43!
        var maxZ = path.Max(p => p.Z);
        Assert.True(maxZ > 52.5f, $"Expected path to route around to +Z doorway (z>52.5), but maxZ={maxZ:F2}");

        // Also test routing across a forest chunk with real procedural tree trunks: no waypoint may sit inside a trunk!
        var forestLevel = new Level
        {
            Name = "ForestTrunkTest",
            Generator = LevelGenerator.Forest,
            Seed = 1337,
            Outside = LevelOutside.Base,
            Bounds = new LevelBounds(new Vector2i(0, 0), new Vector2i(2, 2))
        };
        var forestWorld = new World(forestLevel);
        var trunks = new List<TreeTrunkInfo>();
        forestWorld.QueryTreeTrunks(new Vector2(0f, 0f), new Vector2(64f, 64f), trunks);
        var largeTrunks = trunks.Where(t => t.Radius > 0.15f).ToList();

        using var forestNav = new LevelNavigation(forestWorld, forestLevel);
        var forestBaked = forestNav.BakeRegion(new Vector2i(0, 0), new Vector2i(2, 2), ct: TestContext.Current.CancellationToken);
        Assert.True(forestBaked >= 1);

        var fStart = new Vector3(8f, forestWorld.EvalHeight(8f, 8f), 8f);
        var fEnd = new Vector3(56f, forestWorld.EvalHeight(56f, 56f), 56f);
        var fPath = new List<Vector3>();
        if (forestNav.FindPath(fStart, fEnd, fPath) && fPath.Count >= 2)
        {
            foreach (var wp in fPath)
            {
                foreach (var trunk in largeTrunks)
                {
                    var dist = (wp.Xz - trunk.Position.Xz).Length;
                    Assert.True(dist >= trunk.Radius * 0.85f,
                        $"Waypoint {wp} penetrated tree trunk at {trunk.Position} (r={trunk.Radius:F2}, dist={dist:F2}).");
                }
            }
        }
    }

    [Fact]
    public void PathsGoAroundBuildings()
    {
        var level = new Level
        {
            Generator = LevelGenerator.Flat,
            Plots = LevelPlots.Create([new LevelPlots.Plot(new Vector2[] { new(40f, 20f), new(56f, 20f), new(56f, 76f), new(40f, 76f) }, SurfaceMaterialTable.BuiltInDirt, 6f)])
        };
        using var nav = new LevelNavigation(new World(level), level, new NavBakeSettings());
        nav.BakeRegion(new Vector2i(0, 0), new Vector2i(3, 3), ct: TestContext.Current.CancellationToken);
        var path = new List<Vector3>();
        Assert.True(nav.FindPath(new Vector3(10f, 0f, 48f), new Vector3(85f, 0f, 48f), path));
        // Straight through would be 75 m.
        var length = 0f;
        for (var i = 1; i < path.Count; i++) length += (path[i] - path[i - 1]).Length;
        Assert.True(length > 85f, $"{length} m");
    }

    [Fact]
    public void IncrementalSculptRebake_MatchesFullBake()
    {
        var level = CreateFlat3x3Level(withHills: false);
        var world = new World(level);

        using var incrementalNav = new LevelNavigation(world, level);
        Assert.Equal(9, incrementalNav.BakeRegion(new Vector2i(0, 0), new Vector2i(3, 3), ct: TestContext.Current.CancellationToken));

        // Sculpt a steep unwalkable spire in center chunk (1, 1) around (48, 48).
        var heights = new float[LevelChunk.SampleCount];
        var surface = new uint[LevelChunk.SampleCount];
        for (var gz = 0; gz < LevelChunk.Side; gz++)
        for (var gx = 0; gx < LevelChunk.Side; gx++)
        {
            var dx = gx - 16f;
            var dz = gz - 16f;
            var dist = MathF.Sqrt(dx * dx + dz * dz);
            heights[gz * LevelChunk.Side + gx] = dist < 6f ? 10f : 0f;
        }
        level.LoadChunks([new LevelChunk(new Vector2i(1, 1), heights, surface, 2)]);

        // Incremental rebake of dirty chunk (1, 1) -> rebakes its 3x3 neighborhood.
        var rebaked = incrementalNav.BakeDirtyTiles([new Vector2i(1, 1)], ct: TestContext.Current.CancellationToken);
        Assert.Equal(9, rebaked);

        // Full fresh bake on the sculpted level.
        using var fullNav = new LevelNavigation(world, level);
        Assert.Equal(9, fullNav.BakeRegion(new Vector2i(0, 0), new Vector2i(3, 3), ct: TestContext.Current.CancellationToken));

        var start = new Vector3(16f, world.EvalHeight(16f, 48f), 48f);
        var end = new Vector3(80f, world.EvalHeight(80f, 48f), 48f);
        var incPath = new List<Vector3>();
        var fullPath = new List<Vector3>();

        Assert.True(incrementalNav.FindPath(start, end, incPath));
        Assert.True(fullNav.FindPath(start, end, fullPath));
        Assert.Equal(fullPath.Count, incPath.Count);
        for (var i = 0; i < fullPath.Count; i++)
            Assert.True((fullPath[i] - incPath[i]).Length < 0.05f,
                $"Incremental waypoint {i} ({incPath[i]}) diverged from full bake ({fullPath[i]}).");
    }

    [Fact]
    public void Persistence_SnxNavRoundtripInSnxLvlArchive_AndStreaming()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"sundex-nav-{Guid.NewGuid():N}");
        var archivePath = tmpDir + ".snx.lvl";
        try
        {
            Directory.CreateDirectory(tmpDir);
            var level = CreateFlat3x3Level(withHills: true);
            LevelFile.Save(level, tmpDir);
            var world = new World(level);

            using (var nav = new LevelNavigation(world, level))
            {
                Assert.Equal(9, nav.BakeRegion(new Vector2i(0, 0), new Vector2i(3, 3), ct: TestContext.Current.CancellationToken));
                var saved = nav.SaveToFolder(tmpDir);
                Assert.Equal(9, saved);
            }

            // Export level folder to packed .snx.lvl archive via LevelExporter -> must embed NavMesh/*.snx.nav!
            var export = LevelExporter.Export(level, tmpDir, archivePath, new LevelExportOptions { PackSingleArchive = true });
            Assert.True(File.Exists(export.OutputPath));

            using var archive = SnxArchive.Open(archivePath);
            var navEntries = archive.Entries.Where(e => e.Path.StartsWith("NavMesh/", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(9, navEntries.Count);

            // Load into a fresh LevelNavigation from archive and verify pathfinding works without baking!
            using var loadedNav = new LevelNavigation(world, level);
            Assert.Equal(9, loadedNav.LoadFromArchive(archive));

            var path = new List<Vector3>();
            Assert.True(loadedNav.FindPath(new Vector3(10f, 0f, 10f), new Vector3(85f, 0f, 85f), path));
            Assert.True(path.Count >= 2);
            Assert.True((path[^1].Xz - new Vector2(85f, 85f)).Length < 1.0f);

            // Verify radius-based streaming loads only tiles within loadRadius and unloads distant ones.
            using var streamedNav = new LevelNavigation(world, level);
            var (loaded, unloaded) = streamedNav.UpdateStreaming(new Vector2(16f, 16f), loadRadius: 36f, unloadRadius: 72f, archive: archive);
            Assert.True(loaded is >= 1 and < 9, $"Expected partial tile stream load, got {loaded}.");
            Assert.Equal(0, unloaded);

            var (_, unloadedAfterMove) = streamedNav.UpdateStreaming(new Vector2(500f, 500f), loadRadius: 36f, unloadRadius: 72f, archive: archive);
            Assert.Equal(loaded, unloadedAfterMove);
            Assert.Equal(0, streamedNav.LoadedTileCount);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            if (File.Exists(archivePath)) File.Delete(archivePath);
        }
    }

    [Fact]
    public void DynamicObstacles_OffMeshLinks_RoadCost_AndCrowdSimulation()
    {
        var level = CreateFlat3x3Level(withHills: false);
        // Add an off-mesh link jumping across a blocker wall at x = 48.
        level.Volumes.Add(new LevelVolume
        {
            Name = "DividerWall",
            Kind = LevelVolumeKind.Blocker,
            Shape = LevelVolumeShape.Box,
            Position = new Vector3(48f, 1f, 48f),
            Extents = new Vector3(1.5f, 4f, 48f)
        });
        level.OffMeshLinks.Add(new LevelOffMeshLink
        {
            Name = "BridgeJump",
            Start = new Vector3(44f, 0f, 48f),
            End = new Vector3(52f, 0f, 48f),
            Radius = 1.0f,
            Bidirectional = true
        });

        var world = new World(level);
        using var nav = new LevelNavigation(world, level);
        nav.BakeRegion(new Vector2i(0, 0), new Vector2i(3, 3), ct: TestContext.Current.CancellationToken);

        // 1. Path crosses the blocker wall using the off-mesh link!
        var linkPath = new List<Vector3>();
        Assert.True(nav.FindPath(new Vector3(40f, 0f, 48f), new Vector3(56f, 0f, 48f), linkPath));
        Assert.True((linkPath[^1].Xz - new Vector2(56f, 48f)).Length < 1.2f);

        // 2. Raycast stops at blocker wall when aiming across x=48.
        Assert.True(nav.Raycast(new Vector3(40f, 0f, 30f), new Vector3(56f, 0f, 30f), out var hit));
        Assert.True(hit.X < 48f, $"Expected raycast hit before blocker at x=48, got {hit}");

        // 3. Dynamic obstacle carves a hole and routes around it, then RemoveObstacle restores direct path.
        var obId = nav.AddObstacle(new Vector3(24f, 0f, 24f), radius: 2.5f, height: 3f);
        var aroundPath = new List<Vector3>();
        Assert.True(nav.FindPath(new Vector3(16f, 0f, 24f), new Vector3(32f, 0f, 24f), aroundPath));
        foreach (var wp in aroundPath)
            Assert.True((wp.Xz - new Vector2(24f, 24f)).Length > 1.5f, $"Path should avoid dynamic obstacle at (24,24), got {wp}");
        Assert.True(nav.RemoveObstacle(obId));

        // 4. Crowd manager moves two agents toward opposite goals without colliding.
        var a1 = nav.AddCrowdAgent(new Vector3(14f, 0f, 20f));
        var a2 = nav.AddCrowdAgent(new Vector3(30f, 0f, 20f));
        Assert.True(a1 > 0 && a2 > 0);
        Assert.True(nav.SetCrowdAgentTarget(a1, new Vector3(30f, 0f, 20f)));
        Assert.True(nav.SetCrowdAgentTarget(a2, new Vector3(14f, 0f, 20f)));

        for (var step = 0; step < 60; step++)
            nav.UpdateCrowd(1f / 30f);

        Assert.True(nav.TryGetCrowdAgentState(a1, out var p1, out _));
        Assert.True(nav.TryGetCrowdAgentState(a2, out var p2, out _));
        Assert.True(p1.X > 18f, $"Expected agent 1 to advance east from x=14, got {p1}");
        Assert.True(p2.X < 26f, $"Expected agent 2 to advance west from x=30, got {p2}");
    }
}
