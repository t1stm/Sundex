using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

internal readonly record struct PhysicalDeviceCandidate(
    VkPhysicalDevice Device,
    VkPhysicalDeviceProperties Properties,
    string Name,
    uint GraphicsFamily,
    uint? ComputeFamily,
    uint? TransferFamily,
    bool GraphicsSupportsTimestamps,
    bool ComputeSupportsTimestamps,
    HashSet<string> Extensions,
    bool Is14,
    bool SupportsInt64,
    bool SupportsDivisor,
    bool SupportsMeshShaders,
    bool SupportsAccelerationStructure,
    bool SupportsRayQuery,
    bool SupportsOpacityMicromap,
    bool SupportsShadingRate,
    bool SupportsPushDescriptors,
    bool SupportsBlockCompression);
