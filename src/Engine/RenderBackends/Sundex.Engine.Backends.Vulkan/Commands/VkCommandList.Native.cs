using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

internal partial class VkCommandList
{
    public void RecordNative(ReadOnlySpan<NativeTextureAccess> textures, Action<nint> record)
    {
        RequireOutsidePass();
        foreach (var (texture, write) in textures)
            lock (texture.Backing)
            {
                var res = texture.Backing.Get<VkTextureResource>(device)
                          ?? texture.Backing.Set(device, new VkTextureResource(device));
                res.Prepare(texture, this);
                res.Transition(MainCommandBuffer,
                    write ? VkImageLayout.ImageLayoutGeneral : VkImageLayout.ImageLayoutShaderReadOnlyOptimal,
                    VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit,
                    write
                        ? VkAccessFlagBits2.Access2ShaderStorageReadBit | VkAccessFlagBits2.Access2ShaderStorageWriteBit
                        : VkAccessFlagBits2.Access2ShaderSampledReadBit);
                if (write && texture.Usage.HasFlag(TextureUsage.Sampled))
                    _writtenStorageImages.Add(texture);
            }

        record(MainCommandBuffer.Handle);

        // The library bound its own pipelines and descriptor sets.
        _boundPipeline = VkPipeline.Zero;
        _boundComputePipeline = VkPipeline.Zero;
        _descriptorsDirty = true;
        _computeDescriptorsDirty = true;
    }
}
