using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

public unsafe partial class VkGraphicsDevice
{
    internal sealed class FrameSlot : IDisposable
    {
        private readonly VkDevice _device;
        private readonly uint _graphicsFamily;
        private readonly bool _hasAccelerationStructures;
        private readonly List<VkDescriptorPool> _descriptorPools = [];
        private readonly Lock _descriptorLock = new();
        private int _descriptorPool;
        private readonly List<Action> _retired = [];
        private readonly List<VkCommandBuffer> _extraMainCommands = [];
        private readonly List<VkCommandBuffer> _extraUploadCommands = [];
        private readonly List<VkCommandBuffer> _computeCommands = [];
        private readonly List<VkCommandBuffer> _pendingGraphicsCommands = [];
        private readonly List<VkCommandPool> _workerPools = [];
        private readonly List<VkCommandBuffer> _workerCommands = [];
        private readonly Lock _workerLock = new();
        private int _mainIndex;
        private int _uploadIndex;
        private int _computeCursor;
        private int _workerCursor;
        public readonly VkCommandPool CommandPool;
        public readonly VkCommandPool ComputeCommandPool;
        public readonly VkCommandBuffer UploadCommandBuffer;
        public readonly VkCommandBuffer MainCommandBuffer;
        public readonly VkSemaphore AcquireSemaphore;
        public VkHostRing? HostRing { get; private set; }
        public ulong TimelineValue { get; set; }

        public VkCommandBuffer CurrentMainCommandBuffer =>
            _mainIndex == 0 ? MainCommandBuffer : _extraMainCommands[_mainIndex - 1];

        public VkCommandBuffer CurrentUploadCommandBuffer =>
            _uploadIndex == 0 ? UploadCommandBuffer : _extraUploadCommands[_uploadIndex - 1];

        public IReadOnlyList<VkCommandBuffer> PendingGraphicsCommands => _pendingGraphicsCommands;

        public void AddRetired(Action action) => _retired.Add(action);
        public void QueueGraphicsCommand(VkCommandBuffer cmd) => _pendingGraphicsCommands.Add(cmd);
        public void ClearPendingGraphicsCommands() => _pendingGraphicsCommands.Clear();

        public VkCommandBuffer AdvanceMainCommandBuffer()
        {
            _mainIndex++;
            if (_extraMainCommands.Count < _mainIndex)
                _extraMainCommands.Add(AllocatePrimary(CommandPool));
            return CurrentMainCommandBuffer;
        }

        public VkCommandBuffer AdvanceUploadCommandBuffer()
        {
            _uploadIndex++;
            if (_extraUploadCommands.Count < _uploadIndex)
                _extraUploadCommands.Add(AllocatePrimary(CommandPool));
            return CurrentUploadCommandBuffer;
        }

        /// <summary>A command buffer for one async compute submission; several can be in flight in the same frame.</summary>
        public VkCommandBuffer RentComputeCommandBuffer()
        {
            if (_computeCursor == _computeCommands.Count)
                _computeCommands.Add(AllocatePrimary(ComputeCommandPool));
            return _computeCommands[_computeCursor++];
        }

        private VkCommandBuffer AllocatePrimary(VkCommandPool pool)
        {
            VkCommandBuffer cmd;
            var allocInfo = new VkCommandBufferAllocateInfo
            {
                sType = VkStructureType.StructureTypeCommandBufferAllocateInfo,
                commandPool = pool,
                level = VkCommandBufferLevel.CommandBufferLevelPrimary,
                commandBufferCount = 1
            };
            Check(Vk.AllocateCommandBuffers(_device, &allocInfo, &cmd), "vkAllocateCommandBuffers(extra)");
            return cmd;
        }

        public FrameSlot(VkDevice device, uint graphicsFamily, uint computeFamily, bool hasAccelerationStructures)
        {
            _device = device;
            _graphicsFamily = graphicsFamily;
            _hasAccelerationStructures = hasAccelerationStructures;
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

            var semInfo = new VkSemaphoreCreateInfo { sType = VkStructureType.StructureTypeSemaphoreCreateInfo };
            fixed (VkSemaphore* pSem = &AcquireSemaphore)
                Check(Vk.CreateSemaphore(device, &semInfo, null, pSem), "vkCreateSemaphore(acquire)");
        }

        public void RentWorkerCommandBuffers(Span<VkCommandBuffer> dst)
        {
            lock (_workerLock)
            {
                var start = _workerCursor;
                _workerCursor += dst.Length;
                while (_workerPools.Count < _workerCursor)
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
                for (var i = 0; i < dst.Length; i++)
                    dst[i] = _workerCommands[start + i];
            }
        }

        /// <summary>A set that lasts as long as the frame, for drivers without push descriptors. Any thread can ask.</summary>
        public VkDescriptorSet AllocateDescriptorSet(VkDescriptorSetLayout layout)
        {
            lock (_descriptorLock)
            {
                while (true)
                {
                    var isNew = _descriptorPool == _descriptorPools.Count;
                    if (isNew) _descriptorPools.Add(CreateDescriptorPool());
                    var info = new VkDescriptorSetAllocateInfo
                    {
                        sType = VkStructureType.StructureTypeDescriptorSetAllocateInfo,
                        descriptorPool = _descriptorPools[_descriptorPool],
                        descriptorSetCount = 1,
                        pSetLayouts = &layout
                    };
                    VkDescriptorSet set;
                    var result = Vk.AllocateDescriptorSets(_device, &info, &set);
                    if (result == VkResult.Success) return set;
                    if (isNew) Check(result, "vkAllocateDescriptorSets");
                    _descriptorPool++;
                }
            }
        }

        private VkDescriptorPool CreateDescriptorPool()
        {
            const uint sets = 512;
            var sizes = stackalloc VkDescriptorPoolSize[5];
            sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.DescriptorTypeUniformBuffer, descriptorCount = sets * 2 };
            sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.DescriptorTypeStorageBuffer, descriptorCount = sets * 8 };
            sizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.DescriptorTypeCombinedImageSampler, descriptorCount = sets * 8 };
            sizes[3] = new VkDescriptorPoolSize { type = VkDescriptorType.DescriptorTypeStorageImage, descriptorCount = sets * 2 };
            sizes[4] = new VkDescriptorPoolSize { type = VkDescriptorType.DescriptorTypeAccelerationStructureKhr, descriptorCount = sets };
            var info = new VkDescriptorPoolCreateInfo
            {
                sType = VkStructureType.StructureTypeDescriptorPoolCreateInfo,
                maxSets = sets,
                poolSizeCount = _hasAccelerationStructures ? 5u : 4u,
                pPoolSizes = sizes
            };
            VkDescriptorPool pool;
            Check(Vk.CreateDescriptorPool(_device, &info, null, &pool), "vkCreateDescriptorPool");
            return pool;
        }

        public void InitializeHostRing(VkMemoryAllocator allocator) =>
            HostRing = new VkHostRing(allocator);

        public void ResetCommandPools()
        {
            _mainIndex = 0;
            _uploadIndex = 0;
            _computeCursor = 0;
            _workerCursor = 0;
            _pendingGraphicsCommands.Clear();
            Check(Vk.ResetCommandPool(_device, CommandPool, 0), "vkResetCommandPool");
            Check(Vk.ResetCommandPool(_device, ComputeCommandPool, 0), "vkResetCommandPool(compute)");
            _descriptorPool = 0;
            foreach (var pool in _descriptorPools)
                Check(Vk.ResetDescriptorPool(_device, pool, 0), "vkResetDescriptorPool");
            foreach (var wp in _workerPools)
                Check(Vk.ResetCommandPool(_device, wp, 0), "vkResetCommandPool(worker)");
        }

        public void Reset()
        {
            foreach (var action in _retired) action();
            _retired.Clear();
            ResetCommandPools();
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
            foreach (var pool in _descriptorPools) Vk.DestroyDescriptorPool(_device, pool, null);
            _descriptorPools.Clear();
            if (ComputeCommandPool != VkCommandPool.Zero) Vk.DestroyCommandPool(_device, ComputeCommandPool, null);
            if (CommandPool != VkCommandPool.Zero) Vk.DestroyCommandPool(_device, CommandPool, null);
        }
    }
}
