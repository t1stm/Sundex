using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Backends.Vulkan;

internal partial class VkMemoryAllocator
{
    private bool DetectSharedMemory()
    {
        for (var i = 0; i < _memProps.memoryTypeCount; i++)
        {
            var flags = _memProps.memoryTypes[i].propertyFlags;
            // Lazily allocated memory only takes a render pass's transient attachments, and mobile GPUs have it beside
            // memory that is all shared.
            if (flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyDeviceLocalBit) &&
                !flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit) &&
                !flags.HasFlag(VkMemoryPropertyFlagBits.MemoryPropertyLazilyAllocatedBit))
                return false;
        }

        return true;
    }

    private uint ResolveMemoryType(MemoryPlacement placement, uint typeBits)
    {
        switch (placement)
        {
            case MemoryPlacement.Device when TryFindType(typeBits,
                required: VkMemoryPropertyFlagBits.MemoryPropertyDeviceLocalBit,
                forbidden: VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit,
                out var pureDevice):
                return pureDevice;
            
            case MemoryPlacement.Device:
            {
                if (!_loggedSharedMemory)
                {
                    _loggedSharedMemory = true;
                    _logger.Information(
                        "Shared-memory Vulkan device detected; Device placement uses DeviceMapped without staging.");
                }

                if (TryFindType(typeBits,
                        required: VkMemoryPropertyFlagBits.MemoryPropertyDeviceLocalBit |
                                  VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit |
                                  VkMemoryPropertyFlagBits.MemoryPropertyHostCoherentBit,
                        forbidden: 0,
                        out var sharedDevice))
                    return sharedDevice;
                break;
            }
            
            case MemoryPlacement.DeviceMapped when !DisableRebar && TryFindType(typeBits,
                required: VkMemoryPropertyFlagBits.MemoryPropertyDeviceLocalBit |
                          VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit |
                          VkMemoryPropertyFlagBits.MemoryPropertyHostCoherentBit,
                forbidden: 0,
                out var rebarType,
                minHeapSize: RebarMinHeapSize):
                return rebarType;
            
            case MemoryPlacement.DeviceMapped:
            {
                if (!_loggedRebarFallback)
                {
                    _loggedRebarFallback = true;
                    _logger.Information("DeviceMapped placement falling back to Host memory ({Reason}).",
                        DisableRebar ? "SUNDEX_DISABLE_FEATURES=rebar" : "no ReBAR heap > 256 MiB");
                }

                placement = MemoryPlacement.Host;
                break;
            }
        }

        switch (placement)
        {
            case MemoryPlacement.Host:
            {
                if (TryFindType(typeBits,
                        required: VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit |
                                  VkMemoryPropertyFlagBits.MemoryPropertyHostCoherentBit,
                        forbidden: VkMemoryPropertyFlagBits.MemoryPropertyDeviceLocalBit |
                                   VkMemoryPropertyFlagBits.MemoryPropertyHostCachedBit,
                        out var wcHost))
                    return wcHost;

                if (TryFindType(typeBits,
                        required: VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit |
                                  VkMemoryPropertyFlagBits.MemoryPropertyHostCoherentBit,
                        forbidden: VkMemoryPropertyFlagBits.MemoryPropertyDeviceLocalBit,
                        out var anyHost))
                    return anyHost;
                break;
            }
            case MemoryPlacement.HostCached:
            {
                if (TryFindType(typeBits,
                        required: VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit |
                                  VkMemoryPropertyFlagBits.MemoryPropertyHostCachedBit,
                        forbidden: VkMemoryPropertyFlagBits.MemoryPropertyDeviceLocalBit,
                        out var cachedHost))
                    return cachedHost;

                if (TryFindType(typeBits,
                        required: VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit |
                                  VkMemoryPropertyFlagBits.MemoryPropertyHostCachedBit,
                        forbidden: 0,
                        out var cachedAny))
                    return cachedAny;
                break;
            }
        }

        if (TryFindType(typeBits,
                required: VkMemoryPropertyFlagBits.MemoryPropertyHostVisibleBit |
                          VkMemoryPropertyFlagBits.MemoryPropertyHostCoherentBit,
                forbidden: 0,
                out var fallback))
            return fallback;

        throw new InvalidOperationException(
            $"No Vulkan memory type satisfies placement {placement} (bits 0x{typeBits:X}).");
    }

    private bool TryFindType(
        uint typeBits,
        VkMemoryPropertyFlagBits required,
        VkMemoryPropertyFlagBits forbidden,
        out uint index,
        ulong minHeapSize = 0)
    {
        for (uint i = 0; i < _memProps.memoryTypeCount; i++)
        {
            if ((typeBits & (1u << (int)i)) == 0) continue;
            var type = _memProps.memoryTypes[(int)i];
            if ((type.propertyFlags & required) != required) continue;
            if ((type.propertyFlags & forbidden) != 0) continue;
            if (_memProps.memoryHeaps[(int)type.heapIndex].size < minHeapSize) continue;
            index = i;
            return true;
        }

        index = 0;
        return false;
    }
}
