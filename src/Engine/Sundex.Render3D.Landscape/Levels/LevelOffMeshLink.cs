using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     An authored off-mesh navigation connection (ladder, jump gap, ledge drop) stored in
///     <c>level.snx.json</c> (<c>offMeshLinks[]</c>) and baked into Detour navmesh tiles.
/// </summary>
public sealed record LevelOffMeshLink
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Off-Mesh Link";
    public Vector3 Start { get; init; }
    public Vector3 End { get; init; }
    public float Radius { get; init; } = 0.6f;
    public bool Bidirectional { get; init; } = true;

    /// <summary>Navigation area ID (e.g. Jump = 5, Ladder = 6).</summary>
    public byte Area { get; init; } = 5;

    /// <summary>Bitmask of traversable capability flags.</summary>
    public ushort Flags { get; init; } = 0x0001;
}
