using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;

namespace Sundex.Engine.Backends.Vulkan.RayTracing;

internal sealed unsafe class VkAccelerationStructureResource : IDisposable
{
    private readonly VkGraphicsDevice _vk;

    public VkAccelerationStructureResource(VkGraphicsDevice vk, bool isTopLevel)
    {
        _vk = vk;
        IsTopLevel = isTopLevel;
        _vk.TrackAccelerationStructure(this);
    }

    public bool IsTopLevel { get; }
    public VkAccelerationStructureKHR Handle { get; private set; }
    public VkBuffer Buffer { get; private set; }
    public VkMemoryAllocation? Allocation { get; private set; }
    public ulong DeviceAddress { get; private set; }
    public ulong SizeBytes { get; private set; }
    public AccelerationStructureFlags BuildFlags { get; set; }
    public int LastInstanceCount { get; set; } = -1;
    public bool HasBeenBuilt { get; set; }

    /// <summary>How many times it's been built. A compacted size only fits the build it was measured on.</summary>
    public int BuildCount { get; private set; }
    public bool IsCompacted { get; private set; }
    public bool CompactionRequested { get; set; }
    public bool IsDisposed { get; private set; }

    /// <summary>Notes a new build, which makes a pending compaction's size stale, so it can be asked for again.</summary>
    public void MarkBuilt()
    {
        HasBeenBuilt = true;
        BuildCount++;
        CompactionRequested = false;
    }

    public void EnsureAllocated(ulong requiredSize, bool forceReallocateIfCompacted = false)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var size = Math.Max(256UL, requiredSize);
        if (Handle != VkAccelerationStructureKHR.Zero && SizeBytes >= size &&
            (!forceReallocateIfCompacted || !IsCompacted))
            return;

        var (newHandle, newBuf, newAlloc, newAddr) = CreateBacking(_vk, IsTopLevel, size);

        var oldHandle = Handle;
        var oldBuf = Buffer;
        var oldAlloc = Allocation;

        Handle = newHandle;
        Buffer = newBuf;
        Allocation = newAlloc;
        DeviceAddress = newAddr;
        SizeBytes = size;
        IsCompacted = false;
        CompactionRequested = false;

        RetireParts(oldHandle, oldBuf, oldAlloc);
    }

    public void ReplaceWithCompacted(
        VkAccelerationStructureKHR newHandle,
        VkBuffer newBuffer,
        VkMemoryAllocation newAllocation,
        ulong compactedSize,
        ulong newDeviceAddress)
    {
        var oldHandle = Handle;
        var oldBuf = Buffer;
        var oldAlloc = Allocation;

        Handle = newHandle;
        Buffer = newBuffer;
        Allocation = newAllocation;
        DeviceAddress = newDeviceAddress;
        SizeBytes = compactedSize;
        IsCompacted = true;
        CompactionRequested = false;

        RetireParts(oldHandle, oldBuf, oldAlloc);
    }

    internal static (VkAccelerationStructureKHR Handle, VkBuffer Buffer, VkMemoryAllocation Allocation, ulong DeviceAddress)
        CreateBacking(VkGraphicsDevice vk, bool isTopLevel, ulong size)
    {
        var bufInfo = new VkBufferCreateInfo
        {
            sType = VkStructureType.StructureTypeBufferCreateInfo,
            size = size,
            usage = VkBufferUsageFlagBits.BufferUsageAccelerationStructureStorageBitKhr
                    | VkBufferUsageFlagBits.BufferUsageShaderDeviceAddressBit,
            sharingMode = VkSharingMode.SharingModeExclusive
        };

        VkBuffer buf;
        VkGraphicsDevice.Check(Vk.CreateBuffer(vk.Device, &bufInfo, null, &buf), "vkCreateBuffer(as)");
        var alloc = vk.Allocator!.AllocateBuffer(buf, MemoryPlacement.Device, deviceAddress: true);
        VkGraphicsDevice.Check(Vk.BindBufferMemory(vk.Device, buf, alloc.Memory, alloc.Offset),
            "vkBindBufferMemory(as)");

        var createInfo = new VkAccelerationStructureCreateInfoKHR
        {
            sType = VkStructureType.StructureTypeAccelerationStructureCreateInfoKhr,
            buffer = buf,
            offset = 0,
            size = size,
            type = isTopLevel
                ? VkAccelerationStructureTypeKHR.AccelerationStructureTypeTopLevelKhr
                : VkAccelerationStructureTypeKHR.AccelerationStructureTypeBottomLevelKhr
        };

        VkAccelerationStructureKHR handle;
        var res = vk.RayTracing!.CreateAccelerationStructure(vk.Device, &createInfo, &handle);
        if (res != VkResult.Success)
        {
            Vk.DestroyBuffer(vk.Device, buf, null);
            vk.Allocator.Free(alloc);
            VkGraphicsDevice.Check(res, "vkCreateAccelerationStructureKHR");
        }

        var addrInfo = new VkAccelerationStructureDeviceAddressInfoKHR
        {
            sType = VkStructureType.StructureTypeAccelerationStructureDeviceAddressInfoKhr,
            accelerationStructure = handle
        };
        var addr = vk.RayTracing.GetDeviceAddress(vk.Device, &addrInfo);
        return (handle, buf, alloc, addr);
    }

    private void RetireParts(VkAccelerationStructureKHR handle, VkBuffer buffer, VkMemoryAllocation? alloc)
    {
        if (handle == VkAccelerationStructureKHR.Zero && buffer == VkBuffer.Zero) return;
        _vk.Retire(() =>
        {
            if (handle != VkAccelerationStructureKHR.Zero)
                _vk.RayTracing?.DestroyAccelerationStructure(_vk.Device, handle);
            if (buffer != VkBuffer.Zero)
                Vk.DestroyBuffer(_vk.Device, buffer, null);
            if (alloc is not null)
                _vk.Allocator?.Free(alloc);
        });
    }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        _vk.UntrackAccelerationStructure(this);

        var handle = Handle;
        var buffer = Buffer;
        var alloc = Allocation;
        Handle = VkAccelerationStructureKHR.Zero;
        Buffer = VkBuffer.Zero;
        Allocation = null;
        DeviceAddress = 0;
        SizeBytes = 0;

        RetireParts(handle, buffer, alloc);
    }
}
