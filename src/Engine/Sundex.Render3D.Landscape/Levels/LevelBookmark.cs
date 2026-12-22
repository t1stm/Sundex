using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>A named view of a level that the editor can jump to.</summary>
public sealed record LevelBookmark
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Bookmark";

    /// <summary>What it shows, such as a village. Empty when nobody said.</summary>
    public string Kind { get; init; } = "";

    /// <summary>Where the camera is.</summary>
    public Vector3 Position { get; init; }

    public float Yaw { get; init; } = -90f;
    public float Pitch { get; init; }
}
