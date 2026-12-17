using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe class VkMemoryAllocation(
    VkDeviceMemory memory,
    ulong offset,
    ulong size,
    uint heapIndex,
    VkMemoryPropertyFlagBits propertyFlags,
    byte* mappedPtr,
    VkMemoryBlock? block)
{
    public VkDeviceMemory Memory { get; } = memory;
    public ulong Offset { get; } = offset;
    public ulong Size { get; } = size;
    public uint HeapIndex { get; } = heapIndex;
    public VkMemoryPropertyFlagBits PropertyFlags { get; } = propertyFlags;
    public byte* MappedPtr { get; } = mappedPtr;
    public VkMemoryBlock? Block { get; } = block;
}
