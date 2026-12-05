using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Reactive;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkCommandList
{
    public void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(vertexCount);
        ArgumentOutOfRangeException.ThrowIfNegative(instanceCount);
        ArgumentOutOfRangeException.ThrowIfNegative(firstVertex);
        ArgumentOutOfRangeException.ThrowIfNegative(firstInstance);
        RequirePass();
        if (_skipPass || vertexCount == 0 || instanceCount == 0) return;
        if (_pipeline is not { } pipeline || _shaderRes is not { } shaderRes)
            throw new InvalidOperationException("Select a pipeline before drawing.");

        var pipeLayout = _pulled ? shaderRes.PulledPipelineLayout : shaderRes.PipelineLayout;
        PushDescriptorsIfNeeded(shaderRes, pipeLayout, VkPipelineBindPoint.PipelineBindPointGraphics);
        if (pipeline.VertexBuffers.Length > 0)
        {
            if (_pulled)
                PushPulledStreams(pipeline, pipeLayout, instanceCount);
            else
                BindVertexBuffers(pipeline);
        }

        Vk.CmdDraw(MainCommandBuffer, (uint)vertexCount, (uint)instanceCount, (uint)firstVertex, (uint)firstInstance);
    }

    public void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int vertexOffset = 0,
        int firstInstance = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(indexCount);
        ArgumentOutOfRangeException.ThrowIfNegative(instanceCount);
        ArgumentOutOfRangeException.ThrowIfNegative(firstIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(firstInstance);
        RequirePass();
        if (_skipPass || indexCount == 0 || instanceCount == 0) return;
        if (_pipeline is not { } pipeline || _shaderRes is not { } shaderRes || _indexBuffer is not { } indexBuf)
            throw new InvalidOperationException("Select a pipeline and index buffer before drawing.");

        var pipeLayout = _pulled ? shaderRes.PulledPipelineLayout : shaderRes.PipelineLayout;
        PushDescriptorsIfNeeded(shaderRes, pipeLayout, VkPipelineBindPoint.PipelineBindPointGraphics);
        if (_pulled)
            PushPulledStreams(pipeline, pipeLayout, instanceCount);
        else
            BindVertexBuffers(pipeline);

        Vk.CmdBindIndexBuffer(MainCommandBuffer, indexBuf.ActiveBuffer, 0, _indexType);
        Vk.CmdDrawIndexed(MainCommandBuffer, (uint)indexCount, (uint)instanceCount, (uint)firstIndex, vertexOffset,
            (uint)firstInstance);
    }

    public void DrawIndexedIndirect(GpuBuffer arguments, int byteOffset, int drawCount, int stride = 20)
    {
        RequirePass();
        if (_skipPass || drawCount <= 0) return;
        if (_pipeline is not { } pipeline || _shaderRes is not { } shaderRes || _indexBuffer is not { } indexBuf)
            throw new InvalidOperationException("Select a pipeline and index buffer before drawing.");

        var argRes = PrepareBuffer(arguments, BufferUsage.Indirect);
        var pipeLayout = _pulled ? shaderRes.PulledPipelineLayout : shaderRes.PipelineLayout;
        PushDescriptorsIfNeeded(shaderRes, pipeLayout, VkPipelineBindPoint.PipelineBindPointGraphics);
        if (_pulled) PushPulledStreams(pipeline, pipeLayout, 1);
        else BindVertexBuffers(pipeline);

        Vk.CmdBindIndexBuffer(MainCommandBuffer, indexBuf.ActiveBuffer, 0, _indexType);
        Vk.CmdDrawIndexedIndirect(MainCommandBuffer, argRes.ActiveBuffer, (ulong)byteOffset, (uint)drawCount,
            (uint)stride);
    }

    public void DrawIndexedIndirectCount(GpuBuffer arguments, int byteOffset, GpuBuffer count, int countOffset,
        int maxDrawCount, int stride = 20)
    {
        RequirePass();
        if (_skipPass || maxDrawCount <= 0) return;
        if (_pipeline is not { } pipeline || _shaderRes is not { } shaderRes || _indexBuffer is not { } indexBuf)
            throw new InvalidOperationException("Select a pipeline and index buffer before drawing.");

        var argRes = PrepareBuffer(arguments, BufferUsage.Indirect);
        var cntRes = PrepareBuffer(count, BufferUsage.Indirect);
        var pipeLayout = _pulled ? shaderRes.PulledPipelineLayout : shaderRes.PipelineLayout;
        PushDescriptorsIfNeeded(shaderRes, pipeLayout, VkPipelineBindPoint.PipelineBindPointGraphics);
        if (_pulled) PushPulledStreams(pipeline, pipeLayout, 1);
        else BindVertexBuffers(pipeline);

        Vk.CmdBindIndexBuffer(MainCommandBuffer, indexBuf.ActiveBuffer, 0, _indexType);
        Vk.CmdDrawIndexedIndirectCount(MainCommandBuffer, argRes.ActiveBuffer, (ulong)byteOffset,
            cntRes.ActiveBuffer, (ulong)countOffset, (uint)maxDrawCount, (uint)stride);
    }

    public void DrawMeshTasks(int groupsX, int groupsY = 1, int groupsZ = 1)
    {
        if (!device.Capabilities.SupportsMeshShaders)
            throw new NotSupportedException("Mesh shaders are not enabled on this device.");
        RequirePass();
        if (_skipPass || groupsX <= 0 || groupsY <= 0 || groupsZ <= 0) return;
        if (_shaderRes is not { } shaderRes)
            throw new InvalidOperationException("Select a pipeline before drawing.");

        PushDescriptorsIfNeeded(shaderRes, shaderRes.PipelineLayout, VkPipelineBindPoint.PipelineBindPointGraphics);
        Vk.CmdDrawMeshTasksEXT(MainCommandBuffer, (uint)groupsX, (uint)groupsY, (uint)groupsZ);
    }

    public void DrawMeshTasksIndirect(GpuBuffer arguments, int byteOffset, int drawCount = 1, int stride = 12)
    {
        if (!device.Capabilities.SupportsMeshShaders)
            throw new NotSupportedException("Mesh shaders are not enabled on this device.");
        RequirePass();
        if (_skipPass || drawCount <= 0) return;
        if (_shaderRes is not { } shaderRes)
            throw new InvalidOperationException("Select a pipeline before drawing.");

        var argRes = PrepareBuffer(arguments, BufferUsage.Indirect);
        EnsureBufferReadable(argRes, VkPipelineStageFlagBits2.PipelineStage2DrawIndirectBit,
            VkAccessFlagBits2.Access2IndirectCommandReadBit);
        PushDescriptorsIfNeeded(shaderRes, shaderRes.PipelineLayout, VkPipelineBindPoint.PipelineBindPointGraphics);

        Vk.CmdDrawMeshTasksIndirectEXT(MainCommandBuffer, argRes.ActiveBuffer, (ulong)byteOffset,
            (uint)drawCount, (uint)stride);
    }

    public void DrawMeshTasksIndirectCount(GpuBuffer arguments, int byteOffset, GpuBuffer count, int countOffset,
        int maxDrawCount, int stride = 12)
    {
        if (!device.Capabilities.SupportsMeshShaders)
            throw new NotSupportedException("Mesh shaders are not enabled on this device.");
        RequirePass();
        if (_skipPass || maxDrawCount <= 0) return;
        if (_shaderRes is not { } shaderRes)
            throw new InvalidOperationException("Select a pipeline before drawing.");

        var argRes = PrepareBuffer(arguments, BufferUsage.Indirect);
        var cntRes = PrepareBuffer(count, BufferUsage.Indirect);
        EnsureBufferReadable(argRes, VkPipelineStageFlagBits2.PipelineStage2DrawIndirectBit,
            VkAccessFlagBits2.Access2IndirectCommandReadBit);
        EnsureBufferReadable(cntRes, VkPipelineStageFlagBits2.PipelineStage2DrawIndirectBit,
            VkAccessFlagBits2.Access2IndirectCommandReadBit);
        PushDescriptorsIfNeeded(shaderRes, shaderRes.PipelineLayout, VkPipelineBindPoint.PipelineBindPointGraphics);

        Vk.CmdDrawMeshTasksIndirectCountEXT(MainCommandBuffer, argRes.ActiveBuffer, (ulong)byteOffset,
            cntRes.ActiveBuffer, (ulong)countOffset, (uint)maxDrawCount, (uint)stride);
    }

    private void PushPulledStreams(Pipeline pipeline, VkPipelineLayout pipeLayout, int instanceCount)
    {
        var streams = stackalloc SxPullStream[8];
        for (var slot = 0; slot < pipeline.VertexBuffers.Length; slot++)
        {
            var (gpuBuf, res, byteOffset) = _vertices[slot];
            if (gpuBuf is null || res is null)
                throw new InvalidOperationException("Bind all pipeline vertex buffers before drawing.");

            var layout = pipeline.VertexBuffers[slot];
            if (SundexDevelopment.Enabled && layout.StepRate == VertexStepRate.Instance)
            {
                var needed = (instanceCount + layout.Divisor - 1) / layout.Divisor;
                if (needed > gpuBuf.ElementCapacity)
                {
                    throw new InvalidOperationException(
                        $"Instance draw requires {needed} elements in stream {slot} (divisor {layout.Divisor}), but capacity is {gpuBuf.ElementCapacity}.");
                }
            }

            streams[slot] = new SxPullStream
            {
                Address = res.ActiveDeviceAddress + (ulong)byteOffset,
                Capacity = (uint)layout.EffectiveCapacity(gpuBuf.ElementCapacity),
                Pad = 0
            };
        }

        Vk.CmdPushConstants(MainCommandBuffer, pipeLayout, VkShaderStageFlagBits.ShaderStageVertexBit, 0, 128, streams);
    }

    private void BindVertexBuffers(Pipeline pipeline)
    {
        var bindingCount = 0;
        foreach (var layout in pipeline.VertexBuffers)
            bindingCount += layout.Arrangement == VertexArrangement.AoS ? 1 : layout.GetElements().Count;

        if (bindingCount == 0) return;

        var vkBuffers = stackalloc VkBuffer[bindingCount];
        var vkOffsets = stackalloc ulong[bindingCount];
        var outIdx = 0;

        for (var slot = 0; slot < pipeline.VertexBuffers.Length; slot++)
        {
            var (gpuBuf, res, byteOffset) = _vertices[slot];
            if (gpuBuf is null || res is null)
                throw new InvalidOperationException("Bind all pipeline vertex buffers before drawing.");

            var layout = pipeline.VertexBuffers[slot];
            switch (layout.Arrangement)
            {
                case VertexArrangement.AoS:
                    vkBuffers[outIdx] = res.ActiveBuffer;
                    vkOffsets[outIdx] = (ulong)byteOffset;
                    outIdx++;
                    break;
                case VertexArrangement.SoA:
                {
                    var cap = layout.EffectiveCapacity(gpuBuf.ElementCapacity);
                    var elemCount = layout.GetElements().Count;
                    for (var attr = 0; attr < elemCount; attr++)
                    {
                        vkBuffers[outIdx] = res.ActiveBuffer;
                        vkOffsets[outIdx] = (ulong)(byteOffset + cap * layout.AttributePrefix(attr));
                        outIdx++;
                    }

                    break;
                }
            }
        }

        Vk.CmdBindVertexBuffers(MainCommandBuffer, 0, (uint)bindingCount, vkBuffers, vkOffsets);
    }
}
