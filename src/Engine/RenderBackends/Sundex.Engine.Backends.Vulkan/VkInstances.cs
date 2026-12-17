using OpenTK.Graphics;
using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

/// <summary>
///     OpenTK looks a Vulkan function up on its first call, through the one instance registered with it. This
///     keeps that instance a live one when a probe or a second device comes and goes.
/// </summary>
internal static unsafe class VkInstances
{
    private static readonly List<VkInstance> Live = [];

    public static void Register(VkInstance instance)
    {
        lock (Live)
        {
            Live.Add(instance);
            VKLoader.SetInstance(instance);
        }
    }

    public static void Destroy(VkInstance instance)
    {
        lock (Live)
        {
            Live.Remove(instance);
            if (Live.Count > 0) VKLoader.SetInstance(Live[^1]);
            Vk.DestroyInstance(instance, null);
            if (Live.Count == 0) VKLoader.SetInstance(VkInstance.Zero);
        }
    }
}
