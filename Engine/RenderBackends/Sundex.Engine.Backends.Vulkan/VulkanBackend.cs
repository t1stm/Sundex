using System.Runtime.InteropServices;
using OpenTK.Graphics;
using OpenTK.Graphics.Vulkan;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Serilog;

namespace Sundex.Engine.Backends.Vulkan;

public sealed class VulkanBackend(DeviceRequirements requirements = DeviceRequirements.None) : GraphicsBackend
{
    public override string Name => "Vulkan";

    public override unsafe bool Probe(out string reason)
    {
        GLFWProvider.EnsureInitialized();
        if (!GLFW.VulkanSupported())
        {
            reason = "GLFW reports Vulkan is not supported on this machine.";
            return false;
        }

        try
        {
            VKLoader.Init();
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

        var glfwExts = GLFW.GetRequiredInstanceExtensions();
        var appName = Marshal.StringToHGlobalAnsi("SundexProbe");
        var engineName = Marshal.StringToHGlobalAnsi("Sundex");
        var extPtrs = glfwExts.Select(Marshal.StringToHGlobalAnsi).ToArray();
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

            VKLoader.SetInstance(instance);
            var disabled = ParseDisabled();
            return VkPhysicalDeviceSelector.TrySelect(instance, null, requirements, disabled, out _, out reason);
        }
        finally
        {
            if (instance != VkInstance.Zero) Vk.DestroyInstance(instance, null);
            Marshal.FreeHGlobal(appName);
            Marshal.FreeHGlobal(engineName);
            foreach (var p in extPtrs) Marshal.FreeHGlobal(p);
        }
    }

    public override void ConfigureWindow(NativeWindowSettings settings)
    {
        settings.API = ContextAPI.NoAPI;
    }

    public override IGraphicsDevice CreateDevice(NativeWindow window, ILogger logger)
    {
        var device = new VkGraphicsDevice(window, logger, requirements);
        device.Initialize();
        return device;
    }

    internal static HashSet<string> ParseDisabled()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddTokens(Environment.GetEnvironmentVariable("SUNDEX_VULKAN_DISABLE"), result);
        AddTokens(Environment.GetEnvironmentVariable("SUNDEX_DISABLE_FEATURES"), result);
        return result;

        static void AddTokens(string? raw, HashSet<string> set)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                set.Add(token);
        }
    }

    internal static string FormatVersion(uint apiVersion) =>
        $"{Vk.API_VERSION_MAJOR(apiVersion)}.{Vk.API_VERSION_MINOR(apiVersion)}.{Vk.API_VERSION_PATCH(apiVersion)}";
}
