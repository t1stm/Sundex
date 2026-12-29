using System.Runtime.InteropServices;
using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

internal unsafe partial class VkPipelineManager
{
    private VkPipeline CreateGraphicsPipeline(
        Pipeline pipeline,
        VkShaderResource shader,
        in VkAttachmentFormats attachments,
        bool pulled)
    {
        var isMesh = shader.MeshModule != VkShaderModule.Zero;
        var hasFrag = shader.FragmentModule != VkShaderModule.Zero;
        var vertName = !isMesh ? Marshal.StringToHGlobalAnsi(pulled ? shader.PulledVertexEntry : shader.VertexEntry) : nint.Zero;
        var fragName = hasFrag ? Marshal.StringToHGlobalAnsi(shader.FragmentEntry) : nint.Zero;
        var taskName = isMesh && shader.TaskModule != VkShaderModule.Zero
            ? Marshal.StringToHGlobalAnsi(shader.TaskEntry)
            : nint.Zero;
        var meshName = isMesh ? Marshal.StringToHGlobalAnsi(shader.MeshEntry) : nint.Zero;
        try
        {
            VkSpecializationMapEntry[] vertSpecEntries = [];
            uint[] vertSpecData = [];
            if (pulled)
                VertexPulling.BuildSpecializationData(pipeline, shader.Reflection, out vertSpecEntries,
                    out vertSpecData);

            // Also append user ShaderConstants. The task and mesh stages take the same ones as the fragment stage.
            AppendUserConstants(pipeline.Constants, shader.Reflection, ref vertSpecEntries, ref vertSpecData,
                out var fragSpecEntries, out var fragSpecData);

            fixed (VkSpecializationMapEntry* pVertSpecEntries = vertSpecEntries)
            fixed (uint* pVertSpecData = vertSpecData)
            fixed (VkSpecializationMapEntry* pFragSpecEntries = fragSpecEntries)
            fixed (uint* pFragSpecData = fragSpecData)
            {
                var vertSpecInfo = new VkSpecializationInfo
                {
                    mapEntryCount = (uint)vertSpecEntries.Length,
                    pMapEntries = vertSpecEntries.Length > 0 ? pVertSpecEntries : null,
                    dataSize = (nuint)(vertSpecData.Length * sizeof(uint)),
                    pData = vertSpecData.Length > 0 ? pVertSpecData : null
                };
                var fragSpecInfo = new VkSpecializationInfo
                {
                    mapEntryCount = (uint)fragSpecEntries.Length,
                    pMapEntries = fragSpecEntries.Length > 0 ? pFragSpecEntries : null,
                    dataSize = (nuint)(fragSpecData.Length * sizeof(uint)),
                    pData = fragSpecData.Length > 0 ? pFragSpecData : null
                };

                var stages = stackalloc VkPipelineShaderStageCreateInfo[3];
                uint stageCount = 0;
                if (isMesh)
                {
                    if (shader.TaskModule != VkShaderModule.Zero)
                    {
                        stages[stageCount++] = new VkPipelineShaderStageCreateInfo
                        {
                            sType = VkStructureType.StructureTypePipelineShaderStageCreateInfo,
                            stage = VkShaderStageFlagBits.ShaderStageTaskBitExt,
                            module = shader.TaskModule,
                            pName = (byte*)taskName,
                            pSpecializationInfo = fragSpecEntries.Length > 0 ? &fragSpecInfo : null
                        };
                    }

                    stages[stageCount++] = new VkPipelineShaderStageCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineShaderStageCreateInfo,
                        stage = VkShaderStageFlagBits.ShaderStageMeshBitExt,
                        module = shader.MeshModule,
                        pName = (byte*)meshName,
                        pSpecializationInfo = fragSpecEntries.Length > 0 ? &fragSpecInfo : null
                    };
                }
                else
                {
                    stages[stageCount++] = new VkPipelineShaderStageCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineShaderStageCreateInfo,
                        stage = VkShaderStageFlagBits.ShaderStageVertexBit,
                        module = pulled ? shader.PulledVertexModule : shader.VertexModule,
                        pName = (byte*)vertName,
                        pSpecializationInfo = vertSpecEntries.Length > 0 ? &vertSpecInfo : null
                    };
                }

                if (hasFrag)
                {
                    stages[stageCount++] = new VkPipelineShaderStageCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineShaderStageCreateInfo,
                        stage = VkShaderStageFlagBits.ShaderStageFragmentBit,
                        module = shader.FragmentModule,
                        pName = (byte*)fragName,
                        pSpecializationInfo = fragSpecEntries.Length > 0 ? &fragSpecInfo : null
                    };
                }

                VkVertexInputBindingDescription[] bindings = [];
                VkVertexInputAttributeDescription[] attributes = [];
                VkVertexInputBindingDivisorDescription[] divisors = [];
                if (!pulled)
                    BuildVertexInput(pipeline, out bindings, out attributes, out divisors);

                fixed (VkVertexInputBindingDescription* pBindings = bindings)
                fixed (VkVertexInputAttributeDescription* pAttribs = attributes)
                fixed (VkVertexInputBindingDivisorDescription* pDivisors = divisors)
                {
                    var divInfo = new VkPipelineVertexInputDivisorStateCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineVertexInputDivisorStateCreateInfo,
                        vertexBindingDivisorCount = (uint)divisors.Length,
                        pVertexBindingDivisors = divisors.Length > 0 ? pDivisors : null
                    };

                    var vertexInput = new VkPipelineVertexInputStateCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineVertexInputStateCreateInfo,
                        pNext = divisors.Length > 0 ? &divInfo : null,
                        vertexBindingDescriptionCount = (uint)bindings.Length,
                        pVertexBindingDescriptions = bindings.Length > 0 ? pBindings : null,
                        vertexAttributeDescriptionCount = (uint)attributes.Length,
                        pVertexAttributeDescriptions = attributes.Length > 0 ? pAttribs : null
                    };

                    var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineInputAssemblyStateCreateInfo,
                        topology = MapTopology(pipeline.Topology),
                        primitiveRestartEnable = 0
                    };

                    var viewportState = new VkPipelineViewportStateCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineViewportStateCreateInfo,
                        viewportCount = 1,
                        scissorCount = 1
                    };

                    var rasterizer = new VkPipelineRasterizationStateCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineRasterizationStateCreateInfo,
                        depthClampEnable = pipeline.Raster.DepthClamp ? 1 : 0,
                        polygonMode = pipeline.Raster.Wireframe
                            ? VkPolygonMode.PolygonModeLine
                            : VkPolygonMode.PolygonModeFill,
                        cullMode = MapCullMode(pipeline.Raster.Cull),
                        frontFace = VkFrontFace.FrontFaceCounterClockwise,
                        depthBiasEnable = pipeline.Raster.DepthBias ? 1 : 0,
                        lineWidth = 1.0f
                    };

                    var multisample = new VkPipelineMultisampleStateCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineMultisampleStateCreateInfo,
                        rasterizationSamples = (VkSampleCountFlagBits)attachments.SampleCount
                    };

                    var depthStencil = new VkPipelineDepthStencilStateCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineDepthStencilStateCreateInfo,
                        depthTestEnable = pipeline.Depth.Test ? 1 : 0,
                        depthWriteEnable = pipeline.Depth.Write ? 1 : 0,
                        depthCompareOp = MapCompareOp(pipeline.Depth.Compare)
                    };

                    var blendAttachment = BuildBlendAttachment(pipeline.Blend);
                    var blendAttachments = stackalloc VkPipelineColorBlendAttachmentState[8];
                    for (var i = 0; i < attachments.ColorCount; i++)
                        blendAttachments[i] = blendAttachment;

                    var colorBlend = new VkPipelineColorBlendStateCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineColorBlendStateCreateInfo,
                        attachmentCount = (uint)attachments.ColorCount,
                        pAttachments = attachments.ColorCount > 0 ? blendAttachments : null
                    };

                    var dynStates = stackalloc VkDynamicState[3];
                    dynStates[0] = VkDynamicState.DynamicStateViewport;
                    dynStates[1] = VkDynamicState.DynamicStateScissor;
                    dynStates[2] = VkDynamicState.DynamicStateDepthBias;
                    var dynamicState = new VkPipelineDynamicStateCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineDynamicStateCreateInfo,
                        dynamicStateCount = 3,
                        pDynamicStates = dynStates
                    };

                    var colorFormats = stackalloc VkFormat[8];
                    for (var i = 0; i < attachments.ColorCount; i++)
                        colorFormats[i] = attachments[i];

                    var rendering = new VkPipelineRenderingCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineRenderingCreateInfo,
                        colorAttachmentCount = (uint)attachments.ColorCount,
                        pColorAttachmentFormats = attachments.ColorCount > 0 ? colorFormats : null,
                        depthAttachmentFormat = attachments.DepthFormat
                    };

                    var shadingRate = new VkPipelineFragmentShadingRateStateCreateInfoKHR
                    {
                        sType = VkStructureType.StructureTypePipelineFragmentShadingRateStateCreateInfoKhr,
                        fragmentSize = new VkExtent2D { width = 1, height = 1 }
                    };
                    // The second operation combines with the pass's texture. Without this state it has no effect.
                    shadingRate.combinerOps[0] = VkFragmentShadingRateCombinerOpKHR.FragmentShadingRateCombinerOpKeepKhr;
                    shadingRate.combinerOps[1] = VkFragmentShadingRateCombinerOpKHR.FragmentShadingRateCombinerOpReplaceKhr;
                    if (attachments.ShadingRate && pipeline.CoarseShading) rendering.pNext = &shadingRate;

                    var pipeInfo = new VkGraphicsPipelineCreateInfo
                    {
                        sType = VkStructureType.StructureTypeGraphicsPipelineCreateInfo,
                        pNext = &rendering,
                        flags = attachments.ShadingRate
                            ? VkPipelineCreateFlagBits.PipelineCreateRenderingFragmentShadingRateAttachmentBitKhr
                            : 0,
                        stageCount = stageCount,
                        pStages = stages,
                        pVertexInputState = isMesh ? null : &vertexInput,
                        pInputAssemblyState = isMesh ? null : &inputAssembly,
                        pViewportState = &viewportState,
                        pRasterizationState = &rasterizer,
                        pMultisampleState = &multisample,
                        pDepthStencilState = &depthStencil,
                        pColorBlendState = &colorBlend,
                        pDynamicState = &dynamicState,
                        layout = pulled ? shader.PulledPipelineLayout : shader.PipelineLayout
                    };

                    VkPipeline vkPipe;
                    VkGraphicsDevice.Check(
                        Vk.CreateGraphicsPipelines(vk.Device, cache.Handle, 1, &pipeInfo, null, &vkPipe),
                        "vkCreateGraphicsPipelines");
                    return vkPipe;
                }
            }
        }
        finally
        {
            if (vertName != nint.Zero) Marshal.FreeHGlobal(vertName);
            if (fragName != nint.Zero) Marshal.FreeHGlobal(fragName);
            if (taskName != nint.Zero) Marshal.FreeHGlobal(taskName);
            if (meshName != nint.Zero) Marshal.FreeHGlobal(meshName);
        }
    }
}
