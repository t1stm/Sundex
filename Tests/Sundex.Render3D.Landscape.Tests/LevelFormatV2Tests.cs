using System.Text.Json;
using OpenTK.Mathematics;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Cook;
using Sundex.Engine.Renderer.Assets;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class LevelFormatV2Tests
{
    private const string V1Manifest = """
        {
          "version": 1,
          "name": "Old map",
          "size": { "min": [0, 0], "max": [2, 2] },
          "outside": "void",
          "base": { "generator": "flat", "seed": 7 },
          "spawn": { "position": [12.5, 40], "yaw": -30, "pitch": 2 },
          "environment": { "season": 3, "time": 9.5, "year": 2026, "weather": "light-rain" },
          "treeBark": [4, 5, 6],
          "materials": [],
          "objects": [
            { "name": "House", "mesh": "Assets/house.sxms", "position": [1, 2, 3], "rotation": [0, 45, 0], "scale": 7 },
            { "name": "Rock", "mesh": "Assets/rock.sxms", "position": [4, 5, 6], "rotation": [0, 0, 0], "scale": 0.5 }
          ]
        }
        """;

    [Fact]
    public void V1Folder_LoadsWithDefaults_AndSavesAsV2()
    {
        var dir = CreateTempDir();
        try
        {
            WriteV1Folder(dir);

            var first = LevelFile.Load(dir);
            var second = LevelFile.Load(dir);
            Assert.Equal("Old map", first.Name);
            Assert.Equal(LevelGenerator.Flat, first.Generator);
            Assert.Equal(new LevelHeightRange(-80f, 310f), first.HeightRange);
            Assert.Equal(first.Id, second.Id);
            Assert.Equal(2, first.Objects.Count);
            Assert.Equal(new Vector3(7f), first.Objects[0].Scale);
            Assert.Equal(new Vector3(0.5f), first.Objects[1].Scale);
            Assert.NotEqual(first.Objects[0].Id, first.Objects[1].Id);
            Assert.Equal(first.Objects[0].Id, second.Objects[0].Id);
            Assert.Equal(first.Objects[1].Id, second.Objects[1].Id);
            var spawn = Assert.Single(first.Spawns);
            Assert.Equal(new Vector2(12.5f, 40f), spawn.Position);
            Assert.Equal(-30f, spawn.Yaw);
            Assert.Equal(["player"], spawn.Tags);
            Assert.Equal(1, first.ChunkCount);

            LevelFile.Save(first, dir);
            Assert.True(File.Exists(Path.Combine(dir, LevelFile.ManifestFileName)));
            Assert.True(File.Exists(Path.Combine(dir, LevelFile.ChunksFileName)));
            Assert.False(File.Exists(Path.Combine(dir, LevelFile.LegacyManifestFileName)));
            Assert.False(File.Exists(Path.Combine(dir, LevelFile.LegacyChunksFileName)));
            using (var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, LevelFile.ManifestFileName))))
            {
                Assert.Equal(2, json.RootElement.GetProperty("version").GetInt32());
                Assert.Equal("Old map", json.RootElement.GetProperty("metadata").GetProperty("name").GetString());
                Assert.Equal(1, json.RootElement.GetProperty("spawns").GetArrayLength());
                Assert.Equal(3, json.RootElement.GetProperty("objects")[0].GetProperty("scale").GetArrayLength());
            }

            var migrated = LevelFile.Load(dir);
            Assert.Equal(first.Id, migrated.Id);
            Assert.Equal(first.Objects[0], migrated.Objects[0] with { Tags = first.Objects[0].Tags, Properties = first.Objects[0].Properties });
            Assert.Equal(first.Spawn, migrated.Spawn);
            Assert.Equal(1, migrated.ChunkCount);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void V2Fields_RoundTrip()
    {
        var dir = CreateTempDir();
        try
        {
            var level = new Level
            {
                Name = "Outpost",
                Author = "Tester",
                Description = "A clearing.",
                HeightRange = new LevelHeightRange(-120f, 500f)
            };
            level.Tags.AddRange(["forest", "day"]);
            level.Imports.Add(new LevelImport("../Shared/Medieval", "medieval"));
            level.Imports.Add(new LevelImport("Common"));
            level.Spawns.Add(new LevelSpawn(new Vector2(5f, 6f), 90f) { Id = "spawn_boat", Name = "Boat", Tags = ["npc", "boat"] });

            var parent = new LevelObject { Name = "Lodge", Mesh = "$medieval/house.snx.mesh", Layer = "architecture" };
            using var props = JsonDocument.Parse("""{ "interiorZone": "house_01", "loot": 3 }""");
            var child = new LevelObject
            {
                Name = "Lantern",
                Mesh = "lantern.snx.mesh",
                ParentId = parent.Id,
                Scale = new Vector3(1f, 2f, 3f),
                Tags = ["light"],
                CastShadows = false,
                Collider = ColliderMode.Convex,
                Properties = new Dictionary<string, JsonElement>
                {
                    ["interiorZone"] = props.RootElement.GetProperty("interiorZone").Clone(),
                    ["loot"] = props.RootElement.GetProperty("loot").Clone()
                }
            };
            level.Objects.AddRange([parent, child]);
            level.Materials.Set(level.Materials.AddVariant(level.Materials[SurfaceMaterialTable.BuiltInStone]!, "Cobble") with
            {
                FootstepTag = "cobble"
            });

            LevelFile.Save(level, dir);
            var loaded = LevelFile.Load(dir);

            Assert.Equal(level.Id, loaded.Id);
            Assert.Equal("Tester", loaded.Author);
            Assert.Equal("A clearing.", loaded.Description);
            Assert.Equal(["forest", "day"], loaded.Tags);
            Assert.Equal(level.HeightRange, loaded.HeightRange);
            Assert.Equal(level.Imports, loaded.Imports);
            Assert.Equal(level.Spawns, loaded.Spawns);
            Assert.Equal(level.GetSpawn("boat"), loaded.GetSpawn("boat"));

            var lantern = loaded.Objects[1];
            Assert.Equal(child.Id, lantern.Id);
            Assert.Equal(parent.Id, lantern.ParentId);
            Assert.Equal(new Vector3(1f, 2f, 3f), lantern.Scale);
            Assert.Equal(["light"], lantern.Tags);
            Assert.False(lantern.CastShadows);
            Assert.Equal(ColliderMode.Convex, lantern.Collider);
            Assert.Equal("house_01", lantern.Properties["interiorZone"].GetString());
            Assert.Equal(3, lantern.Properties["loot"].GetInt32());
            Assert.Equal("architecture", loaded.Objects[0].Layer);
            Assert.Equal("$medieval/house.snx.mesh", loaded.Objects[0].Mesh);
            Assert.Contains(loaded.Materials.CustomMaterials, m => m is { Name: "Cobble", FootstepTag: "cobble" });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("\"mesh\": \"$nope/house.snx.mesh\"")]
    [InlineData("\"mesh\": \"$medieval/../../escape.snx.mesh\"")]
    [InlineData("\"mesh\": \"../escape.snx.mesh\"")]
    [InlineData("\"mesh\": \"/etc/passwd\"")]
    public void V2_RejectsBadAssetReferences(string meshField)
    {
        var dir = CreateTempDir();
        try
        {
            var level = new Level();
            level.Imports.Add(new LevelImport("../Shared/Medieval", "medieval"));
            level.Objects.Add(new LevelObject { Name = "House", Mesh = "$medieval/house.snx.mesh" });
            LevelFile.Save(level, dir);
            var manifest = Path.Combine(dir, LevelFile.ManifestFileName);
            File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"mesh\": \"$medieval/house.snx.mesh\"", meshField));
            Assert.Throws<InvalidDataException>(() => LevelFile.Load(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void V2_RejectsParentCyclesDuplicateIdsAndBadImports()
    {
        var a = new LevelObject { Name = "A", Mesh = "a.snx.mesh" };
        var b = new LevelObject { Name = "B", Mesh = "b.snx.mesh", ParentId = a.Id };
        AssertLoadFails(l => l.Objects.AddRange([a with { ParentId = b.Id }, b]));
        AssertLoadFails(l => l.Objects.AddRange([a, a with { Name = "Copy" }]));
        AssertLoadFails(l => l.Objects.Add(a with { ParentId = Guid.NewGuid() }));

        var level = new Level();
        level.Imports.Add(new LevelImport("", "medieval"));
        Assert.Throws<InvalidDataException>(() => LevelFile.Capture(level));
        level.Imports.Clear();
        level.Imports.AddRange([new LevelImport("A", "lib"), new LevelImport("B", "lib")]);
        Assert.Throws<InvalidDataException>(() => LevelFile.Capture(level));
        level.Imports.Clear();
        level.Imports.Add(new LevelImport("A", "bad alias"));
        Assert.Throws<InvalidDataException>(() => LevelFile.Capture(level));
    }

    [Fact]
    public void AssetResolver_FindsAliasedPlainAndLocalAssets_AndStaysInside()
    {
        var root = CreateTempDir();
        try
        {
            var levelDir = Path.Combine(root, "MyMap");
            var medieval = Path.Combine(root, "Shared", "Medieval");
            var searchRoot = Path.Combine(root, "GameAssets");
            Touch(Path.Combine(levelDir, "Assets", "local.snx.mesh"));
            Touch(Path.Combine(medieval, "house.snx.mesh"));
            Touch(Path.Combine(searchRoot, "Common", "rock.snx.mesh"));

            var resolver = new LevelAssetResolver(levelDir,
                [new LevelImport("../Shared/Medieval", "medieval"), new LevelImport("Common")], [searchRoot]);

            Assert.Equal(Path.Combine(medieval, "house.snx.mesh"), resolver.Resolve("$medieval/house.snx.mesh"));
            Assert.Equal(Path.Combine(searchRoot, "Common", "rock.snx.mesh"), resolver.Resolve("rock.snx.mesh"));
            Assert.Equal(Path.Combine(levelDir, "Assets", "local.snx.mesh"), resolver.Resolve("Assets/local.snx.mesh"));
            Assert.Equal(Path.Combine(levelDir, "missing.snx.mesh"), resolver.Resolve("missing.snx.mesh"));
            Assert.Throws<InvalidDataException>(() => resolver.Resolve("$medieval/../../MyMap/Assets/local.snx.mesh"));
            Assert.Throws<InvalidDataException>(() => resolver.Resolve("$nope/house.snx.mesh"));
            Assert.Throws<InvalidDataException>(() => resolver.Resolve("$/house.snx.mesh"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CookModel_KeepsSameNamedSourcesApart_AndReusesUnchangedOnes()
    {
        var root = CreateTempDir();
        try
        {
            var redSource = Path.Combine(root, "a", "rock.glb");
            var blueSource = Path.Combine(root, "b", "rock.glb");
            Directory.CreateDirectory(Path.GetDirectoryName(redSource)!);
            Directory.CreateDirectory(Path.GetDirectoryName(blueSource)!);
            TestModels.WriteMinimalGlb(redSource, new Rgba32(220, 60, 40, 255));
            TestModels.WriteMinimalGlb(blueSource, new Rgba32(40, 60, 220, 255));
            var assets = Path.Combine(root, "Level", "Assets");

            var red = SceneCooker.CookModel(redSource, assets);
            var blue = SceneCooker.CookModel(blueSource, assets);
            var redAgain = SceneCooker.CookModel(redSource, assets);

            Assert.NotEqual(red, blue);
            Assert.Equal(red, redAgain);
            Assert.StartsWith("rock_", Path.GetFileName(red));
            Assert.EndsWith(CookedMesh.FileExtension, red);
            var redTexture = CookedMesh.Load(red).Materials[0].BaseColorTexture;
            var blueTexture = CookedMesh.Load(blue).Materials[0].BaseColorTexture;
            Assert.NotEqual(redTexture, blueTexture);
            Assert.True(File.Exists(Path.Combine(assets, redTexture!)));
            Assert.True(File.Exists(Path.Combine(assets, blueTexture!)));

            var manifest = SceneCooker.ReadManifest(assets);
            Assert.Equal(2, manifest.Count);
            Assert.Contains(manifest, m => m.Mesh == Path.GetFileName(red) && m.Source == redSource && m.Textures.Contains(redTexture));
            Assert.Contains(manifest, m => m.Mesh == Path.GetFileName(blue) && m.Source == blueSource);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void AssertLoadFails(Action<Level> setup)
    {
        var dir = CreateTempDir();
        try
        {
            var level = new Level();
            setup(level);
            LevelFile.Save(level, dir);
            Assert.Throws<InvalidDataException>(() => LevelFile.Load(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // A version 1 folder as the v1 editor wrote it: level.json plus a chunks.bin holding one chunk.
    private static void WriteV1Folder(string dir)
    {
        var source = new Level { Bounds = new LevelBounds(new Vector2i(0, 0), new Vector2i(2, 2)), Outside = LevelOutside.Void };
        var (h, s) = LevelChunk.CreateEmptyBuffers();
        Array.Fill(h, 1.5f);
        Assert.True(source.TrySetChunk(new Vector2i(1, 1), new LevelChunk(new Vector2i(1, 1), h, s, 1)));
        LevelFile.Save(source, dir);
        File.Move(Path.Combine(dir, LevelFile.ChunksFileName), Path.Combine(dir, LevelFile.LegacyChunksFileName));
        File.Delete(Path.Combine(dir, LevelFile.ManifestFileName));
        File.WriteAllText(Path.Combine(dir, LevelFile.LegacyManifestFileName), V1Manifest);
    }

    private static void Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1]);
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sundex-level-v2-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
