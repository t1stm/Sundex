using System.Runtime.InteropServices;
using OpenTK.Graphics.Vulkan;
using Sundex.Reactive;

namespace Sundex.Engine.Backends.Vulkan;

internal static unsafe class VkPhysicalDeviceSelector
{
    internal static bool TrySelect(
        VkInstance instance,
        VkSurfaceKHR? surface,
        DeviceRequirements reqs,
        IReadOnlySet<string> disabled,
        out PhysicalDeviceCandidate selected,
        out string reason)
    {
        selected = default;
        uint gpuCount = 0;
        var enumRes = Vk.EnumeratePhysicalDevices(instance, &gpuCount, null);
        if (enumRes != VkResult.Success || gpuCount == 0)
        {
            reason = "no Vulkan physical devices found";
            return false;
        }

        var gpus = new VkPhysicalDevice[gpuCount];
        fixed (VkPhysicalDevice* pGpus = gpus)
            Vk.EnumeratePhysicalDevices(instance, &gpuCount, pGpus);

        var filter = SundexEnvironment.VulkanDevice;
        var candidates = new List<(VkPhysicalDevice Device, VkPhysicalDeviceProperties Props, int Priority)>();

        foreach (var gpu in gpus)
        {
            VkPhysicalDeviceProperties props;
            Vk.GetPhysicalDeviceProperties(gpu, &props);
            var name = ReadAnsi(&props.deviceName);
            if (!string.IsNullOrWhiteSpace(filter) &&
                !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var priority = props.deviceType switch
            {
                VkPhysicalDeviceType.PhysicalDeviceTypeDiscreteGpu => 0,
                VkPhysicalDeviceType.PhysicalDeviceTypeIntegratedGpu => 1,
                VkPhysicalDeviceType.PhysicalDeviceTypeVirtualGpu => 2,
                VkPhysicalDeviceType.PhysicalDeviceTypeCpu => 3,
                _ => 4
            };
            candidates.Add((gpu, props, priority));
        }

        if (candidates.Count == 0)
        {
            reason = string.IsNullOrWhiteSpace(filter)
                ? "no Vulkan physical devices found"
                : $"no Vulkan device matching SUNDEX_VULKAN_DEVICE='{filter}'";
            return false;
        }

        candidates.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        reason = "no suitable Vulkan device found";

        foreach (var (gpu, props, _) in candidates)
        {
            if (EvaluateDevice(gpu, props, surface, reqs, disabled, out selected, out var failReason))
            {
                reason = string.Empty;
                return true;
            }
            reason = failReason;
        }

        return false;
    }

    private static bool EvaluateDevice(
        VkPhysicalDevice gpu,
        VkPhysicalDeviceProperties props,
        VkSurfaceKHR? surface,
        DeviceRequirements reqs,
        IReadOnlySet<string> disabled,
        out PhysicalDeviceCandidate candidate,
        out string reason)
    {
        candidate = default;
        var name = ReadAnsi(&props.deviceName);
        if (props.apiVersion < Vk.MAKE_API_VERSION(0, 1, 3, 0))
        {
            reason = $"{name} supports Vulkan {VulkanBackend.FormatVersion(props.apiVersion)}, need 1.3+";
            return false;
        }

        var extensions = ReadDeviceExtensions(gpu);

        if (!extensions.Contains("VK_KHR_swapchain"))
        {
            reason = $"{name} lacks VK_KHR_swapchain";
            return false;
        }

        var is14 = props.apiVersion >= Vk.MAKE_API_VERSION(0, 1, 4, 0);
        var supportsPushDescriptors = !disabled.Contains("push-descriptor") &&
                                      (is14 || extensions.Contains("VK_KHR_push_descriptor"));

        FindQueueFamilies(gpu, surface, out var graphicsFamily, out var computeFamily, out var transferFamily,
            out var graphicsTimestamps, out var computeTimestamps);

        if (graphicsFamily is null)
        {
            reason = $"{name} has no graphics queue supporting presentation";
            return false;
        }

        if (disabled.Contains("async-compute")) computeFamily = null;
        if (disabled.Contains("transfer-queue")) transferFamily = null;

        var hasAsExts = extensions.Contains("VK_KHR_acceleration_structure") &&
                        extensions.Contains("VK_KHR_deferred_host_operations");
        var hasRqExt = hasAsExts && extensions.Contains("VK_KHR_ray_query");
        var hasOmmExt = hasRqExt && extensions.Contains("VK_EXT_opacity_micromap");

        var ommFeatures = new VkPhysicalDeviceOpacityMicromapFeaturesEXT
        {
            sType = VkStructureType.StructureTypePhysicalDeviceOpacityMicromapFeaturesExt
        };
        var rqFeatures = new VkPhysicalDeviceRayQueryFeaturesKHR
        {
            sType = VkStructureType.StructureTypePhysicalDeviceRayQueryFeaturesKhr
        };
        var asFeatures = new VkPhysicalDeviceAccelerationStructureFeaturesKHR
        {
            sType = VkStructureType.StructureTypePhysicalDeviceAccelerationStructureFeaturesKhr
        };
        var hasRateExt = extensions.Contains("VK_KHR_fragment_shading_rate");
        var rateFeatures = new VkPhysicalDeviceFragmentShadingRateFeaturesKHR
        {
            sType = VkStructureType.StructureTypePhysicalDeviceFragmentShadingRateFeaturesKhr
        };
        void* extFeatTail = hasRateExt ? &rateFeatures : null;
        var hasMeshExt = extensions.Contains("VK_EXT_mesh_shader");
        var meshFeatures = new VkPhysicalDeviceMeshShaderFeaturesEXT
        {
            sType = VkStructureType.StructureTypePhysicalDeviceMeshShaderFeaturesExt
        };
        if (hasMeshExt)
        {
            meshFeatures.pNext = extFeatTail;
            extFeatTail = &meshFeatures;
        }
        if (hasOmmExt)
        {
            ommFeatures.pNext = extFeatTail;
            extFeatTail = &ommFeatures;
        }
        if (hasRqExt)
        {
            rqFeatures.pNext = extFeatTail;
            extFeatTail = &rqFeatures;
        }
        if (hasAsExts)
        {
            asFeatures.pNext = extFeatTail;
            extFeatTail = &asFeatures;
        }

        var vk14 = new VkPhysicalDeviceVulkan14Features
        {
            sType = VkStructureType.StructureTypePhysicalDeviceVulkan14Features,
            pNext = extFeatTail
        };
        var vk13 = new VkPhysicalDeviceVulkan13Features
        {
            sType = VkStructureType.StructureTypePhysicalDeviceVulkan13Features,
            pNext = is14 ? &vk14 : extFeatTail
        };
        var vk12 = new VkPhysicalDeviceVulkan12Features
        {
            sType = VkStructureType.StructureTypePhysicalDeviceVulkan12Features,
            pNext = &vk13
        };
        var vk11 = new VkPhysicalDeviceVulkan11Features
        {
            sType = VkStructureType.StructureTypePhysicalDeviceVulkan11Features,
            pNext = &vk12
        };
        var features2 = new VkPhysicalDeviceFeatures2
        {
            sType = VkStructureType.StructureTypePhysicalDeviceFeatures2,
            pNext = &vk11
        };
        Vk.GetPhysicalDeviceFeatures2(gpu, &features2);

        if (vk13.dynamicRendering == 0) { reason = $"{name} lacks dynamicRendering"; return false; }
        if (vk13.synchronization2 == 0) { reason = $"{name} lacks synchronization2"; return false; }
        if (vk12.timelineSemaphore == 0) { reason = $"{name} lacks timelineSemaphore"; return false; }
        if (vk12.bufferDeviceAddress == 0) { reason = $"{name} lacks bufferDeviceAddress"; return false; }

        if (reqs.HasFlag(DeviceRequirements.Renderer3D))
        {
            if (vk12.descriptorIndexing == 0 ||
                vk12.runtimeDescriptorArray == 0 ||
                vk12.descriptorBindingPartiallyBound == 0 ||
                vk12.descriptorBindingVariableDescriptorCount == 0 ||
                vk12.descriptorBindingSampledImageUpdateAfterBind == 0 ||
                vk12.descriptorBindingStorageImageUpdateAfterBind == 0 ||
                vk12.shaderSampledImageArrayNonUniformIndexing == 0 ||
                vk12.shaderStorageImageArrayNonUniformIndexing == 0)
            {
                reason = $"{name} lacks required 3D descriptorIndexing features";
                return false;
            }
            if (vk12.drawIndirectCount == 0) { reason = $"{name} lacks drawIndirectCount"; return false; }
            if (vk12.samplerFilterMinmax == 0) { reason = $"{name} lacks samplerFilterMinmax"; return false; }
            if (vk11.shaderDrawParameters == 0) { reason = $"{name} lacks shaderDrawParameters"; return false; }
            if (features2.features.multiDrawIndirect == 0) { reason = $"{name} lacks multiDrawIndirect"; return false; }
            if (features2.features.drawIndirectFirstInstance == 0) { reason = $"{name} lacks drawIndirectFirstInstance"; return false; }
            if (features2.features.depthClamp == 0) { reason = $"{name} lacks depthClamp"; return false; }
            if (features2.features.imageCubeArray == 0) { reason = $"{name} lacks imageCubeArray"; return false; }
            if (features2.features.independentBlend == 0) { reason = $"{name} lacks independentBlend"; return false; }

            VkFormatProperties fmtProps;
            Vk.GetPhysicalDeviceFormatProperties(gpu, VkFormat.FormatD32Sfloat, &fmtProps);
            if (!fmtProps.optimalTilingFeatures.HasFlag(VkFormatFeatureFlagBits.FormatFeatureDepthStencilAttachmentBit))
            {
                reason = $"{name} lacks D32_SFLOAT depth attachment support";
                return false;
            }
        }

        // On phones they are either too small for the renderer, or a driver imitates them with compute shaders.
        var supportsMeshShaders = !disabled.Contains("mesh-shader") && hasMeshExt && !OperatingSystem.IsAndroid() &&
                                  meshFeatures.meshShader != 0 && meshFeatures.taskShader != 0 &&
                                  HoldsLargestMeshGroup(gpu);
        if (reqs.HasFlag(DeviceRequirements.MeshShaders) && !supportsMeshShaders)
        {
            reason = $"{name} lacks VK_EXT_mesh_shader";
            return false;
        }

        var supportsAccelerationStructure =
            !disabled.Contains("acceleration-structure") &&
            hasAsExts &&
            asFeatures.accelerationStructure != 0;

        var supportsRayQuery =
            supportsAccelerationStructure &&
            !disabled.Contains("ray-query") &&
            hasRqExt &&
            rqFeatures.rayQuery != 0;

        var supportsOpacityMicromap =
            supportsRayQuery &&
            !disabled.Contains("opacity-micromap") &&
            hasOmmExt &&
            ommFeatures.micromap != 0;

        // The renderer writes the rates from a compute shader, as r8ui.
        var supportsShadingRate =
            !disabled.Contains("shading-rate") &&
            hasRateExt &&
            rateFeatures.pipelineFragmentShadingRate != 0 &&
            rateFeatures.attachmentFragmentShadingRate != 0 &&
            features2.features.shaderStorageImageExtendedFormats != 0;

        if (reqs.HasFlag(DeviceRequirements.RayQuery) && !supportsRayQuery)
        {
            reason = $"{name} lacks required ray query support (VK_KHR_acceleration_structure, VK_KHR_deferred_host_operations, VK_KHR_ray_query)";
            return false;
        }

        if (reqs.HasFlag(DeviceRequirements.AsyncCompute) && computeFamily is null)
        {
            reason = $"{name} has no dedicated async compute queue family";
            return false;
        }

        var supportsDivisor = !disabled.Contains("divisor") &&
                              ((is14 && vk14.vertexAttributeInstanceRateDivisor != 0) ||
                               extensions.Contains("VK_KHR_vertex_attribute_divisor"));

        candidate = new PhysicalDeviceCandidate(
            gpu,
            props,
            name,
            graphicsFamily.Value,
            computeFamily,
            transferFamily,
            graphicsTimestamps,
            computeFamily.HasValue && computeTimestamps,
            extensions,
            is14,
            features2.features.shaderInt64 != 0,
            supportsDivisor,
            supportsMeshShaders,
            supportsAccelerationStructure,
            supportsRayQuery,
            supportsOpacityMicromap,
            supportsShadingRate,
            supportsPushDescriptors,
            !disabled.Contains("block-compression") && features2.features.textureCompressionBC != 0);
        reason = string.Empty;
        return true;
    }

    // The 3D renderer's largest mesh group. A GPU counts its vertices in steps of its own: Adreno's is 256, which makes
    // pipelines fail to link that fit everywhere else.
    private static bool HoldsLargestMeshGroup(VkPhysicalDevice gpu)
    {
        const uint vertices = 128;
        const uint vertexBytes = 11 * 16;
        var mesh = new VkPhysicalDeviceMeshShaderPropertiesEXT
        {
            sType = VkStructureType.StructureTypePhysicalDeviceMeshShaderPropertiesExt
        };
        var props = new VkPhysicalDeviceProperties2
        {
            sType = VkStructureType.StructureTypePhysicalDeviceProperties2,
            pNext = &mesh
        };
        Vk.GetPhysicalDeviceProperties2(gpu, &props);
        var step = Math.Max(1, mesh.meshOutputPerVertexGranularity);
        return (vertices + step - 1) / step * step * vertexBytes <= mesh.maxMeshOutputMemorySize;
    }

    private static HashSet<string> ReadDeviceExtensions(VkPhysicalDevice gpu)
    {
        uint extCount = 0;
        Vk.EnumerateDeviceExtensionProperties(gpu, null, &extCount, null);
        var extProps = new VkExtensionProperties[extCount];
        fixed (VkExtensionProperties* pExt = extProps)
            Vk.EnumerateDeviceExtensionProperties(gpu, null, &extCount, pExt);

        var extensions = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < extCount; i++)
        {
            fixed (VkExtensionProperties* pExt = &extProps[i])
                extensions.Add(Marshal.PtrToStringAnsi((nint)(&pExt->extensionName)) ?? "");
        }

        return extensions;
    }

    private static void FindQueueFamilies(
        VkPhysicalDevice gpu,
        VkSurfaceKHR? surface,
        out uint? graphicsFamily,
        out uint? computeFamily,
        out uint? transferFamily,
        out bool graphicsSupportsTimestamps,
        out bool computeSupportsTimestamps)
    {
        uint qCount = 0;
        Vk.GetPhysicalDeviceQueueFamilyProperties(gpu, &qCount, null);
        var qProps = new VkQueueFamilyProperties[qCount];
        fixed (VkQueueFamilyProperties* pQ = qProps)
            Vk.GetPhysicalDeviceQueueFamilyProperties(gpu, &qCount, pQ);

        graphicsFamily = null;
        computeFamily = null;
        transferFamily = null;
        graphicsSupportsTimestamps = false;
        computeSupportsTimestamps = false;

        for (uint i = 0; i < qCount; i++)
        {
            var flags = qProps[i].queueFlags;
            if (flags.HasFlag(VkQueueFlagBits.QueueGraphicsBit) && graphicsFamily is null)
            {
                var presentOk = true;
                if (surface is { } surf)
                {
                    var surfSupport = 0;
                    Vk.GetPhysicalDeviceSurfaceSupportKHR(gpu, i, surf, &surfSupport);
                    presentOk = surfSupport != 0;
                }
                if (presentOk)
                {
                    graphicsFamily = i;
                    graphicsSupportsTimestamps = qProps[i].timestampValidBits > 0;
                }
            }
            if (!flags.HasFlag(VkQueueFlagBits.QueueGraphicsBit) && flags.HasFlag(VkQueueFlagBits.QueueComputeBit) && computeFamily is null)
            {
                computeFamily = i;
                computeSupportsTimestamps = qProps[i].timestampValidBits > 0;
            }
            if (!flags.HasFlag(VkQueueFlagBits.QueueGraphicsBit) && !flags.HasFlag(VkQueueFlagBits.QueueComputeBit) &&
                flags.HasFlag(VkQueueFlagBits.QueueTransferBit) && transferFamily is null)
                transferFamily = i;
        }
    }

    internal static string ReadAnsi(void* ptr) =>
        Marshal.PtrToStringAnsi((nint)ptr) ?? "";
}
