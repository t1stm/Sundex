using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkShaderResource
{
    private static VkShaderResource Create(VkGraphicsDevice vk, Shader shader)
    {
        var bundle = shader.Bundle;
        var vertEntry = bundle.FindEntryPoint(ShaderStage.Vertex);
        var fragEntry = bundle.FindEntryPoint(ShaderStage.Fragment);
        var compEntry = bundle.FindEntryPoint(ShaderStage.Compute);
        // A shader with both a mesh and a vertex stage has the latter for devices without mesh shaders.
        var isMesh = vk.Capabilities.SupportsMeshShaders || vertEntry is null;
        var taskEntry = isMesh ? bundle.FindEntryPoint(ShaderStage.Task) : null;
        var meshEntry = isMesh ? bundle.FindEntryPoint(ShaderStage.Mesh) : null;
        if (meshEntry is not null) vertEntry = null;

        var hasGraphics = vertEntry is not null || meshEntry is not null;
        var hasCompute = compEntry is not null;
        if (!hasGraphics && !hasCompute)
            throw new InvalidOperationException($"Shader '{shader.Location}' has neither graphics nor compute entry points.");

        var vertMod = VkShaderModule.Zero;
        var pulledVertMod = VkShaderModule.Zero;
        var fragMod = VkShaderModule.Zero;
        var compMod = VkShaderModule.Zero;
        var taskMod = VkShaderModule.Zero;
        var meshMod = VkShaderModule.Zero;
        var set0Layout = VkDescriptorSetLayout.Zero;
        var pipelineLayout = VkPipelineLayout.Zero;
        var pulledPipelineLayout = VkPipelineLayout.Zero;
        var computePipelineLayout = VkPipelineLayout.Zero;

        try
        {
            if (hasGraphics)
            {
                if (vertEntry is not null)
                {
                    if (vertEntry.Spirv.Length == 0)
                        throw new InvalidOperationException($"Shader '{shader.Location}' is missing vertex SPIR-V bytecode.");
                    vertMod = CreateModule(vk.Device, vertEntry.Spirv);
                    if (vertEntry.PulledSpirv.Length > 0)
                        pulledVertMod = CreateModule(vk.Device, vertEntry.PulledSpirv);
                }
                if (taskEntry is not null && taskEntry.Spirv.Length > 0)
                    taskMod = CreateModule(vk.Device, taskEntry.Spirv);
                if (meshEntry is not null)
                {
                    if (meshEntry.Spirv.Length == 0)
                        throw new InvalidOperationException($"Shader '{shader.Location}' is missing mesh SPIR-V bytecode.");
                    meshMod = CreateModule(vk.Device, meshEntry.Spirv);
                }
                if (fragEntry is not null)
                {
                    if (fragEntry.Spirv.Length == 0)
                        throw new InvalidOperationException($"Shader '{shader.Location}' is missing fragment SPIR-V bytecode.");
                    fragMod = CreateModule(vk.Device, fragEntry.Spirv);
                }
            }
            if (hasCompute)
            {
                if (compEntry!.Spirv.Length == 0)
                    throw new InvalidOperationException($"Shader '{shader.Location}' is missing compute SPIR-V bytecode.");
                compMod = CreateModule(vk.Device, compEntry.Spirv);
            }

            var set0Bindings = bundle.Reflection.Bindings
                .Where(b => b.Set == 0)
                .Select(b => new VkDescriptorSetLayoutBinding
                {
                    binding = (uint)b.Binding,
                    descriptorType = b.Type switch
                    {
                        ShaderBindingType.UniformBuffer => VkDescriptorType.DescriptorTypeUniformBuffer,
                        ShaderBindingType.Texture => VkDescriptorType.DescriptorTypeCombinedImageSampler,
                        ShaderBindingType.StorageBuffer => VkDescriptorType.DescriptorTypeStorageBuffer,
                        ShaderBindingType.StorageImage => VkDescriptorType.DescriptorTypeStorageImage,
                        ShaderBindingType.Sampler => VkDescriptorType.DescriptorTypeSampler,
                        ShaderBindingType.AccelerationStructure => VkDescriptorType.DescriptorTypeAccelerationStructureKhr,
                        _ => throw new ArgumentOutOfRangeException(nameof(shader), b.Type, "Unsupported shader binding type.")
                    },
                    descriptorCount = 1,
                    stageFlags = VkShaderStageFlagBits.ShaderStageAllGraphics | VkShaderStageFlagBits.ShaderStageComputeBit |
                                 (meshMod != VkShaderModule.Zero
                                     ? VkShaderStageFlagBits.ShaderStageTaskBitExt | VkShaderStageFlagBits.ShaderStageMeshBitExt
                                     : 0)
                })
                .ToArray();

            fixed (VkDescriptorSetLayoutBinding* pBindings = set0Bindings)
            {
                var layoutInfo = new VkDescriptorSetLayoutCreateInfo
                {
                    sType = VkStructureType.StructureTypeDescriptorSetLayoutCreateInfo,
                    flags = vk.PoolsDescriptors ? 0 : VkDescriptorSetLayoutCreateFlagBits.DescriptorSetLayoutCreatePushDescriptorBit,
                    bindingCount = (uint)set0Bindings.Length,
                    pBindings = set0Bindings.Length > 0 ? pBindings : null
                };
                VkGraphicsDevice.Check(Vk.CreateDescriptorSetLayout(vk.Device, &layoutInfo, null, &set0Layout),
                    "vkCreateDescriptorSetLayout");
            }

            var usesBindless = vk.Bindless is not null && bundle.Reflection.Bindings.Any(b => b.Set == 1);
            var setLayouts = stackalloc VkDescriptorSetLayout[2];
            setLayouts[0] = set0Layout;
            setLayouts[1] = usesBindless ? vk.Bindless!.SetLayout : VkDescriptorSetLayout.Zero;
            var layoutCount = usesBindless ? 2u : 1u;

            if (hasGraphics)
            {
                var graphicsStages = VkShaderStageFlagBits.ShaderStageAllGraphics
                                     | (meshMod != VkShaderModule.Zero
                                         ? VkShaderStageFlagBits.ShaderStageTaskBitExt | VkShaderStageFlagBits.ShaderStageMeshBitExt
                                         : 0);
                pipelineLayout = CreatePipelineLayout(vk.Device, setLayouts, layoutCount, graphicsStages,
                    "vkCreatePipelineLayout");
            }

            if (pulledVertMod != VkShaderModule.Zero)
            {
                pulledPipelineLayout = CreatePipelineLayout(vk.Device, setLayouts, layoutCount,
                    VkShaderStageFlagBits.ShaderStageVertexBit, "vkCreatePipelineLayout(pulled)");
            }

            if (hasCompute)
            {
                computePipelineLayout = CreatePipelineLayout(vk.Device, setLayouts, layoutCount,
                    VkShaderStageFlagBits.ShaderStageComputeBit, "vkCreatePipelineLayout(compute)");
            }

            var created = new VkShaderResource(vk, shader.Version, vertMod, pulledVertMod, fragMod, compMod, taskMod, meshMod,
                vertEntry?.Name ?? "", vertEntry is not null ? $"{vertEntry.Name}Pulled" : "", fragEntry?.Name ?? "", compEntry?.Name ?? "",
                taskEntry?.Name ?? "", meshEntry?.Name ?? "",
                set0Layout, pipelineLayout, pulledPipelineLayout, computePipelineLayout, bundle.Reflection, usesBindless);
            vk.TrackShaderResource(created);
            return created;
        }
        catch
        {
            if (computePipelineLayout != VkPipelineLayout.Zero) Vk.DestroyPipelineLayout(vk.Device, computePipelineLayout, null);
            if (pulledPipelineLayout != VkPipelineLayout.Zero) Vk.DestroyPipelineLayout(vk.Device, pulledPipelineLayout, null);
            if (pipelineLayout != VkPipelineLayout.Zero) Vk.DestroyPipelineLayout(vk.Device, pipelineLayout, null);
            if (set0Layout != VkDescriptorSetLayout.Zero) Vk.DestroyDescriptorSetLayout(vk.Device, set0Layout, null);
            if (meshMod != VkShaderModule.Zero) Vk.DestroyShaderModule(vk.Device, meshMod, null);
            if (taskMod != VkShaderModule.Zero) Vk.DestroyShaderModule(vk.Device, taskMod, null);
            if (compMod != VkShaderModule.Zero) Vk.DestroyShaderModule(vk.Device, compMod, null);
            if (fragMod != VkShaderModule.Zero) Vk.DestroyShaderModule(vk.Device, fragMod, null);
            if (pulledVertMod != VkShaderModule.Zero) Vk.DestroyShaderModule(vk.Device, pulledVertMod, null);
            if (vertMod != VkShaderModule.Zero) Vk.DestroyShaderModule(vk.Device, vertMod, null);
            throw;
        }
    }

    private static VkShaderModule CreateModule(VkDevice device, byte[] spirv)
    {
        VkShaderModule mod;
        fixed (byte* pCode = spirv)
        {
            var info = new VkShaderModuleCreateInfo
            {
                sType = VkStructureType.StructureTypeShaderModuleCreateInfo,
                codeSize = (nuint)spirv.Length,
                pCode = (uint*)pCode
            };
            VkGraphicsDevice.Check(Vk.CreateShaderModule(device, &info, null, &mod), "vkCreateShaderModule");
        }
        return mod;
    }

    private static VkPipelineLayout CreatePipelineLayout(VkDevice device, VkDescriptorSetLayout* setLayouts,
        uint setLayoutCount, VkShaderStageFlagBits pushConstantStages, string operation)
    {
        var pushRange = new VkPushConstantRange
        {
            stageFlags = pushConstantStages,
            offset = 0,
            size = 128
        };
        var info = new VkPipelineLayoutCreateInfo
        {
            sType = VkStructureType.StructureTypePipelineLayoutCreateInfo,
            setLayoutCount = setLayoutCount,
            pSetLayouts = setLayouts,
            pushConstantRangeCount = 1,
            pPushConstantRanges = &pushRange
        };
        VkPipelineLayout layout;
        VkGraphicsDevice.Check(Vk.CreatePipelineLayout(device, &info, null, &layout), operation);
        return layout;
    }
}
