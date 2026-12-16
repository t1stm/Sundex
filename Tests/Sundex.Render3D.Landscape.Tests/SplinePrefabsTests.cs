using System.Text.Json;
using System.Text.Json.Nodes;
using OpenTK.Mathematics;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape.Levels;
using IOPath = System.IO.Path;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class SplinePrefabsTests
{
    private const string Path = "Prefabs/lamp.snx.prefab";
    private static readonly Vector3 Offset = new(3f, 0.5f, 1f);

    // A post with an arm that leans every way, a light emitter on the arm and a light of the level's own.
    private static LevelPrefab LampPost()
    {
        var post = new LevelObject { Name = "Post", Mesh = "Assets/post.snx.mesh", Position = new Vector3(7f, 0f, 2f) };
        var arm = new LevelObject
        {
            Name = "Arm", ParentId = post.Id, Position = new Vector3(8f, 4f, 2.5f), Rotation = new Vector3(20f, 35f, 50f)
        };
        var bulb = new LevelObject
        {
            Name = "Bulb", ParentId = arm.Id, Position = new Vector3(9f, 4f, 2f),
            Components = [new LevelComponentData("sundex.light_emitter", JsonSerializer.SerializeToElement(new { radius = 9 }))]
        };
        var glow = new LevelLight { Name = "Glow", Position = new Vector3(7f, 1f, 2f), Rotation = new Vector3(0f, 0f, 30f) };
        return LevelPrefab.CreateFromSelection("Lamp", [post, arm, bulb], [glow], []).Prefab;
    }

    private static (World World, Level Level, LevelSpline Path) Hills()
    {
        var level = new Level { Name = "Lamps", Generator = LevelGenerator.Forest };
        var spline = new LevelSpline
        {
            Name = "Path", ScatterSpacing = 8f, ScatterOffset = Offset,
            Points = [new(new Vector3(0f, 0f, 0f)), new(new Vector3(30f, 0f, 10f)), new(new Vector3(40f, 0f, 45f))]
        };
        level.Splines.Add(spline);
        return (new World(level), level, spline);
    }

    [Fact]
    public void Prefabs_StandAtTheirOffset_FacingAlongTheSpline()
    {
        var (world, level, path) = Hills();
        var lamp = LampPost();
        Apply(level, SplinePrefabs.Scatter(world, path, Path, lamp, level));

        var samples = LevelSplineMath.SampleBySpacing(path, 8f);
        Assert.Equal(samples.Count, level.PrefabInstances.Count);
        Assert.Equal(samples.Count * 3, level.Objects.Count);
        Assert.Equal(samples.Count, level.Lights.Count);
        for (var i = 0; i < samples.Count; i++)
        {
            var instance = level.PrefabInstances[i];
            var forward = Vector3.Normalize(new Vector3(samples[i].Tangent.X, 0f, samples[i].Tangent.Z));
            var right = Vector3.Cross(forward, Vector3.UnitY);
            var at = samples[i].Position + right * Offset.X + forward * Offset.Z;
            Assert.Equal(at.X, instance.Position.X, 1e-3f);
            Assert.Equal(at.Z, instance.Position.Z, 1e-3f);
            Assert.Equal(world.HeightAt(instance.Position.X, instance.Position.Z) + Offset.Y, instance.Position.Y, 1e-3f);
            var facing = Vector3.TransformRow(Vector3.UnitZ, EulerAngles.ToMatrix(instance.Rotation));
            Assert.True((facing - forward).Length < 1e-3f);
            AssertWhole(level, instance, lamp);
        }
        Assert.True(level.PrefabInstances.Select(p => MathF.Round(p.Rotation.Y)).Distinct().Count() > 2, "The path should bend.");
    }

    [Fact]
    public void Prefabs_FollowTheirSpline_WithWhatWasEditedInThem()
    {
        var (world, level, path) = Hills();
        var lamp = LampPost();
        Apply(level, SplinePrefabs.Scatter(world, path, Path, lamp, level));
        var ids = level.PrefabInstances.ConvertAll(p => p.Id);

        // One lamp's bulb is moved, and it gets a sign that isn't part of the prefab.
        var edited = level.PrefabInstances[2];
        var bulb = level.Objects.FindIndex(o => o.PrefabInstanceId == edited.Id && o.Name == "Bulb");
        level.Objects[bulb] = level.Objects[bulb] with { Position = level.Objects[bulb].Position + new Vector3(0f, 1f, 0f) };
        var post = level.Objects.Find(o => o.PrefabInstanceId == edited.Id && o.Name == "Post")!;
        var sign = new LevelObject { Name = "Sign", ParentId = post.Id, Position = post.Position + new Vector3(0f, 2f, 0f) };
        level.Objects.Insert(0, sign);

        // The path turns and gets shorter: the first lamps go along, and the rest go away whole.
        path = path with { Points = [new(new Vector3(0f, 0f, 0f)), new(new Vector3(-20f, 0f, 20f))] };
        Apply(level, SplinePrefabs.Follow(world, path, level, _ => lamp));
        var left = LevelSplineMath.SampleBySpacing(path, 8f).Count;
        Assert.InRange(left, 3, ids.Count - 1);
        Assert.Equal(ids[..left], level.PrefabInstances.ConvertAll(p => p.Id));
        Assert.Equal(left * 3 + 1, level.Objects.Count);
        Assert.Equal(left, level.Lights.Count);
        AssertWhole(level, level.PrefabInstances[0], lamp);
        var moved = level.PrefabInstances[2];
        Assert.NotEqual(edited.Position, moved.Position);
        Assert.Equal(LocalTo(edited, sign.BuildWorldMatrix()), LocalTo(moved, level.FindObject(sign.Id)!.BuildWorldMatrix()), Near);
        Assert.Equal(moved.Position.Y + 5f, level.Objects.Find(o => o.PrefabInstanceId == moved.Id && o.Name == "Bulb")!.Position.Y, 1e-3f);
        Assert.Equal(0, SplinePrefabs.Follow(world, path, level, _ => lamp).Count);

        // Longer again: whole new ones fill the rest. A prefab that can't be read leaves their places empty.
        path = Hills().Path with { Id = path.Id };
        Assert.Equal(left, Applied(level, SplinePrefabs.Follow(world, path, level, _ => null)).PrefabInstances.Count);
        Apply(level, SplinePrefabs.Follow(world, path, level, _ => lamp));
        Assert.Equal(ids.Count, level.PrefabInstances.Count);
        AssertWhole(level, level.PrefabInstances[^1], lamp);

        // The same side again is the same row with a new offset; the other side is another row.
        path = path with { ScatterOffset = new Vector3(5f, 0f, 0f) };
        Apply(level, SplinePrefabs.Scatter(world, path, Path, lamp, level));
        Assert.Equal(ids.Count, level.PrefabInstances.Count);
        Assert.All(level.PrefabInstances, p => Assert.Equal(5f, p.SplineLink!.Offset.X));
        path = path with { ScatterOffset = new Vector3(-5f, 0f, 0f) };
        Apply(level, SplinePrefabs.Scatter(world, path, Path, lamp, level));
        Assert.Equal(ids.Count * 2, level.PrefabInstances.Count);

        // A lamp that was deleted by hand comes back when its row is scattered again.
        level.Objects.RemoveAll(o => o.PrefabInstanceId == level.PrefabInstances[^1].Id);
        level.Lights.RemoveAll(l => l.PrefabInstanceId == level.PrefabInstances[^1].Id);
        Apply(level, SplinePrefabs.Scatter(world, path, Path, lamp, level));
        Assert.Equal(ids.Count * 2, level.PrefabInstances.Count);
        Assert.All(level.PrefabInstances, p => Assert.Equal(1, level.Lights.Count(l => l.PrefabInstanceId == p.Id)));

        Apply(level, SplinePrefabs.Remove(level, path.Id));
        Assert.Empty(level.PrefabInstances);
        Assert.Empty(level.Objects);
        Assert.Empty(level.Lights);
    }

    [Fact]
    public void ApplyingATurnedInstance_ChangesOnlyWhatWasEdited()
    {
        var (world, level, path) = Hills();
        var lamp = LampPost();
        Apply(level, SplinePrefabs.Scatter(world, path, Path, lamp, level));
        var instance = level.PrefabInstances[3];
        Assert.True(MathF.Abs(instance.Rotation.Y) > 5f);

        var unedited = lamp.UpdateFromInstance(level, instance);
        Assert.Equal(instance.SplineLink, unedited.Instance.SplineLink);
        Assert.True((unedited.Instance.Position - instance.Position).Length < 1e-3f);
        for (var i = 0; i < lamp.Objects.Count; i++)
            Assert.Equal(Matrix(lamp.Objects[i]), Matrix(unedited.Prefab.Objects[i]), Near);

        // Untouched members record no override, and a raised bulb is raised on every lamp, each in its own direction.
        foreach (var member in level.Objects.Where(o => o.PrefabInstanceId == instance.Id))
            lamp.RecordObjectOverride(instance, member);
        Assert.Empty(instance.Overrides);
        var bulb = level.Objects.FindIndex(o => o.PrefabInstanceId == instance.Id && o.Name == "Bulb");
        level.Objects[bulb] = level.Objects[bulb] with { Position = level.Objects[bulb].Position + new Vector3(0f, 2f, 0f) };
        var (updated, applied, _) = lamp.UpdateFromInstance(level, instance);
        level.PrefabInstances[3] = applied;
        LevelPrefab.PropagateToLevel(level, Path, updated);
        Assert.All(level.PrefabInstances, p => AssertWhole(level, p, updated));
        Assert.Equal(lamp.Objects[2].Position.Y + 2f, updated.Objects[2].Position.Y, 1e-3f);
    }

    [Fact]
    public void Links_SurviveSaving_AndOffsetsToTheSideOnlyStayOneNumber()
    {
        var (world, level, path) = Hills();
        Apply(level, SplinePrefabs.Scatter(world, path, Path, LampPost(), level));
        var folder = Directory.CreateTempSubdirectory("sundex-lamps-").FullName;
        try
        {
            LevelFile.Save(level, folder);
            var loaded = LevelFile.Load(folder);
            Assert.Equal(level.PrefabInstances.ConvertAll(p => p.SplineLink), loaded.PrefabInstances.ConvertAll(p => p.SplineLink));
            Assert.Equal(Offset, loaded.Splines[0].ScatterOffset);
            Assert.Equal(8f, loaded.Splines[0].ScatterSpacing);
            Assert.Equal(0, SplinePrefabs.Follow(new World(loaded), loaded.Splines[0], loaded, _ => null).Count);

            // As every level had it before offsets had three numbers.
            var manifest = IOPath.Combine(folder, LevelFile.ManifestFileName);
            var json = JsonNode.Parse(File.ReadAllText(manifest))!;
            json["splines"]![0]!["scatterOffset"] = -2.5f;
            File.WriteAllText(manifest, json.ToJsonString());
            loaded = LevelFile.Load(folder);
            Assert.Equal(new Vector3(-2.5f, 0f, 0f), loaded.Splines[0].ScatterOffset);
            LevelFile.Save(loaded, folder);
            json = JsonNode.Parse(File.ReadAllText(manifest))!;
            Assert.Equal(-2.5f, json["splines"]![0]!["scatterOffset"]!.GetValue<float>());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // Everything in the prefab is in the instance, placed and turned as the instance is.
    private static void AssertWhole(Level level, LevelPrefabInstance instance, LevelPrefab prefab)
    {
        foreach (var entry in prefab.Objects)
        {
            var member = Assert.Single(level.Objects, o => o.PrefabInstanceId == instance.Id && o.PrefabMemberId == entry.LocalId);
            Assert.Equal(Matrix(entry), LocalTo(instance, member.BuildWorldMatrix()), Near);
        }
        foreach (var entry in prefab.Lights)
        {
            var member = Assert.Single(level.Lights, l => l.PrefabInstanceId == instance.Id && l.PrefabMemberId == entry.LocalId);
            Assert.Equal(
                Matrix(new PrefabObjectEntry { Position = entry.Position, Rotation = entry.Rotation }),
                LocalTo(instance, Matrix(new PrefabObjectEntry { Position = member.Position, Rotation = member.Rotation })), Near);
        }
    }

    private static Matrix4 Matrix(PrefabObjectEntry entry) =>
        new LevelObject { Position = entry.Position, Rotation = entry.Rotation, Scale = entry.Scale }.BuildWorldMatrix();

    private static Matrix4 LocalTo(LevelPrefabInstance instance, Matrix4 world) =>
        world * new LevelObject { Position = instance.Position, Rotation = instance.Rotation }.BuildWorldMatrix().Inverted();

    private static bool Near(Matrix4 a, Matrix4 b)
    {
        for (var row = 0; row < 4; row++)
            for (var column = 0; column < 4; column++)
                if (MathF.Abs(a[row, column] - b[row, column]) > 2e-3f)
                    return false;
        return true;
    }

    private static Level Applied(Level level, PrefabChanges changes)
    {
        Apply(level, changes);
        return level;
    }

    private static void Apply(Level level, PrefabChanges changes)
    {
        for (var i = 0; i < changes.Count; i++)
        {
            var (before, after, _) = changes[i];
            switch (after ?? before)
            {
                case LevelPrefabInstance instance: Set(level.PrefabInstances, p => p.Id == instance.Id, after); break;
                case LevelObject obj: Set(level.Objects, o => o.Id == obj.Id, after); break;
                case LevelLight light: Set(level.Lights, l => l.Id == light.Id, after); break;
            }
        }

        static void Set<T>(List<T> list, Predicate<T> match, object? value)
        {
            var at = list.FindIndex(match);
            if (value is null) list.RemoveAt(at);
            else if (at >= 0) list[at] = (T)value;
            else list.Add((T)value);
        }
    }
}
