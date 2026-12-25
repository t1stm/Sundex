using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

// Mesa's Turnip on Qualcomm's kernel driver (25.3 at least) checks a timeline semaphore with a timeout of 0, which that
// kernel takes for "forever". Any use of a timeline then waits for all work on the GPU, and the CPU and the GPU take
// turns. There, each graphics submission signals a fence of its own and nothing touches the timeline.
public unsafe partial class VkGraphicsDevice
{
    private readonly Queue<(ulong Value, VkFence Fence)> _submitFences = new();
    private readonly Stack<VkFence> _freeFences = new();
    private bool _usesSubmitFences;
    private ulong _completedSubmission;

    // The last submission known to be done. With fences that's the last one waited for, because a check would wait as well.
    internal ulong CompletedSubmission
    {
        get
        {
            if (_usesSubmitFences) return _completedSubmission;
            ulong completed = 0;
            Check(Vk.GetSemaphoreCounterValue(_device, _timeline, &completed), "vkGetSemaphoreCounterValue");
            return completed;
        }
    }

    private static bool NeedsSubmitFences(VkPhysicalDevice device) =>
        OperatingSystem.IsAndroid() && IsMesaTurnip(device);

    internal static bool IsMesaTurnip(VkPhysicalDevice device)
    {
        var driver = new VkPhysicalDeviceDriverProperties { sType = VkStructureType.StructureTypePhysicalDeviceDriverProperties };
        var properties = new VkPhysicalDeviceProperties2
        {
            sType = VkStructureType.StructureTypePhysicalDeviceProperties2,
            pNext = &driver
        };
        Vk.GetPhysicalDeviceProperties2(device, &properties);
        return driver.driverID == VkDriverId.DriverIdMesaTurnip;
    }

    private VkFence RentSubmitFence(ulong value)
    {
        if (!_freeFences.TryPop(out var fence))
        {
            var info = new VkFenceCreateInfo { sType = VkStructureType.StructureTypeFenceCreateInfo };
            Check(Vk.CreateFence(_device, &info, null, &fence), "vkCreateFence");
        }
        _submitFences.Enqueue((value, fence));
        return fence;
    }

    private void WaitForSubmitFences(ulong value)
    {
        while (_submitFences.TryPeek(out var oldest) && oldest.Value <= value)
        {
            var fence = oldest.Fence;
            Check(Vk.WaitForFences(_device, 1, &fence, 1, ulong.MaxValue), "vkWaitForFences");
            Check(Vk.ResetFences(_device, 1, &fence), "vkResetFences");
            _submitFences.Dequeue();
            _freeFences.Push(fence);
            _completedSubmission = oldest.Value;
        }
    }

    private void DestroySubmitFences()
    {
        foreach (var (_, fence) in _submitFences) Vk.DestroyFence(_device, fence, null);
        foreach (var fence in _freeFences) Vk.DestroyFence(_device, fence, null);
    }
}
