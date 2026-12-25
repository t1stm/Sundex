using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Backends.Vulkan.RayTracing;

/// <summary>
///     Per-frame-slot device-local bump allocator for acceleration structure build/update scratch memory.
///     Lazily allocates each slot on first RT use and emits an AS_BUILD -> AS_BUILD barrier if a single frame wraps around.
/// </summary>
internal sealed unsafe class VkAsScratchPool : IDisposable
{
    private const ulong InitialChunkSize = 16UL * 1024 * 1024;
    private readonly VkGraphicsDevice _vk;
    private readonly ulong _alignment;
    private readonly ScratchSlot[] _slots = new ScratchSlot[VkGraphicsDevice.FramesInFlight];
    private int _activeSlot;
    private bool _disposed;

    public VkAsScratchPool(VkGraphicsDevice vk)
    {
        _vk = vk;
        _alignment = Math.Max(256UL, Math.Max(1UL, vk.MinAsScratchOffsetAlignment));
    }

    public void BeginFrame(int frameSlot)
    {
        _activeSlot = frameSlot;
        _slots[frameSlot].Offset = 0;
    }

    public ulong Allocate(VkCommandBuffer cmd, ulong requiredSize)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var size = Math.Max(256UL, requiredSize);
        ref var slot = ref _slots[_activeSlot];

        // Grow backing buffer if a single build exceeds current capacity (including base alignment slack).
        var baseSlack = AlignUp(slot.BaseDeviceAddress, _alignment) - slot.BaseDeviceAddress;
        if (slot.Buffer == VkBuffer.Zero || baseSlack + size > slot.Capacity)
        {
            var newSize = AlignUp(Math.Max(size + _alignment, Math.Max(InitialChunkSize, slot.Capacity + InitialChunkSize)),
                InitialChunkSize);
            AllocateBacking(ref slot, newSize, retireOld: slot.Buffer != VkBuffer.Zero);
            slot.Offset = 0;
        }

        var alignedAddr = AlignUp(slot.BaseDeviceAddress + slot.Offset, _alignment);
        var endOffset = (alignedAddr - slot.BaseDeviceAddress) + size;
        if (endOffset > slot.Capacity)
        {
            // Wait for prior AS builds using the earlier scratch region before wrapping back to offset 0.
            var barrier = new VkMemoryBarrier2
            {
                sType = VkStructureType.StructureTypeMemoryBarrier2,
                srcStageMask = VkPipelineStageFlagBits2.PipelineStage2AccelerationStructureBuildBitKhr,
                srcAccessMask = VkAccessFlagBits2.Access2AccelerationStructureWriteBitKhr
                                | VkAccessFlagBits2.Access2AccelerationStructureReadBitKhr,
                dstStageMask = VkPipelineStageFlagBits2.PipelineStage2AccelerationStructureBuildBitKhr,
                dstAccessMask = VkAccessFlagBits2.Access2AccelerationStructureWriteBitKhr
                                | VkAccessFlagBits2.Access2AccelerationStructureReadBitKhr
            };
            var dep = new VkDependencyInfo
            {
                sType = VkStructureType.StructureTypeDependencyInfo,
                memoryBarrierCount = 1,
                pMemoryBarriers = &barrier
            };
            Vk.CmdPipelineBarrier2(cmd, &dep);

            slot.Offset = 0;
            alignedAddr = AlignUp(slot.BaseDeviceAddress, _alignment);
            endOffset = (alignedAddr - slot.BaseDeviceAddress) + size;
        }

        slot.Offset = endOffset;
        return alignedAddr;
    }

    private void AllocateBacking(ref ScratchSlot slot, ulong size, bool retireOld)
    {
        var oldBuf = slot.Buffer;
        var oldAlloc = slot.Allocation;

        var info = new VkBufferCreateInfo
        {
            sType = VkStructureType.StructureTypeBufferCreateInfo,
            size = size,
            usage = VkBufferUsageFlagBits.BufferUsageStorageBufferBit
                    | VkBufferUsageFlagBits.BufferUsageShaderDeviceAddressBit,
            sharingMode = VkSharingMode.SharingModeExclusive
        };

        VkBuffer buf;
        VkGraphicsDevice.Check(Vk.CreateBuffer(_vk.Device, &info, null, &buf), "vkCreateBuffer(asScratch)");
        var alloc = _vk.Allocator!.AllocateBuffer(buf, MemoryPlacement.Device, deviceAddress: true);
        VkGraphicsDevice.Check(Vk.BindBufferMemory(_vk.Device, buf, alloc.Memory, alloc.Offset),
            "vkBindBufferMemory(asScratch)");

        var addrInfo = new VkBufferDeviceAddressInfo
        {
            sType = VkStructureType.StructureTypeBufferDeviceAddressInfo,
            buffer = buf
        };
        slot.BaseDeviceAddress = Vk.GetBufferDeviceAddress(_vk.Device, &addrInfo);
        slot.Buffer = buf;
        slot.Allocation = alloc;
        slot.Capacity = size;

        if (retireOld && oldBuf != VkBuffer.Zero)
        {
            _vk.Retire(() =>
            {
                Vk.DestroyBuffer(_vk.Device, oldBuf, null);
                if (oldAlloc is not null) _vk.Allocator?.Free(oldAlloc);
            });
        }
    }

    private static ulong AlignUp(ulong value, ulong alignment) =>
        (value + alignment - 1UL) / alignment * alignment;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (var i = 0; i < _slots.Length; i++)
        {
            var buf = _slots[i].Buffer;
            var alloc = _slots[i].Allocation;
            _slots[i] = default;
            if (buf != VkBuffer.Zero) Vk.DestroyBuffer(_vk.Device, buf, null);
            if (alloc is not null) _vk.Allocator?.Free(alloc);
        }
    }

    private struct ScratchSlot
    {
        public VkBuffer Buffer;
        public VkMemoryAllocation? Allocation;
        public ulong Capacity;
        public ulong BaseDeviceAddress;
        public ulong Offset;
    }
}
