using System.Collections;
using System.Reflection;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class LevelCopyTests
{
    // The ground, where the level is stored, and the first spawn under another name.
    private static readonly string[] NotCopied =
    [
        nameof(Level.Bounds), nameof(Level.Outside), nameof(Level.Generator), nameof(Level.Seed), nameof(Level.Ground),
        nameof(Level.Plots),
        nameof(Level.FolderPath), nameof(Level.ArchivePath), nameof(Level.Spawn)
    ];

    /// <summary>
    ///     Goes over every property a level has, so one added later fails here until it's filled in below and copied:
    ///     baking once dropped a level's water, sounds, decals, probes and nav links.
    /// </summary>
    [Fact]
    public void CopyContentTo_CopiesEverythingButTheGround()
    {
        var spline = new LevelSpline { Kind = SplineKind.River, Points = [new(new Vector3(0, 0, 0)), new(new Vector3(20, 0, 0))] };
        var source = new Level
        {
            Name = "Source", Author = "Someone", Description = "A level",
            HeightRange = new LevelHeightRange(-20f, 90f), TreeLine = 1900f, SnowLine = 2300f,
            WorldPartition = new WorldPartitionConfig { CellSize = 64f },
            Environment = new LevelEnvironment(Seasons.Autumn, 3f)
        };
        source.Tags.Add("tag");
        source.Imports.Add(new LevelImport("../lib", "lib"));
        source.Spawns.Add(new LevelSpawn(new Vector2(5f, 6f)) { Id = "second" });
        source.TreeBark[1] = SurfaceMaterialTable.BuiltInOakBark;
        source.Materials.Set(source.Materials.AddVariant(source.Materials[SurfaceMaterialTable.BuiltInStone]!, "Cobble"));
        source.Objects.Add(new LevelObject());
        source.Lights.Add(new LevelLight());
        source.Volumes.Add(new LevelVolume());
        source.AudioEmitters.Add(new LevelAudioEmitter());
        source.WaterBodies.Add(new LevelWaterBody { Kind = WaterBodyKind.River, SplineId = spline.Id });
        source.Splines.Add(spline);
        source.Decals.Add(new LevelDecal());
        source.Probes.Add(new LevelProbe());
        source.OffMeshLinks.Add(new LevelOffMeshLink());
        source.Bookmarks.Add(new LevelBookmark());
        source.Junctions.Add(new LevelJunction());
        source.PrefabInstances.Add(new LevelPrefabInstance());
        source.VegetationExclusions.Add(VegetationExclusion.FromWorldAabb(new Vector2(30f), new Vector2(40f)));

        var copy = new Level();
        source.CopyContentTo(copy);

        var fresh = new Level();
        foreach (var property in typeof(Level).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (NotCopied.Contains(property.Name)) continue;
            if (property.PropertyType != typeof(string) && typeof(IList).IsAssignableFrom(property.PropertyType))
            {
                var want = ((IList)property.GetValue(source)!).Cast<object>().ToList();
                Assert.False(want.SequenceEqual(((IList)property.GetValue(fresh)!).Cast<object>()), $"Fill in {property.Name} above.");
                Assert.True(want.SequenceEqual(((IList)property.GetValue(copy)!).Cast<object>()), $"{property.Name} isn't copied.");
            }
            else if (property.CanWrite)
            {
                Assert.False(Equals(property.GetValue(source), property.GetValue(fresh)), $"Fill in {property.Name} above.");
                Assert.True(Equals(property.GetValue(source), property.GetValue(copy)), $"{property.Name} isn't copied.");
            }
        }
        Assert.Equal(source.Materials.CustomMaterials, copy.Materials.CustomMaterials);

        // What's worked out from the lists is ready too.
        Assert.True(copy.IsVegetationExcluded(35f, 35f));
        Assert.True(new World(new Level { Generator = LevelGenerator.Flat }.With(source)).QueryWater(10f, 0f).InWater);
    }
}

file static class LevelCopy
{
    public static Level With(this Level level, Level content)
    {
        content.CopyContentTo(level);
        return level;
    }
}
