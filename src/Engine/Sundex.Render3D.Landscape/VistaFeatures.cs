namespace Sundex.Render3D.Landscape;

// Keep in sync with world_terrain.slang.
[Flags]
public enum VistaFeatures : uint
{
    None = 0,
    MeadowColorMatch = 1u << 0,
    MeadowDetail = 1u << 1,
    L2Feathering = 1u << 2,
    GeologicalMaterials = 1u << 3,
    ForestEdges = 1u << 4,
    ValleyHaze = 1u << 5,
    Placement = GeologicalMaterials | ForestEdges,
    All = MeadowColorMatch | MeadowDetail | L2Feathering | Placement | ValleyHaze
}

internal sealed class PlacementRequest(VistaFeatures features, long generation)
{
    private readonly CancellationTokenSource _cancellation = new();
    public VistaFeatures Features { get; } = features;
    public long Generation { get; } = generation;
    public CancellationToken Token => _cancellation.Token;
    public void Cancel() => _cancellation.Cancel();
}
