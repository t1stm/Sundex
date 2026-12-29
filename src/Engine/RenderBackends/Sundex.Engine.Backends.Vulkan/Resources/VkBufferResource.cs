using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe partial class VkBufferResource : IDisposable
{
    private readonly VkGraphicsDevice _vk;
    private readonly VkMemoryAllocator _allocator;
    private readonly MemoryPlacement _placement;
    private readonly BufferUsage _usage;
    private readonly SlotCopy[] _copies = new SlotCopy[VkGraphicsDevice.FramesInFlight];
    private readonly bool _multiCopy;
    private int _activeSlot;

    public VkBufferResource(VkGraphicsDevice vk, MemoryPlacement placement, BufferUsage usage = BufferUsage.Storage)
    {
        _vk = vk;
        _allocator = vk.Allocator!;
        _placement = placement;
        _usage = usage;
        _multiCopy = placement is MemoryPlacement.DeviceMapped or MemoryPlacement.Host or MemoryPlacement.HostCached ||
                     (placement is MemoryPlacement.Auto or MemoryPlacement.Device && _allocator.IsSharedMemory);
        for (var i = 0; i < _copies.Length; i++)
            _copies[i].PendingFrom = int.MaxValue;
    }

    public VkBuffer ActiveBuffer => _copies[_activeSlot].Buffer;
    public ulong ActiveDeviceAddress => _copies[_activeSlot].DeviceAddress;
    public int ActiveByteCapacity => _copies[_activeSlot].ByteCapacity;
    public byte* ActiveMappedPtr => _copies[_activeSlot].Allocation is { } alloc ? alloc.MappedPtr : null;
    public VkMemoryPropertyFlagBits MemoryPropertyFlags =>
        _copies[_activeSlot].Allocation?.PropertyFlags ?? 0;
    public VkPipelineStageFlagBits2 LastWriteStage { get; set; }
    public VkAccessFlagBits2 LastWriteAccess { get; set; }

    public void Prepare(GpuBuffer buffer, VkCommandList commands)
    {
        if (buffer is GpuOnlyBuffer)
        {
            EnsureCapacity(0, Math.Max(16, buffer.Capacity));
            buffer.DeviceAddress = ActiveDeviceAddress;
            return;
        }

        var sink = new BufferUploadSink(this, buffer, commands);
        buffer.CollectUploads(ref sink);
        if (_copies[_activeSlot].Buffer == VkBuffer.Zero)
            EnsureCapacity(_activeSlot, 16);
        _copies[_activeSlot].LastUsedFrame = _vk.FrameCounter;
        buffer.DeviceAddress = ActiveDeviceAddress;
        buffer.Uploaded();
    }

    internal int AcquireWritableSlot()
    {
        if (!_multiCopy) return 0;
        var safeFrame = _vk.FrameCounter - VkGraphicsDevice.FramesInFlight;
        var preferred = _vk.CurrentFrameIndex;
        if (_copies[preferred].LastUsedFrame <= safeFrame)
            return preferred;
        for (var i = 0; i < _copies.Length; i++)
        {
            if (_copies[i].LastUsedFrame <= safeFrame)
                return i;
        }
        return preferred;
    }

    private void EnsureCapacity(int slot, int requiredBytes)
    {
        var size = Math.Max(16, requiredBytes);
        ref var copy = ref _copies[slot];
        if (copy.Buffer != VkBuffer.Zero && copy.ByteCapacity >= size) return;

        var newCap = copy.ByteCapacity == 0 ? size : Math.Max(size, copy.ByteCapacity * 2);
        var oldBuffer = copy.Buffer;
        var oldAlloc = copy.Allocation;

        var bufUsage = VkBufferUsageFlagBits.BufferUsageVertexBufferBit
                     | VkBufferUsageFlagBits.BufferUsageIndexBufferBit
                     | VkBufferUsageFlagBits.BufferUsageUniformBufferBit
                     | VkBufferUsageFlagBits.BufferUsageStorageBufferBit
                     | VkBufferUsageFlagBits.BufferUsageIndirectBufferBit
                     | VkBufferUsageFlagBits.BufferUsageTransferSrcBit
                     | VkBufferUsageFlagBits.BufferUsageTransferDstBit
                     | VkBufferUsageFlagBits.BufferUsageShaderDeviceAddressBit;
        if (_usage.HasFlag(BufferUsage.AccelerationStructureBuildInput) && _vk.SupportsAccelerationStructure)
            bufUsage |= VkBufferUsageFlagBits.BufferUsageAccelerationStructureBuildInputReadOnlyBitKhr;

        var families = stackalloc uint[3];
        var familyCount = _vk.SharingFamilies(families);
        var info = new VkBufferCreateInfo
        {
            sType = VkStructureType.StructureTypeBufferCreateInfo,
            size = (ulong)newCap,
            usage = bufUsage,
            sharingMode = familyCount > 0 ? VkSharingMode.SharingModeConcurrent : VkSharingMode.SharingModeExclusive,
            queueFamilyIndexCount = familyCount,
            pQueueFamilyIndices = families
        };

        VkBuffer buf;
        VkGraphicsDevice.Check(Vk.CreateBuffer(_vk.Device, &info, null, &buf), "vkCreateBuffer");
        var alloc = _allocator.AllocateBuffer(buf, _placement, deviceAddress: true);
        VkGraphicsDevice.Check(Vk.BindBufferMemory(_vk.Device, buf, alloc.Memory, alloc.Offset), "vkBindBufferMemory");

        var addrInfo = new VkBufferDeviceAddressInfo
        {
            sType = VkStructureType.StructureTypeBufferDeviceAddressInfo,
            buffer = buf
        };
        var addr = Vk.GetBufferDeviceAddress(_vk.Device, &addrInfo);

        copy = new SlotCopy
        {
            Buffer = buf,
            Allocation = alloc,
            ByteCapacity = newCap,
            DeviceAddress = addr
        };

        if (oldBuffer != VkBuffer.Zero)
        {
            _vk.Retire(() =>
            {
                Vk.DestroyBuffer(_vk.Device, oldBuffer, null);
                if (oldAlloc is not null) _allocator.Free(oldAlloc);
            });
        }
    }

    public void Dispose()
    {
        for (var i = 0; i < _copies.Length; i++)
        {
            var buf = _copies[i].Buffer;
            var alloc = _copies[i].Allocation;
            _copies[i] = default;
            if (buf == VkBuffer.Zero) continue;
            _vk.Retire(() =>
            {
                Vk.DestroyBuffer(_vk.Device, buf, null);
                if (alloc is not null) _allocator.Free(alloc);
            });
        }
    }

    private struct SlotCopy
    {
        public VkBuffer Buffer;
        public VkMemoryAllocation? Allocation;
        public int ByteCapacity;
        public ulong DeviceAddress;
        public bool NeedsFullSync;
        public int PendingFrom;
        public int PendingTo;
        public long LastUsedFrame;
    }
}
