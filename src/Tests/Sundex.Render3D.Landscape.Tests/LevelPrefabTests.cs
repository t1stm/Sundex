using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class LevelPrefabTests
{
    [Fact]
    public void Prefab_Instantiate_OverrideProperty_ModifySource_PropagatePreservesOverride()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sundex-prefab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var srcObj = new LevelObject
            {
                Name = "LampPost",
                Mesh = "Assets/lamp.snx.mesh",
                Position = new Vector3(10f, 0f, 10f),
                Scale = Vector3.One,
                Properties = new Dictionary<string, JsonElement>
                {
                    ["health"] = JsonSerializer.SerializeToElement(100),
                    ["label"] = JsonSerializer.SerializeToElement("default")
                }
            };
            var srcLight = new LevelLight
            {
                Name = "LanternBulb",
                Type = LevelLightType.Point,
                Position = new Vector3(10f, 3f, 10f),
                Intensity = 14f,
                Radius = 16f,
                NightOnly = true
            };
            var srcVol = new LevelVolume
            {
                Name = "LampAudio",
                Kind = LevelVolumeKind.Audio,
                Shape = LevelVolumeShape.Sphere,
                Position = new Vector3(10f, 1.5f, 10f),
                Extents = new Vector3(5f, 5f, 5f)
            };

            var (prefab, _) = LevelPrefab.CreateFromSelection("StreetLamp", [srcObj], [srcLight], [srcVol]);
            var prefabRel = "Prefabs/streetlamp.snx.prefab";
            var prefabFull = Path.Combine(tempDir, prefabRel);
            LevelPrefab.Save(prefab, prefabFull);

            var loaded = LevelPrefab.Load(prefabFull);
            Assert.Equal("StreetLamp", loaded.Name);
            Assert.Single(loaded.Objects);
            Assert.Single(loaded.Lights);
            Assert.Single(loaded.Volumes);

            var level = new Level();
            var instA = loaded.Instantiate(prefabRel, new Vector3(0f, 0f, 0f));
            var instB = loaded.Instantiate(prefabRel, new Vector3(50f, 0f, 20f));
            AddInstantiation(level, instA);
            AddInstantiation(level, instB);

            // Override label property and position on instA's object, and intensity on instA's light.
            var objA = level.Objects.Single(o => o.PrefabInstanceId == instA.Instance.Id);
            var objAProps = new Dictionary<string, JsonElement>(objA.Properties)
            {
                ["label"] = JsonSerializer.SerializeToElement("hero-lamp")
            };
            var editedObjA = objA with { Position = objA.Position + new Vector3(2f, 0f, 0f), Properties = objAProps };
            level.Objects[level.Objects.FindIndex(o => o.Id == objA.Id)] = editedObjA;
            loaded.RecordObjectOverride(instA.Instance, editedObjA);

            var lightA = level.Lights.Single(l => l.PrefabInstanceId == instA.Instance.Id);
            var editedLightA = lightA with { Intensity = 42f };
            level.Lights[level.Lights.FindIndex(l => l.Id == lightA.Id)] = editedLightA;
            loaded.RecordLightOverride(instA.Instance, editedLightA);

            // Modify prefab source: change health 100->200, label "default"->"updated", mesh, light radius 16->28, intensity 14->22, and add a trigger volume.
            var updatedPrefab = new LevelPrefab { Name = loaded.Name };
            var origObj = loaded.Objects[0];
            updatedPrefab.Objects.Add(origObj with
            {
                Mesh = "Assets/lamp_v2.snx.mesh",
                Properties = new Dictionary<string, JsonElement>
                {
                    ["health"] = JsonSerializer.SerializeToElement(200),
                    ["label"] = JsonSerializer.SerializeToElement("updated")
                }
            });
            updatedPrefab.Lights.Add(loaded.Lights[0] with { Radius = 28f, Intensity = 22f });
            updatedPrefab.Volumes.Add(loaded.Volumes[0]);
            updatedPrefab.Volumes.Add(new PrefabVolumeEntry
            {
                LocalId = "vol_new",
                Name = "LampTrigger",
                Kind = LevelVolumeKind.Trigger,
                Shape = LevelVolumeShape.Box,
                Position = Vector3.Zero,
                Extents = new Vector3(3f, 2f, 3f)
            });

            var propagated = LevelPrefab.PropagateToLevel(level, prefabRel, updatedPrefab);
            Assert.Equal(2, propagated);

            // instA must keep its overridden label, position, and light intensity, while receiving non-overridden updates.
            var finalObjA = level.Objects.Single(o => o.PrefabInstanceId == instA.Instance.Id);
            Assert.Equal("Assets/lamp_v2.snx.mesh", finalObjA.Mesh);
            Assert.Equal(200, finalObjA.Properties["health"].GetInt32());
            Assert.Equal("hero-lamp", finalObjA.Properties["label"].GetString());
            Assert.True((finalObjA.Position - editedObjA.Position).Length < 1e-3f);

            var finalLightA = level.Lights.Single(l => l.PrefabInstanceId == instA.Instance.Id);
            Assert.Equal(42f, finalLightA.Intensity, 3);
            Assert.Equal(28f, finalLightA.Radius, 3);
            Assert.Equal(2, level.Volumes.Count(v => v.PrefabInstanceId == instA.Instance.Id));

            // instB had no overrides so it gets all updates from the modified source.
            var finalObjB = level.Objects.Single(o => o.PrefabInstanceId == instB.Instance.Id);
            Assert.Equal("Assets/lamp_v2.snx.mesh", finalObjB.Mesh);
            Assert.Equal(200, finalObjB.Properties["health"].GetInt32());
            Assert.Equal("updated", finalObjB.Properties["label"].GetString());

            var finalLightB = level.Lights.Single(l => l.PrefabInstanceId == instB.Instance.Id);
            Assert.Equal(22f, finalLightB.Intensity, 3);
            Assert.Equal(28f, finalLightB.Radius, 3);
            Assert.Equal(2, level.Volumes.Count(v => v.PrefabInstanceId == instB.Instance.Id));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }

        static void AddInstantiation(Level level, PrefabInstantiation inst)
        {
            level.PrefabInstances.Add(inst.Instance);
            level.Objects.AddRange(inst.Objects);
            level.Lights.AddRange(inst.Lights);
            level.Volumes.AddRange(inst.Volumes);
        }
    }
}
