using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

public unsafe partial class VkGraphicsDevice
{
    internal sealed class FrameSlot : IDisposable
    {
        private readonly VkDevice _device;
        private readonly uint _graphicsFamily;
        private readonly List<Action> _retired = [];
        private readonly List<VkCommandPool> _workerPools = [];
        private readonly List<VkCommandBuffer> _workerCommands = [];
        private readonly Lock _workerLock = new();
        public readonly VkCommandPool CommandPool;
        public readonly VkCommandPool ComputeCommandPool;
        public readonly VkCommandBuffer UploadCommandBuffer;
        public readonly VkCommandBuffer MainCommandBuffer;
        public readonly VkCommandBuffer ComputeCommandBuffer;
        public readonly VkSemaphore AcquireSemaphore;
        public VkHostRing? HostRing { get; private set; }
        public ulong TimelineValue { get; set; }

        public void AddRetired(Action action) => _retired.Add(action);

        public FrameSlot(VkDevice device, uint graphicsFamily, uint computeFamily)
        {
            _device = device;
            _graphicsFamily = graphicsFamily;
            var poolInfo = new VkCommandPoolCreateInfo
            {
                sType = VkStructureType.StructureTypeCommandPoolCreateInfo,
                flags = VkCommandPoolCreateFlagBits.CommandPoolCreateResetCommandBufferBit,
                queueFamilyIndex = graphicsFamily
            };
            fixed (VkCommandPool* pPool = &CommandPool)
                Check(Vk.CreateCommandPool(device, &poolInfo, null, pPool), "vkCreateCommandPool");

            var commands = stackalloc VkCommandBuffer[2];
            var allocInfo = new VkCommandBufferAllocateInfo
            {
                sType = VkStructureType.StructureTypeCommandBufferAllocateInfo,
                commandPool = CommandPool,
                level = VkCommandBufferLevel.CommandBufferLevelPrimary,
                commandBufferCount = 2
            };
            Check(Vk.AllocateCommandBuffers(device, &allocInfo, commands), "vkAllocateCommandBuffers");
            UploadCommandBuffer = commands[0];
            MainCommandBuffer = commands[1];

            var cPoolInfo = new VkCommandPoolCreateInfo
            {
                sType = VkStructureType.StructureTypeCommandPoolCreateInfo,
                flags = VkCommandPoolCreateFlagBits.CommandPoolCreateResetCommandBufferBit,
                queueFamilyIndex = computeFamily
            };
            fixed (VkCommandPool* pCPool = &ComputeCommandPool)
                Check(Vk.CreateCommandPool(device, &cPoolInfo, null, pCPool), "vkCreateCommandPool(compute)");

            var cAlloc = new VkCommandBufferAllocateInfo
            {
                sType = VkStructureType.StructureTypeCommandBufferAllocateInfo,
                commandPool = ComputeCommandPool,
                level = VkCommandBufferLevel.CommandBufferLevelPrimary,
                commandBufferCount = 1
            };
            fixed (VkCommandBuffer* pCCmd = &ComputeCommandBuffer)
                Check(Vk.AllocateCommandBuffers(device, &cAlloc, pCCmd), "vkAllocateCommandBuffers(compute)");

            var semInfo = new VkSemaphoreCreateInfo { sType = VkStructureType.StructureTypeSemaphoreCreateInfo };
            fixed (VkSemaphore* pSem = &AcquireSemaphore)
                Check(Vk.CreateSemaphore(device, &semInfo, null, pSem), "vkCreateSemaphore(acquire)");
        }

        public VkCommandBuffer RentWorkerCommandBuffer(int workerIndex)
        {
            lock (_workerLock)
            {
                while (_workerPools.Count <= workerIndex)
                {
                    var poolInfo = new VkCommandPoolCreateInfo
                    {
                        sType = VkStructureType.StructureTypeCommandPoolCreateInfo,
                        flags = VkCommandPoolCreateFlagBits.CommandPoolCreateResetCommandBufferBit,
                        queueFamilyIndex = _graphicsFamily
                    };
                    VkCommandPool pool;
                    Check(Vk.CreateCommandPool(_device, &poolInfo, null, &pool), "vkCreateCommandPool(worker)");
                    VkCommandBuffer cmd;
                    var alloc = new VkCommandBufferAllocateInfo
                    {
                        sType = VkStructureType.StructureTypeCommandBufferAllocateInfo,
                        commandPool = pool,
                        level = VkCommandBufferLevel.CommandBufferLevelPrimary,
                        commandBufferCount = 1
                    };
                    Check(Vk.AllocateCommandBuffers(_device, &alloc, &cmd), "vkAllocateCommandBuffers(worker)");
                    _workerPools.Add(pool);
                    _workerCommands.Add(cmd);
                }
                return _workerCommands[workerIndex];
            }
        }

        public void InitializeHostRing(VkMemoryAllocator allocator) =>
            HostRing = new VkHostRing(allocator);

        public void Reset()
        {
            foreach (var action in _retired) action();
            _retired.Clear();
            Check(Vk.ResetCommandPool(_device, CommandPool, 0), "vkResetCommandPool");
            Check(Vk.ResetCommandPool(_device, ComputeCommandPool, 0), "vkResetCommandPool(compute)");
            foreach (var wp in _workerPools)
                Check(Vk.ResetCommandPool(_device, wp, 0), "vkResetCommandPool(worker)");
            HostRing?.Reset();
        }

        public void Dispose()
        {
            foreach (var action in _retired) action();
            _retired.Clear();
            HostRing?.Dispose();
            if (AcquireSemaphore != VkSemaphore.Zero) Vk.DestroySemaphore(_device, AcquireSemaphore, null);
            foreach (var wp in _workerPools)
                if (wp != VkCommandPool.Zero)
                    Vk.DestroyCommandPool(_device, wp, null);
            _workerPools.Clear();
            _workerCommands.Clear();
            if (ComputeCommandPool != VkCommandPool.Zero) Vk.DestroyCommandPool(_device, ComputeCommandPool, null);
            if (CommandPool != VkCommandPool.Zero) Vk.DestroyCommandPool(_device, CommandPool, null);
        }
    }
}
