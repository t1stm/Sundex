using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.ECS.Tests;

public sealed class LevelPersistenceAndPrefabTests
{
    [Fact]
    public void LevelFile_RoundTripsTypedAndUnknownComponentsIntact()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sundex-ecs-level-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var campfireDoc = JsonDocument.Parse("""
            {
              "fuelSeconds": 600,
              "warmthRadius": 6.5,
              "isLit": true,
              "flameColor": [1.0, 0.55, 0.15],
              "crackleClip": "$shared/audio/campfire.ogg"
            }
            """);
            using var unknownDoc = JsonDocument.Parse("""
            {
              "secretCode": 42,
              "nested": { "flag": true, "tags": ["a", "b"] }
            }
            """);

            var level = new Level { Name = "ECS Roundtrip" };
            var objId = Guid.NewGuid();
            level.Objects.Add(new LevelObject
            {
                Id = objId,
                Name = "Campfire_01",
                Position = new Vector3(-1106f, 20.9f, 981f),
                Components =
                [
                    new LevelComponentData("forest.campfire", campfireDoc.RootElement.Clone()),
                    new LevelComponentData("mod.future_plugin_component", unknownDoc.RootElement.Clone())
                ]
            });

            LevelFile.Save(level, dir);
            var jsonText = File.ReadAllText(Path.Combine(dir, LevelFile.ManifestFileName));
            Assert.Contains("\"components\"", jsonText);
            Assert.Contains("\"forest.campfire\"", jsonText);
            Assert.Contains("\"mod.future_plugin_component\"", jsonText);

            var loaded = LevelFile.Load(dir);
            var loadedObj = Assert.Single(loaded.Objects);
            Assert.Equal(objId, loadedObj.Id);
            Assert.Equal(2, loadedObj.Components.Count);

            Assert.Equal("forest.campfire", loadedObj.Components[0].Type);
            Assert.Equal(600f, loadedObj.Components[0].Data.GetProperty("fuelSeconds").GetSingle());
            Assert.Equal(6.5f, loadedObj.Components[0].Data.GetProperty("warmthRadius").GetSingle());

            // Unknown component survives save/load verbatim
            Assert.Equal("mod.future_plugin_component", loadedObj.Components[1].Type);
            Assert.Equal(42, loadedObj.Components[1].Data.GetProperty("secretCode").GetInt32());
            Assert.True(loadedObj.Components[1].Data.GetProperty("nested").GetProperty("flag").GetBoolean());

            // Re-saving without any game plugin preserves unknown component verbatim
            var dir2 = dir + "-resave";
            try
            {
                LevelFile.Save(loaded, dir2);
                var reloaded = LevelFile.Load(dir2);
                var obj2 = Assert.Single(reloaded.Objects);
                Assert.Equal(2, obj2.Components.Count);
                Assert.Equal(42, obj2.Components[1].Data.GetProperty("secretCode").GetInt32());
            }
            finally
            {
                if (Directory.Exists(dir2)) Directory.Delete(dir2, true);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Prefab_UpdatedFromAnInstance_KeepsMemberIds_AndTakesInNewChildren()
    {
        var post = new LevelObject { Name = "Post", Position = new Vector3(10, 0, 10) };
        var sign = new LevelObject { Name = "Sign", ParentId = post.Id, Position = new Vector3(10, 2, 11) };
        var (prefab, pivot) = LevelPrefab.CreateFromSelection("Lamp", [post, sign], [], []);
        Assert.Equal(post.Position, pivot);
        prefab.Exclusions.Add(VegetationExclusion.FromCenterHalfExtentsYaw(Vector2.Zero, Vector2.One, 0f));

        var level = new Level { Name = "Prefab Test" };
        var a = prefab.Instantiate("Prefabs/Lamp.snx.prefab", new Vector3(50, 0, 50));
        var b = prefab.Instantiate("Prefabs/Lamp.snx.prefab", new Vector3(-50, 0, 0));
        level.PrefabInstances.AddRange([a.Instance, b.Instance]);
        level.Objects.AddRange([.. a.Objects, .. b.Objects]);

        // On the first one, the post goes 4 m along with everything on it, and a light comes first in the list.
        for (var i = 0; i < 2; i++)
        {
            level.Objects[i] = level.Objects[i] with { Position = level.Objects[i].Position + new Vector3(4, 0, 0) };
            prefab.RecordObjectOverride(a.Instance, level.Objects[i]);
        }
        using var emitterJson = JsonDocument.Parse("""{"type": "Spot", "radius": 9}""");
        var light = new LevelObject
        {
            Name = "Light",
            ParentId = level.Objects[0].Id,
            Position = new Vector3(54, 3, 50),
            Components = [new LevelComponentData("sundex.light_emitter", emitterJson.RootElement.Clone())]
        };
        level.Objects.Insert(0, light);

        var (updated, applied, joined) = prefab.UpdateFromInstance(level, a.Instance);
        Assert.Equal(light.Id, Assert.Single(joined).Id);
        Assert.Equal(new Vector3(54, 0, 50), applied.Position);
        Assert.Empty(applied.Overrides);
        Assert.Single(updated.Exclusions);
        foreach (var entry in prefab.Objects)
        {
            var same = Assert.Single(updated.Objects, e => e.LocalId == entry.LocalId);
            Assert.Equal(entry.Name, same.Name);
            Assert.Equal(entry.Position, same.Position);
        }

        level.PrefabInstances[0] = applied;
        level.Objects[0] = joined[0];
        Assert.Equal(2, LevelPrefab.PropagateToLevel(level, "Prefabs/Lamp.snx.prefab", updated));
        Assert.Equal(6, level.Objects.Count);
        Assert.Equal(new Vector3(54, 3, 50), level.FindObject(light.Id)!.Position);
        var copy = Assert.Single(level.Objects, o => o.Name == "Light" && o.Id != light.Id);
        Assert.Equal(b.Objects[0].Id, copy.ParentId);
        Assert.Equal(new Vector3(-50, 3, 0), copy.Position);
        Assert.Equal(9f, Assert.Single(copy.Components).Data.GetProperty("radius").GetSingle());
        Assert.Equal(b.Objects[1].Position, level.FindObject(b.Objects[1].Id)!.Position);
    }

    [Fact]
    public void Prefab_StoresAndPropagatesComponentOverridesByTypeKey()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sundex-ecs-prefab-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var defaultCampfire = JsonDocument.Parse("""{"fuelSeconds": 600, "warmthRadius": 6.5, "isLit": true}""");
            using var defaultAudio = JsonDocument.Parse("""{"clip": "fire.ogg", "volume": 0.8}""");
            using var tunedCampfire = JsonDocument.Parse("""{"fuelSeconds": 1800, "warmthRadius": 12.0, "isLit": true}""");
            using var updatedDefaultAudio = JsonDocument.Parse("""{"clip": "fire_v2.ogg", "volume": 0.95}""");

            var sourceObj = new LevelObject
            {
                Name = "LanternPost",
                Position = new Vector3(10, 0, 10),
                Components =
                [
                    new LevelComponentData("forest.campfire", defaultCampfire.RootElement.Clone()),
                    new LevelComponentData("sundex.audio_source", defaultAudio.RootElement.Clone())
                ]
            };

            var (prefab, _) = LevelPrefab.CreateFromSelection("CampfireSite", [sourceObj], [], []);
            var prefabPath = Path.Combine(dir, "CampfireSite.snx.prefab");
            LevelPrefab.Save(prefab, prefabPath);

            var loadedPrefab = LevelPrefab.Load(prefabPath);
            Assert.Equal(2, loadedPrefab.Objects[0].Components.Count);

            var level = new Level { Name = "Prefab Test" };
            var inst = loadedPrefab.Instantiate("Prefabs/CampfireSite.snx.prefab", new Vector3(50, 0, 50));
            level.PrefabInstances.Add(inst.Instance);
            level.Objects.AddRange(inst.Objects);

            // Override forest.campfire on this instance while leaving sundex.audio_source untouched
            var placedObj = level.Objects[0];
            var editedObj = placedObj with
            {
                Components =
                [
                    new LevelComponentData("forest.campfire", tunedCampfire.RootElement.Clone()),
                    placedObj.Components[1]
                ]
            };
            level.Objects[0] = editedObj;
            loadedPrefab.RecordObjectOverride(inst.Instance, editedObj);

            // Save & reload level to prove prefab member component overrides serialize cleanly
            LevelFile.Save(level, dir);
            var reloadedLevel = LevelFile.Load(dir);

            // Update prefab's default audio component and propagate to level
            loadedPrefab.Objects[0] = loadedPrefab.Objects[0] with
            {
                Components =
                [
                    loadedPrefab.Objects[0].Components[0],
                    new LevelComponentData("sundex.audio_source", updatedDefaultAudio.RootElement.Clone())
                ]
            };

            var propagated = LevelPrefab.PropagateToLevel(reloadedLevel, "Prefabs/CampfireSite.snx.prefab", loadedPrefab);
            Assert.Equal(1, propagated);

            var finalObj = Assert.Single(reloadedLevel.Objects);
            var campfireComp = Assert.Single(finalObj.Components, c => c.Type == "forest.campfire");
            var audioComp = Assert.Single(finalObj.Components, c => c.Type == "sundex.audio_source");

            // Tuned override survived propagation!
            Assert.Equal(1800f, campfireComp.Data.GetProperty("fuelSeconds").GetSingle());
            Assert.Equal(12.0f, campfireComp.Data.GetProperty("warmthRadius").GetSingle());
            // Non-overridden prefab edit propagated!
            Assert.Equal("fire_v2.ogg", audioComp.Data.GetProperty("clip").GetString());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
