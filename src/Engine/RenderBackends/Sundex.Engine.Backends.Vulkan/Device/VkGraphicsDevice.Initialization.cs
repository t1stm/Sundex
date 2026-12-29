using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Backends.Vulkan.RayTracing;
using Sundex.Engine.Renderer.Debug;
using Sundex.Reactive;

namespace Sundex.Engine.Backends.Vulkan;

public unsafe partial class VkGraphicsDevice
{
    internal void Initialize()
    {
        _window.LoadVulkan();

        DisabledFeatures = SundexEnvironment.DisabledFeatures;
        CreateInstance();
        _surface = _window.CreateSurface(_instance);

        if (!VkPhysicalDeviceSelector.TrySelect(_instance, _surface, _requirements, DisabledFeatures,
                out var candidate, out var reason))
        {
            throw new NotSupportedException($"No suitable Vulkan device: {reason}");
        }

        PhysicalDevice = candidate.Device;
        GraphicsFamily = candidate.GraphicsFamily;
        _usesSubmitFences = NeedsSubmitFences(candidate.Device);
        // Only on request, as resources that two queues share can cost older GPUs their image compression.
        HasAsyncComputeQueue = candidate.ComputeFamily.HasValue && !_usesSubmitFences && !DisabledFeatures.Contains("async-compute")
                               && (_requirements.HasFlag(DeviceRequirements.AsyncCompute) || SundexEnvironment.AsyncCompute);
        ComputeFamily = HasAsyncComputeQueue ? candidate.ComputeFamily!.Value : GraphicsFamily;
        GraphicsSupportsTimestamps = candidate.GraphicsSupportsTimestamps;
        ComputeSupportsTimestamps = HasAsyncComputeQueue && candidate.ComputeSupportsTimestamps;
        HasTransferQueue = candidate.TransferFamily.HasValue && !DisabledFeatures.Contains("transfer-queue");
        TransferFamily = HasTransferQueue ? candidate.TransferFamily!.Value : GraphicsFamily;
        IsVulkan14 = candidate.Is14;
        SupportsDivisor = candidate.SupportsDivisor;
        SupportsInt64 = candidate.SupportsInt64;
        PoolsDescriptors = !candidate.SupportsPushDescriptors;
        SamplesBlocks = candidate.SupportsBlockCompression;
        SupportsMemoryBudget = candidate.Extensions.Contains("VK_EXT_memory_budget");

        CreateDevice(candidate);
        ReadDeviceProperties(candidate);
        CreateTimelineSemaphores();
        CreateCommandResources();

        SetAllocator(new VkMemoryAllocator(this, _logger));
        if (SupportsAccelerationStructure)
        {
            RayTracing = new VkRayTracingFunctions(_device, OpacityMicromapEnabled);
            AsScratchPool = new VkAsScratchPool(this);
            // Mesa Turnip's bvh/copy.comp copies tu_accel_struct_header without relocating bvh_ptr to the
            // destination address, so once the source BLAS is retired and reused, tracing the compacted BLAS
            // follows a dangling pointer and hangs the GPU.
            if (!IsMesaTurnip(PhysicalDevice) && !DisabledFeatures.Contains("blas-compaction"))
                BlasCompactor = new VkBlasCompactor(this);
        }
        CreateSamplers();
        Bindless = _requirements.HasFlag(DeviceRequirements.Renderer3D) ? new VkBindless(this) : null;
        _pipelineCache = new VkPipelineCacheStore(this, _logger);
        Pipelines = new VkPipelineManager(this, _pipelineCache);
        Swapchain = new VkSwapchain(PhysicalDevice, _device, _surface, Capabilities.HdrOutput, HasHdrMetadata);
        _commands = new VkCommandList(this, _logger);
        RenderGraph = new VkRenderGraph(this, _logger);
        if (_marksPasses) PassMarks = new VkPassMarks(this);
    }

    private void CreateInstance()
    {
        var validation = SundexEnvironment.VulkanValidation;

        var loaderVersion = Vk.MAKE_API_VERSION(0, 1, 0, 0);
        Vk.EnumerateInstanceVersion(&loaderVersion);
        var apiVersion = loaderVersion >= Vk.MAKE_API_VERSION(0, 1, 4, 0)
            ? Vk.MAKE_API_VERSION(0, 1, 4, 0)
            : Vk.MAKE_API_VERSION(0, 1, 3, 0);

        var instanceExts = new List<string>(_window.InstanceExtensions);
        var instanceLayers = new List<string>();
        if (SundexEnvironment.Hdr == true && HasInstanceExtension("VK_EXT_swapchain_colorspace"))
            instanceExts.Add("VK_EXT_swapchain_colorspace");

        if (SundexDevelopment.Enabled)
        {
            if (HasInstanceExtension("VK_EXT_debug_utils"))
            {
                instanceExts.Add("VK_EXT_debug_utils");
                SupportsDebugUtils = true;
            }
            if (HasInstanceLayer("VK_LAYER_KHRONOS_validation"))
                instanceLayers.Add("VK_LAYER_KHRONOS_validation");
        }

        var appName = Marshal.StringToHGlobalAnsi("Sundex");
        var engineName = Marshal.StringToHGlobalAnsi("Sundex");
        var extPtrs = instanceExts.Select(Marshal.StringToHGlobalAnsi).ToArray();
        var layerPtrs = instanceLayers.Select(Marshal.StringToHGlobalAnsi).ToArray();

        try
        {
            var appInfo = new VkApplicationInfo
            {
                sType = VkStructureType.StructureTypeApplicationInfo,
                pApplicationName = (byte*)appName,
                applicationVersion = 1,
                pEngineName = (byte*)engineName,
                engineVersion = 1,
                apiVersion = apiVersion
            };

            delegate* unmanaged[Cdecl]<VkDebugUtilsMessageSeverityFlagBitsEXT, VkDebugUtilsMessageTypeFlagBitsEXT,
                VkDebugUtilsMessengerCallbackDataEXT*, void*, int> cb = &DebugCallback;

            var debugCreateInfo = new VkDebugUtilsMessengerCreateInfoEXT
            {
                sType = VkStructureType.StructureTypeDebugUtilsMessengerCreateInfoExt,
                messageSeverity = VkDebugUtilsMessageSeverityFlagBitsEXT.DebugUtilsMessageSeverityWarningBitExt
                                | VkDebugUtilsMessageSeverityFlagBitsEXT.DebugUtilsMessageSeverityErrorBitExt
                                | VkDebugUtilsMessageSeverityFlagBitsEXT.DebugUtilsMessageSeverityInfoBitExt,
                messageType = VkDebugUtilsMessageTypeFlagBitsEXT.DebugUtilsMessageTypeGeneralBitExt
                            | VkDebugUtilsMessageTypeFlagBitsEXT.DebugUtilsMessageTypeValidationBitExt
                            | VkDebugUtilsMessageTypeFlagBitsEXT.DebugUtilsMessageTypePerformanceBitExt,
                pfnUserCallback = cb,
                pUserData = (void*)GCHandle.ToIntPtr(_selfHandle)
            };

            var enables = new List<VkValidationFeatureEnableEXT>();
            if (validation.Contains("sync"))
                enables.Add(VkValidationFeatureEnableEXT.ValidationFeatureEnableSynchronizationValidationExt);
            if (validation.Contains("gpu"))
                enables.Add(VkValidationFeatureEnableEXT.ValidationFeatureEnableGpuAssistedExt);

            var enableArr = enables.ToArray();
            fixed (nint* pExts = extPtrs)
            fixed (nint* pLayers = layerPtrs)
            fixed (VkValidationFeatureEnableEXT* pEnables = enableArr)
            {
                var valFeatures = new VkValidationFeaturesEXT
                {
                    sType = VkStructureType.StructureTypeValidationFeaturesExt,
                    pNext = SupportsDebugUtils ? &debugCreateInfo : null,
                    enabledValidationFeatureCount = (uint)enableArr.Length,
                    pEnabledValidationFeatures = pEnables
                };

                void* pNext = enableArr.Length > 0
                    ? &valFeatures
                    : SupportsDebugUtils ? &debugCreateInfo : null;

                var instInfo = new VkInstanceCreateInfo
                {
                    sType = VkStructureType.StructureTypeInstanceCreateInfo,
                    pNext = pNext,
                    pApplicationInfo = &appInfo,
                    enabledLayerCount = (uint)layerPtrs.Length,
                    ppEnabledLayerNames = (byte**)pLayers,
                    enabledExtensionCount = (uint)extPtrs.Length,
                    ppEnabledExtensionNames = (byte**)pExts
                };
                fixed (VkInstance* pInst = &_instance)
                    Check(Vk.CreateInstance(&instInfo, null, pInst), "vkCreateInstance");
            }

            VkInstances.Register(_instance);

            if (!SupportsDebugUtils) return;
            fixed (VkDebugUtilsMessengerEXT* pMsg = &_debugMessenger)
                Check(Vk.CreateDebugUtilsMessengerEXT(_instance, &debugCreateInfo, null, pMsg),
                    "vkCreateDebugUtilsMessengerEXT");
            RenderMarker.Sink = _markerSink;
        }
        finally
        {
            Marshal.FreeHGlobal(appName);
            Marshal.FreeHGlobal(engineName);
            foreach (var p in extPtrs) Marshal.FreeHGlobal(p);
            foreach (var p in layerPtrs) Marshal.FreeHGlobal(p);
        }
    }

    private void ReadDeviceProperties(PhysicalDeviceCandidate candidate)
    {
        var props = candidate.Properties;
        VendorId = props.vendorID;
        DeviceId = props.deviceID;
        DriverVersion = props.driverVersion;
        MinUniformBufferOffsetAlignment = Math.Max(16UL, props.limits.minUniformBufferOffsetAlignment);
        TimestampPeriod = props.limits.timestampPeriod;
        MaxVertexInputBindings = props.limits.maxVertexInputBindings;

        if (SupportsAccelerationStructure)
        {
            var asProps = new VkPhysicalDeviceAccelerationStructurePropertiesKHR
            {
                sType = VkStructureType.StructureTypePhysicalDeviceAccelerationStructurePropertiesKhr
            };
            var props2 = new VkPhysicalDeviceProperties2
            {
                sType = VkStructureType.StructureTypePhysicalDeviceProperties2,
                pNext = &asProps
            };
            Vk.GetPhysicalDeviceProperties2(PhysicalDevice, &props2);
            MinAsScratchOffsetAlignment = asProps.minAccelerationStructureScratchOffsetAlignment;
            MaxGeometryCount = asProps.maxGeometryCount;
            MaxInstanceCount = asProps.maxInstanceCount;
        }

        var rateProps = new VkPhysicalDeviceFragmentShadingRatePropertiesKHR
        {
            sType = VkStructureType.StructureTypePhysicalDeviceFragmentShadingRatePropertiesKhr
        };
        if (ShadingRateEnabled)
        {
            var props2 = new VkPhysicalDeviceProperties2
            {
                sType = VkStructureType.StructureTypePhysicalDeviceProperties2,
                pNext = &rateProps
            };
            Vk.GetPhysicalDeviceProperties2(PhysicalDevice, &props2);
        }

        var hdr = SundexEnvironment.Hdr == true && VkSwapchain.FindHdrFormat(VkSwapchain.SurfaceFormats(PhysicalDevice, _surface)) is not null;
        if (SundexEnvironment.Hdr == true && !hdr)
            _logger.Warning("SUNDEX_HDR is ignored: the desktop offers this window no HDR10 format.");

        Capabilities = new DeviceCapabilities
        {
            Vendor = $"0x{props.vendorID:X4}",
            Renderer = candidate.Name,
            Version = $"Vulkan {VulkanBackend.FormatVersion(props.apiVersion)}",
            MaxTexture2DSize = (int)props.limits.maxImageDimension2D,
            MaxTexture2DLayers = (int)props.limits.maxImageArrayLayers,
            SupportsCompute = true,
            SupportsDebug = SupportsDebugUtils,
            Supports3D = _requirements.HasFlag(DeviceRequirements.Renderer3D),
            SupportsMeshShaders = MeshShadersEnabled,
            SupportsPrimitiveId = PrimitiveIdEnabled,
            SupportsSampleShading = SampleShadingEnabled,
            SupportsMultisampledIds = props.limits.standardSampleLocations != 0 && CanMultisample(VkFormat.FormatR32g32Uint),
            SupportsTaskShaders = MeshShadersEnabled && !DisabledFeatures.Contains("task-shader"),
            SupportsRayQuery = RayQueryEnabled,
            SupportsAsyncCompute = HasAsyncComputeQueue,
            SupportsAccelerationStructure = SupportsAccelerationStructure,
            SupportsOpacityMicromap = OpacityMicromapEnabled,
            ComputeSubgroupSize = PickComputeSubgroupSize(),
            // ponytail: square texels, which every known GPU has; pass both sides if one turns up without.
            ShadingRateTexelSize = (int)rateProps.minFragmentShadingRateAttachmentTexelSize.width,
            ShadingRateMaxSamples = (int)rateProps.maxFragmentShadingRateRasterizationSamples,
            HdrOutput = hdr
        };

        _logger.Information("Vulkan device: {Renderer} ({Version}), 1.4={Is14}, divisor={Divisor}, budget={Budget}, taskShaders={TaskShaders}, rayQuery={RayQuery}, omm={Omm}, wave={Wave}, shadingRate={ShadingRate}, pushDescriptors={PushDescriptors}, blockCompression={BlockCompression}",
            Capabilities.Renderer, Capabilities.Version, candidate.Is14, SupportsDivisor, SupportsMemoryBudget, Capabilities.SupportsTaskShaders, RayQueryEnabled, OpacityMicromapEnabled, Capabilities.ComputeSubgroupSize, ShadingRateEnabled, !PoolsDescriptors, SamplesBlocks);
    }

    // Whether color targets of the format can have 4 samples that shaders read, created as VkTextureResource does.
    private bool CanMultisample(VkFormat format)
    {
        VkImageFormatProperties properties;
        var result = Vk.GetPhysicalDeviceImageFormatProperties(PhysicalDevice, format, VkImageType.ImageType2D, VkImageTiling.ImageTilingOptimal,
            VkImageUsageFlagBits.ImageUsageColorAttachmentBit | VkImageUsageFlagBits.ImageUsageSampledBit
            | VkImageUsageFlagBits.ImageUsageTransferSrcBit | VkImageUsageFlagBits.ImageUsageTransferDstBit, 0, &properties);
        return result == VkResult.Success && properties.sampleCounts.HasFlag(VkSampleCountFlagBits.SampleCount4Bit);
    }

    private int PickComputeSubgroupSize()
    {
        if (!SubgroupSizeControlEnabled) return 0;
        var props13 = new VkPhysicalDeviceVulkan13Properties
        {
            sType = VkStructureType.StructureTypePhysicalDeviceVulkan13Properties
        };
        var props = new VkPhysicalDeviceProperties2
        {
            sType = VkStructureType.StructureTypePhysicalDeviceProperties2,
            pNext = &props13
        };
        Vk.GetPhysicalDeviceProperties2(PhysicalDevice, &props);
        if (!props13.requiredSubgroupSizeStages.HasFlag(VkShaderStageFlagBits.ShaderStageComputeBit)) return 0;

        if (props13.maxSubgroupSize >= 64 && props13.minSubgroupSize <= 64 && !DisabledFeatures.Contains("wave64")) return 64;
        return props13.maxSubgroupSize >= 32 && props13.minSubgroupSize <= 32 ? 32 : 0;
    }

    private void CreateTimelineSemaphores()
    {
        var semTypeInfo = new VkSemaphoreTypeCreateInfo
        {
            sType = VkStructureType.StructureTypeSemaphoreTypeCreateInfo,
            semaphoreType = VkSemaphoreType.SemaphoreTypeTimeline,
            initialValue = 0
        };
        var semInfo = new VkSemaphoreCreateInfo
        {
            sType = VkStructureType.StructureTypeSemaphoreCreateInfo,
            pNext = &semTypeInfo
        };
        fixed (VkSemaphore* pTl = &_timeline)
            Check(Vk.CreateSemaphore(_device, &semInfo, null, pTl), "vkCreateSemaphore(timeline)");
        fixed (VkSemaphore* pCtl = &_computeTimeline)
            Check(Vk.CreateSemaphore(_device, &semInfo, null, pCtl), "vkCreateSemaphore(computeTimeline)");
        fixed (VkSemaphore* pTtl = &_transferTimeline)
            Check(Vk.CreateSemaphore(_device, &semInfo, null, pTtl), "vkCreateSemaphore(transferTimeline)");
    }

    private void CreateCommandResources()
    {
        for (var i = 0; i < FramesInFlight; i++)
            _frames[i] = new FrameSlot(_device, GraphicsFamily, ComputeFamily, SupportsAccelerationStructure);

        var tPoolInfo = new VkCommandPoolCreateInfo
        {
            sType = VkStructureType.StructureTypeCommandPoolCreateInfo,
            flags = VkCommandPoolCreateFlagBits.CommandPoolCreateResetCommandBufferBit,
            queueFamilyIndex = TransferFamily
        };
        fixed (VkCommandPool* pTp = &_transferPool)
            Check(Vk.CreateCommandPool(_device, &tPoolInfo, null, pTp), "vkCreateCommandPool(transfer)");
    }

    private void CreateSamplers()
    {
        for (var i = 0; i < _samplers.Length; i++)
            _samplers[i] = CreateSampler((Sampler)i);
    }

    private VkSampler CreateSampler(Sampler s)
    {
        {
            var filter = s == Sampler.NearestClamp ? VkFilter.FilterNearest : VkFilter.FilterLinear;
            var mipMode = s is Sampler.LinearMipmapClamp or Sampler.LinearMipmapRepeat or Sampler.AnisotropicRepeat or Sampler.MinReduction
                ? VkSamplerMipmapMode.SamplerMipmapModeLinear
                : VkSamplerMipmapMode.SamplerMipmapModeNearest;
            var addr = s switch
            {
                Sampler.LinearMipmapRepeat or Sampler.AnisotropicRepeat => VkSamplerAddressMode.SamplerAddressModeRepeat,
                Sampler.ShadowCompare => VkSamplerAddressMode.SamplerAddressModeClampToBorder,
                _ => VkSamplerAddressMode.SamplerAddressModeClampToEdge
            };

            var reduction = new VkSamplerReductionModeCreateInfo
            {
                sType = VkStructureType.StructureTypeSamplerReductionModeCreateInfo,
                reductionMode = VkSamplerReductionMode.SamplerReductionModeMin
            };

            var info = new VkSamplerCreateInfo
            {
                sType = VkStructureType.StructureTypeSamplerCreateInfo,
                pNext = s == Sampler.MinReduction && _requirements.HasFlag(DeviceRequirements.Renderer3D) ? &reduction : null,
                magFilter = filter,
                minFilter = filter,
                mipmapMode = mipMode,
                addressModeU = addr,
                addressModeV = addr,
                addressModeW = addr,
                anisotropyEnable = s == Sampler.AnisotropicRepeat ? 1 : 0,
                maxAnisotropy = s == Sampler.AnisotropicRepeat ? 16.0f : 1.0f,
                compareEnable = s == Sampler.ShadowCompare ? 1 : 0,
                compareOp = VkCompareOp.CompareOpGreaterOrEqual,
                borderColor = VkBorderColor.BorderColorFloatOpaqueBlack,
                maxLod = mipMode == VkSamplerMipmapMode.SamplerMipmapModeLinear ? 16.0f : 0.0f,
                mipLodBias = s == Sampler.AnisotropicRepeat ? _appliedMipLodBias : 0f
            };
            VkSampler sampler;
            Check(Vk.CreateSampler(_device, &info, null, &sampler), "vkCreateSampler");
            return sampler;
        }
    }

    /// <summary>Rebuilds the biased sampler when <see cref="MipLodBias" /> has changed. Runs before a frame records.</summary>
    private void ApplyMipLodBias()
    {
        if (MathF.Abs(MipLodBias - _appliedMipLodBias) < 1e-3f) return;
        // Command buffers in flight and the bindless set still reference the old sampler.
        Vk.DeviceWaitIdle(_device);
        _appliedMipLodBias = MipLodBias;
        const Sampler biased = Sampler.AnisotropicRepeat;
        var old = _samplers[(int)biased];
        _samplers[(int)biased] = CreateSampler(biased);
        Bindless?.UpdateSampler(biased);
        Vk.DestroySampler(_device, old, null);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DebugCallback(
        VkDebugUtilsMessageSeverityFlagBitsEXT severity,
        VkDebugUtilsMessageTypeFlagBitsEXT types,
        VkDebugUtilsMessengerCallbackDataEXT* data,
        void* userData)
    {
        if (userData == null) return 0;
        var handle = GCHandle.FromIntPtr((nint)userData);
        if (handle.Target is not VkGraphicsDevice dev) return 0;

        var msg = Marshal.PtrToStringAnsi((nint)data->pMessage) ?? "";
        if (severity.HasFlag(VkDebugUtilsMessageSeverityFlagBitsEXT.DebugUtilsMessageSeverityErrorBitExt))
            dev._logger.Warning("[VK] {Message}", msg);
        else
            dev._logger.Debug("[VK {Severity}] {Message}", severity, msg);
        return 0;
    }

    private static bool HasInstanceExtension(string name)
    {
        uint count = 0;
        Vk.EnumerateInstanceExtensionProperties(null, &count, null);
        var props = new VkExtensionProperties[count];
        fixed (VkExtensionProperties* p = props)
            Vk.EnumerateInstanceExtensionProperties(null, &count, p);
        for (var i = 0; i < count; i++)
        {
            fixed (VkExtensionProperties* pExt = &props[i])
                if (Marshal.PtrToStringAnsi((nint)(&pExt->extensionName)) == name)
                    return true;
        }
        return false;
    }

    private static bool HasInstanceLayer(string name)
    {
        uint count = 0;
        Vk.EnumerateInstanceLayerProperties(&count, null);
        var props = new VkLayerProperties[count];
        fixed (VkLayerProperties* p = props)
            Vk.EnumerateInstanceLayerProperties(&count, p);
        for (var i = 0; i < count; i++)
        {
            fixed (VkLayerProperties* pLay = &props[i])
                if (Marshal.PtrToStringAnsi((nint)(&pLay->layerName)) == name)
                    return true;
        }
        return false;
    }
}
