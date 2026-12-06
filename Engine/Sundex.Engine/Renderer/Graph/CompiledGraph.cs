using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Renderer.Graph;

public readonly record struct GraphResourceDesc(
    GraphResourceKind Kind,
    bool IsImported,
    GPUTexture? ImportedTexture,
    GpuBuffer? ImportedBuffer,
    TransientTexture TextureDesc,
    TransientBuffer BufferDesc,
    GpuAccelerationStructure? ImportedAccelerationStructure = null);

public readonly record struct GraphResourceAccess(
    int ResourceIndex,
    GraphResourceKind Kind,
    GraphAccessKind Access,
    BufferAccess BufferAccess,
    bool IsColorAttachment,
    bool IsDepthAttachment,
    bool IsDepthReadOnly,
    Vector4? ClearColor,
    float? ClearDepth);

public readonly record struct GraphBarrier(
    int PassIndex,
    int ResourceIndex,
    GraphResourceKind Kind,
    GraphAccessKind PrevAccess,
    GraphAccessKind NextAccess,
    PassQueue PrevQueue,
    PassQueue NextQueue);

public readonly record struct GraphAliasAssignment(
    int ResourceIndex,
    int AliasGroup,
    long Offset,
    long Size);

public sealed class CompiledGraph
{
    internal readonly List<int> LivePassIndices = [];
    internal readonly List<GraphBarrier> BarriersList = [];
    internal readonly List<GraphAliasAssignment> AliasesList = [];
    internal long TransientHeapBytes;
    internal int CulledCount;

    public IReadOnlyList<int> ExecutedPasses => LivePassIndices;
    public IReadOnlyList<GraphBarrier> Barriers => BarriersList;
    public IReadOnlyList<GraphAliasAssignment> Aliases => AliasesList;
    public int CulledPassCount => CulledCount;
    public long TotalTransientHeapBytes => TransientHeapBytes;
}
