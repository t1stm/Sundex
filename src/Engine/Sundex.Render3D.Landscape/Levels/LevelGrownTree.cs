using System.Text.Json;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     A tree of the kind that grows in forests, planted by a <see cref="LevelObject" /> with a <see cref="ComponentType" />
///     component. It stands where the object is, turned about Y and scaled like it.
/// </summary>
/// <param name="Age">From 0, a sapling, to 1.</param>
// ponytail: only drawn as far as World.NearTreeDistance, since the distant ones are scattered on the GPU from the ground's
// materials. Trees in the streamed cells of a partitioned level aren't planted.
public readonly record struct LevelGrownTree(Vector3 Position, TreeKind Species, float Yaw, float Scale, float Age, bool IsDead, uint Seed)
{
    public const string ComponentType = "sundex.grown_tree";
    public const float DefaultAge = 0.7f;

    /// <summary>About how high it reaches, in metres.</summary>
    public float Height => TreeSpecies.All[(int)Species].Height * Scale;

    /// <summary>The tree that <paramref name="obj" /> plants, if any.</summary>
    public static bool TryRead(LevelObject obj, out LevelGrownTree tree)
    {
        tree = default;
        for (var i = 0; i < obj.Components.Count; i++)
        {
            if (!string.Equals(obj.Components[i].Type, ComponentType, StringComparison.Ordinal)) continue;
            var (species, age, isDead) = Read(obj.Components[i].Data);
            // Trees with neighbouring IDs still look different.
            var seed = BitConverter.ToUInt32(obj.Id.ToByteArray(), 0) * 2654435761u;
            tree = new LevelGrownTree(obj.Position, species, MathHelper.DegreesToRadians(obj.Rotation.Y), Math.Clamp(obj.Scale.Y, 0.05f, 4f), age, isDead, seed);
            return true;
        }
        return false;
    }

    public static (TreeKind Species, float Age, bool IsDead) Read(JsonElement json)
    {
        var (species, age, isDead) = (TreeKind.Oak, DefaultAge, false);
        if (json.ValueKind != JsonValueKind.Object) return (species, age, isDead);
        if (json.TryGetProperty("species", out var s) && s.ValueKind == JsonValueKind.String && Enum.TryParse<TreeKind>(s.GetString(), true, out var kind) && Enum.IsDefined(kind))
            species = kind;
        if (json.TryGetProperty("age", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetSingle(out var years) && float.IsFinite(years)) age = Math.Clamp(years, 0f, 1f);
        if (json.TryGetProperty("dead", out var d)) isDead = d.ValueKind == JsonValueKind.True;
        return (species, age, isDead);
    }
}
