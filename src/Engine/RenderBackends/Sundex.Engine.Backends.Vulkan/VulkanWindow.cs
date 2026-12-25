using System.Reflection;
using System.Runtime.InteropServices;
using OpenTK.Graphics;
using OpenTK.Graphics.Vulkan;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;

namespace Sundex.Engine.Backends.Vulkan;

/// <summary>What the Vulkan backend needs from the system's windows: the loader, a surface and its size.</summary>
public abstract class VulkanWindow
{
    /// <summary>The instance extensions that surfaces of this kind need.</summary>
    internal abstract IReadOnlyList<string> InstanceExtensions { get; }

    /// <summary>Its size in pixels, which is zero while there's nothing to draw on.</summary>
    public abstract Vector2i FramebufferSize { get; }

    /// <summary>The app in the window, if it has settings for the device, such as vertical sync.</summary>
    internal virtual IGameHost? Host => null;

    /// <summary>Finds the system's Vulkan library.</summary>
    internal abstract void LoadVulkan();

    /// <summary>Makes a surface for the window, or returns none while there's nothing to draw on.</summary>
    internal abstract VkSurfaceKHR CreateSurface(VkInstance instance);
}

/// <summary>A window of GLFW's, on a desktop. Without a window it only says what windows need.</summary>
internal sealed class GlfwVulkanWindow(NativeWindow? window) : VulkanWindow
{
    internal override IReadOnlyList<string> InstanceExtensions => GLFW.GetRequiredInstanceExtensions();
    public override Vector2i FramebufferSize => window!.FramebufferSize;
    internal override IGameHost? Host => window as IGameHost;

    internal override void LoadVulkan()
    {
        GLFWProvider.EnsureInitialized();
        VKLoader.Init();
    }

    internal override unsafe VkSurfaceKHR CreateSurface(VkInstance instance)
    {
        var result = GLFW.CreateWindowSurface(new VkHandle((ulong)instance.Handle), window!.WindowPtr, null, out var surface);
        if (result != (int)VkResult.Success)
            throw new InvalidOperationException($"GLFW.CreateWindowSurface failed: {result}");
        return new VkSurfaceKHR(surface.Handle);
    }
}

/// <summary>
///     The surface of an Android view. The system takes it away when the app leaves the screen: set
///     <see cref="NativeWindow" /> to null and call <see cref="VkGraphicsDevice.ReleaseSurface" /> before that returns.
/// </summary>
public sealed class AndroidVulkanWindow(IGameHost? host = null) : VulkanWindow
{
    private Vector2i _size;

    internal override IReadOnlyList<string> InstanceExtensions => ["VK_KHR_surface", "VK_KHR_android_surface"];
    public override Vector2i FramebufferSize => NativeWindow == 0 ? Vector2i.Zero : _size;
    internal override IGameHost? Host => host;

    /// <summary>The <c>ANativeWindow*</c> to draw on, or 0.</summary>
    public nint NativeWindow { get; private set; }

    /// <summary>Opens a Vulkan loader of the app's own, or returns 0 for the system's.</summary>
    public Func<nint>? OpenVulkan { get; init; }

    public void SetNativeWindow(nint nativeWindow, Vector2i size)
    {
        NativeWindow = nativeWindow;
        _size = size;
    }

    internal override void LoadVulkan()
    {
        // VKLoader.Init doesn't know Android, so this does what it would do.
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var handle = typeof(VKLoader).GetField("VulkanHandle", hidden)!;
        if ((nint)handle.GetValue(null)! != 0) return;
        var library = OpenVulkan?.Invoke() is { } own and not 0 ? own : NativeLibrary.Load("libvulkan.so");
        typeof(VKLoader).Assembly.GetType("OpenTK.Graphics.Vulkan.VkPointers", throwOnError: true)!
            .GetField("_vkGetInstanceProcAddr_fnptr", hidden)!
            .SetValue(null, NativeLibrary.GetExport(library, "vkGetInstanceProcAddr"));
        handle.SetValue(null, library);
    }

    internal override unsafe VkSurfaceKHR CreateSurface(VkInstance instance)
    {
        if (NativeWindow == 0) return VkSurfaceKHR.Zero;
        var info = new VkAndroidSurfaceCreateInfoKHR
        {
            sType = VkStructureType.StructureTypeAndroidSurfaceCreateInfoKhr,
            window = NativeWindow
        };
        VkSurfaceKHR surface;
        VkGraphicsDevice.Check(Vk.CreateAndroidSurfaceKHR(instance, &info, null, &surface), "vkCreateAndroidSurfaceKHR");
        return surface;
    }
}
