using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class LevelFileTests
{
    [Fact]
    public void SurfaceMaterialGpu_IsExactly128Bytes()
    {
        Assert.Equal(128, Unsafe.SizeOf<SurfaceMaterialGpu>());
    }

    [Fact]
    public void Level_RoundTrips_FixedAndInfinite_WithMaterialsObjectsAndChunks()
    {
        var dir = CreateTempDir();
        try
        {
            var level = new Level
            {
                Name = "Test Spawn",
                Bounds = new LevelBounds(new Vector2i(-4, 2), new Vector2i(4, 10)),
                Outside = LevelOutside.Void,
                Generator = LevelGenerator.Forest,
                Seed = 1337,
                Spawn = new LevelSpawn(new Vector2(-32.5f, 128.25f), -45f, -5f),
                Environment = new LevelEnvironment(Seasons.Autumn, 14.5f, 2028, WeatherMode.LightRain)
            };

            var packedEarth = level.Materials.AddVariant(level.Materials[SurfaceMaterialTable.BuiltInDirt]!, "Packed earth") with
            {
                Low = new Vector3(0.06f, 0.03f, 0.02f),
                High = new Vector3(0.20f, 0.12f, 0.06f),
                Grass = 0f,
                Trees = 0f
            };
            level.Materials.Set(packedEarth);
            level.Objects.Add(new LevelObject
            {
                Name = "House",
                Mesh = "Assets/building_home_B_red.sxms",
                Position = new Vector3(10f, 20.5f, 96f),
                Rotation = new Vector3(0f, 20f, 0f),
                Scale = new Vector3(7f)
            });

            var (h, s) = LevelChunk.CreateEmptyBuffers();
            for (var i = 0; i < LevelChunk.SampleCount; i++)
            {
                h[i] = (i % 32) * 0.25f - 2f;
                s[i] = LevelChunk.PackSurface(packedEarth.Id, SurfaceMaterialTable.BuiltInGrass, (byte)(i & 255), 255);
            }
            Assert.True(level.TrySetChunk(new Vector2i(-1, 3), new LevelChunk(new Vector2i(-1, 3), h, s, 1)));

            LevelFile.Save(level, dir);
            Assert.True(File.Exists(Path.Combine(dir, LevelFile.ManifestFileName)));
            Assert.True(File.Exists(Path.Combine(dir, LevelFile.ChunksFileName)));

            var loaded = LevelFile.Load(dir);
            Assert.Equal("Test Spawn", loaded.Name);
            Assert.Equal(level.Bounds, loaded.Bounds);
            Assert.Equal(LevelOutside.Void, loaded.Outside);
            Assert.Equal(LevelGenerator.Forest, loaded.Generator);
            Assert.Equal(1337, loaded.Seed);
            Assert.Equal(level.Spawn, loaded.Spawn);
            Assert.Equal(level.Environment, loaded.Environment);
            Assert.NotNull(loaded.Materials[packedEarth.Id]);
            Assert.Equal("Packed earth", loaded.Materials[packedEarth.Id]!.Name);
            Assert.Single(loaded.Objects);
            Assert.Equal("House", loaded.Objects[0].Name);
            Assert.Equal(new Vector3(7f), loaded.Objects[0].Scale);
            Assert.Equal(level.Objects[0].Id, loaded.Objects[0].Id);
            Assert.Equal(level.Id, loaded.Id);

            var chunk = loaded.TryGetChunk(new Vector2i(-1, 3));
            Assert.NotNull(chunk);
            for (var i = 0; i < LevelChunk.SampleCount; i++)
            {
                Assert.Equal(h[i], chunk!.HeightDelta[i]);
                Assert.Equal(s[i], chunk.Surface[i]);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void LevelFile_RejectsCorruptAndInvalidInputs()
    {
        var dir = CreateTempDir();
        try
        {
            var valid = new Level { Name = "Valid", Bounds = new LevelBounds(new Vector2i(0, 0), new Vector2i(2, 2)) };
            LevelFile.Save(valid, dir);

            // 1. Asset path escape
            var escapeJson = File.ReadAllText(Path.Combine(dir, LevelFile.ManifestFileName))
                .Replace("\"objects\": []", "\"objects\": [{\"name\":\"Bad\",\"mesh\":\"../outside.sxms\",\"position\":[0,0,0],\"rotation\":[0,0,0],\"scale\":1}]");
            File.WriteAllText(Path.Combine(dir, LevelFile.ManifestFileName), escapeJson);
            Assert.Throws<InvalidDataException>(() => LevelFile.Load(dir));

            // Restore valid manifest
            LevelFile.Save(valid, dir);

            // 2. Corrupt chunk store magic
            WriteBrotli(Path.Combine(dir, LevelFile.ChunksFileName), [0xDE, 0xAD, 0xBE, 0xEF, 1, 0, 0, 0, 0, 0, 0, 0]);
            Assert.Throws<InvalidDataException>(() => LevelFile.Load(dir));

            // 3. Truncated chunk store
            WriteBrotli(Path.Combine(dir, LevelFile.ChunksFileName), [0x53, 0x58, 0x4C, 0x56, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0]);
            Assert.Throws<InvalidDataException>(() => LevelFile.Load(dir));

            // 4. NaN height in the chunk store
            var nanBody = new byte[12 + 8 + LevelChunk.ByteSize];
            BitConverter.GetBytes(0x564C5853u).CopyTo(nanBody, 0);
            BitConverter.GetBytes(1u).CopyTo(nanBody, 4);
            BitConverter.GetBytes(1).CopyTo(nanBody, 8);
            BitConverter.GetBytes(float.NaN).CopyTo(nanBody, 20);
            WriteBrotli(Path.Combine(dir, LevelFile.ChunksFileName), nanBody);
            Assert.Throws<InvalidDataException>(() => LevelFile.Load(dir));

            // 5. Unknown material ID in the chunk store
            var badMatBody = new byte[12 + 8 + LevelChunk.ByteSize];
            BitConverter.GetBytes(0x564C5853u).CopyTo(badMatBody, 0);
            BitConverter.GetBytes(1u).CopyTo(badMatBody, 4);
            BitConverter.GetBytes(1).CopyTo(badMatBody, 8);
            var badPacked = LevelChunk.PackSurface(200, 0, 0, 255);
            BitConverter.GetBytes(badPacked).CopyTo(badMatBody, 20 + LevelChunk.SampleCount * 4);
            WriteBrotli(Path.Combine(dir, LevelFile.ChunksFileName), badMatBody);
            Assert.Throws<InvalidDataException>(() => LevelFile.Load(dir));

            // 6. Duplicate chunk coordinates
            var dupBody = new byte[12 + 2 * (8 + LevelChunk.ByteSize)];
            BitConverter.GetBytes(0x564C5853u).CopyTo(dupBody, 0);
            BitConverter.GetBytes(1u).CopyTo(dupBody, 4);
            BitConverter.GetBytes(2).CopyTo(dupBody, 8);
            WriteBrotli(Path.Combine(dir, LevelFile.ChunksFileName), dupBody);
            Assert.Throws<InvalidDataException>(() => LevelFile.Load(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MaterialTable_Accepts256Materials_AndRefuses257th()
    {
        var table = new SurfaceMaterialTable();
        var dirt = table[SurfaceMaterialTable.BuiltInDirt]!;

        // 0..6 are built-ins, 7..15 reserved, 16..255 = 240 custom slots.
        for (var i = 0; i < 240; i++)
        {
            var added = table.AddVariant(dirt, $"Custom {i}");
            Assert.Equal((byte)(16 + i), added.Id);
        }

        Assert.Throws<InvalidOperationException>(() => table.AddVariant(dirt, "Overflow 257"));

        // Verify LevelFile accepts a full 240 custom + built-ins table and refuses >256 entries in JSON.
        var dir = CreateTempDir();
        try
        {
            var level = new Level { Name = "Full materials" };
            for (var i = 0; i < 240; i++)
                level.Materials.AddVariant(dirt, $"Mat {i}");
            LevelFile.Save(level, dir);
            var loaded = LevelFile.Load(dir);
            Assert.Equal(240, loaded.Materials.CustomMaterials.Count());

            // Inject a 257th material entry with ID 256 -> must fail validation.
            var json = File.ReadAllText(Path.Combine(dir, LevelFile.ManifestFileName));
            var idx = json.LastIndexOf("  ],", StringComparison.Ordinal);
            Assert.True(idx > 0);
            var patched = json.Insert(idx, ",{\"id\":256,\"name\":\"TooMany\",\"variant\":\"soil\",\"low\":[0.1,0.1,0.1],\"high\":[0.2,0.2,0.2]}\n");
            File.WriteAllText(Path.Combine(dir, LevelFile.ManifestFileName), patched);
            Assert.Throws<InvalidDataException>(() => LevelFile.Load(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentChunkEdits_WhileWorkerThreadsBuildTrees_NeverThrowOrCorrupt()
    {
        var level = new Level { Generator = LevelGenerator.Forest, Seed = 1337 };
        var world = new World(level, VistaFeatures.All);
        var spawnChunk = new Vector2i(
            (int)MathF.Floor(world.SpawnPosition.X / World.ChunkSize),
            (int)MathF.Floor(world.SpawnPosition.Y / World.ChunkSize));

        using var cts = new CancellationTokenSource();
        var errors = new ConcurrentBag<Exception>();

        var readers = Enumerable.Range(0, 4).Select(t => Task.Run(() =>
        {
            var rng = new Random(100 + t);
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var coord = spawnChunk + new Vector2i(rng.Next(-2, 3), rng.Next(-2, 3));
                    var h = world.EvalHeight(coord.X * 32 + 5.3f, coord.Y * 32 + 12.7f);
                    Assert.True(float.IsFinite(h));
                    var vista = world.VistaSurfaceAt(coord.X * 32 + 5.3f, coord.Y * 32 + 12.7f, VistaFeatures.All);
                    Assert.True(float.IsFinite(vista.X) && float.IsFinite(vista.W));
                    _ = world.GrassDensityAt(coord.X * 32 + 5.3f, coord.Y * 32 + 12.7f, VistaFeatures.All);
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                    break;
                }
            }
        }, TestContext.Current.CancellationToken)).ToArray();

        for (var iter = 0; iter < 60; iter++)
        {
            var (heights, surfaces) = LevelChunk.CreateEmptyBuffers();
            Array.Fill(heights, (iter % 10) * 0.5f);
            var mat = (iter & 1) == 0 ? SurfaceMaterialTable.BuiltInDirt : SurfaceMaterialTable.BuiltInForestFloor;
            Array.Fill(surfaces, LevelChunk.PackSurface(mat, 0, 0, 255));
            level.TrySetChunk(spawnChunk, new LevelChunk(spawnChunk, heights, surfaces, 0));
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }

        cts.Cancel();
        await Task.WhenAll(readers);
        Assert.Empty(errors);
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sundex-level-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteBrotli(string path, byte[] raw)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var brotli = new BrotliStream(fs, CompressionLevel.Fastest);
        brotli.Write(raw);
    }
}
