using OpenTK.Graphics.Vulkan;
using Serilog;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe partial class VkMemoryAllocator : IDisposable
{
    public const ulong BlockSize = 64UL * 1024 * 1024;
    public const ulong DedicatedThreshold = 16UL * 1024 * 1024;
    private const ulong RebarMinHeapSize = 256UL * 1024 * 1024;

    private readonly VkGraphicsDevice _vk;
    private readonly ILogger _logger;
    private readonly VkPhysicalDeviceMemoryProperties _memProps;
    private readonly List<VkMemoryBlock> _blocks = [];
    private readonly long[] _sundexUsage;
    private readonly Lock _lock = new();
    private bool _loggedRebarFallback;
    private bool _loggedSharedMemory;

    public VkMemoryAllocator(VkGraphicsDevice vk, ILogger logger)
    {
        _vk = vk;
        _logger = logger;

        VkPhysicalDeviceMemoryProperties2 props2 = new()
        {
            sType = VkStructureType.StructureTypePhysicalDeviceMemoryProperties2
        };
        Vk.GetPhysicalDeviceMemoryProperties2(vk.PhysicalDevice, &props2);
        _memProps = props2.memoryProperties;
        _sundexUsage = new long[_memProps.memoryHeapCount];

        DisableRebar = vk.DisabledFeatures.Contains("rebar");
        IsSharedMemory = DetectSharedMemory();
    }

    public bool DisableRebar { get; }
    public bool IsSharedMemory { get; }
    public VkDevice Device => _vk.Device;
    public VkGraphicsDevice Owner => _vk;

    public VkMemoryAllocation AllocateBuffer(VkBuffer buffer, MemoryPlacement placement, bool deviceAddress = true, ulong minAlignment = 1)
    {
        VkMemoryRequirements reqs;
        Vk.GetBufferMemoryRequirements(_vk.Device, buffer, &reqs);
        if (minAlignment > reqs.alignment)
            reqs.alignment = minAlignment;

        var effective = placement == MemoryPlacement.Auto ? MemoryPlacement.Device : placement;
        var typeIndex = ResolveMemoryType(effective, reqs.memoryTypeBits);

        lock (_lock)
        {
            try
            {
                return AllocateInternal(reqs, typeIndex, isImage: false, deviceAddress);
            }
            catch (OutOfMemoryException) when (effective is MemoryPlacement.Device or MemoryPlacement.DeviceMapped)
            {
                _logger.Warning("VRAM exhausted allocating {Bytes} byte buffer; falling back to Host placement.",
                    reqs.size);
                var hostType = ResolveMemoryType(MemoryPlacement.Host, reqs.memoryTypeBits);
                return AllocateInternal(reqs, hostType, isImage: false, deviceAddress);
            }
        }
    }

    public VkMemoryAllocation AllocateImage(VkImage image)
    {
        VkMemoryRequirements reqs;
        Vk.GetImageMemoryRequirements(_vk.Device, image, &reqs);

        var typeIndex = ResolveMemoryType(MemoryPlacement.Device, reqs.memoryTypeBits);

        lock (_lock)
        {
            try
            {
                return AllocateInternal(reqs, typeIndex, isImage: true, deviceAddress: false);
            }
            catch (OutOfMemoryException)
            {
                var stats = QueryMemoryStats();
                var summary = string.Join(", ", stats.Select(s =>
                    $"[(DeviceLocal={s.DeviceLocal}) Size={s.Size / (1024 * 1024)}MiB Budget={s.Budget / (1024 * 1024)}MiB Sundex={s.SundexUsage / (1024 * 1024)}MiB]"));
                throw new OutOfMemoryException(
                    $"Out of device memory allocating {reqs.size} byte image. Heaps: {summary}");
            }
        }
    }

    public void Free(VkMemoryAllocation alloc)
    {
        Interlocked.Add(ref _sundexUsage[alloc.HeapIndex], -(long)alloc.Size);
        if (alloc.Block is { } block)
        {
            lock (_lock) block.FreeList.Free(alloc.Offset, alloc.Size);
            return;
        }

        if (alloc.MappedPtr != null) Vk.UnmapMemory(_vk.Device, alloc.Memory);
        if (alloc.Memory != VkDeviceMemory.Zero) Vk.FreeMemory(_vk.Device, alloc.Memory, null);
    }

    public MemoryHeapStats[] QueryMemoryStats()
    {
        var count = (int)_memProps.memoryHeapCount;
        var result = new MemoryHeapStats[count];

        VkPhysicalDeviceMemoryBudgetPropertiesEXT budget = new()
        {
            sType = VkStructureType.StructureTypePhysicalDeviceMemoryBudgetPropertiesExt
        };
        VkPhysicalDeviceMemoryProperties2 props2 = new()
        {
            sType = VkStructureType.StructureTypePhysicalDeviceMemoryProperties2,
            pNext = _vk.SupportsMemoryBudget ? &budget : null
        };
        Vk.GetPhysicalDeviceMemoryProperties2(_vk.PhysicalDevice, &props2);

        for (var i = 0; i < count; i++)
        {
            var heap = props2.memoryProperties.memoryHeaps[i];
            var devLocal = heap.flags.HasFlag(VkMemoryHeapFlagBits.MemoryHeapDeviceLocalBit);
            var size = (long)heap.size;
            var heapBudget = _vk.SupportsMemoryBudget ? (long)budget.heapBudget[i] : size;
            var heapUsage = _vk.SupportsMemoryBudget ? (long)budget.heapUsage[i] : Volatile.Read(ref _sundexUsage[i]);
            result[i] = new MemoryHeapStats(devLocal, size, heapBudget, heapUsage, Volatile.Read(ref _sundexUsage[i]));
        }

        return result;
    }

    private VkMemoryAllocation AllocateInternal(VkMemoryRequirements reqs, uint typeIndex, bool isImage,
        bool deviceAddress)
    {
        var type = _memProps.memoryTypes[(int)typeIndex];
        var hostVisible = type.propertyFlags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit);

        if (reqs.size <= DedicatedThreshold)
        {
            foreach (var block in _blocks)
            {
                if (block.MemoryTypeIndex != typeIndex || block.IsImage != isImage) continue;
                if (deviceAddress && !block.DeviceAddress) continue;
                if (!block.FreeList.TryAllocate(reqs.size, reqs.alignment, out var offset)) continue;

                Interlocked.Add(ref _sundexUsage[block.HeapIndex], (long)reqs.size);
                return new VkMemoryAllocation(
                    block.Memory, offset, reqs.size, block.HeapIndex,
                    type.propertyFlags, block.MappedPtr != null ? block.MappedPtr + offset : null, block);
            }

            var blockDeviceAddress = deviceAddress || !isImage;
            var newBlock = AllocateBlock(BlockSize, typeIndex, type.heapIndex, isImage, hostVisible, blockDeviceAddress);
            _blocks.Add(newBlock);
            if (!newBlock.FreeList.TryAllocate(reqs.size, reqs.alignment, out var newOffset))
                throw new OutOfMemoryException("Failed to sub-allocate from freshly created 64 MiB Vulkan block.");

            Interlocked.Add(ref _sundexUsage[newBlock.HeapIndex], (long)reqs.size);
            return new VkMemoryAllocation(
                newBlock.Memory, newOffset, reqs.size, newBlock.HeapIndex,
                type.propertyFlags, newBlock.MappedPtr != null ? newBlock.MappedPtr + newOffset : null, newBlock);
        }

        var dedicatedMem = AllocateRaw(reqs.size, typeIndex, deviceAddress);
        byte* mapped = null;
        if (hostVisible)
        {
            void* p = null;
            VkGraphicsDevice.Check(Vk.MapMemory(_vk.Device, dedicatedMem, 0, reqs.size, 0, &p),
                "vkMapMemory(dedicated)");
            mapped = (byte*)p;
        }

        Interlocked.Add(ref _sundexUsage[type.heapIndex], (long)reqs.size);
        return new VkMemoryAllocation(
            dedicatedMem, 0, reqs.size, type.heapIndex, type.propertyFlags, mapped, null);
    }

    private VkMemoryBlock AllocateBlock(ulong size, uint typeIndex, uint heapIndex, bool isImage, bool hostVisible,
        bool deviceAddress)
    {
        var mem = AllocateRaw(size, typeIndex, deviceAddress);
        byte* mapped = null;
        if (!hostVisible) return new VkMemoryBlock(_vk.Device, mem, size, typeIndex, heapIndex, isImage, deviceAddress, mapped);

        void* p = null;
        VkGraphicsDevice.Check(Vk.MapMemory(_vk.Device, mem, 0, size, 0, &p), "vkMapMemory(block)");
        mapped = (byte*)p;
        return new VkMemoryBlock(_vk.Device, mem, size, typeIndex, heapIndex, isImage, deviceAddress, mapped);
    }

    private VkDeviceMemory AllocateRaw(ulong size, uint typeIndex, bool deviceAddress)
    {
        var flagsInfo = new VkMemoryAllocateFlagsInfo
        {
            sType = VkStructureType.StructureTypeMemoryAllocateFlagsInfo,
            flags = VkMemoryAllocateFlagBits.MemoryAllocateDeviceAddressBit
        };
        var allocInfo = new VkMemoryAllocateInfo
        {
            sType = VkStructureType.StructureTypeMemoryAllocateInfo,
            pNext = deviceAddress ? &flagsInfo : null,
            allocationSize = size,
            memoryTypeIndex = typeIndex
        };

        VkDeviceMemory mem;
        var res = Vk.AllocateMemory(_vk.Device, &allocInfo, null, &mem);
        if (res == VkResult.ErrorOutOfDeviceMemory)
            throw new OutOfMemoryException(
                $"VK_ERROR_OUT_OF_DEVICE_MEMORY allocating {size} bytes on type {typeIndex}.");
        VkGraphicsDevice.Check(res, "vkAllocateMemory");
        return mem;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var block in _blocks) block.Dispose();
            _blocks.Clear();
        }
    }
}
