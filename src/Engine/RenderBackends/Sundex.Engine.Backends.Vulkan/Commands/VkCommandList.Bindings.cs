using System.Runtime.InteropServices;
using OpenTK.Graphics.Vulkan;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;
using Sundex.Reactive;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkCommandList
{
    public void SetPipeline(Pipeline pipeline)
    {
        RequirePass();
        if (_skipPass) return;

        var shaderRes = VkShaderResource.GetOrCreate(device, pipeline.Shader, logger);
        var pulled = VertexPulling.ShouldPull(device, pipeline, shaderRes);
        var vkPipe = device.Pipelines.GetOrCreate(
            pipeline, shaderRes, in _activeAttachments, pulled);

        if (_boundPipeline != vkPipe)
        {
            Vk.CmdBindPipeline(MainCommandBuffer, VkPipelineBindPoint.PipelineBindPointGraphics, vkPipe);
            _boundPipeline = vkPipe;
        }

        if (_pipeline == pipeline && _shaderRes == shaderRes && _pulled == pulled) return;
        _pipeline = pipeline;
        _shaderRes = shaderRes;
        _pulled = pulled;
        if (_vertices.Length < pipeline.VertexBuffers.Length)
            Array.Resize(ref _vertices, pipeline.VertexBuffers.Length);
        Array.Clear(_vertices);
        _indexBuffer = null;
        _descriptorsDirty = true;
    }

    public void SetView(in Matrix4 viewProjection)
    {
        RequirePass();
        if (_skipPass) return;
        if (_hasView && _view == viewProjection) return;
        _view = viewProjection;
        _hasView = true;

        var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<Matrix4>(in _view));
        var slice = device.CurrentFrame.HostRing!.Allocate(bytes.Length, (int)device.MinUniformBufferOffsetAlignment);
        fixed (byte* pSrc = bytes)
            Buffer.MemoryCopy(pSrc, slice.MappedPtr, bytes.Length, bytes.Length);
        _uniforms[0] = (slice.Buffer, slice.Offset, (ulong)bytes.Length);
        _descriptorsDirty = true;
    }

    public void PushUniforms(int binding, ReadOnlySpan<byte> data)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(binding, 1);
        ValidateBinding(binding, ShaderBindingType.UniformBuffer);
        if (InPass && _skipPass) return;

        var slice = device.CurrentFrame.HostRing!.Allocate(Math.Max(1, data.Length),
            (int)device.MinUniformBufferOffsetAlignment);
        if (!data.IsEmpty)
        {
            fixed (byte* pSrc = data)
                Buffer.MemoryCopy(pSrc, slice.MappedPtr, data.Length, data.Length);
        }

        _uniforms[binding] = (slice.Buffer, slice.Offset, (ulong)Math.Max(1, data.Length));
        _descriptorsDirty = true;
        _computeDescriptorsDirty = true;
    }

    // What a sliced dispatch pushes again for each slice.
    private readonly byte[] _computeConstants = new byte[128];
    private int _computeConstantsLength;

    public void PushConstants(ReadOnlySpan<byte> data)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(data.Length, 128);
        if (_skipPass || data.IsEmpty) return;

        if (InPass)
        {
            if (_shaderRes is not { } shaderRes)
                throw new InvalidOperationException("Select a pipeline before pushing constants.");
            var layout = _pulled ? shaderRes.PulledPipelineLayout : shaderRes.PipelineLayout;
            var stage = _pulled
                ? VkShaderStageFlagBits.ShaderStageVertexBit
                : VkShaderStageFlagBits.ShaderStageAllGraphics
                  | (shaderRes.MeshModule != VkShaderModule.Zero
                      ? VkShaderStageFlagBits.ShaderStageTaskBitExt | VkShaderStageFlagBits.ShaderStageMeshBitExt
                      : 0);
            fixed (byte* pData = data)
                Vk.CmdPushConstants(MainCommandBuffer, layout, stage, 0, (uint)data.Length, pData);
        }
        else if (_computeShaderRes is { } compShaderRes)
        {
            if (_computePipeline is { Sliced: true })
            {
                data.CopyTo(_computeConstants);
                _computeConstantsLength = data.Length;
            }
            fixed (byte* pData = data)
                Vk.CmdPushConstants(MainCommandBuffer, compShaderRes.ComputePipelineLayout,
                    VkShaderStageFlagBits.ShaderStageComputeBit, 0, (uint)data.Length, pData);
        }
        else
        {
            throw new InvalidOperationException("Select a graphics or compute pipeline before pushing constants.");
        }
    }

    public void SetUniformBuffer(int binding, GpuBuffer buffer)
    {
        RequirePass();
        ArgumentOutOfRangeException.ThrowIfLessThan(binding, 2);
        ValidateBinding(binding, ShaderBindingType.UniformBuffer);
        if (_skipPass) return;

        var res = PrepareBuffer(buffer, BufferUsage.Uniform);
        _uniforms[binding] = (res.ActiveBuffer, 0UL, (ulong)Math.Min(res.ActiveByteCapacity, 65536));
        _descriptorsDirty = true;
    }

    public void SetTexture(int binding, GPUTexture texture, Sampler sampler)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(binding, 2);
        ValidateBinding(binding, ShaderBindingType.Texture);
        if (InPass && _skipPass) return;

        VkTextureResource texRes;
        lock (texture.Backing)
        {
            texRes = texture.Backing.Get<VkTextureResource>(device)
                     ?? texture.Backing.Set(device, new VkTextureResource(device));
            texRes.Prepare(texture, this);
            if (!InPass) MakeReadable(texRes);
        }

        _textures[binding] = (texRes.View, device.GetSampler(sampler), texRes.IsDepth);
        _descriptorsDirty = true;
        _computeDescriptorsDirty = true;
    }

    /// <summary>Moves a texture to the layout that shaders sample it in, for passes that are recorded into another command buffer.</summary>
    internal void MakeReadable(GPUTexture texture)
    {
        lock (texture.Backing)
        {
            var texRes = texture.Backing.Get<VkTextureResource>(device)
                         ?? texture.Backing.Set(device, new VkTextureResource(device));
            texRes.Prepare(texture, this);
            MakeReadable(texRes);
        }
    }

    private void MakeReadable(VkTextureResource texRes)
    {
        var expectedLayout = texRes.IsDepth
            ? VkImageLayout.ImageLayoutDepthReadOnlyOptimal
            : VkImageLayout.ImageLayoutShaderReadOnlyOptimal;
        if (texRes.CurrentLayout == expectedLayout) return;
        var dstStage = VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit
                       | VkPipelineStageFlagBits2.PipelineStage2VertexShaderBit
                       | VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit;
        if (device.MeshShadersEnabled)
            dstStage |= VkPipelineStageFlagBits2.PipelineStage2TaskShaderBitExt
                        | VkPipelineStageFlagBits2.PipelineStage2MeshShaderBitExt;
        texRes.Transition(MainCommandBuffer, expectedLayout, dstStage, VkAccessFlagBits2.Access2ShaderReadBit);
    }

    public void SetStorageBuffer(int binding, GpuBuffer buffer, bool writable)
    {
        var res = PrepareBuffer(buffer, BufferUsage.Storage);
        // GpuBuffer.Capacity counts elements for typed buffers, so the range comes from the allocation.
        _storageBuffers[binding] = (res, 0UL, (ulong)res.ActiveByteCapacity, writable);
        _descriptorsDirty = true;
        _computeDescriptorsDirty = true;
    }

    public void SetStorageTexture(int binding, GPUTexture texture, int mip = 0)
    {
        if (!texture.Usage.HasFlag(TextureUsage.Storage))
            throw new ArgumentException("Texture needs TextureUsage.Storage.", nameof(texture));
        VkTextureResource texRes;
        lock (texture.Backing)
        {
            texRes = texture.Backing.Get<VkTextureResource>(device)
                     ?? texture.Backing.Set(device, new VkTextureResource(device));
            texRes.Prepare(texture, this);
            MakeStorageWritable(texture, texRes);
        }

        var storageView = mip == 0 && texture.Dimension is TextureDimension.Texture2DArray
                              or TextureDimension.Texture3D
                              or TextureDimension.Cube
                              or TextureDimension.CubeArray
            ? texRes.View
            : texRes.GetAttachmentView(mip, 0);
        _storageImages[binding] = (storageView, texture);
        _descriptorsDirty = true;
        _computeDescriptorsDirty = true;
    }

    private void MakeStorageWritable(GPUTexture texture, VkTextureResource resource)
    {
        resource.Transition(MainCommandBuffer,
            VkImageLayout.ImageLayoutGeneral,
            VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit |
            VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit,
            VkAccessFlagBits2.Access2ShaderStorageReadBit | VkAccessFlagBits2.Access2ShaderStorageWriteBit);
        if (texture.Usage.HasFlag(TextureUsage.Sampled))
            _writtenStorageImages.Add(texture);
    }

    public void SetVertexBuffer(int slot, GpuBuffer buffer, int byteOffset = 0)
    {
        RequirePass();
        if (_pipeline is null) throw new InvalidOperationException("Select a pipeline before binding vertices.");
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, _pipeline.VertexBuffers.Length);
        ArgumentOutOfRangeException.ThrowIfNegative(byteOffset);
        if (_skipPass) return;

        var res = PrepareBuffer(buffer, BufferUsage.Vertex);
        _vertices[slot] = (buffer, res, byteOffset);
    }

    public void SetIndexBuffer(GpuBuffer<int> buffer)
    {
        RequirePass();
        if (_skipPass) return;
        _indexBuffer = PrepareBuffer(buffer, BufferUsage.Index);
        _indexType = VkIndexType.IndexTypeUint32;
    }

    public void SetIndexBuffer(GpuBuffer<ushort> buffer) => SetIndexBuffer(buffer, index16: true);

    public void SetIndexBuffer(GpuBuffer buffer, bool index16 = false)
    {
        RequirePass();
        if (_skipPass) return;
        _indexBuffer = PrepareBuffer(buffer, BufferUsage.Index);
        _indexType = index16 ? VkIndexType.IndexTypeUint16 : VkIndexType.IndexTypeUint32;
    }

    private VkBufferResource PrepareBuffer(GpuBuffer buffer, BufferUsage expectedUsage)
    {
        if (!buffer.Usage.HasFlag(expectedUsage))
            throw new ArgumentException($"Expected a {expectedUsage} buffer.", nameof(buffer));
        lock (buffer.Backing)
        {
            var res = buffer.Backing.Get<VkBufferResource>(device);
            if (res is null)
            {
                res = new VkBufferResource(device, buffer.Placement, buffer.Usage);
                buffer.Backing.Set(device, res);
            }

            res.Prepare(buffer, this);
            return res;
        }
    }

    private void ValidateBinding(int binding, ShaderBindingType expected)
    {
        var shader = InPass ? _pipeline?.Shader : _computePipeline?.Shader;
        if (!SundexDevelopment.Enabled || shader is null) return;
        if (!shader.Reflection.TryGetBinding(binding, out var info))
            throw new ArgumentException($"Shader '{shader.Location}' has no binding at slot {binding}.",
                nameof(binding));
        if (info.Type != expected)
            throw new ArgumentException($"Shader '{shader.Location}' binding {binding} is {info.Type}, not {expected}.",
                nameof(binding));
    }
}
