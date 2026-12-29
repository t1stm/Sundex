using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Renderer.Graph;

public readonly struct PassResources
{
    private readonly RenderGraph _graph;
    internal PassResources(RenderGraph graph) => _graph = graph;

    public GPUTexture GetTexture(TextureHandle handle) => _graph.ResolveTexture(handle.Index);
    public GpuBuffer GetBuffer(BufferHandle handle) => _graph.ResolveBuffer(handle.Index);
    public GpuAccelerationStructure GetAccelerationStructure(AccelerationStructureHandle handle) =>
        _graph.ResolveAccelerationStructure(handle.Index);
}

public readonly ref struct PassBuilder
{
    private readonly RenderGraph _graph;
    private readonly RenderGraph.PassRecord _pass;

    internal PassBuilder(RenderGraph graph, RenderGraph.PassRecord pass)
    {
        _graph = graph;
        _pass = pass;
    }

    public void Color(TextureHandle texture, Vector4? clear = null) =>
        _graph.AddAccess(_pass, texture.Index, GraphResourceKind.Texture, GraphAccessKind.Write,
            default, isColor: true, isDepth: false, isDepthRo: false, clear, null);

    public void Depth(TextureHandle texture, float? clear = null, bool readOnly = false) =>
        _graph.AddAccess(_pass, texture.Index, GraphResourceKind.Texture,
            readOnly ? GraphAccessKind.Read : GraphAccessKind.ReadWrite,
            default, isColor: false, isDepth: true, isDepthRo: readOnly, null, clear);

    public void Read(TextureHandle texture) =>
        _graph.AddAccess(_pass, texture.Index, GraphResourceKind.Texture, GraphAccessKind.Read,
            default, false, false, false, null, null);

    public void Write(TextureHandle texture) =>
        _graph.AddAccess(_pass, texture.Index, GraphResourceKind.Texture, GraphAccessKind.Write,
            default, false, false, false, null, null);

    public void Read(BufferHandle buffer, BufferAccess access = BufferAccess.Storage) =>
        _graph.AddAccess(_pass, buffer.Index, GraphResourceKind.Buffer, GraphAccessKind.Read,
            access, false, false, false, null, null);

    public void Write(BufferHandle buffer, BufferAccess access = BufferAccess.StorageWrite) =>
        _graph.AddAccess(_pass, buffer.Index, GraphResourceKind.Buffer, GraphAccessKind.Write,
            access, false, false, false, null, null);

    public void Read(AccelerationStructureHandle tlas) =>
        _graph.AddAccess(_pass, tlas.Index, GraphResourceKind.AccelerationStructure, GraphAccessKind.Read,
            default, false, false, false, null, null);

    public void Write(AccelerationStructureHandle tlas) =>
        _graph.AddAccess(_pass, tlas.Index, GraphResourceKind.AccelerationStructure, GraphAccessKind.Write,
            default, false, false, false, null, null);

    public void Parallel() => _pass.IsParallel = true;

    /// <summary>
    ///     Lets a graphics pass run while <see cref="PassQueue.AsyncCompute" /> passes before it still do, unless the accesses
    ///     that both declared conflict. Without it the pass waits for them. Only for passes that declare everything they share
    ///     with compute passes, also what shaders reach by address or bindless index.
    /// </summary>
    public void OverlapsCompute() => _pass.OverlapsCompute = true;
    public void SideEffects() => _pass.HasSideEffects = true;
}
