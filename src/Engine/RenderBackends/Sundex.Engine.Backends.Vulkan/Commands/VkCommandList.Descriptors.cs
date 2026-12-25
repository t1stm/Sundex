using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkCommandList
{
    private void PushDescriptorsIfNeeded(VkShaderResource shaderRes, VkPipelineLayout pipeLayout,
        VkPipelineBindPoint bindPoint)
    {
        if (bindPoint == VkPipelineBindPoint.PipelineBindPointGraphics)
        {
            if (!_descriptorsDirty) return;
            _descriptorsDirty = false;
        }
        else
        {
            if (!_computeDescriptorsDirty) return;
            _computeDescriptorsDirty = false;
        }

        var bindings = shaderRes.Reflection.Bindings;
        var count = 0;
        for (var i = 0; i < bindings.Count; i++)
            if (bindings[i].Set == 0)
                count++;
        if (count == 0 && !shaderRes.UsesBindless) return;

        var writes = stackalloc VkWriteDescriptorSet[count];
        var bufInfos = stackalloc VkDescriptorBufferInfo[count];
        var imgInfos = stackalloc VkDescriptorImageInfo[count];
        var asWrites = stackalloc VkWriteDescriptorSetAccelerationStructureKHR[count];
        var asHandles = stackalloc VkAccelerationStructureKHR[count];
        var writeCount = 0;

        for (var i = 0; i < bindings.Count; i++)
        {
            var b = bindings[i];
            if (b.Set != 0) continue;
            switch (b.Type)
            {
                case ShaderBindingType.UniformBuffer when _uniforms.TryGetValue(b.Binding, out var ubo):
                    bufInfos[writeCount] = new VkDescriptorBufferInfo
                    {
                        buffer = ubo.Buffer,
                        offset = ubo.Offset,
                        range = ubo.Range
                    };
                    writes[writeCount] = new VkWriteDescriptorSet
                    {
                        sType = VkStructureType.StructureTypeWriteDescriptorSet,
                        dstBinding = (uint)b.Binding,
                        descriptorCount = 1,
                        descriptorType = VkDescriptorType.DescriptorTypeUniformBuffer,
                        pBufferInfo = &bufInfos[writeCount]
                    };
                    writeCount++;
                    break;
                case ShaderBindingType.Texture when _textures.TryGetValue(b.Binding, out var tex):
                    imgInfos[writeCount] = new VkDescriptorImageInfo
                    {
                        sampler = tex.Sampler,
                        imageView = tex.View,
                        imageLayout = tex.IsDepth
                            ? VkImageLayout.ImageLayoutDepthReadOnlyOptimal
                            : VkImageLayout.ImageLayoutShaderReadOnlyOptimal
                    };
                    writes[writeCount] = new VkWriteDescriptorSet
                    {
                        sType = VkStructureType.StructureTypeWriteDescriptorSet,
                        dstBinding = (uint)b.Binding,
                        descriptorCount = 1,
                        descriptorType = VkDescriptorType.DescriptorTypeCombinedImageSampler,
                        pImageInfo = &imgInfos[writeCount]
                    };
                    writeCount++;
                    break;
                case ShaderBindingType.StorageBuffer when _storageBuffers.TryGetValue(b.Binding, out var sb):
                    bufInfos[writeCount] = new VkDescriptorBufferInfo
                    {
                        buffer = sb.Resource.ActiveBuffer,
                        offset = sb.Offset,
                        range = sb.Range
                    };
                    writes[writeCount] = new VkWriteDescriptorSet
                    {
                        sType = VkStructureType.StructureTypeWriteDescriptorSet,
                        dstBinding = (uint)b.Binding,
                        descriptorCount = 1,
                        descriptorType = VkDescriptorType.DescriptorTypeStorageBuffer,
                        pBufferInfo = &bufInfos[writeCount]
                    };
                    writeCount++;
                    break;
                case ShaderBindingType.StorageImage when _storageImages.TryGetValue(b.Binding, out var si):
                    imgInfos[writeCount] = new VkDescriptorImageInfo
                    {
                        imageView = si.View,
                        imageLayout = VkImageLayout.ImageLayoutGeneral
                    };
                    writes[writeCount] = new VkWriteDescriptorSet
                    {
                        sType = VkStructureType.StructureTypeWriteDescriptorSet,
                        dstBinding = (uint)b.Binding,
                        descriptorCount = 1,
                        descriptorType = VkDescriptorType.DescriptorTypeStorageImage,
                        pImageInfo = &imgInfos[writeCount]
                    };
                    writeCount++;
                    break;
                case ShaderBindingType.AccelerationStructure when _accelerationStructures.TryGetValue(b.Binding, out var accel):
                    asHandles[writeCount] = accel;
                    asWrites[writeCount] = new VkWriteDescriptorSetAccelerationStructureKHR
                    {
                        sType = VkStructureType.StructureTypeWriteDescriptorSetAccelerationStructureKhr,
                        accelerationStructureCount = 1,
                        pAccelerationStructures = &asHandles[writeCount]
                    };
                    writes[writeCount] = new VkWriteDescriptorSet
                    {
                        sType = VkStructureType.StructureTypeWriteDescriptorSet,
                        pNext = &asWrites[writeCount],
                        dstBinding = (uint)b.Binding,
                        descriptorCount = 1,
                        descriptorType = VkDescriptorType.DescriptorTypeAccelerationStructureKhr
                    };
                    writeCount++;
                    break;
            }
        }

        if (shaderRes.UsesBindless && device.Bindless is { } bindless)
        {
            var bSet = bindless.DescriptorSet;
            Vk.CmdBindDescriptorSets(MainCommandBuffer, bindPoint, pipeLayout, 1, 1, &bSet, 0, null);
        }

        if (writeCount == 0) return;
        if (device.PoolsDescriptors)
        {
            var set = device.CurrentFrame.AllocateDescriptorSet(shaderRes.Set0Layout);
            for (var i = 0; i < writeCount; i++) writes[i].dstSet = set;
            Vk.UpdateDescriptorSets(device.Device, (uint)writeCount, writes, 0, null);
            Vk.CmdBindDescriptorSets(MainCommandBuffer, bindPoint, pipeLayout, 0, 1, &set, 0, null);
        }
        else if (device.IsVulkan14)
            Vk.CmdPushDescriptorSet(MainCommandBuffer, bindPoint, pipeLayout, 0, (uint)writeCount, writes);
        else
            Vk.CmdPushDescriptorSetKHR(MainCommandBuffer, bindPoint, pipeLayout, 0, (uint)writeCount, writes);
    }
}
