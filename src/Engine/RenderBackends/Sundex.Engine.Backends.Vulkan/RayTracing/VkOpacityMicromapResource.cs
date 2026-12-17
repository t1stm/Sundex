using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Backends.Vulkan.RayTracing;

/// <summary>Vulkan backing for optional VK_EXT_opacity_micromap resources.</summary>
internal sealed unsafe class VkOpacityMicromapResource : IDisposable
{
    private readonly VkGraphicsDevice _vk;

    public VkOpacityMicromapResource(VkGraphicsDevice vk)
    {
        _vk = vk;
        _vk.TrackOpacityMicromap(this);
    }

    public VkMicromapEXT Handle { get; private set; }
    public VkBuffer Buffer { get; private set; }
    public VkMemoryAllocation? Allocation { get; private set; }
    public ulong SizeBytes { get; private set; }
    public bool IsDisposed { get; private set; }

    public void EnsureAllocated(ulong requiredSize)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (!_vk.OpacityMicromapEnabled || _vk.RayTracing is not { HasOpacityMicromap: true } rt)
            throw new NotSupportedException("VK_EXT_opacity_micromap is not enabled on this device.");

        var size = Math.Max(256UL, requiredSize);
        if (Handle != VkMicromapEXT.Zero && SizeBytes >= size) return;

        var bufInfo = new VkBufferCreateInfo
        {
            sType = VkStructureType.StructureTypeBufferCreateInfo,
            size = size,
            usage = VkBufferUsageFlagBits.BufferUsageMicromapStorageBitExt
                    | VkBufferUsageFlagBits.BufferUsageShaderDeviceAddressBit,
            sharingMode = VkSharingMode.SharingModeExclusive
        };

        VkBuffer buf;
        VkGraphicsDevice.Check(Vk.CreateBuffer(_vk.Device, &bufInfo, null, &buf), "vkCreateBuffer(micromap)");
        var alloc = _vk.Allocator!.AllocateBuffer(buf, MemoryPlacement.Device, deviceAddress: true);
        VkGraphicsDevice.Check(Vk.BindBufferMemory(_vk.Device, buf, alloc.Memory, alloc.Offset),
            "vkBindBufferMemory(micromap)");

        var createInfo = new VkMicromapCreateInfoEXT
        {
            sType = VkStructureType.StructureTypeMicromapCreateInfoExt,
            buffer = buf,
            offset = 0,
            size = size,
            type = VkMicromapTypeEXT.MicromapTypeOpacityMicromapExt
        };

        VkMicromapEXT handle;
        var res = rt.CreateMicromap(_vk.Device, &createInfo, &handle);
        if (res != VkResult.Success)
        {
            Vk.DestroyBuffer(_vk.Device, buf, null);
            _vk.Allocator.Free(alloc);
            VkGraphicsDevice.Check(res, "vkCreateMicromapEXT");
        }

        var oldHandle = Handle;
        var oldBuf = Buffer;
        var oldAlloc = Allocation;

        Handle = handle;
        Buffer = buf;
        Allocation = alloc;
        SizeBytes = size;

        RetireParts(oldHandle, oldBuf, oldAlloc);
    }

    private void RetireParts(VkMicromapEXT handle, VkBuffer buffer, VkMemoryAllocation? alloc)
    {
        if (handle == VkMicromapEXT.Zero && buffer == VkBuffer.Zero) return;
        _vk.Retire(() =>
        {
            if (handle != VkMicromapEXT.Zero)
                _vk.RayTracing?.DestroyMicromap(_vk.Device, handle);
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
        _vk.UntrackOpacityMicromap(this);

        var handle = Handle;
        var buffer = Buffer;
        var alloc = Allocation;
        Handle = VkMicromapEXT.Zero;
        Buffer = VkBuffer.Zero;
        Allocation = null;
        SizeBytes = 0;

        RetireParts(handle, buffer, alloc);
    }
}
