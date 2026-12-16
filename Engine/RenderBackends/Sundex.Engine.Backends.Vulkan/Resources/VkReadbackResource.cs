using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;
using SystemBuffer = System.Buffer;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe class VkReadbackResource : IDisposable, IReadbackBacking
{
    private readonly VkGraphicsDevice _vk;
    private VkBuffer _buffer;
    private VkMemoryAllocation? _allocation;

    public VkBuffer Buffer => _buffer;
    public int ByteSize { get; }
    public ulong ReadyTimeline { get; set; }
    public long ReadyFrame { get; set; }
    public bool HasPendingCopy { get; set; }

    public VkReadbackResource(VkGraphicsDevice vk, int byteSize)
    {
        _vk = vk;
        ByteSize = byteSize;
        var info = new VkBufferCreateInfo
        {
            sType = VkStructureType.StructureTypeBufferCreateInfo,
            size = (ulong)Math.Max(16, byteSize),
            usage = VkBufferUsageFlagBits.BufferUsageTransferDstBit,
            sharingMode = VkSharingMode.SharingModeExclusive
        };
        fixed (VkBuffer* pBuf = &_buffer)
            VkGraphicsDevice.Check(Vk.CreateBuffer(vk.Device, &info, null, pBuf), "vkCreateBuffer(readback)");
        _allocation = vk.Allocator!.AllocateBuffer(_buffer, MemoryPlacement.HostCached, deviceAddress: false);
        VkGraphicsDevice.Check(Vk.BindBufferMemory(vk.Device, _buffer, _allocation.Memory, _allocation.Offset),
            "vkBindBufferMemory(readback)");
    }

    public bool TryRead(Span<byte> destination, out long frame)
    {
        if (!HasPendingCopy || ReadyTimeline == 0 || _allocation is null)
        {
            frame = 0;
            return false;
        }

        ulong completed = 0;
        VkGraphicsDevice.Check(Vk.GetSemaphoreCounterValue(_vk.Device, _vk.TimelineSemaphore, &completed),
            "vkGetSemaphoreCounterValue");
        if (completed < ReadyTimeline)
        {
            frame = 0;
            return false;
        }

        fixed (byte* pDst = destination)
            SystemBuffer.MemoryCopy(_allocation.MappedPtr, pDst, destination.Length, ByteSize);
        frame = ReadyFrame;
        return true;
    }

    public void Dispose()
    {
        var buf = _buffer;
        var alloc = _allocation;
        _buffer = default;
        _allocation = null;
        if (buf == VkBuffer.Zero) return;
        _vk.Retire(() =>
        {
            Vk.DestroyBuffer(_vk.Device, buf, null);
            if (alloc is not null) _vk.Allocator?.Free(alloc);
        });
    }
}
