using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Renderer;

/// <summary>
///     Raw Vulkan handles, for native libraries such as upscalers that record into the engine's command buffers
///     (see <see cref="ICommandList.RecordNative" />). Only the Vulkan device implements it.
/// </summary>
public interface IVulkanNativeAccess
{
    nint PhysicalDevice { get; }
    nint Device { get; }

    /// <summary>The address of <c>vkGetDeviceProcAddr</c>.</summary>
    nint GetDeviceProcAddr { get; }

    /// <summary>The texture's <c>VkImage</c>, allocating it first if needed.</summary>
    ulong Image(GPUTexture texture);

    /// <summary>Waits for the GPU to finish all submitted work, before a library frees what it recorded with.</summary>
    void WaitIdle();
}

/// <summary>A texture a native library reads (sampled, in compute) or writes (storage) in <see cref="ICommandList.RecordNative" />.</summary>
public readonly record struct NativeTextureAccess(GPUTexture Texture, bool Write);
