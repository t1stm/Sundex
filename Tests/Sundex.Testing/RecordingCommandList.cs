using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Testing;

public sealed class RecordingCommandList : ICommandList
{
    public List<(string Name, object? Data)> Calls { get; } = [];

    public void BeginPass(in PassDescription pass) => Calls.Add((nameof(BeginPass), pass));
    public void EndPass() => Calls.Add((nameof(EndPass), null));
    public Vector2i TargetSize { get; set; }

    public void SetPipeline(Pipeline pipeline) => Calls.Add((nameof(SetPipeline), pipeline));
    public void SetView(in Matrix4 viewProjection) => Calls.Add((nameof(SetView), viewProjection));
    public void PushUniforms(int binding, ReadOnlySpan<byte> data) => Calls.Add((nameof(PushUniforms), (binding, data.ToArray())));
    public void PushConstants(ReadOnlySpan<byte> data) => Calls.Add((nameof(PushConstants), data.ToArray()));
    public void SetUniformBuffer(int binding, GpuBuffer buffer) => Calls.Add((nameof(SetUniformBuffer), (binding, buffer)));
    public void SetTexture(int binding, GPUTexture texture, Sampler sampler) => Calls.Add((nameof(SetTexture), (binding, texture, sampler)));
    public void SetVertexBuffer(int slot, GpuBuffer buffer, int byteOffset = 0) => Calls.Add((nameof(SetVertexBuffer), (slot, buffer, byteOffset)));
    public void SetIndexBuffer(GpuBuffer<int> buffer) => Calls.Add((nameof(SetIndexBuffer), buffer));
    public void SetIndexBuffer(GpuBuffer<ushort> buffer) => Calls.Add((nameof(SetIndexBuffer), buffer));
    public void SetIndexBuffer(GpuBuffer buffer, bool index16 = false) => Calls.Add((nameof(SetIndexBuffer), buffer));
    public void SetScissor(Box2i? physicalPixels) => Calls.Add((nameof(SetScissor), physicalPixels));
    public void SetViewport(Box2 physicalPixels, float minDepth = 0f, float maxDepth = 1f) =>
        Calls.Add((nameof(SetViewport), (physicalPixels, minDepth, maxDepth)));
    public void SetDepthBias(float constant, float slope, float clamp = 0f) =>
        Calls.Add((nameof(SetDepthBias), (constant, slope, clamp)));
    public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0) =>
        Calls.Add((nameof(Draw), (vertexCount, instanceCount, firstVertex, firstInstance)));
    public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int vertexOffset = 0, int firstInstance = 0) =>
        Calls.Add((nameof(DrawIndexed), (indexCount, instanceCount, firstIndex, vertexOffset, firstInstance)));
    public void DrawIndexedIndirect(GpuBuffer arguments, int byteOffset, int drawCount, int stride = 20) =>
        Calls.Add((nameof(DrawIndexedIndirect), (arguments, byteOffset, drawCount, stride)));
    public void DrawIndexedIndirectCount(GpuBuffer arguments, int byteOffset, GpuBuffer count, int countOffset, int maxDrawCount, int stride = 20) =>
        Calls.Add((nameof(DrawIndexedIndirectCount), (arguments, byteOffset, count, countOffset, maxDrawCount, stride)));
    public void DrawMeshTasks(int groupsX, int groupsY = 1, int groupsZ = 1) =>
        Calls.Add((nameof(DrawMeshTasks), (groupsX, groupsY, groupsZ)));
    public void DrawMeshTasksIndirect(GpuBuffer arguments, int byteOffset, int drawCount = 1, int stride = 12) =>
        Calls.Add((nameof(DrawMeshTasksIndirect), (arguments, byteOffset, drawCount, stride)));
    public void DrawMeshTasksIndirectCount(GpuBuffer arguments, int byteOffset, GpuBuffer count, int countOffset, int maxDrawCount, int stride = 12) =>
        Calls.Add((nameof(DrawMeshTasksIndirectCount), (arguments, byteOffset, count, countOffset, maxDrawCount, stride)));

    public void SetComputePipeline(ComputePipeline pipeline) => Calls.Add((nameof(SetComputePipeline), pipeline));
    public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1) => Calls.Add((nameof(Dispatch), (groupsX, groupsY, groupsZ)));
    public void DispatchIndirect(GpuBuffer arguments, int byteOffset) => Calls.Add((nameof(DispatchIndirect), (arguments, byteOffset)));
    public void SetStorageBuffer(int binding, GpuBuffer buffer, bool writable) => Calls.Add((nameof(SetStorageBuffer), (binding, buffer, writable)));
    public void SetStorageTexture(int binding, GPUTexture texture, int mip = 0) => Calls.Add((nameof(SetStorageTexture), (binding, texture, mip)));
    public void BuildBlas(GpuAccelerationStructure blas, ReadOnlySpan<BlasTriangleGeometry> geometries,
        AccelerationStructureFlags flags = AccelerationStructureFlags.PreferFastTrace, bool update = false) =>
        Calls.Add((nameof(BuildBlas), (blas, geometries.ToArray(), flags, update)));
    public void RequestBlasCompaction(GpuAccelerationStructure blas) => Calls.Add((nameof(RequestBlasCompaction), blas));
    public void CompactPendingBlases() => Calls.Add((nameof(CompactPendingBlases), null));
    public void BuildTlas(GpuAccelerationStructure tlas, GpuBuffer instanceBuffer, int instanceCount,
        AccelerationStructureFlags flags = AccelerationStructureFlags.PreferFastTrace, bool update = false) =>
        Calls.Add((nameof(BuildTlas), (tlas, instanceBuffer, instanceCount, flags, update)));
    public void SetAccelerationStructure(int binding, GpuAccelerationStructure tlas) =>
        Calls.Add((nameof(SetAccelerationStructure), (binding, tlas)));
    public void EmitAccelerationStructureBarrier() => Calls.Add((nameof(EmitAccelerationStructureBarrier), null));
    public void CopyBuffer(GpuBuffer source, int sourceOffset, GpuBuffer destination, int destinationOffset, int byteCount) =>
        Calls.Add((nameof(CopyBuffer), (source, sourceOffset, destination, destinationOffset, byteCount)));
    public void CopyToReadback(GpuBuffer source, int sourceOffset, ReadbackBuffer destination, int byteCount) =>
        Calls.Add((nameof(CopyToReadback), (source, sourceOffset, destination, byteCount)));
    public void FillBuffer(GpuBuffer buffer, int byteOffset, int byteCount, uint value) =>
        Calls.Add((nameof(FillBuffer), (buffer, byteOffset, byteCount, value)));

    public void CopyFromTarget(Box2i physicalPixels, GPUTexture destination) =>
        Calls.Add((nameof(CopyFromTarget), (physicalPixels, destination)));
    public void CopyToTarget(GPUTexture source) => Calls.Add((nameof(CopyToTarget), source));
    public void GenerateMipmaps(GPUTexture texture) => Calls.Add((nameof(GenerateMipmaps), texture));
    public void PushLabel(ReadOnlySpan<char> name) => Calls.Add((nameof(PushLabel), name.ToString()));
    public void PopLabel() => Calls.Add((nameof(PopLabel), null));
}
