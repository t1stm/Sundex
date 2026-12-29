using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.RayTracing;

namespace Sundex.Engine.Backends.Vulkan.RayTracing;

internal sealed unsafe class VkAccelerationStructureResource : IDisposable
{
    private readonly VkGraphicsDevice _vk;
    private readonly BackingSlot[] _slots;
    private int _activeSlot;

    public VkAccelerationStructureResource(VkGraphicsDevice vk, bool isTopLevel)
    {
        _vk = vk;
        IsTopLevel = isTopLevel;
        _slots = new BackingSlot[isTopLevel ? VkGraphicsDevice.FramesInFlight : 1];
        _vk.TrackAccelerationStructure(this);
    }

    public bool IsTopLevel { get; }
    public VkAccelerationStructureKHR Handle => _slots[_activeSlot].Handle;
    public VkBuffer Buffer => _slots[_activeSlot].Buffer;
    public VkMemoryAllocation? Allocation => _slots[_activeSlot].Allocation;
    public ulong DeviceAddress => _slots[_activeSlot].DeviceAddress;
    public ulong SizeBytes => _slots[_activeSlot].SizeBytes;
    public AccelerationStructureFlags BuildFlags { get; set; }
    public int LastInstanceCount { get; set; } = -1;
    public long LastUpdateFrame { get; set; } = long.MinValue / 2;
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

    public void MarkUsed() => _slots[_activeSlot].LastUsedFrame = _vk.FrameCounter;

    public void EnsureAllocated(ulong requiredSize, bool forceReallocate = false)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var size = Math.Max(256UL, requiredSize);

        if (IsTopLevel)
        {
            var safeFrame = _vk.FrameCounter - VkGraphicsDevice.FramesInFlight;
            var slot = AcquireTopLevelSlot(safeFrame);
            _activeSlot = slot;
            ref var target = ref _slots[slot];
            if (!forceReallocate && target.Handle != VkAccelerationStructureKHR.Zero && target.SizeBytes >= size &&
                target.LastUsedFrame <= safeFrame)
            {
                target.LastUsedFrame = _vk.FrameCounter;
                return;
            }

            var (newHandle, newBuf, newAlloc, newAddr) = CreateBacking(_vk, isTopLevel: true, size);
            var oldHandle = target.Handle;
            var oldBuf = target.Buffer;
            var oldAlloc = target.Allocation;

            target = new BackingSlot
            {
                Handle = newHandle,
                Buffer = newBuf,
                Allocation = newAlloc,
                DeviceAddress = newAddr,
                SizeBytes = size,
                LastUsedFrame = _vk.FrameCounter
            };
            IsCompacted = false;
            CompactionRequested = false;

            RetireParts(oldHandle, oldBuf, oldAlloc);
            return;
        }

        ref var blasSlot = ref _slots[0];
        if (!forceReallocate && blasSlot.Handle != VkAccelerationStructureKHR.Zero && blasSlot.SizeBytes >= size && !IsCompacted)
            return;

        var (handle, buf, alloc, addr) = CreateBacking(_vk, isTopLevel: false, size);
        var prevHandle = blasSlot.Handle;
        var prevBuf = blasSlot.Buffer;
        var prevAlloc = blasSlot.Allocation;

        blasSlot = new BackingSlot
        {
            Handle = handle,
            Buffer = buf,
            Allocation = alloc,
            DeviceAddress = addr,
            SizeBytes = size,
            LastUsedFrame = _vk.FrameCounter
        };
        IsCompacted = false;
        CompactionRequested = false;

        RetireParts(prevHandle, prevBuf, prevAlloc);
    }

    private int AcquireTopLevelSlot(long safeFrame)
    {
        if (!HasBeenBuilt) return 0;
        var next = (_activeSlot + 1) % _slots.Length;
        if (_slots[next].Handle == VkAccelerationStructureKHR.Zero || _slots[next].LastUsedFrame <= safeFrame)
            return next;
        for (var i = 0; i < _slots.Length; i++)
        {
            if (i != _activeSlot && _slots[i].LastUsedFrame <= safeFrame)
                return i;
        }
        return next;
    }

    public void ReplaceWithCompacted(
        VkAccelerationStructureKHR newHandle,
        VkBuffer newBuffer,
        VkMemoryAllocation newAllocation,
        ulong compactedSize,
        ulong newDeviceAddress)
    {
        ref var slot = ref _slots[_activeSlot];
        var oldHandle = slot.Handle;
        var oldBuf = slot.Buffer;
        var oldAlloc = slot.Allocation;

        slot = new BackingSlot
        {
            Handle = newHandle,
            Buffer = newBuffer,
            Allocation = newAllocation,
            DeviceAddress = newDeviceAddress,
            SizeBytes = compactedSize,
            LastUsedFrame = _vk.FrameCounter
        };
        IsCompacted = true;
        CompactionRequested = false;

        RetireParts(oldHandle, oldBuf, oldAlloc);
    }

    internal static (VkAccelerationStructureKHR Handle, VkBuffer Buffer, VkMemoryAllocation Allocation, ulong DeviceAddress)
        CreateBacking(VkGraphicsDevice vk, bool isTopLevel, ulong size)
    {
        size = Math.Max(256UL, size);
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
        // Acceleration structure buffers require 256-byte base alignment (VUID-VkAccelerationStructureCreateInfoKHR-offset-03734).
        var alloc = vk.Allocator!.AllocateBuffer(buf, MemoryPlacement.Device, deviceAddress: true, minAlignment: 256UL);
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

        for (var i = 0; i < _slots.Length; i++)
        {
            var handle = _slots[i].Handle;
            var buffer = _slots[i].Buffer;
            var alloc = _slots[i].Allocation;
            _slots[i] = default;
            RetireParts(handle, buffer, alloc);
        }
    }

    private struct BackingSlot
    {
        public VkAccelerationStructureKHR Handle;
        public VkBuffer Buffer;
        public VkMemoryAllocation? Allocation;
        public ulong DeviceAddress;
        public ulong SizeBytes;
        public long LastUsedFrame;
    }
}
