using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe class VkMemoryBlock(
    VkDevice device,
    VkDeviceMemory memory,
    ulong size,
    uint memoryTypeIndex,
    uint heapIndex,
    bool isImage,
    bool deviceAddress,
    byte* mappedPtr) : IDisposable
{
    public VkDeviceMemory Memory { get; } = memory;
    public uint MemoryTypeIndex { get; } = memoryTypeIndex;
    public uint HeapIndex { get; } = heapIndex;
    public bool IsImage { get; } = isImage;
    public bool DeviceAddress { get; } = deviceAddress;
    public byte* MappedPtr { get; } = mappedPtr;
    public VkBlockFreeList FreeList { get; } = new(size);

    public void Dispose()
    {
        if (MappedPtr != null) Vk.UnmapMemory(device, Memory);
        if (Memory != VkDeviceMemory.Zero) Vk.FreeMemory(device, Memory, null);
    }
}
