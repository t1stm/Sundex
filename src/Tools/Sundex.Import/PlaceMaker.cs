using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Import;

/// <summary>Turns cities, towns, villages and their districts into bookmarks.</summary>
internal static class PlaceMaker
{
    // Some places are on the map twice, as a point and as an outline.
    private const float SamePlace = 2000f;

    private const float Pitch = -35f;

    /// <summary>The kinds of places that get a bookmark, by OpenStreetMap's <c>place</c> tag.</summary>
    public static bool IsPlace(IReadOnlyDictionary<string, string> tags) => KindOf(tags.GetValueOrDefault("place")).Kind.Length > 0;

    private static (int Rank, string Kind, float Height) KindOf(string? place) => place switch
    {
        "city" => (0, "City", 350f),
        "town" => (1, "Town", 250f),
        "village" => (2, "Village", 160f),
        "suburb" or "quarter" or "neighbourhood" => (3, "District", 120f),
        _ => (4, "", 0f)
    };

    /// <param name="places">Those that are points come before those that are outlines, which give way to them.</param>
    public static void AddTo(Level level, World world, IEnumerable<(IReadOnlyDictionary<string, string> Tags, Vector2 At)> places)
    {
        var found = new List<(int Rank, string Name, LevelBookmark Bookmark)>();
        var byName = new Dictionary<string, List<Vector2>>();
        foreach (var (tags, at) in places)
        {
            var (rank, kind, height) = KindOf(tags.GetValueOrDefault("place"));
            if (kind.Length == 0 || tags.GetValueOrDefault("name")?.Trim() is not { Length: > 0 } name) continue;
            if (!byName.TryGetValue(name, out var same)) byName[name] = same = [];
            if (same.Exists(s => (s - at).LengthSquared < SamePlace * SamePlace)) continue;
            same.Add(at);

            // From the south, where the sun is, with the place in the middle of the view.
            var ground = world.HeightAt(at.X, at.Y);
            var back = height / MathF.Tan(MathHelper.DegreesToRadians(-Pitch));
            var clear = world.HeightAt(at.X, at.Y + back) + 20f;
            found.Add((rank, name, new LevelBookmark
            {
                Name = tags.GetValueOrDefault("name:en")?.Trim() is { Length: > 0 } english && english != name ? $"{name} ({english})" : name,
                Kind = kind, Position = new Vector3(at.X, MathF.Max(ground + height, clear), at.Y + back), Yaw = -90f, Pitch = Pitch
            }));
        }
        found.Sort((a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : string.CompareOrdinal(a.Name, b.Name));
        foreach (var (_, _, bookmark) in found) level.Bookmarks.Add(bookmark);
    }
}
