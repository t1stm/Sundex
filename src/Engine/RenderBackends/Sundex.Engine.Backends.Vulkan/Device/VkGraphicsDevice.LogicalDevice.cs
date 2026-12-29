using System.Runtime.InteropServices;
using OpenTK.Graphics.Vulkan;
using Sundex.Reactive;

namespace Sundex.Engine.Backends.Vulkan;

public unsafe partial class VkGraphicsDevice
{
    private void CreateDevice(PhysicalDeviceCandidate candidate)
    {
        var devExts = new List<string> { "VK_KHR_swapchain" };
        if (candidate is { Is14: false, SupportsPushDescriptors: true }) devExts.Add("VK_KHR_push_descriptor");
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

        ShadingRateEnabled = candidate.SupportsShadingRate && EnableFor3D("VK_KHR_fragment_shading_rate");

        // FSR 4's shaders need these. Its library looks at what the GPU supports, so whatever the GPU has must be on.
        _marksPasses = SundexEnvironment.GpuMarks && EnableFor3D(VkPassMarks.Extension);
        var enableCoopMatrix = EnableFor3D("VK_KHR_cooperative_matrix");
        var enableFloat8 = EnableFor3D("VK_EXT_shader_float8");
        var enableDerivatives = EnableFor3D("VK_KHR_compute_shader_derivatives");

        bool EnableFor3D(string extension)
        {
            if (!_requirements.HasFlag(DeviceRequirements.Renderer3D) || !candidate.Extensions.Contains(extension)) return false;
            devExts.Add(extension);
            return true;
        }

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

            // Filled with what the GPU supports, then chained into the device as they are.
            void* fsr4Feats = null;
            var coopMatrixFeatures = new VkPhysicalDeviceCooperativeMatrixFeaturesKHR
            {
                sType = VkStructureType.StructureTypePhysicalDeviceCooperativeMatrixFeaturesKhr
            };
            if (enableCoopMatrix) fsr4Feats = &coopMatrixFeatures;
            var float8Features = new VkPhysicalDeviceShaderFloat8FeaturesEXT
            {
                sType = VkStructureType.StructureTypePhysicalDeviceShaderFloat8FeaturesExt,
                pNext = fsr4Feats
            };
            if (enableFloat8) fsr4Feats = &float8Features;
            var derivativeFeatures = new VkPhysicalDeviceComputeShaderDerivativesFeaturesKHR
            {
                sType = VkStructureType.StructureTypePhysicalDeviceComputeShaderDerivativesFeaturesKhr,
                pNext = fsr4Feats
            };
            if (enableDerivatives) fsr4Feats = &derivativeFeatures;

            var supported13 = new VkPhysicalDeviceVulkan13Features
            {
                sType = VkStructureType.StructureTypePhysicalDeviceVulkan13Features,
                pNext = fsr4Feats
            };
            var supported12 = new VkPhysicalDeviceVulkan12Features
            {
                sType = VkStructureType.StructureTypePhysicalDeviceVulkan12Features,
                pNext = &supported13
            };
            var supported11 = new VkPhysicalDeviceVulkan11Features
            {
                sType = VkStructureType.StructureTypePhysicalDeviceVulkan11Features,
                pNext = &supported12
            };
            var supported = new VkPhysicalDeviceFeatures2
            {
                sType = VkStructureType.StructureTypePhysicalDeviceFeatures2,
                pNext = &supported11
            };
            Vk.GetPhysicalDeviceFeatures2(PhysicalDevice, &supported);
            var supported10 = supported.features;
            SubgroupSizeControlEnabled = (supported13.subgroupSizeControl & renderer3D) != 0;
            var memoryModel = supported12.vulkanMemoryModel & supported12.vulkanMemoryModelDeviceScope & renderer3D;
            // Only allowed with robustBufferAccess, which stays off.
            coopMatrixFeatures.cooperativeMatrixRobustBufferAccess = 0;

            PrimitiveIdEnabled = enableMesh || (supported10.geometryShader & renderer3D) != 0;
            SampleShadingEnabled = (supported10.sampleRateShading & renderer3D) != 0;
            var features10 = new VkPhysicalDeviceFeatures
            {
                multiDrawIndirect = renderer3D,
                drawIndirectFirstInstance = renderer3D,
                depthClamp = renderer3D,
                textureCompressionBC = SamplesBlocks ? renderer3D : 0,
                imageCubeArray = renderer3D,
                independentBlend = renderer3D,
                samplerAnisotropy = supported10.samplerAnisotropy,
                fillModeNonSolid = supported10.fillModeNonSolid,
                // Storage images in r8, r16f and rg16f, which the upscalers write.
                shaderStorageImageExtendedFormats = supported10.shaderStorageImageExtendedFormats,
                shaderStorageImageWriteWithoutFormat = supported10.shaderStorageImageWriteWithoutFormat & renderer3D,
                shaderInt16 = supported10.shaderInt16 & renderer3D,
                // Not for geometry shaders: fragment shaders may read SV_PrimitiveID only with this or with mesh shaders.
                geometryShader = supported10.geometryShader & renderer3D & (enableMesh ? 0 : 1),
                sampleRateShading = supported10.sampleRateShading & renderer3D,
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
            var rateFeatures = new VkPhysicalDeviceFragmentShadingRateFeaturesKHR
            {
                sType = VkStructureType.StructureTypePhysicalDeviceFragmentShadingRateFeaturesKhr,
                pipelineFragmentShadingRate = 1,
                attachmentFragmentShadingRate = 1
            };
            var extFeatTail = fsr4Feats;
            if (ShadingRateEnabled)
            {
                rateFeatures.pNext = extFeatTail;
                extFeatTail = &rateFeatures;
            }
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
                pushDescriptor = candidate is { Is14: true, SupportsPushDescriptors: true } ? 1 : 0,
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
                synchronization2 = 1,
                subgroupSizeControl = supported13.subgroupSizeControl & renderer3D,
                shaderIntegerDotProduct = supported13.shaderIntegerDotProduct & renderer3D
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
                samplerFilterMinmax = renderer3D,
                shaderFloat16 = supported12.shaderFloat16 & renderer3D,
                shaderInt8 = supported12.shaderInt8 & renderer3D,
                // The engine's own atomics use device scope, which the memory model only allows with the second feature.
                vulkanMemoryModel = memoryModel,
                vulkanMemoryModelDeviceScope = memoryModel
            };
            var vk11 = new VkPhysicalDeviceVulkan11Features
            {
                sType = VkStructureType.StructureTypePhysicalDeviceVulkan11Features,
                pNext = &vk12,
                shaderDrawParameters = 1,
                storageBuffer16BitAccess = supported11.storageBuffer16BitAccess & renderer3D,
                variablePointersStorageBuffer = supported11.variablePointersStorageBuffer & renderer3D,
                variablePointers = supported11.variablePointers & renderer3D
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
