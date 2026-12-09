using OpenTK.Graphics;
using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

public sealed unsafe partial class VkGraphicsDevice : IVulkanNativeAccess
{
    nint IVulkanNativeAccess.PhysicalDevice => PhysicalDevice.Handle;
    nint IVulkanNativeAccess.Device => _device.Handle;
    nint IVulkanNativeAccess.GetDeviceProcAddr => VKLoader.GetInstanceProcAddress(_instance, "vkGetDeviceProcAddr");

    ulong IVulkanNativeAccess.Image(GPUTexture texture)
    {
        lock (texture.Backing)
        {
            var res = texture.Backing.Get<VkTextureResource>(this)
                      ?? texture.Backing.Set(this, new VkTextureResource(this));
            res.EnsureAllocated(texture);
            return res.ImageHandle.Handle;
        }
    }

    void IVulkanNativeAccess.WaitIdle() => Vk.DeviceWaitIdle(_device);
}
