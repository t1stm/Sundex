using OpenTK.Graphics;
using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan.RayTracing;

internal sealed unsafe class VkRayTracingFunctions
{
    private readonly delegate* unmanaged[Cdecl]<VkDevice, VkAccelerationStructureCreateInfoKHR*, VkAllocationCallbacks*, VkAccelerationStructureKHR*, VkResult> _createAs;
    private readonly delegate* unmanaged[Cdecl]<VkDevice, VkAccelerationStructureKHR, VkAllocationCallbacks*, void> _destroyAs;
    private readonly delegate* unmanaged[Cdecl]<VkDevice, VkAccelerationStructureBuildTypeKHR, VkAccelerationStructureBuildGeometryInfoKHR*, uint*, VkAccelerationStructureBuildSizesInfoKHR*, void> _getBuildSizes;
    private readonly delegate* unmanaged[Cdecl]<VkDevice, VkAccelerationStructureDeviceAddressInfoKHR*, ulong> _getDeviceAddress;
    private readonly delegate* unmanaged[Cdecl]<VkCommandBuffer, uint, VkAccelerationStructureBuildGeometryInfoKHR*, VkAccelerationStructureBuildRangeInfoKHR**, void> _cmdBuildAs;
    private readonly delegate* unmanaged[Cdecl]<VkCommandBuffer, uint, VkAccelerationStructureKHR*, VkQueryType, VkQueryPool, uint, void> _cmdWriteProps;
    private readonly delegate* unmanaged[Cdecl]<VkCommandBuffer, VkCopyAccelerationStructureInfoKHR*, void> _cmdCopyAs;

    private readonly delegate* unmanaged[Cdecl]<VkDevice, VkMicromapCreateInfoEXT*, VkAllocationCallbacks*, VkMicromapEXT*, VkResult> _createMicromap;
    private readonly delegate* unmanaged[Cdecl]<VkDevice, VkMicromapEXT, VkAllocationCallbacks*, void> _destroyMicromap;
    private readonly delegate* unmanaged[Cdecl]<VkDevice, VkAccelerationStructureBuildTypeKHR, VkMicromapBuildInfoEXT*, VkMicromapBuildSizesInfoEXT*, void> _getMicromapBuildSizes;
    private readonly delegate* unmanaged[Cdecl]<VkCommandBuffer, uint, VkMicromapBuildInfoEXT*, void> _cmdBuildMicromaps;

    public bool HasOpacityMicromap { get; }

    public VkRayTracingFunctions(VkDevice device, bool loadOpacityMicromap)
    {
        _createAs = (delegate* unmanaged[Cdecl]<VkDevice, VkAccelerationStructureCreateInfoKHR*, VkAllocationCallbacks*, VkAccelerationStructureKHR*, VkResult>)
            RequireProc(device, "vkCreateAccelerationStructureKHR");
        _destroyAs = (delegate* unmanaged[Cdecl]<VkDevice, VkAccelerationStructureKHR, VkAllocationCallbacks*, void>)
            RequireProc(device, "vkDestroyAccelerationStructureKHR");
        _getBuildSizes = (delegate* unmanaged[Cdecl]<VkDevice, VkAccelerationStructureBuildTypeKHR, VkAccelerationStructureBuildGeometryInfoKHR*, uint*, VkAccelerationStructureBuildSizesInfoKHR*, void>)
            RequireProc(device, "vkGetAccelerationStructureBuildSizesKHR");
        _getDeviceAddress = (delegate* unmanaged[Cdecl]<VkDevice, VkAccelerationStructureDeviceAddressInfoKHR*, ulong>)
            RequireProc(device, "vkGetAccelerationStructureDeviceAddressKHR");
        _cmdBuildAs = (delegate* unmanaged[Cdecl]<VkCommandBuffer, uint, VkAccelerationStructureBuildGeometryInfoKHR*, VkAccelerationStructureBuildRangeInfoKHR**, void>)
            RequireProc(device, "vkCmdBuildAccelerationStructuresKHR");
        _cmdWriteProps = (delegate* unmanaged[Cdecl]<VkCommandBuffer, uint, VkAccelerationStructureKHR*, VkQueryType, VkQueryPool, uint, void>)
            RequireProc(device, "vkCmdWriteAccelerationStructuresPropertiesKHR");
        _cmdCopyAs = (delegate* unmanaged[Cdecl]<VkCommandBuffer, VkCopyAccelerationStructureInfoKHR*, void>)
            RequireProc(device, "vkCmdCopyAccelerationStructureKHR");

        if (loadOpacityMicromap)
        {
            _createMicromap = (delegate* unmanaged[Cdecl]<VkDevice, VkMicromapCreateInfoEXT*, VkAllocationCallbacks*, VkMicromapEXT*, VkResult>)
                RequireProc(device, "vkCreateMicromapEXT");
            _destroyMicromap = (delegate* unmanaged[Cdecl]<VkDevice, VkMicromapEXT, VkAllocationCallbacks*, void>)
                RequireProc(device, "vkDestroyMicromapEXT");
            _getMicromapBuildSizes = (delegate* unmanaged[Cdecl]<VkDevice, VkAccelerationStructureBuildTypeKHR, VkMicromapBuildInfoEXT*, VkMicromapBuildSizesInfoEXT*, void>)
                RequireProc(device, "vkGetMicromapBuildSizesEXT");
            _cmdBuildMicromaps = (delegate* unmanaged[Cdecl]<VkCommandBuffer, uint, VkMicromapBuildInfoEXT*, void>)
                RequireProc(device, "vkCmdBuildMicromapsEXT");
            HasOpacityMicromap = true;
        }
    }

    public VkResult CreateAccelerationStructure(VkDevice device, VkAccelerationStructureCreateInfoKHR* createInfo,
        VkAccelerationStructureKHR* result) => _createAs(device, createInfo, null, result);

    public void DestroyAccelerationStructure(VkDevice device, VkAccelerationStructureKHR handle) =>
        _destroyAs(device, handle, null);

    public void GetBuildSizes(VkDevice device, VkAccelerationStructureBuildTypeKHR buildType,
        VkAccelerationStructureBuildGeometryInfoKHR* buildInfo, uint* maxPrimitiveCounts,
        VkAccelerationStructureBuildSizesInfoKHR* sizeInfo) =>
        _getBuildSizes(device, buildType, buildInfo, maxPrimitiveCounts, sizeInfo);

    public ulong GetDeviceAddress(VkDevice device, VkAccelerationStructureDeviceAddressInfoKHR* info) =>
        _getDeviceAddress(device, info);

    public void CmdBuildAccelerationStructures(VkCommandBuffer cmd, uint infoCount,
        VkAccelerationStructureBuildGeometryInfoKHR* infos, VkAccelerationStructureBuildRangeInfoKHR** rangeInfos) =>
        _cmdBuildAs(cmd, infoCount, infos, rangeInfos);

    public void CmdWriteAccelerationStructuresProperties(VkCommandBuffer cmd, uint count,
        VkAccelerationStructureKHR* structures, VkQueryType queryType, VkQueryPool queryPool, uint firstQuery) =>
        _cmdWriteProps(cmd, count, structures, queryType, queryPool, firstQuery);

    public void CmdCopyAccelerationStructure(VkCommandBuffer cmd, VkCopyAccelerationStructureInfoKHR* info) =>
        _cmdCopyAs(cmd, info);

    public VkResult CreateMicromap(VkDevice device, VkMicromapCreateInfoEXT* createInfo, VkMicromapEXT* result) =>
        _createMicromap(device, createInfo, null, result);

    public void DestroyMicromap(VkDevice device, VkMicromapEXT micromap) =>
        _destroyMicromap(device, micromap, null);

    public void GetMicromapBuildSizes(VkDevice device, VkAccelerationStructureBuildTypeKHR buildType,
        VkMicromapBuildInfoEXT* buildInfo, VkMicromapBuildSizesInfoEXT* sizeInfo) =>
        _getMicromapBuildSizes(device, buildType, buildInfo, sizeInfo);

    public void CmdBuildMicromaps(VkCommandBuffer cmd, uint infoCount, VkMicromapBuildInfoEXT* infos) =>
        _cmdBuildMicromaps(cmd, infoCount, infos);

    private static nint RequireProc(VkDevice device, string name)
    {
        var ptr = VKLoader.GetDeviceProcAddr(device, name);
        if (ptr == nint.Zero)
            throw new InvalidOperationException($"Failed to load required Vulkan ray tracing function '{name}'.");
        return ptr;
    }
}
