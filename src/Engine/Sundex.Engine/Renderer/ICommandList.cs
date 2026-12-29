using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.RayTracing;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Renderer;

public interface ICommandList
{
    /// <summary>
    ///     Begins drawing into a target. A pass begun inside another suspends it, and its <see cref="EndPass" />
    ///     resumes the outer pass with its target, contents and scissor. Set the pipeline, buffers and textures
    ///     again after either.
    /// </summary>
    void BeginPass(in PassDescription pass);
    void EndPass();

    /// <summary>The size of the active pass target in physical pixels.</summary>
    Vector2i TargetSize { get; }

    void SetPipeline(Pipeline pipeline);
    void SetView(in Matrix4 viewProjection);

    /// <summary>Copies the uniform bytes now so subsequent writes cannot change this draw's data.</summary>
    void PushUniforms(int binding, ReadOnlySpan<byte> data);
    void PushConstants(ReadOnlySpan<byte> data);
    void SetUniformBuffer(int binding, GpuBuffer buffer);
    void SetTexture(int binding, GPUTexture texture, Sampler sampler);
    void SetVertexBuffer(int slot, GpuBuffer buffer, int byteOffset = 0);
    void SetIndexBuffer(GpuBuffer<int> buffer);
    void SetIndexBuffer(GpuBuffer<ushort> buffer);
    void SetIndexBuffer(GpuBuffer buffer, bool index16 = false);

    /// <summary>Sets a scissor in top-left physical pixels. Null uses the whole target.</summary>
    void SetScissor(Box2i? physicalPixels);
    void SetViewport(Box2 physicalPixels, float minDepth = 0f, float maxDepth = 1f);
    void SetDepthBias(float constant, float slope, float clamp = 0f);

    void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0);
    void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int vertexOffset = 0, int firstInstance = 0);
    void DrawIndexedIndirect(GpuBuffer arguments, int byteOffset, int drawCount, int stride = 20);
    void DrawIndexedIndirectCount(GpuBuffer arguments, int byteOffset, GpuBuffer count, int countOffset, int maxDrawCount, int stride = 20);
    void DrawMeshTasks(int groupsX, int groupsY = 1, int groupsZ = 1);
    void DrawMeshTasksIndirect(GpuBuffer arguments, int byteOffset, int drawCount = 1, int stride = 12);
    void DrawMeshTasksIndirectCount(GpuBuffer arguments, int byteOffset, GpuBuffer count, int countOffset, int maxDrawCount, int stride = 12);

    // Compute, between passes only.
    void SetComputePipeline(ComputePipeline pipeline);
    void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1);
    void DispatchIndirect(GpuBuffer arguments, int byteOffset);
    void SetStorageBuffer(int binding, GpuBuffer buffer, bool writable);
    void SetStorageTexture(int binding, GPUTexture texture, int mip = 0);

    // Ray tracing acceleration structures (Vulkan RT tier; builds/compaction/barriers between passes only).
    void BuildBlas(GpuAccelerationStructure blas, ReadOnlySpan<BlasTriangleGeometry> geometries,
        AccelerationStructureFlags flags = AccelerationStructureFlags.PreferFastTrace, bool update = false);
    void RequestBlasCompaction(GpuAccelerationStructure blas);
    void CompactPendingBlases();
    void BuildTlas(GpuAccelerationStructure tlas, GpuBuffer instanceBuffer, int instanceCount,
        AccelerationStructureFlags flags = AccelerationStructureFlags.PreferFastTrace, bool update = false);
    void SetAccelerationStructure(int binding, GpuAccelerationStructure tlas);
    void EmitAccelerationStructureBarrier();

    // Copies, between passes only.
    void CopyBuffer(GpuBuffer source, int sourceOffset, GpuBuffer destination, int destinationOffset, int byteCount);
    void CopyToReadback(GpuBuffer source, int sourceOffset, ReadbackBuffer destination, int byteCount);
    void FillBuffer(GpuBuffer buffer, int byteOffset, int byteCount, uint value);

    /// <summary>Fills a color texture, as clearing an attachment does but also on the compute queue.</summary>
    void ClearTexture(GPUTexture texture, Vector4 color) =>
        throw new NotSupportedException("This backend can only clear attachments.");

    /// <summary>
    ///     Copies a region of the active target into the destination's level 0 at texel 0, 0, keeping the
    ///     target's contents and the pass state. The region uses top-left physical pixels, lies inside the
    ///     target and fits in the destination. Texel row 0 receives the top row of the region.
    /// </summary>
    void CopyFromTarget(Box2i physicalPixels, GPUTexture destination);

    /// <summary>Copies a render target to the origin of the active target, ignoring the scissor. Parts outside the target are skipped.</summary>
    void CopyToTarget(GPUTexture source);
    void GenerateMipmaps(GPUTexture texture);

    /// <summary>
    ///     Hands the native command buffer (a <c>VkCommandBuffer</c> on Vulkan) to a library that records into it,
    ///     outside a pass. The textures first move to the layout their access needs: sampled by compute for reads,
    ///     storage for writes, and the library must leave them there. Pipelines and descriptors rebind on next use.
    /// </summary>
    void RecordNative(ReadOnlySpan<NativeTextureAccess> textures, Action<nint> record) =>
        throw new NotSupportedException("This backend can't hand out its command buffer.");

    void PushLabel(ReadOnlySpan<char> name);
    void PopLabel();
}

public readonly record struct ColorAttachment(
    GPUTexture Texture,
    // In an integer format, each component as a whole number: above 2^24 only the ones that a float holds are exact.
    Vector4? Clear = null,
    // The average of the samples, which integer formats don't have.
    GPUTexture? Resolve = null,
    int Mip = 0,
    int Layer = 0);

public readonly record struct DepthAttachment(
    GPUTexture Texture,
    float? Clear = null,
    bool Store = true,
    int Layer = 0,
    // A single-sampled texture that a multisampled depth resolves into when the pass ends. It keeps each
    // pixel's smallest depth: the farthest sample under reversed Z, as occlusion culling needs.
    GPUTexture? Resolve = null);

[InlineArray(8)]
public struct ColorAttachments
{
    private ColorAttachment _first;
}

public readonly record struct PassDescription(GPUTexture? Target = null, Vector4? ClearColor = null)
{
    public ColorAttachments Colors { get; init; }
    public int ColorCount { get; init; }
    public DepthAttachment? Depth { get; init; }

    /// <summary>
    ///     How coarsely the pass shades its <see cref="PipelineDescription.CoarseShading" /> pipelines: an R8Uint texture
    ///     with a texel per <see cref="DeviceCapabilities.ShadingRateTexelSize" /> pixels, each
    ///     <c>log2(width) &lt;&lt; 2 | log2(height)</c> of the pixels that share a shaded color. Needs <see cref="Colors" />
    ///     or <see cref="Depth" />.
    /// </summary>
    public GPUTexture? ShadingRate { get; init; }
}

public readonly record struct RenderContext(ICommandList Commands, Camera Camera);

public enum Sampler
{
    LinearClamp,
    LinearMipmapClamp,
    NearestClamp,
    LinearMipmapRepeat,
    AnisotropicRepeat,
    ShadowCompare,
    MinReduction
}

public static class CommandListExtensions
{
    extension(ICommandList commands)
    {
        public void PushUniforms<T>(int binding, in T data)
            where T : unmanaged => commands.PushUniforms(binding, MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in data)));

        public void PushConstants<T>(in T data)
            where T : unmanaged => commands.PushConstants(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in data)));

        public RenderContext WithCamera(Camera camera)
        {
            commands.SetView(camera.GetVPMatrix());
            return new RenderContext(commands, camera);
        }
    }
}
