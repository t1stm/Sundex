using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Shaders;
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
        MarkDrawStorageWrites();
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
        MarkDrawStorageWrites();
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
        MarkDrawStorageWrites();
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
        MarkDrawStorageWrites();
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
        MarkDrawStorageWrites();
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
        MarkDrawStorageWrites();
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
        MarkDrawStorageWrites();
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

    private void MarkDrawStorageWrites()
    {
        if (_shaderRes is { } shaderRes)
            MarkStorageWrites(shaderRes, VkPipelineStageFlagBits2.PipelineStage2AllGraphicsBit);
    }

    // Records the storage buffers a draw's or dispatch's shaders may write, so the next pass's BeginPass, or the next
    // read outside a pass, waits for the writes. Bindings outlive a pipeline, so ones it doesn't have are skipped.
    private void MarkStorageWrites(VkShaderResource shaderRes, VkPipelineStageFlagBits2 stage)
    {
        if (_storageBuffers.Count == 0) return;
        var bindings = shaderRes.Reflection.Bindings;
        for (var i = 0; i < bindings.Count; i++)
        {
            var b = bindings[i];
            if (b is { Set: 0, Type: ShaderBindingType.StorageBuffer } &&
                _storageBuffers.TryGetValue(b.Binding, out var sb) && sb.Writable)
                MarkBufferWritten(sb.Resource, stage, VkAccessFlagBits2.Access2ShaderStorageWriteBit);
        }
    }
}
