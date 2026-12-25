using System.Runtime.InteropServices;
using OpenTK.Graphics.Vulkan;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Reactive;

namespace Sundex.Engine.Backends.Vulkan;

public sealed class VulkanBackend(DeviceRequirements requirements = DeviceRequirements.None) : GraphicsBackend
{
    public override string Name => "Vulkan";

    public override bool Probe(out string reason) => Probe(new GlfwVulkanWindow(null), out reason);

    /// <summary>Whether this machine can run the backend in a window like <paramref name="window" />.</summary>
    public unsafe bool Probe(VulkanWindow window, out string reason)
    {
        try
        {
            window.LoadVulkan();
        }
        catch (Exception ex)
        {
            reason = $"Failed to initialize Vulkan loader: {ex.Message}";
            return false;
        }

        var instanceVersion = Vk.MAKE_API_VERSION(0, 1, 0, 0);
        if (Vk.EnumerateInstanceVersion(&instanceVersion) != VkResult.Success ||
            instanceVersion < Vk.MAKE_API_VERSION(0, 1, 3, 0))
        {
            reason = $"Vulkan 1.3 or later is required (instance is {FormatVersion(instanceVersion)}).";
            return false;
        }

        var appName = Marshal.StringToHGlobalAnsi("SundexProbe");
        var engineName = Marshal.StringToHGlobalAnsi("Sundex");
        var extPtrs = window.InstanceExtensions.Select(Marshal.StringToHGlobalAnsi).ToArray();
        VkInstance instance = default;

        try
        {
            var appInfo = new VkApplicationInfo
            {
                sType = VkStructureType.StructureTypeApplicationInfo,
                pApplicationName = (byte*)appName,
                applicationVersion = 1,
                pEngineName = (byte*)engineName,
                engineVersion = 1,
                apiVersion = Vk.MAKE_API_VERSION(0, 1, 3, 0)
            };

            fixed (nint* pExts = extPtrs)
            {
                var instInfo = new VkInstanceCreateInfo
                {
                    sType = VkStructureType.StructureTypeInstanceCreateInfo,
                    pApplicationInfo = &appInfo,
                    enabledExtensionCount = (uint)extPtrs.Length,
                    ppEnabledExtensionNames = (byte**)pExts
                };
                var res = Vk.CreateInstance(&instInfo, null, &instance);
                if (res != VkResult.Success)
                {
                    reason = $"vkCreateInstance failed: {res}.";
                    return false;
                }
            }

            VkInstances.Register(instance);
            return VkPhysicalDeviceSelector.TrySelect(instance, null, requirements, SundexEnvironment.DisabledFeatures,
                out _, out reason);
        }
        finally
        {
            if (instance != VkInstance.Zero) VkInstances.Destroy(instance);
            Marshal.FreeHGlobal(appName);
            Marshal.FreeHGlobal(engineName);
            foreach (var p in extPtrs) Marshal.FreeHGlobal(p);
        }
    }

    public override void ConfigureWindow(NativeWindowSettings settings)
    {
        settings.API = ContextAPI.NoAPI;
    }

    public override IGraphicsDevice CreateDevice(NativeWindow window, ILogger logger) =>
        CreateDevice(new GlfwVulkanWindow(window), logger);

    /// <summary>Creates the device for a window, which must have something to draw on.</summary>
    public VkGraphicsDevice CreateDevice(VulkanWindow window, ILogger logger)
    {
        var device = new VkGraphicsDevice(window, logger, requirements);
        device.Initialize();
        return device;
    }

    internal static string FormatVersion(uint apiVersion) =>
        $"{Vk.API_VERSION_MAJOR(apiVersion)}.{Vk.API_VERSION_MINOR(apiVersion)}.{Vk.API_VERSION_PATCH(apiVersion)}";
}
