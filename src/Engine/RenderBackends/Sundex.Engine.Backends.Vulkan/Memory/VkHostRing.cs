using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe class VkHostRing : IDisposable
{
    private const int InitialChunkSize = 4 * 1024 * 1024;
    private readonly VkMemoryAllocator _allocator;
    private readonly List<Chunk> _chunks = [];
    private readonly Lock _lock = new();
    private int _currentChunk;

    public VkHostRing(VkMemoryAllocator allocator)
    {
        _allocator = allocator;
        _chunks.Add(CreateChunk(InitialChunkSize));
    }

    public readonly struct Slice(VkBuffer buffer, ulong offset, byte* mappedPtr)
    {
        public VkBuffer Buffer { get; } = buffer;
        public ulong Offset { get; } = offset;
        public byte* MappedPtr { get; } = mappedPtr;
    }

    public void Reset()
    {
        lock (_lock)
        {
            foreach (var chunk in _chunks)
                chunk.Offset = 0;
            _currentChunk = 0;
        }
    }

    public Slice Allocate(int size, int alignment = 16)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        if (size == 0) size = 1;
        if (alignment < 1) alignment = 1;

        lock (_lock)
        {
            var chunk = _chunks[_currentChunk];
            var aligned = AlignUp(chunk.Offset, alignment);
            if (aligned + size <= chunk.Size)
            {
                chunk.Offset = aligned + size;
                return new Slice(chunk.Buffer, (ulong)aligned, chunk.Allocation.MappedPtr + aligned);
            }

            // Check if an already-allocated next chunk fits
            while (_currentChunk + 1 < _chunks.Count)
            {
                _currentChunk++;
                chunk = _chunks[_currentChunk];
                aligned = AlignUp(chunk.Offset, alignment);
                if (aligned + size > chunk.Size) continue;
                chunk.Offset = aligned + size;
                return new Slice(chunk.Buffer, (ulong)aligned, chunk.Allocation.MappedPtr + aligned);
            }

            var nextSize = Math.Max(InitialChunkSize, size + alignment);
            var next = CreateChunk(nextSize);
            _chunks.Add(next);
            _currentChunk = _chunks.Count - 1;
            next.Offset = size;
            return new Slice(next.Buffer, 0, next.Allocation.MappedPtr);
        }
    }

    private Chunk CreateChunk(int size)
    {
        var families = stackalloc uint[3];
        var familyCount = _allocator.Owner.SharingFamilies(families);
        var bufInfo = new VkBufferCreateInfo
        {
            sType = VkStructureType.StructureTypeBufferCreateInfo,
            size = (ulong)size,
            usage = VkBufferUsageFlagBits.BufferUsageUniformBufferBit
                    | VkBufferUsageFlagBits.BufferUsageVertexBufferBit
                    | VkBufferUsageFlagBits.BufferUsageIndexBufferBit
                    | VkBufferUsageFlagBits.BufferUsageStorageBufferBit
                    | VkBufferUsageFlagBits.BufferUsageTransferSrcBit
                    | VkBufferUsageFlagBits.BufferUsageShaderDeviceAddressBit,
            sharingMode = familyCount > 0 ? VkSharingMode.SharingModeConcurrent : VkSharingMode.SharingModeExclusive,
            queueFamilyIndexCount = familyCount,
            pQueueFamilyIndices = families
        };

        VkBuffer buffer;
        VkGraphicsDevice.Check(Vk.CreateBuffer(_allocator.Device, &bufInfo, null, &buffer), "vkCreateBuffer(ring)");
        var alloc = _allocator.AllocateBuffer(buffer, MemoryPlacement.DeviceMapped, deviceAddress: true);
        VkGraphicsDevice.Check(Vk.BindBufferMemory(_allocator.Device, buffer, alloc.Memory, alloc.Offset),
            "vkBindBufferMemory(ring)");
        return new Chunk(buffer, alloc, size);
    }

    private static int AlignUp(int value, int alignment) =>
        (value + alignment - 1) / alignment * alignment;

    public void Dispose()
    {
        foreach (var c in _chunks)
        {
            Vk.DestroyBuffer(_allocator.Device, c.Buffer, null);
            _allocator.Free(c.Allocation);
        }

        _chunks.Clear();
    }

    private sealed class Chunk(VkBuffer buffer, VkMemoryAllocation allocation, int size)
    {
        public VkBuffer Buffer { get; } = buffer;
        public VkMemoryAllocation Allocation { get; } = allocation;
        public int Size { get; } = size;
        public int Offset { get; set; }
    }
}
