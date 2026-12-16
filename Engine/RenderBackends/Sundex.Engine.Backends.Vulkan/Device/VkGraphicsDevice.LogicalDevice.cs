using System.Runtime.InteropServices;
using OpenTK.Graphics.Vulkan;
using Sundex.Reactive;

namespace Sundex.Engine.Backends.Vulkan;

public unsafe partial class VkGraphicsDevice
{
    private void CreateDevice(PhysicalDeviceCandidate candidate)
    {
        var devExts = new List<string> { "VK_KHR_swapchain" };
        if (!candidate.Is14) devExts.Add("VK_KHR_push_descriptor");
        if (candidate is { Is14: false, SupportsDivisor: true } && candidate.Extensions.Contains("VK_KHR_vertex_attribute_divisor"))
            devExts.Add("VK_KHR_vertex_attribute_divisor");
        if (SupportsMemoryBudget) devExts.Add("VK_EXT_memory_budget");
        HasHdrMetadata = SundexEnvironment.Hdr == true && candidate.Extensions.Contains("VK_EXT_hdr_metadata");
        if (HasHdrMetadata) devExts.Add("VK_EXT_hdr_metadata");
        var enableAs = candidate.SupportsAccelerationStructure;
        if (enableAs)
        {
            devExts.Add("VK_KHR_acceleration_structure");
            devExts.Add("VK_KHR_deferred_host_operations");
            SupportsAccelerationStructure = true;
        }
        // A 3D device takes ray query when it has it; RayQuery makes it a requirement.
        var enableRq = enableAs && candidate.SupportsRayQuery &&
                       (_requirements.HasFlag(DeviceRequirements.RayQuery) ||
                        _requirements.HasFlag(DeviceRequirements.Renderer3D));
        RayQueryEnabled = enableRq;
        if (enableRq)
            devExts.Add("VK_KHR_ray_query");

        var enableOmm = enableRq && candidate.SupportsOpacityMicromap;
        OpacityMicromapEnabled = enableOmm;
        if (enableOmm)
            devExts.Add("VK_EXT_opacity_micromap");

        // A 3D device takes mesh shaders when it has them; MeshShaders makes them a requirement.
        var enableMesh = _requirements.HasFlag(DeviceRequirements.MeshShaders) ||
                         (_requirements.HasFlag(DeviceRequirements.Renderer3D) && candidate.SupportsMeshShaders);
        MeshShadersEnabled = enableMesh;
        if (enableMesh)
            devExts.Add("VK_EXT_mesh_shader");

        var extPtrs = devExts.Select(Marshal.StringToHGlobalAnsi).ToArray();
        try
        {
            var priority = 1.0f;
            var qInfos = stackalloc VkDeviceQueueCreateInfo[3];
            uint qInfoCount = 0;
            qInfos[qInfoCount++] = new VkDeviceQueueCreateInfo
            {
                sType = VkStructureType.StructureTypeDeviceQueueCreateInfo,
                queueFamilyIndex = candidate.GraphicsFamily,
                queueCount = 1,
                pQueuePriorities = &priority
            };
            if (HasAsyncComputeQueue && ComputeFamily != candidate.GraphicsFamily)
            {
                qInfos[qInfoCount++] = new VkDeviceQueueCreateInfo
                {
                    sType = VkStructureType.StructureTypeDeviceQueueCreateInfo,
                    queueFamilyIndex = ComputeFamily,
                    queueCount = 1,
                    pQueuePriorities = &priority
                };
            }
            if (HasTransferQueue && TransferFamily != candidate.GraphicsFamily && TransferFamily != ComputeFamily)
            {
                qInfos[qInfoCount++] = new VkDeviceQueueCreateInfo
                {
                    sType = VkStructureType.StructureTypeDeviceQueueCreateInfo,
                    queueFamilyIndex = TransferFamily,
                    queueCount = 1,
                    pQueuePriorities = &priority
                };
            }

            var renderer3D = _requirements.HasFlag(DeviceRequirements.Renderer3D) ? 1 : 0;
            VkPhysicalDeviceFeatures supported10;
            Vk.GetPhysicalDeviceFeatures(PhysicalDevice, &supported10);

            var features10 = new VkPhysicalDeviceFeatures
            {
                multiDrawIndirect = renderer3D,
                drawIndirectFirstInstance = renderer3D,
                depthClamp = renderer3D,
                textureCompressionBC = renderer3D,
                imageCubeArray = renderer3D,
                independentBlend = renderer3D,
                samplerAnisotropy = supported10.samplerAnisotropy,
                fillModeNonSolid = supported10.fillModeNonSolid,
                // Storage images in r8, r16f and rg16f, which the upscalers write.
                shaderStorageImageExtendedFormats = supported10.shaderStorageImageExtendedFormats,
                shaderInt64 = candidate.SupportsInt64 ? 1 : 0
            };

            var meshFeatures = new VkPhysicalDeviceMeshShaderFeaturesEXT
            {
                sType = VkStructureType.StructureTypePhysicalDeviceMeshShaderFeaturesExt,
                taskShader = 1,
                meshShader = 1
            };
            var ommFeatures = new VkPhysicalDeviceOpacityMicromapFeaturesEXT
            {
                sType = VkStructureType.StructureTypePhysicalDeviceOpacityMicromapFeaturesExt,
                micromap = 1
            };
            var rqFeatures = new VkPhysicalDeviceRayQueryFeaturesKHR
            {
                sType = VkStructureType.StructureTypePhysicalDeviceRayQueryFeaturesKhr,
                rayQuery = 1
            };
            var asFeatures = new VkPhysicalDeviceAccelerationStructureFeaturesKHR
            {
                sType = VkStructureType.StructureTypePhysicalDeviceAccelerationStructureFeaturesKhr,
                accelerationStructure = 1
            };
            void* extFeatTail = null;
            if (enableMesh)
            {
                meshFeatures.pNext = extFeatTail;
                extFeatTail = &meshFeatures;
            }
            if (enableOmm)
            {
                ommFeatures.pNext = extFeatTail;
                extFeatTail = &ommFeatures;
            }
            if (enableRq)
            {
                rqFeatures.pNext = extFeatTail;
                extFeatTail = &rqFeatures;
            }
            if (enableAs)
            {
                asFeatures.pNext = extFeatTail;
                extFeatTail = &asFeatures;
            }
            var divExt = new VkPhysicalDeviceVertexAttributeDivisorFeaturesKHR
            {
                sType = VkStructureType.StructureTypePhysicalDeviceVertexAttributeDivisorFeaturesKhr,
                pNext = extFeatTail,
                vertexAttributeInstanceRateDivisor = 1
            };
            var vk14 = new VkPhysicalDeviceVulkan14Features
            {
                sType = VkStructureType.StructureTypePhysicalDeviceVulkan14Features,
                pNext = extFeatTail,
                pushDescriptor = candidate.Is14 ? 1 : 0,
                vertexAttributeInstanceRateDivisor = candidate is { Is14: true, SupportsDivisor: true } ? 1 : 0
            };

            var tail = candidate.Is14
                ? &vk14
                : candidate.SupportsDivisor
                    ? &divExt
                    : extFeatTail;

            var vk13 = new VkPhysicalDeviceVulkan13Features
            {
                sType = VkStructureType.StructureTypePhysicalDeviceVulkan13Features,
                pNext = tail,
                dynamicRendering = 1,
                synchronization2 = 1
            };
            var vk12 = new VkPhysicalDeviceVulkan12Features
            {
                sType = VkStructureType.StructureTypePhysicalDeviceVulkan12Features,
                pNext = &vk13,
                timelineSemaphore = 1,
                bufferDeviceAddress = 1,
                hostQueryReset = 1,
                descriptorIndexing = renderer3D,
                runtimeDescriptorArray = renderer3D,
                descriptorBindingPartiallyBound = renderer3D,
                descriptorBindingVariableDescriptorCount = renderer3D,
                descriptorBindingSampledImageUpdateAfterBind = renderer3D,
                descriptorBindingStorageImageUpdateAfterBind = renderer3D,
                shaderSampledImageArrayNonUniformIndexing = renderer3D,
                shaderStorageImageArrayNonUniformIndexing = renderer3D,
                drawIndirectCount = renderer3D,
                samplerFilterMinmax = renderer3D
            };
            var vk11 = new VkPhysicalDeviceVulkan11Features
            {
                sType = VkStructureType.StructureTypePhysicalDeviceVulkan11Features,
                pNext = &vk12,
                shaderDrawParameters = 1
            };

            fixed (nint* pExts = extPtrs)
            fixed (VkDevice* pDev = &_device)
            {
                var devInfo = new VkDeviceCreateInfo
                {
                    sType = VkStructureType.StructureTypeDeviceCreateInfo,
                    pNext = &vk11,
                    queueCreateInfoCount = qInfoCount,
                    pQueueCreateInfos = qInfos,
                    enabledExtensionCount = (uint)extPtrs.Length,
                    ppEnabledExtensionNames = (byte**)pExts,
                    pEnabledFeatures = &features10
                };
                Check(Vk.CreateDevice(PhysicalDevice, &devInfo, null, pDev), "vkCreateDevice");
            }

            fixed (VkQueue* pQ = &_graphicsQueue)
                Vk.GetDeviceQueue(_device, candidate.GraphicsFamily, 0, pQ);
            if (HasAsyncComputeQueue)
            {
                fixed (VkQueue* pCq = &_computeQueue)
                    Vk.GetDeviceQueue(_device, ComputeFamily, 0, pCq);
            }
            else
            {
                _computeQueue = _graphicsQueue;
            }
            if (HasTransferQueue)
            {
                fixed (VkQueue* pTq = &_transferQueue)
                    Vk.GetDeviceQueue(_device, TransferFamily, 0, pTq);
            }
            else
            {
                _transferQueue = _graphicsQueue;
            }
        }
        finally
        {
            foreach (var p in extPtrs) Marshal.FreeHGlobal(p);
        }
    }
}
