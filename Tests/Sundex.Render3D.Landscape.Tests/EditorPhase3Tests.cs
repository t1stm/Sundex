using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Editor;
using Sundex.Editor.Gizmos;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class EditorPhase3Tests
{
    [Fact]
    public void Prefab_Instantiate_OverrideProperty_ModifySource_PropagatePreservesOverride()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sundex-phase3-prefab-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void Volume_Containment_RotatedOBB_Sphere_And_Polygon()
    {
        // Box rotated 45° around Y: half-extents (10, 2, 2), centered at (100, 10, 50).
        var obb = new LevelVolume
        {
            Name = "RotatedHallway",
            Kind = LevelVolumeKind.Audio,
            Shape = LevelVolumeShape.Box,
            Position = new Vector3(100f, 10f, 50f),
            Rotation = new Vector3(0f, 45f, 0f),
            Extents = new Vector3(10f, 2f, 2f)
        };
        var diag = 8f / MathF.Sqrt(2f);
        // Point along the rotated X axis (inside OBB). Note: OpenTK Ry(+45°) maps +X to (+cos, 0, -sin).
        Assert.True(obb.Contains(new Vector3(100f + diag, 10.5f, 50f - diag)));
        // Point along the orthogonal diagonal (outside thin Z=2m thickness, even though within axis-aligned AABB).
        Assert.False(obb.Contains(new Vector3(100f + diag, 10.5f, 50f + diag)));
        // Point above Y half-extent.
        Assert.False(obb.Contains(new Vector3(100f, 12.5f, 50f)));

        // Sphere volume: radius 6m centered at (-20, 5, 30).
        var sphere = new LevelVolume
        {
            Name = "FogPocket",
            Kind = LevelVolumeKind.Fog,
            Shape = LevelVolumeShape.Sphere,
            Position = new Vector3(-20f, 5f, 30f),
            Extents = new Vector3(6f, 6f, 6f)
        };
        Assert.True(sphere.Contains(new Vector3(-20f, 5f, 30f)));
        Assert.True(sphere.Contains(new Vector3(-20f + 5.9f, 5f, 30f)));
        Assert.False(sphere.Contains(new Vector3(-20f + 4.5f, 5f + 4.5f, 30f))); // dist = 6.36 > 6

        // Concave L-shaped extruded 2D polygon volume.
        var poly = new LevelVolume
        {
            Name = "CourtyardL",
            Kind = LevelVolumeKind.Trigger,
            Shape = LevelVolumeShape.Polygon,
            Position = new Vector3(0f, 10f, 0f),
            Extents = new Vector3(1f, 3f, 1f),
            Polygon =
            [
                new Vector2(0f, 0f),
                new Vector2(10f, 0f),
                new Vector2(10f, 4f),
                new Vector2(4f, 4f),
                new Vector2(4f, 10f),
                new Vector2(0f, 10f)
            ]
        };
        Assert.True(poly.Contains(new Vector3(2f, 11f, 8f)));
        Assert.True(poly.Contains(new Vector3(8f, 9f, 2f)));
        Assert.False(poly.Contains(new Vector3(7f, 10f, 7f))); // inside concave cutout
        Assert.False(poly.Contains(new Vector3(2f, 14f, 2f))); // above Y half-height
    }

    [Fact]
    public void Light_NightOnly_And_TimeCurve_ToggleAcrossDayNightCycle()
    {
        var world = new World(1337);
        var dayNight = new DayNight { DayLengthMinutes = 0f, Year = 2027 };
        var lights = new LightTable();
        var atmo = new AtmosphereSettings();

        var streetlamp = new LevelLight
        {
            Name = "Streetlamp",
            Intensity = 20f,
            Radius = 18f,
            NightOnly = true
        };
        var timedLight = new LevelLight
        {
            Name = "NightShop",
            Intensity = 15f,
            Radius = 12f,
            TimeCurve = new LightTimeCurve(19.5f, 5.5f, 0.5f)
        };

        // High noon in summer: sun is high -> nightOnly and overnight timeCurve are completely off.
        world.Season = Seasons.Summer;
        dayNight.TimeOfDay = 12.0f;
        dayNight.Update(0f, 0f, world, lights, atmo);
        var noonSunAlt = Ephemeris.Altitude(dayNight.Sky.TowardSun);
        Assert.True(noonSunAlt > 20f);
        Assert.Equal(0f, streetlamp.EvaluateIntensity(dayNight.TimeOfDay, noonSunAlt));
        Assert.Equal(0f, timedLight.EvaluateIntensity(dayNight.TimeOfDay, noonSunAlt));

        // Midnight: sun is well below horizon -> both lights are at full intensity.
        dayNight.TimeOfDay = 0.0f;
        dayNight.Update(0f, 0f, world, lights, atmo);
        var midnightSunAlt = Ephemeris.Altitude(dayNight.Sky.TowardSun);
        Assert.True(dayNight.KeyIsMoon);
        Assert.True(midnightSunAlt < -3.5f);
        Assert.Equal(20f, streetlamp.EvaluateIntensity(dayNight.TimeOfDay, midnightSunAlt), 3);
        Assert.Equal(15f, timedLight.EvaluateIntensity(dayNight.TimeOfDay, midnightSunAlt), 3);

        // Verify Kelvin color temperature presets produce warm candle vs neutral daylight.
        var candle = LevelLight.KelvinToLinearRgb(LevelLight.CandleKelvin);
        var daylight = LevelLight.KelvinToLinearRgb(LevelLight.DaylightKelvin);
        Assert.True(candle.X > candle.Y && candle.Y > candle.Z);
        Assert.True(MathF.Abs(daylight.X - daylight.Z) < 0.15f);
    }

    [Fact]
    public void LevelFile_Roundtrips_Phase3_Lights_Volumes_Prefabs_And_Environment()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sundex-phase3-file-" + Guid.NewGuid().ToString("N"));
        try
        {
            var level = new Level
            {
                Name = "Phase3Map",
                Environment = new LevelEnvironment(
                    Season: Seasons.Autumn,
                    Time: 21.25f,
                    Year: 2029,
                    Weather: WeatherMode.LightRain,
                    DayLengthMinutes: 18f,
                    WindDirectionDeg: 145f,
                    WindStrength: 1.8f,
                    HazeDensity: 0.0012f,
                    HazeHeightFalloff: 0.025f,
                    CloudCoverage: 0.72f,
                    Tonemapper: Tonemapper.AgXPunchy,
                    MoonAge: 14.5f,
                    FollowCalendar: false,
                    NightSkyBrightness: 1.45f,
                    CloudDensity: 1.15f,
                    CloudShadowStrength: 0.65f,
                    PrecipitationAmount: 0.75f,
                    FallingLeafAmount: 0.4f,
                    SkyIntensity: 1.25f,
                    MieAnisotropy: 0.84f,
                    AutoExposure: false,
                    ExposureEv: 0.6f,
                    NightVision: false,
                    BloomIntensity: 0.85f,
                    BloomThreshold: 2.1f)
            };
            level.Spawns.Add(new LevelSpawn(new Vector2(42f, -15f), 90f, -5f)
            {
                Id = "spawn_east",
                Name = "East Gate",
                Tags = ["player", "checkpoint"]
            });
            level.Lights.Add(new LevelLight
            {
                Name = "PorchLantern",
                Type = LevelLightType.Point,
                Position = new Vector3(1f, 4f, 2f),
                Color = new Vector3(1f, 0.7f, 0.35f),
                Intensity = 18f,
                Radius = 20f,
                NightOnly = true,
                Tags = ["lantern"]
            });
            level.Lights.Add(new LevelLight
            {
                Name = "GateSpot",
                Type = LevelLightType.Spot,
                Position = new Vector3(8f, 6f, 2f),
                Rotation = new Vector3(15f, 45f, 0f),
                Intensity = 30f,
                Radius = 25f,
                InnerConeDegrees = 18f,
                OuterConeDegrees = 34f,
                TimeCurve = new LightTimeCurve(18f, 6f, 1f)
            });
            level.Volumes.Add(new LevelVolume
            {
                Name = "InteriorAudio",
                Kind = LevelVolumeKind.Audio,
                Shape = LevelVolumeShape.Box,
                Position = new Vector3(5f, 3f, 5f),
                Rotation = new Vector3(0f, 30f, 0f),
                Extents = new Vector3(4f, 3f, 5f),
                Tags = ["indoor"],
                Properties = new Dictionary<string, JsonElement>
                {
                    ["reverbPreset"] = JsonSerializer.SerializeToElement("wood_room"),
                    ["muffleRain"] = JsonSerializer.SerializeToElement(true)
                }
            });
            level.PrefabInstances.Add(new LevelPrefabInstance
            {
                PrefabPath = "Prefabs/lamp.snx.prefab",
                Name = "Lamp",
                Position = new Vector3(12f, 0f, 12f),
                Overrides = new Dictionary<string, PrefabMemberOverride>
                {
                    ["light_0"] = new PrefabMemberOverride { Intensity = 25f, NightOnly = false }
                }
            });

            LevelFile.Save(level, tempDir);
            var loaded = LevelFile.Load(tempDir);

            Assert.Equal(level.Environment, loaded.Environment);
            Assert.Equal(2, loaded.Spawns.Count);
            Assert.Equal("spawn_east", loaded.Spawns[1].Id);
            Assert.Equal(2, loaded.Lights.Count);
            Assert.Equal(LevelLightType.Point, loaded.Lights[0].Type);
            Assert.True(loaded.Lights[0].NightOnly);
            Assert.Equal(LevelLightType.Spot, loaded.Lights[1].Type);
            Assert.Equal(18f, loaded.Lights[1].InnerConeDegrees);
            Assert.Equal(34f, loaded.Lights[1].OuterConeDegrees);
            Assert.Equal(new LightTimeCurve(18f, 6f, 1f), loaded.Lights[1].TimeCurve);
            Assert.Single(loaded.Volumes);
            Assert.Equal(LevelVolumeKind.Audio, loaded.Volumes[0].Kind);
            Assert.True(loaded.Volumes[0].TryGetString("reverbPreset", out var preset) && preset == "wood_room");
            Assert.True(loaded.Volumes[0].TryGetBool("muffleRain", out var muffle) && muffle);
            Assert.Single(loaded.PrefabInstances);
            Assert.Equal(25f, loaded.PrefabInstances[0].Overrides["light_0"].Intensity);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void VolumeResizeGizmo_BoxFaceDrag_AnchorsOppositeFace_And_SphereScalesRadius()
    {
        var box = new LevelVolume
        {
            Shape = LevelVolumeShape.Box,
            Position = Vector3.Zero,
            Extents = new Vector3(4f, 3f, 4f)
        };
        // Camera looking toward origin from (0, 2, 15).
        var view = new GizmoView(new Vector3(0f, 2f, 15f), Vector3.Normalize(new Vector3(0f, -2f, -15f)),
            Vector3.UnitX, Vector3.UnitY, MathHelper.DegreesToRadians(60f), 720f);

        var gizmo = new VolumeResizeGizmo();
        // Ray straight at +X face handle (4, 0, 0).
        var handlePos = new Vector3(4f, 0f, 0f);
        var rayDir = Vector3.Normalize(handlePos - view.Position);
        Assert.True(gizmo.Begin(view, view.Position, rayDir, box));

        // Drag +X face outward to x = 6 (delta = +2): opposite face stays at x = -4, so new center X = +1, half-extent X = 5.
        var targetPos = new Vector3(6f, 0f, 0f);
        var dragDir = Vector3.Normalize(targetPos - view.Position);
        var resized = gizmo.Drag(view.Position, dragDir);
        Assert.NotNull(resized);
        Assert.InRange(resized!.Extents.X, 4.9f, 5.1f);
        Assert.InRange(resized.Position.X, 0.9f, 1.1f);
        Assert.InRange(resized.Position.X - resized.Extents.X, -4.1f, -3.9f);
        gizmo.End();

        // Sphere resize adjusts radius symmetrically.
        var sphere = new LevelVolume { Shape = LevelVolumeShape.Sphere, Position = Vector3.Zero, Extents = new Vector3(4f) };
        Assert.True(gizmo.Begin(view, view.Position, rayDir, sphere));
        var resizedSphere = gizmo.Drag(view.Position, dragDir);
        Assert.NotNull(resizedSphere);
        Assert.InRange(resizedSphere!.Extents.X, 5.9f, 6.1f);
        Assert.Equal(Vector3.Zero, resizedSphere.Position);
    }

    [Fact]
    public void SpawnEditCommand_UndoRedo_AndMerge_WorkCorrectly()
    {
        var level = new Level();
        var undo = new UndoStack();
        var orig = level.Spawns[0];
        var mid = orig with { Position = new Vector2(10f, 20f) };
        var end = orig with { Position = new Vector2(30f, 40f) };

        level.Spawns[0] = mid;
        undo.Push(new SpawnEditCommand(level, orig, mid, 0, () => { }));
        level.Spawns[0] = end;
        undo.Push(new SpawnEditCommand(level, mid, end, 0, () => { }));
        undo.EndGesture();

        Assert.Equal(1, undo.Count);
        Assert.True(undo.Undo());
        Assert.Equal(orig.Position, level.Spawns[0].Position);
        Assert.True(undo.Redo());
        Assert.Equal(end.Position, level.Spawns[0].Position);
    }
}
