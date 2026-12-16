using System.Buffers.Binary;
using System.Text.Json;
using OpenTK.Mathematics;
using Serilog.Core;
using Sundex.Audio;
using Sundex.Audio.Null;
using Sundex.Editor;
using Sundex.Engine.Renderer.Assets;
using Sundex.Physics;
using Sundex.Render3D.Landscape.Audio;
using Sundex.Render3D.Landscape.Levels;
using NVector3 = System.Numerics.Vector3;

namespace Sundex.Render3D.Landscape.Tests;

public class LevelAudioTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sundex-audio-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static byte[] CreateMinimalWavBytes(int frames = 4800, int sampleRate = 48000)
    {
        var dataBytes = frames * 2; // mono 16-bit
        var wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), (uint)(36 + dataBytes));
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), 16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), (uint)dataBytes);
        for (var i = 0; i < frames; i++)
        {
            var s = (short)(MathF.Sin(2f * MathF.PI * 330f * i / sampleRate) * 12000f);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 2, 2), s);
        }
        return wav;
    }

    [Fact]
    public void AudioEmitterJsonV2RoundtripAndV1Compatibility()
    {
        var dir = TempDir();
        try
        {
            var level = new Level { Name = "Audio Roundtrip", Generator = LevelGenerator.Flat };
            var emitterId = Guid.NewGuid();
            level.AudioEmitters.Add(new LevelAudioEmitter
            {
                Id = emitterId,
                Name = "Campfire Crackle",
                Clip = "Assets/campfire.wav",
                Position = new Vector3(-12.5f, 1.4f, 8.25f),
                Volume = 0.78f,
                Pitch = 1.05f,
                MinDistance = 1.5f,
                MaxDistance = 24f,
                Rolloff = 1.35f,
                Attenuation = AudioAttenuationModel.Exponential,
                Looping = true,
                Occlude = true,
                NightOnly = true,
                Enabled = true,
                Tags = ["fire", "ambient"]
            });

            LevelFile.Save(level, dir);
            var loaded = LevelFile.Load(dir);

            Assert.Single(loaded.AudioEmitters);
            var em = loaded.AudioEmitters[0];
            Assert.Equal(emitterId, em.Id);
            Assert.Equal("Campfire Crackle", em.Name);
            Assert.Equal("Assets/campfire.wav", em.Clip);
            Assert.Equal(new Vector3(-12.5f, 1.4f, 8.25f), em.Position);
            Assert.Equal(0.78f, em.Volume, 3);
            Assert.Equal(1.05f, em.Pitch, 3);
            Assert.Equal(1.5f, em.MinDistance, 3);
            Assert.Equal(24f, em.MaxDistance, 3);
            Assert.Equal(1.35f, em.Rolloff, 3);
            Assert.Equal(AudioAttenuationModel.Exponential, em.Attenuation);
            Assert.True(em.Looping);
            Assert.True(em.Occlude);
            Assert.True(em.NightOnly);
            Assert.Equal(["fire", "ambient"], em.Tags);

            // v1 manifest without audioEmitters still loads cleanly with an empty list
            var v1Dir = TempDir();
            try
            {
                File.WriteAllText(Path.Combine(v1Dir, "level.json"), """
                    {
                      "version": 1,
                      "name": "Legacy",
                      "base": { "generator": "flat", "seed": 1 },
                      "spawn": { "position": [0, 0], "yaw": -90, "pitch": 0 }
                    }
                    """);
                var v1 = LevelFile.Load(v1Dir);
                Assert.Empty(v1.AudioEmitters);
            }
            finally
            {
                Directory.Delete(v1Dir, recursive: true);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnteringAudioVolumeBlendsReverbAndWeatherLpfWithPriority()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var houseVol = new LevelVolume
        {
            Name = "Wood Cabin",
            Kind = LevelVolumeKind.Audio,
            Shape = LevelVolumeShape.Box,
            Position = new Vector3(0f, 2f, 0f),
            Extents = new Vector3(10f, 5f, 10f),
            Properties = new Dictionary<string, JsonElement>
            {
                ["reverbPreset"] = JsonSerializer.SerializeToElement("wood_room"),
                ["muffleRain"] = JsonSerializer.SerializeToElement(true),
                ["muffleWind"] = JsonSerializer.SerializeToElement(true),
                ["priority"] = JsonSerializer.SerializeToElement(1),
                ["blendSeconds"] = JsonSerializer.SerializeToElement(0.2f)
            }
        };
        var cellarVol = new LevelVolume
        {
            Name = "Stone Cellar",
            Kind = LevelVolumeKind.Audio,
            Shape = LevelVolumeShape.Box,
            Position = new Vector3(0f, 1f, 0f),
            Extents = new Vector3(3f, 3f, 3f),
            Properties = new Dictionary<string, JsonElement>
            {
                ["reverbPreset"] = JsonSerializer.SerializeToElement("cave"),
                ["muffleRain"] = JsonSerializer.SerializeToElement(true),
                ["priority"] = JsonSerializer.SerializeToElement(5),
                ["blendSeconds"] = JsonSerializer.SerializeToElement(0.2f)
            }
        };
        level.Volumes.Add(houseVol);
        level.Volumes.Add(cellarVol);

        var world = new World(level, VistaFeatures.None) { Weather = WeatherMode.HeavyRain };
        using var device = new NullAudioDevice(Logger.None, AudioDevice.DefaultSampleRate);
        using var audio = new LevelAudioRuntime(level, world, device: device);

        // Outdoors first
        for (var i = 0; i < 30; i++)
            audio.Update(0.05f, new Vector3(50f, 2f, 50f), -Vector3.UnitZ, Vector3.UnitY);

        Assert.Null(audio.ActiveAudioVolume);
        Assert.True(audio.WeatherBus.LowPassCutoffHz > 18000f);
        Assert.InRange(audio.CurrentReverb.RoomSize, ReverbPreset.ForestOpen.RoomSize - 0.02f, ReverbPreset.ForestOpen.RoomSize + 0.02f);

        // Step inside cabin (outside cellar)
        for (var i = 0; i < 40; i++)
            audio.Update(0.05f, new Vector3(6f, 2f, 0f), -Vector3.UnitZ, Vector3.UnitY);

        Assert.Equal(houseVol.Id, audio.ActiveAudioVolume?.Id);
        Assert.InRange(audio.WeatherBus.LowPassCutoffHz, 680f, 760f);
        Assert.InRange(audio.CurrentReverb.RoomSize, ReverbPreset.WoodRoom.RoomSize - 0.03f, ReverbPreset.WoodRoom.RoomSize + 0.03f);
        Assert.True(audio.CurrentRainMuffleGain < 0.45f);
        Assert.True(audio.CurrentWindMuffleGain < 0.40f);

        // Step into higher-priority cellar inside cabin
        for (var i = 0; i < 40; i++)
            audio.Update(0.05f, new Vector3(0f, 1f, 0f), -Vector3.UnitZ, Vector3.UnitY);

        Assert.Equal(cellarVol.Id, audio.ActiveAudioVolume?.Id);
        Assert.InRange(audio.CurrentReverb.RoomSize, ReverbPreset.Cave.RoomSize - 0.03f, ReverbPreset.Cave.RoomSize + 0.03f);
        Assert.Equal(audio.CurrentReverb, device.LastReverb);
    }

    [Fact]
    public void Box3DColliderBetweenListenerAndEmitterLowersVoiceLpfCutoff()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var emitter = new LevelAudioEmitter
        {
            Name = "Campfire Behind Wall",
            Position = new Vector3(10f, 1.5f, 0f),
            Volume = 0.9f,
            MinDistance = 1f,
            MaxDistance = 30f,
            Occlude = true
        };
        level.AudioEmitters.Add(emitter);

        var world = new World(level, VistaFeatures.None);
        using var physics = new LevelPhysics(world, p => p);
        using var device = new NullAudioDevice(Logger.None, AudioDevice.DefaultSampleRate);
        using var audio = new LevelAudioRuntime(level, world, physics: physics, device: device);

        var listenerPos = new Vector3(0f, 1.5f, 0f);
        // Clear line of sight first
        for (var i = 0; i < 20; i++)
            audio.Update(0.05f, listenerPos, Vector3.UnitX, Vector3.UnitY);

        var voice = audio.TryGetEmitterVoice(emitter.Id);
        Assert.NotNull(voice);
        Assert.True(voice!.LowPassCutoffHz > 18000f, $"Expected clear cutoff near 20000 Hz, got {voice.LowPassCutoffHz}");

        // Place a solid Box3D wall between listener (0, 1.5, 0) and emitter (10, 1.5, 0)
        var wall = new LevelVolume
        {
            Name = "Stone Wall",
            Kind = LevelVolumeKind.Blocker,
            Shape = LevelVolumeShape.Box,
            Position = new Vector3(5f, 1.5f, 0f),
            Extents = new Vector3(0.5f, 3f, 5f)
        };
        physics.AddVolume(wall);

        for (var i = 0; i < 30; i++)
            audio.Update(0.05f, listenerPos, Vector3.UnitX, Vector3.UnitY);

        Assert.True(audio.GetEmitterObstruction(emitter.Id) > 0.95f);
        Assert.True(voice.LowPassCutoffHz < 1100f, $"Expected occluded cutoff near 900 Hz, got {voice.LowPassCutoffHz}");
        Assert.True(voice.Volume < emitter.Volume * 0.6f);

        // Remove wall and verify cutoff recovers back to open air
        physics.RemoveVolume(wall.Id);
        for (var i = 0; i < 30; i++)
            audio.Update(0.05f, listenerPos, Vector3.UnitX, Vector3.UnitY);

        Assert.True(voice.LowPassCutoffHz > 18000f, $"Expected recovered cutoff near 20000 Hz, got {voice.LowPassCutoffHz}");
    }

    [Fact]
    public void FootstepControllerSelectsSurfaceTagAndSnowAndFires3DOneShots()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        // Paint stone at (4, 4)
        var chunk = new LevelChunk(new Vector2i(0, 0), new float[LevelChunk.SampleCount], new uint[LevelChunk.SampleCount], 1);
        var (heights, surfaces) = chunk.CloneBuffers();
        for (var lz = 2; lz <= 6; lz++)
            for (var lx = 2; lx <= 6; lx++)
                surfaces[(lz << 5) | lx] = LevelChunk.PackSurface(SurfaceMaterialTable.BuiltInStone, 0, 0, 255);
        level.TrySetChunk(new Vector2i(0, 0), new LevelChunk(new Vector2i(0, 0), heights, surfaces, 2));

        var world = new World(level, VistaFeatures.None) { Season = Seasons.Summer };
        using var device = new NullAudioDevice(Logger.None, AudioDevice.DefaultSampleRate);
        using var audio = new LevelAudioRuntime(level, world, device: device);

        // Walk over grass at (20, 20)
        var feetGrass = new Vector3(20f, 0f, 20f);
        for (var i = 0; i < 20; i++)
            audio.Footsteps.Update(0.05f, feetGrass, horizontalSpeed: 3.0f, grounded: true);

        Assert.True(audio.Footsteps.StepCount >= 1);
        Assert.Equal("grass", audio.Footsteps.LastPlayedTag);
        Assert.NotEmpty(device.OneShots3D);

        // Walk over painted rock at (4, 4)
        audio.Footsteps.TriggerStep(new Vector3(4f, 0f, 4f));
        Assert.Equal("stone", audio.Footsteps.LastPlayedTag);

        // Switch to deep winter -> SnowWeight > 0.35 selects "snow"
        world.Season = Seasons.Winter;
        var winterSample = world.QuerySurface(20f, 20f);
        Assert.True(winterSample.SnowWeight > FootstepController.SnowWeightThreshold);
        audio.Footsteps.TriggerStep(feetGrass);
        Assert.Equal("snow", audio.Footsteps.LastPlayedTag);

        // Airborne -> landing thud triggers a step
        var beforeLand = audio.Footsteps.StepCount;
        audio.Footsteps.Update(0.05f, feetGrass, horizontalSpeed: 0f, grounded: false);
        audio.Footsteps.Update(0.05f, feetGrass, horizontalSpeed: 0f, grounded: true, landingSpeed: 5.5f);
        Assert.Equal(beforeLand + 1, audio.Footsteps.StepCount);
    }

    [Fact]
    public void EmitterPoolingCapsAt48AndSyncEmittersHandlesHotReloadEdits()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        for (var i = 0; i < 64; i++)
        {
            level.AudioEmitters.Add(new LevelAudioEmitter
            {
                Name = $"Emitter {i}",
                Position = new Vector3(i * 0.4f, 1f, 0f),
                Volume = 0.8f,
                MinDistance = 1f,
                MaxDistance = 50f
            });
        }

        var world = new World(level, VistaFeatures.None);
        using var device = new NullAudioDevice(Logger.None, AudioDevice.DefaultSampleRate);
        using var audio = new LevelAudioRuntime(level, world, device: device);

        audio.Update(0.016f, Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
        Assert.Equal(LevelAudioRuntime.MaxActiveSpatialVoices, audio.ActiveSpatialVoiceCount);

        // Hot-reload style mutation: move emitter 0 and remove all others
        var kept = level.AudioEmitters[0] with { Position = new Vector3(3f, 2f, -4f), Volume = 0.42f };
        level.AudioEmitters.Clear();
        level.AudioEmitters.Add(kept);
        audio.SyncEmitters();

        Assert.Equal(1, audio.ActiveSpatialVoiceCount);
        var voice = audio.TryGetEmitterVoice(kept.Id);
        Assert.NotNull(voice);
        Assert.Equal(new NVector3(3f, 2f, -4f), voice!.WorldPosition);
        Assert.Equal(0.42f, voice.Volume, 2);
    }

    [Fact]
    public void ValidatorAndExporterBundleLocalAndSharedLibraryAudioClips()
    {
        var root = TempDir();
        try
        {
            var levelDir = Path.Combine(root, "my_level");
            var libDir = Path.Combine(root, "shared_lib");
            Directory.CreateDirectory(Path.Combine(levelDir, "Assets", "audio"));
            Directory.CreateDirectory(Path.Combine(libDir, "audio"));

            var wav = CreateMinimalWavBytes();
            File.WriteAllBytes(Path.Combine(levelDir, "Assets", "audio", "campfire.wav"), wav);
            File.WriteAllBytes(Path.Combine(libDir, "audio", "hearth.wav"), wav);
            File.WriteAllBytes(Path.Combine(libDir, "audio", "river.wav"), wav);

            var level = new Level { Name = "Audio Export Test", Generator = LevelGenerator.Flat };
            level.Imports.Add(new LevelImport("../shared_lib", "shared"));
            level.AudioEmitters.Add(new LevelAudioEmitter
            {
                Name = "Local Campfire",
                Clip = "Assets/audio/campfire.wav",
                Position = new Vector3(0f, 1f, 0f)
            });
            level.AudioEmitters.Add(new LevelAudioEmitter
            {
                Name = "Shared River",
                Clip = "$shared/audio/river.wav",
                Position = new Vector3(5f, 1f, 0f)
            });
            level.Volumes.Add(new LevelVolume
            {
                Name = "Cabin Interior",
                Kind = LevelVolumeKind.Audio,
                Position = new Vector3(0f, 2f, 0f),
                Extents = new Vector3(4f, 3f, 4f),
                Properties = new Dictionary<string, JsonElement>
                {
                    ["reverbPreset"] = JsonSerializer.SerializeToElement("wood_room"),
                    ["muffleRain"] = JsonSerializer.SerializeToElement(true),
                    ["ambientClip"] = JsonSerializer.SerializeToElement("$shared/audio/hearth.wav")
                }
            });
            LevelFile.Save(level, levelDir);

            // Validator reports 0 errors and does not mark campfire.wav as orphaned
            var report = LevelValidator.Validate(level, levelDir);
            Assert.False(report.HasErrors, string.Join("; ", report.Issues.Select(i => i.Message)));
            Assert.DoesNotContain("Assets/audio/campfire.wav", report.OrphanedAssets);

            // Thin export preserves $shared/... imports and bundles local clip
            var thinPath = Path.Combine(root, "thin.snx.lvl");
            LevelExporter.Export(level, levelDir, thinPath, new LevelExportOptions
            {
                Mode = LevelExportMode.Thin,
                PackSingleArchive = true
            });
            using (var thinArchive = SnxArchive.Open(thinPath))
            {
                Assert.True(thinArchive.Contains("Assets/audio/campfire.wav"));
                Assert.False(thinArchive.Contains("Assets/lib_shared/audio/river.wav"));
            }
            var thinLoaded = LevelFile.Load(thinPath);
            Assert.Equal("$shared/audio/river.wav", thinLoaded.AudioEmitters[1].Clip);
            Assert.True(thinLoaded.Volumes[0].TryGetString("ambientClip", out var thinAmb));
            Assert.Equal("$shared/audio/hearth.wav", thinAmb);

            // Standalone export embeds shared clips into Assets/lib_shared/... and clears external imports
            var standalonePath = Path.Combine(root, "standalone.snx.lvl");
            LevelExporter.Export(level, levelDir, standalonePath, new LevelExportOptions
            {
                Mode = LevelExportMode.Standalone,
                PackSingleArchive = true
            });
            using (var standaloneArchive = SnxArchive.Open(standalonePath))
            {
                Assert.True(standaloneArchive.Contains("Assets/audio/campfire.wav"));
                Assert.True(standaloneArchive.Contains("Assets/lib_shared/audio/river.wav"));
                Assert.True(standaloneArchive.Contains("Assets/lib_shared/audio/hearth.wav"));
            }
            var standaloneLoaded = LevelFile.Load(standalonePath);
            Assert.Empty(standaloneLoaded.Imports);
            Assert.Equal("Assets/lib_shared/audio/river.wav", standaloneLoaded.AudioEmitters[1].Clip);
            Assert.True(standaloneLoaded.Volumes[0].TryGetString("ambientClip", out var saAmb));
            Assert.Equal("Assets/lib_shared/audio/hearth.wav", saAmb);

            // Missing clip fails validation with an Error
            level.AudioEmitters.Add(new LevelAudioEmitter { Name = "Broken", Clip = "Assets/audio/missing.wav" });
            var badReport = LevelValidator.Validate(level, levelDir);
            Assert.True(badReport.HasErrors);
            Assert.Contains(badReport.Issues, i => i.Severity == ValidationSeverity.Error && i.Message.Contains("missing.wav"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NightOnlyEmitterFollowsSunAltitudeAndAudioEmitterCommandMerges()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var crickets = new LevelAudioEmitter
        {
            Name = "Night Crickets",
            Position = new Vector3(4f, 1f, 0f),
            Volume = 0.7f,
            MaxDistance = 30f,
            NightOnly = true
        };
        level.AudioEmitters.Add(crickets);

        Assert.Equal(0f, crickets.EvaluateTimeMultiplier(sunAltitudeDeg: 20f));
        Assert.Equal(1f, crickets.EvaluateTimeMultiplier(sunAltitudeDeg: -10f));

        // Verify AudioEmitterEditCommand consecutive slider edits merge into one undo step
        var undo = new UndoStack();
        var after1 = crickets with { Volume = 0.5f };
        var after2 = crickets with { Volume = 0.3f };
        undo.Push(new AudioEmitterEditCommand(null!, crickets, after1, 0, () => { }));
        undo.Push(new AudioEmitterEditCommand(null!, after1, after2, 0, () => { }));
        Assert.Equal(1, undo.Count);
        undo.EndGesture();
        undo.Push(new AudioEmitterEditCommand(null!, after2, crickets with { Volume = 0.9f }, 0, () => { }));
        Assert.Equal(2, undo.Count);
    }
}
