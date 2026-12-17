using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Shaders;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Backends.Vulkan;

internal partial class VkCommandList
{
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

        PushComputeDescriptorsAndBarriers(shaderRes);
        Vk.CmdDispatch(MainCommandBuffer, (uint)groupsX, (uint)groupsY, (uint)groupsZ);
        MarkWritableComputeBuffers(VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit);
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
        MarkWritableComputeBuffers(VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit);
    }

    private void PushComputeDescriptorsAndBarriers(VkShaderResource shaderRes)
    {
        foreach (var b in shaderRes.Reflection.Bindings)
        {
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

    private void MarkWritableComputeBuffers(VkPipelineStageFlagBits2 stage)
    {
        foreach (var (_, sb) in _storageBuffers)
        {
            if (sb.Writable)
                MarkBufferWritten(sb.Resource, stage, VkAccessFlagBits2.Access2ShaderStorageWriteBit);
        }
    }
}
