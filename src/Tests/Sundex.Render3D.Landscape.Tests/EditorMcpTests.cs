using System.Text.Json;
using System.Text.Json.Nodes;
using OpenTK.Mathematics;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.ECS.Components;
using Sundex.Editor.Mcp;
using Sundex.Engine.Renderer.Assets;
using Sundex.Render3D.Landscape.Levels;
using Xunit;

namespace Sundex.Render3D.Landscape.Tests;

public class EditorMcpTests
{
    public static TheoryData<string, float> Solids => new()
    {
        { """{"shape":"Box","size":[2,3,4]}""", 24f },
        { """{"shape":"Box","size":[2,3,4],"scale":[-1,1,1],"rotation":[0,30,0]}""", 24f },
        { """{"shape":"Box","size":[2,2,2],"bevel":0.1}""", 7.89f },
        { """{"shape":"Cylinder","radius":1,"height":2,"sides":64}""", 6.27f },
        { """{"shape":"Sphere","radius":1,"sides":64}""", 4.17f },
        { """{"shape":"Extrude","height":2,"points":[[0,0],[2,0],[2,1],[1,1],[1,2],[0,2]]}""", 6f },
        { """{"shape":"Extrude","height":2,"points":[[0,2],[1,2],[1,1],[2,1],[2,0],[0,0]]}""", 6f },
        { """{"shape":"Tube","points":[[0,0,0],[0,0,4]],"radius":0.5,"sides":32}""", 3.12f },
        { """{"shape":"Wall","size":[4,3,0.5],"openings":[{"fill":"None","y":1,"width":1,"height":1}]}""", 5.5f },
        { """{"shape":"Wall","size":[4,3,0.5],"openings":[{"fill":"None","y":0,"width":1,"height":2,"arch":true}]}""", 5.05f },
        { """{"shape":"Roof","style":"Hip","size":[6,2,4],"overhang":0,"thickness":0.5}""", 30.7f }
    };

    // A face that's turned inside out would take away from the volume, and wouldn't be drawn.
    [Theory]
    [MemberData(nameof(Solids))]
    public void Parts_of_models_are_closed_and_face_outwards(string part, float volume)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sundex-model-{Guid.NewGuid():N}.gltf");
        try
        {
            var builder = new ModelBuilder([new ModelBuilder.Finish(new ModelMaterial { Name = "a" }, null)]);
            builder.Add((ModelPart)McpJson.Patched(new ModelPart(), typeof(ModelPart), JsonNode.Parse(part)!.AsObject()));
            builder.Write(path);
            var mesh = GltfCooker.Cook(path, quantizePositions: false);
            var first = mesh.Lods.Length > 0 ? mesh.Submeshes.Skip((int)mesh.Lods[0].SubmeshOffset).Take((int)mesh.Lods[0].SubmeshCount) : mesh.Submeshes;
            var sum = 0f;
            foreach (var submesh in first)
                for (var i = (int)submesh.IndexOffset; i < submesh.IndexOffset + submesh.IndexCount; i += 3)
                {
                    var (a, b, c) = (mesh.FloatPositions[mesh.Indices[i]], mesh.FloatPositions[mesh.Indices[i + 1]], mesh.FloatPositions[mesh.Indices[i + 2]]);
                    sum += Vector3.Dot(a, Vector3.Cross(b, c)) / 6f;
                }
            Assert.InRange(sum, volume * 0.98f, volume * 1.02f);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Two surfaces in one place flicker. The corners of four walls overlap, and so do details that end level with a wall.
    [Theory]
    [InlineData("""{"shape":"Walls","size":[4,3,5],"thickness":0.4,"material":"a"}""", """{"shape":"Box","size":[1,1,0.5],"position":[0,1,2.25],"material":"b"}""", 1f)]
    [InlineData("""{"shape":"Box","size":[2,2,2],"material":"a"}""", """{"shape":"Box","size":[1,1,1],"position":[0,0.5,0.5],"rotation":[0,0,30],"material":"b"}""", 1f)]
    [InlineData("""{"shape":"Box","size":[2,2,2],"scale":[-1,1,1],"material":"a"}""", """{"shape":"Box","size":[1,2,2],"position":[0,0,0],"material":"b"}""", 2f)]
    public void Models_have_one_surface_in_one_place(string first, string second, float shown)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sundex-model-{Guid.NewGuid():N}.gltf");
        try
        {
            var builder = new ModelBuilder([new ModelBuilder.Finish(new ModelMaterial { Name = "a" }, null), new ModelBuilder.Finish(new ModelMaterial { Name = "b" }, null)]);
            foreach (var part in (string[])[first, second]) builder.Add((ModelPart)McpJson.Patched(new ModelPart(), typeof(ModelPart), JsonNode.Parse(part)!.AsObject()));
            builder.Write(path);
            var mesh = GltfCooker.Cook(path, quantizePositions: false);
            // The area that faces +Z in the plane of the front, by material. The later part keeps all of its own.
            var areas = new Dictionary<string, float>();
            var front = mesh.FloatPositions.Max(p => p.Z);
            foreach (var submesh in mesh.Lods.Length > 0 ? mesh.Submeshes.Take((int)mesh.Lods[0].SubmeshCount) : mesh.Submeshes)
                for (var i = (int)submesh.IndexOffset; i < submesh.IndexOffset + submesh.IndexCount; i += 3)
                {
                    var (a, b, c) = (mesh.FloatPositions[mesh.Indices[i]], mesh.FloatPositions[mesh.Indices[i + 1]], mesh.FloatPositions[mesh.Indices[i + 2]]);
                    if (MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) < front - 1e-3f) continue;
                    var name = mesh.Materials[submesh.MaterialIndex].Name;
                    areas[name] = areas.GetValueOrDefault(name) + Vector3.Cross(b - a, c - a).Z / 2f;
                }
            var whole = first.Contains("Walls") ? 12f : 4f;
            Assert.Equal(shown, areas["b"], 1e-3f);
            Assert.Equal(whole - shown, areas["a"], 1e-3f);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("Bush")]
    [InlineData("Hedge")]
    [InlineData("Ivy")]
    [InlineData("Flowers")]
    [InlineData("Fern")]
    [InlineData("Reeds")]
    public void Plants_have_the_size_they_were_asked_for(string kind)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"sundex-plant-{Guid.NewGuid():N}");
        try
        {
            var plant = new PlantShape { Kind = Enum.Parse<PlantKind>(kind), Size = [1.2f, 1f, 0.8f], Blossom = "#c03050" };
            var builder = new ModelBuilder(ModelBuilder.FinishesOf(plant, folder));
            builder.AddPlant(plant);
            Assert.InRange(builder.Triangles, 500, 120_000);
            builder.Write(Path.Combine(folder, "plant.gltf"));
            var mesh = GltfCooker.Cook(Path.Combine(folder, "plant.gltf"), quantizePositions: false);
            var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
            foreach (var p in mesh.FloatPositions) (min, max) = (Vector3.ComponentMin(min, p), Vector3.ComponentMax(max, p));
            Assert.InRange(max.X - min.X, 0.6f, 1.6f);
            Assert.InRange(max.Y, 0.6f, 1.25f);
            Assert.InRange(min.Y, -0.15f, 0.1f);
            // Leaves share no corners with each other, and still have to be drawn many at a time.
            Assert.True(mesh.Indices.Length / 3 > mesh.Meshlets.Length * 8);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Objects_can_plant_trees()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var world = new World(1);
        world.SetLevel(level);
        var tree = new LevelObject { Position = new Vector3(40f, 0f, 70f), Components = [new LevelComponentData(LevelGrownTree.ComponentType, JsonSerializer.SerializeToElement(new { species = "Birch" }))] };
        Assert.True(LevelGrownTree.TryRead(tree, out var grown));
        Assert.Equal((TreeKind.Birch, LevelGrownTree.DefaultAge), (grown.Species, grown.Age));
        level.SetGrownTrees([grown]);
        Assert.Equal([grown], level.GrownTreesIn(new Vector2i(1, 2)).ToArray());
        Assert.Contains(world.GetChunk(new Vector2i(1, 2)).Trees, t => t.Position == grown.Position);
        level.SetGrownTrees([]);
        Assert.DoesNotContain(world.GetChunk(new Vector2i(1, 2)).Trees, t => t.Position == grown.Position);
    }

    [Fact]
    public void Grass_is_as_tall_as_what_it_grows_on()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var world = new World(1);
        world.SetLevel(level);
        Assert.Equal(1f, world.GrassHeightAt(5f, 5f));
        level.Materials.Set(level.Materials[SurfaceMaterialTable.BuiltInGrass]! with { GrassHeight = 0.2f });
        Assert.Equal(0.2f, world.GrassHeightAt(5f, 5f));
    }

    [Fact]
    public void A_smaller_texture_starts_at_a_lower_level()
    {
        var image = new Ktx2Image { Width = 1024, Height = 512, MipLevels = [new byte[64], new byte[32], new byte[16], new byte[8]] };
        var smaller = EditorScene.McpTools.Smaller(image, 256)!;
        Assert.Equal((256, 128, 2), (smaller.Width, smaller.Height, smaller.MipLevels.Length));
        Assert.Null(EditorScene.McpTools.Smaller(smaller, 256));
    }

    [Fact]
    public void A_patch_changes_only_the_fields_it_has()
    {
        var light = new LevelLight { Name = "Lamp", Intensity = 5f, Tags = ["street"] };
        var patched = (LevelLight)McpJson.Patched(light, typeof(LevelLight), JsonNode.Parse("""{"position":[1,2,3],"name":"Lantern"}""")!.AsObject());
        Assert.Equal(light with { Name = "Lantern", Position = new Vector3(1f, 2f, 3f), Tags = patched.Tags, Properties = patched.Properties }, patched);
        Assert.Equal(light.Tags, patched.Tags);
        var wrong = Assert.Throws<ArgumentException>(() => McpJson.Patched(light, typeof(LevelLight), new JsonObject { ["brightness"] = 1 }));
        Assert.Contains("intensity", wrong.Message);
        wrong = Assert.Throws<ArgumentException>(() => McpJson.Patched(light, typeof(LevelLight), new JsonObject { ["type"] = "Bulb" }));
        Assert.Contains("Point", wrong.Message);

        var stone = SurfaceMaterialTable.CreateBuiltIns()[SurfaceMaterialTable.BuiltInStone];
        Assert.Equal(stone with { Roughness = 0.5f },
            McpJson.Patched(stone, typeof(SurfaceMaterial), JsonNode.Parse("""{"roughness":0.5}""")!.AsObject()));
    }

    [Fact]
    public void A_region_is_full_inside_and_fades_out_at_its_edge()
    {
        var area = new Region { Polygon = [[0f, 0f], [10f, 0f], [10f, 10f], [0f, 10f]], Feather = 2f };
        Assert.Equal(1f, area.WeightAt(new Vector2(5f, 5f)));
        Assert.InRange(area.WeightAt(new Vector2(11f, 5f)), 0.01f, 0.99f);
        Assert.Equal(0f, area.WeightAt(new Vector2(12.1f, 5f)));
        var turned = new Region { Rectangle = [0f, 0f, 10f, 4f, 90f], Feather = 0f };
        Assert.Equal((1f, 0f), (turned.WeightAt(new Vector2(0f, 4.5f)), turned.WeightAt(new Vector2(4.5f, 0f))));
        var front = Vector3.Transform(new Vector3(0f, 0f, 9f), LocalTransform.RotationFromEulerDegrees(new Vector3(0f, 30f, 0f)));
        Assert.Equal(1f, new Region { Rectangle = [0f, 0f, 1f, 20f, 30f], Feather = 0f }.WeightAt(front.Xz));
        var stroke = new Region { Points = [[0f, 0f], [20f, 0f]], Radius = 3f };
        Assert.Equal(1f, stroke.WeightAt(new Vector2(10f, 0f)));
        Assert.Equal(0f, stroke.WeightAt(new Vector2(10f, 3.1f)));
    }

    // The user's view and the one that takes pictures each keep their own copy of the ground on the GPU.
    [Fact]
    public void Both_views_of_a_level_see_each_change()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        HashSet<Vector2i> first = [], second = [];
        level.DrainGpuDirty(first);
        level.DrainGpuDirty(second, view: 1);
        first.Clear();
        second.Clear();
        var (heights, surface) = LevelChunk.CreateEmptyBuffers();
        Assert.True(level.TrySetChunk(new Vector2i(2, 3), new LevelChunk(new Vector2i(2, 3), heights, surface, 1)));
        level.DrainGpuDirty(first);
        level.DrainGpuDirty(second, view: 1);
        Assert.Contains(new Vector2i(2, 3), first);
        Assert.Contains(new Vector2i(2, 3), second);
    }

    [Fact]
    public void An_edit_can_be_taken_back_when_later_ones_changed_other_things()
    {
        var level = new Level();
        LevelSpline Spline(string name) => new() { Name = name, Points = [new(Vector3.Zero), new(new Vector3(9f, 0f, 0f))] };
        var (undo, a, b) = (new UndoStack(), Spline("a"), Spline("b"));
        SplineEditCommand Add(LevelSpline? before, LevelSpline? after)
        {
            var edit = new SplineEditCommand(level, before, after, level.Splines.Count, () => { });
            edit.Redo();
            undo.EndGesture();
            undo.Push(edit);
            return edit;
        }
        var (addA, addB) = (Add(null, a), Add(null, b));
        var renameB = Add(b, b with { Name = "c" });

        Assert.Same(renameB, undo.TakeBack(addB)); // refuses
        Assert.Null(undo.TakeBack(addA));
        Assert.Equal(["c"], level.Splines.Select(s => s.Name));
        Assert.Null(undo.TakeBack(renameB));
        Assert.Null(undo.TakeBack(addB)); // since nothing is left that builds on it
        Assert.Empty(level.Splines);
        while (undo.CanUndo) undo.Undo();
        Assert.Empty(level.Splines);
        while (undo.CanRedo) undo.Redo();
        Assert.Empty(level.Splines);
    }

    private static CookedMesh Built(params string[] parts)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sundex-model-{Guid.NewGuid():N}.gltf");
        try
        {
            var builder = new ModelBuilder([new ModelBuilder.Finish(new ModelMaterial { Name = "a", TileMeters = 0.7f }, null)]);
            foreach (var part in parts) builder.Add((ModelPart)McpJson.Patched(new ModelPart(), typeof(ModelPart), JsonNode.Parse(part)!.AsObject()));
            builder.Write(path);
            return GltfCooker.Cook(path, quantizePositions: false);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Soft_parts_stay_out_of_the_collider()
    {
        // A washing line: two posts, and a sheet between them.
        var mesh = Built("""{"shape":"Box","size":[0.1,2,0.1],"position":[-1,0,0]}""", """{"shape":"Box","size":[0.1,2,0.1],"position":[1,0,0]}""",
            """{"shape":"Card","size":[1.6,1.2],"position":[0,0.7,0],"collides":false}""");
        Assert.All(mesh.ColliderVertices, v => Assert.InRange(MathF.Abs(v.X), 0.94f, 1.06f));
        Assert.Equal(24, mesh.ColliderIndices.Length / 3);
        Assert.Contains(mesh.FloatPositions, p => MathF.Abs(p.X) is > 0.7f and < 0.9f);
        Assert.Throws<ArgumentException>(() => Built("""{"shape":"Card","collides":false}"""));
    }

    [Theory]
    [InlineData("""{"shape":"Card","size":[0.6,0.3],"fitTexture":true}""")]
    [InlineData("""{"shape":"Box","size":[0.6,0.3,0.1],"position":[3,1,2],"fitTexture":true}""")]
    public void A_texture_can_fit_each_face(string part)
    {
        var uvs = Built(part).UVs.Select(uv => new Vector2((float)uv.U, (float)uv.V)).ToArray();
        Assert.All(uvs, uv => Assert.True(uv.X is < 0.001f or > 0.999f && uv.Y is < 0.001f or > 0.999f, $"{uv}"));
        Assert.All(uvs, uv => Assert.InRange(uv.X + uv.Y, -0.001f, 2.001f));
        Assert.Contains(uvs, uv => uv.X + uv.Y > 1.99f);
    }

    [Fact]
    public void Floors_and_shelves_of_detailed_models_keep_their_collision()
    {
        // A floor of boards, a mantel, and enough round things to go over the limit.
        var mesh = Built("""{"shape":"Box","size":[0.19,0.03,4],"position":[-2,0,0],"repeat":{"count":21,"step":[0.2,0,0]}}""",
            """{"shape":"Box","size":[1.5,0.05,0.2],"position":[0,1.4,-1.8]}""",
            """{"shape":"Sphere","radius":0.05,"sides":24,"position":[-1.8,0.4,-1.5],"repeat":{"count":12,"step":[0.3,0,0]},"repeatAcross":{"count":6,"step":[0,0,0.5]}}""");
        var triangles = LevelPhysics.CollisionAsset.Triangles(mesh).Length / 3;
        Assert.True(triangles > 10_000);
        Assert.True(mesh.ColliderIndices.Length / 3 < triangles / 2);
        using var collider = LevelPhysics.CollisionAsset.MeshOf(mesh)!;
        Assert.InRange(LevelValidator.FindGaps(mesh, collider).Area, 0f, 0.05f);

        // Without the mantel's triangles it's noticed, with its place.
        var kept = new List<uint>();
        for (var i = 0; i < mesh.ColliderIndices.Length; i += 3)
            if (mesh.ColliderVertices[mesh.ColliderIndices[i]].Y < 1.35f) kept.AddRange(mesh.ColliderIndices.AsSpan(i, 3));
        mesh.ColliderIndices = [.. kept];
        using var broken = LevelPhysics.CollisionAsset.MeshOf(mesh)!;
        var gaps = LevelValidator.FindGaps(mesh, broken);
        Assert.InRange(gaps.Area, 0.28f, 0.32f);
        Assert.Equal(1.45f, gaps.At.Y, 0.01f);
    }

    [Fact]
    public void Surfaces_of_a_model_are_found_with_their_place()
    {
        // A room with a floor of boards, a table and a window sill. The top of the beam under the floor isn't free.
        var mesh = Built("""{"shape":"Box","size":[0.19,0.03,4],"position":[-1.9,0,0],"repeat":{"count":20,"step":[0.2,0,0]}}""", """{"shape":"Box","size":[4,0.2,0.2],"position":[0,-0.22,0]}""",
            """{"shape":"Box","size":[1.2,0.04,0.8],"position":[0.5,0.71,0.3]}""", """{"shape":"Box","size":[1,0.04,0.2],"position":[0,1,-1.9]}""", """{"shape":"Box","size":[4,0.1,4],"position":[0,2.5,0]}""");
        var place = new LevelObject { Position = new Vector3(100f, 10f, -50f), Rotation = new Vector3(0f, 90f, 0f) }.BuildWorldMatrix();
        var found = LevelSurface.Of(mesh, place, 90f, 0.02f, 0.1f);
        Assert.True(found.Count == 4, string.Join("\n", found));
        var floor = found.Single(s => MathF.Abs(s.At.Y - 10.03f) < 0.005f);
        Assert.Equal(2.47f, floor.Free, 0.01f);
        Assert.Equal((3.99f, 4f), (floor.Size.X, floor.Size.Y), (l, r) => MathF.Abs(l.Item1 - r.Item1) < 0.02f && MathF.Abs(l.Item2 - r.Item2) < 0.02f);
        var table = found.Single(s => MathF.Abs(s.At.Y - 10.75f) < 0.005f);
        Assert.Equal((0.96f, 1.2f, 0.8f), (MathF.Round(table.Area, 2), MathF.Round(table.Size.X, 2), MathF.Round(table.Size.Y, 2)));
        // The model's +X points to -Z there, and its +Z to +X.
        Assert.True((table.Middle - new Vector2(100.3f, -50.5f)).Length < 0.01f, $"{table.Middle}");
        Assert.Contains(found, s => MathF.Abs(s.At.Y - 11.04f) < 0.005f && MathF.Abs(s.Free - 1.46f) < 0.01f);
    }

    [Fact]
    public void Settling_drops_things_onto_what_is_there()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var world = new World(1);
        world.SetLevel(level);
        var ground = world.HeightAt(0f, 0f);
        var meshes = new Dictionary<string, byte[]>();
        foreach (var (name, part) in new[] { ("table", """{"shape":"Box","size":[1,0.8,1]}"""), ("cup", """{"shape":"Box","size":[0.1,0.1,0.1]}""") })
        {
            using var stream = new MemoryStream();
            Built(part).Write(stream);
            meshes[name] = stream.ToArray();
        }
        var table = new LevelObject { Mesh = "table", Collider = ColliderMode.TriMesh, Position = new Vector3(0f, ground, 0f) };
        var cup = new LevelObject { Mesh = "cup", Collider = ColliderMode.None, Static = true, Position = new Vector3(0.2f, ground + 0.9f, 0f) };
        var beside = cup with { Id = Guid.NewGuid(), Position = new Vector3(2f, ground + 0.3f, 0f) };
        var gone = cup with { Id = Guid.NewGuid(), Mesh = "nothing" };
        using var settling = new Settling(world, path => meshes.TryGetValue(path, out var bytes) ? new MemoryStream(bytes) : throw new FileNotFoundException(path), [cup, beside, gone], [table], 3f);
        while (!settling.Advance(5.0))
        {
        }
        Assert.Same(gone, Assert.Single(settling.Failed).Object);
        var rests = settling.Result();
        Assert.Equal(ground + 0.8f, rests.Single(r => r.Object == cup).Position.Y, 0.01f);
        Assert.Equal(ground, rests.Single(r => r.Object == beside).Position.Y, 0.02f);
        Assert.All(rests, r => Assert.True(r is { IsLost: false, StillMoves: false, Turned: < 1f }));
    }

    [Fact]
    public void Painting_tells_what_it_painted_and_what_it_left()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var world = new World(1);
        world.SetLevel(level);
        var (dirt, stone) = (SurfaceMaterialTable.BuiltInDirt, SurfaceMaterialTable.BuiltInStone);
        var under = world.QuerySurface(10f, 10f).MaterialId;
        Assert.NotEqual(dirt, under);
        var brush = new TerrainBrush();
        brush.BeginStroke("Paint", 0f);
        PaintEdit Square(float size) => new() { Rectangle = [10f, 10f, size, size], Feather = 0f };
        var first = EditorScene.McpTools.Paint(brush, world, level, Square(8.5f), dirt, null, null);
        Assert.Equal((81, 0), first);
        // Sees what the edit before it painted, though that isn't in the level yet.
        var second = EditorScene.McpTools.Paint(brush, world, level, Square(12.5f), stone, [under], null);
        Assert.Equal((169 - 81, 81), second);
        var patches = Square(60.5f);
        (patches.PatchSize, patches.PatchCoverage) = (3f, 0.75f);
        var third = EditorScene.McpTools.Paint(brush, world, level, patches, dirt, [under], null);
        Assert.Equal(169, third.Kept);
        Assert.InRange(third.Painted / (61f * 61f - 169f), 0.6f, 0.85f);
        Assert.NotNull(brush.EndStroke(level));
    }

    [Fact]
    public void Clients_that_end_without_a_word_leave_the_list()
    {
        var agents = new AgentActivity();
        var later = Environment.TickCount64 + AgentActivity.IdleMs + 1000;
        agents.Seen("listener", null, hasLeft: false, listens: true);
        var listener = agents.Connect("listener", "Claude Code");
        var busy = agents.Connect("busy", "Script");
        var call = agents.Begin(busy, "create_model", false, null);
        for (var i = 0; i < 10; i++) agents.End(agents.Begin(agents.Connect($"{i}", "Script"), "level_info", true, null), null);
        agents.LeaveIdle(Environment.TickCount64);
        Assert.Equal(12, agents.Snapshot().Connections.Length);
        agents.LeaveIdle(later);
        var (left, _) = agents.Snapshot();
        Assert.Equal(4, left.Length);
        Assert.Equal([listener, busy], left.Where(c => !c.HasLeft));
        agents.End(call, null);

        // It's back with its next request, and stays without one while its stream is open.
        agents.Seen("busy", null, hasLeft: false);
        Assert.False(busy.HasLeft);
        agents.Seen("listener", null, hasLeft: true);
        Assert.True(listener.HasLeft);

        // Runs of one script under the same name are one client.
        agents.Seen("run 1", "gardener", hasLeft: false);
        var gardener = agents.Connect("run 1", "Script");
        agents.Seen("run 2", "gardener", hasLeft: false);
        Assert.Same(gardener, agents.Connect("run 2", "Script"));
        agents.Seen("run 2", null, hasLeft: false, listens: true);
        agents.Seen("run 3", "gardener", hasLeft: false);
        Assert.NotSame(gardener, agents.Connect("run 3", "Script"));
    }

    [Fact]
    public void A_site_that_refuses_says_for_how_long()
    {
        Assert.Contains("for 23 hours", Cc0Library.TooMany("api.openverse.org", TimeSpan.FromSeconds(82504)));
        Assert.Contains("OPENVERSE_CLIENT_ID", Cc0Library.TooMany("api.openverse.org", null));
        Assert.Equal("ambientcg.com takes no more requests for 2 minutes.", Cc0Library.TooMany("ambientcg.com", TimeSpan.FromSeconds(90)));
    }
}
