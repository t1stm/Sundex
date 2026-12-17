using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Backends.Vulkan.RayTracing;

/// <summary>
///     Device-local bump allocator for acceleration structure build/update scratch memory.
///     Resets at BeginFrame and emits an AS_BUILD -> AS_BUILD barrier if a single frame wraps around.
/// </summary>
internal sealed unsafe class VkAsScratchPool : IDisposable
{
    private const ulong InitialChunkSize = 16UL * 1024 * 1024;
    private readonly VkGraphicsDevice _vk;
    private readonly ulong _alignment;
    private VkBuffer _buffer;
    private VkMemoryAllocation? _allocation;
    private ulong _capacity;
    private ulong _baseDeviceAddress;
    private ulong _offset;
    private bool _disposed;

    public VkAsScratchPool(VkGraphicsDevice vk)
    {
        _vk = vk;
        _alignment = Math.Max(256UL, Math.Max(1UL, vk.MinAsScratchOffsetAlignment));
        AllocateBacking(InitialChunkSize, retireOld: false);
    }

    public void BeginFrame() => _offset = 0;

    public ulong Allocate(VkCommandBuffer cmd, ulong requiredSize)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var size = Math.Max(256UL, requiredSize);

        // Grow backing buffer if a single build exceeds current capacity (including base alignment slack).
        var baseSlack = AlignUp(_baseDeviceAddress, _alignment) - _baseDeviceAddress;
        if (_buffer == VkBuffer.Zero || baseSlack + size > _capacity)
        {
            var newSize = AlignUp(Math.Max(size + _alignment, Math.Max(InitialChunkSize, _capacity + InitialChunkSize)),
                InitialChunkSize);
            AllocateBacking(newSize, retireOld: true);
            _offset = 0;
        }

        var alignedAddr = AlignUp(_baseDeviceAddress + _offset, _alignment);
        var endOffset = (alignedAddr - _baseDeviceAddress) + size;
        if (endOffset > _capacity)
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

            _offset = 0;
            alignedAddr = AlignUp(_baseDeviceAddress, _alignment);
            endOffset = (alignedAddr - _baseDeviceAddress) + size;
        }

        _offset = endOffset;
        return alignedAddr;
    }

    private void AllocateBacking(ulong size, bool retireOld)
    {
        var oldBuf = _buffer;
        var oldAlloc = _allocation;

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
        _baseDeviceAddress = Vk.GetBufferDeviceAddress(_vk.Device, &addrInfo);
        _buffer = buf;
        _allocation = alloc;
        _capacity = size;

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
        var buf = _buffer;
        var alloc = _allocation;
        _buffer = VkBuffer.Zero;
        _allocation = null;
        _capacity = 0;
        _baseDeviceAddress = 0;
        if (buf != VkBuffer.Zero) Vk.DestroyBuffer(_vk.Device, buf, null);
        if (alloc is not null) _vk.Allocator?.Free(alloc);
    }
}
