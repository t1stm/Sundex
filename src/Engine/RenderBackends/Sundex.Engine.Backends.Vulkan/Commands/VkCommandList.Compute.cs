using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Shaders;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Backends.Vulkan;

internal partial class VkCommandList
{
    /// <summary>Lets a pass set bindings that the last pass's shader doesn't have.</summary>
    internal void ForgetComputePipeline() => _computePipeline = null;

    public void SetComputePipeline(ComputePipeline pipeline)
    {
        RequireOutsidePass();
        var shaderRes = VkShaderResource.GetOrCreate(device, pipeline.Shader, logger);
        var vkPipe = device.Pipelines.GetOrCreateCompute(pipeline, shaderRes);
        if (_boundComputePipeline != vkPipe)
        {
            Vk.CmdBindPipeline(MainCommandBuffer, VkPipelineBindPoint.PipelineBindPointCompute, vkPipe);
            _boundComputePipeline = vkPipe;
        }

        if (_computePipeline == pipeline && _computeShaderRes == shaderRes) return;
        _computePipeline = pipeline;
        _computeShaderRes = shaderRes;
        _computeDescriptorsDirty = true;
    }

    public void Dispatch(int groupsX, int groupsY = 1, int groupsZ = 1)
    {
        RequireOutsidePass();
        if (_computeShaderRes is not { } shaderRes)
            throw new InvalidOperationException("Select a compute pipeline before Dispatch.");
        if (groupsX <= 0 || groupsY <= 0 || groupsZ <= 0) return;

        if (_computePipeline is { Sliced: true } pipeline)
        {
            DispatchSlices(pipeline, shaderRes, groupsX, groupsY, groupsZ);
            return;
        }

        PushComputeDescriptorsAndBarriers(shaderRes);
        Vk.CmdDispatch(MainCommandBuffer, (uint)groupsX, (uint)groupsY, (uint)groupsZ);
        MarkStorageWrites(shaderRes, VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit);
    }

    private void DispatchSlices(ComputePipeline pipeline, VkShaderResource shaderRes, int groupsX, int groupsY, int groupsZ)
    {
        const int sliceGroups = 2048;
        var rows = Math.Max(1, sliceGroups / (groupsX * groupsZ));
        for (var row = 0; row < groupsY; row += rows)
        {
            if (row > 0)
            {
                // The next command buffer starts without the pipeline and its constants, and the split made what was written
                // readable.
                device.FlushGraphicsMidFrame();
                foreach (var binding in shaderRes.Reflection.Bindings)
                {
                    if (binding is not { Set: 0, Type: ShaderBindingType.StorageImage } ||
                        !_storageImages.TryGetValue(binding.Binding, out var image)) continue;
                    lock (image.Texture.Backing)
                        if (image.Texture.Backing.Get<VkTextureResource>(device) is { } resource) MakeStorageWritable(image.Texture, resource);
                }
                SetComputePipeline(pipeline);
                PushConstants(_computeConstants.AsSpan(0, _computeConstantsLength));
            }
            PushComputeDescriptorsAndBarriers(shaderRes);
            Vk.CmdDispatchBase(MainCommandBuffer, 0, (uint)row, 0, (uint)groupsX, (uint)Math.Min(rows, groupsY - row), (uint)groupsZ);
            MarkStorageWrites(shaderRes, VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit);
        }
    }

    public void DispatchIndirect(GpuBuffer arguments, int byteOffset)
    {
        RequireOutsidePass();
        if (_computeShaderRes is not { } shaderRes)
            throw new InvalidOperationException("Select a compute pipeline before DispatchIndirect.");

        var argRes = PrepareBuffer(arguments, BufferUsage.Indirect);
        // Include compute storage access alongside indirect read so a buffer bound as both indirect
        // arguments and storage buffer (e.g. atomic counters) stays synchronized before LastWriteAccess resets.
        EnsureBufferReadable(argRes,
            VkPipelineStageFlagBits2.PipelineStage2DrawIndirectBit
            | VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
            VkAccessFlagBits2.Access2IndirectCommandReadBit
            | VkAccessFlagBits2.Access2ShaderStorageReadBit
            | VkAccessFlagBits2.Access2ShaderStorageWriteBit);
        PushComputeDescriptorsAndBarriers(shaderRes);
        Vk.CmdDispatchIndirect(MainCommandBuffer, argRes.ActiveBuffer, (ulong)byteOffset);
        MarkStorageWrites(shaderRes, VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit);
    }

    private void PushComputeDescriptorsAndBarriers(VkShaderResource shaderRes)
    {
        var bindings = shaderRes.Reflection.Bindings;
        for (var i = 0; i < bindings.Count; i++)
        {
            var b = bindings[i];
            if (b is { Set: 0, Type: ShaderBindingType.StorageBuffer } &&
                _storageBuffers.TryGetValue(b.Binding, out var sb))
            {
                EnsureBufferReadable(sb.Resource,
                    VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                    sb.Writable
                        ? VkAccessFlagBits2.Access2ShaderStorageReadBit | VkAccessFlagBits2.Access2ShaderStorageWriteBit
                        : VkAccessFlagBits2.Access2ShaderStorageReadBit);
            }
            else if (b is { Set: 0, Type: ShaderBindingType.AccelerationStructure })
            {
                EmitAsToComputeBarrierIfNeeded();
                FlushPendingBufferBarriersForComputeBda();
            }
        }

        if (_accelerationStructures.Count > 0)
        {
            EmitAsToComputeBarrierIfNeeded();
            FlushPendingBufferBarriersForComputeBda();
        }

        PushDescriptorsIfNeeded(shaderRes, shaderRes.ComputePipelineLayout,
            VkPipelineBindPoint.PipelineBindPointCompute);
    }
}
