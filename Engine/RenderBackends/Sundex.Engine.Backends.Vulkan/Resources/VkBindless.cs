using OpenTK.Graphics.Vulkan;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe class VkBindless : IDisposable
{
    public const int MaxTextures = 4096;
    public const int MaxCubes = 256;
    public const int MaxSamplers = 16;
    public const int MaxStorageImages = 256;

    private readonly VkGraphicsDevice _vk;
    private readonly VkDescriptorSetLayout _setLayout;
    private readonly VkDescriptorPool _pool;
    private readonly VkDescriptorSet _descriptorSet;

    private readonly Lock _lock = new();
    private readonly Queue<int> _freeTexSlots = new();
    private readonly Queue<int> _freeCubeSlots = new();
    private int _nextTexSlot;
    private int _nextCubeSlot;
    private bool _disposed;

    public VkDescriptorSetLayout SetLayout => _setLayout;
    public VkDescriptorSet DescriptorSet => _descriptorSet;

    public VkBindless(VkGraphicsDevice vk)
    {
        _vk = vk;
        var stages = VkShaderStageFlagBits.ShaderStageAllGraphics | VkShaderStageFlagBits.ShaderStageComputeBit |
                     (vk.MeshShadersEnabled
                         ? VkShaderStageFlagBits.ShaderStageTaskBitExt | VkShaderStageFlagBits.ShaderStageMeshBitExt
                         : 0);

        var bindings = stackalloc VkDescriptorSetLayoutBinding[4];
        bindings[0] = new VkDescriptorSetLayoutBinding
        {
            binding = 0,
            descriptorType = VkDescriptorType.DescriptorTypeSampledImage,
            descriptorCount = MaxTextures,
            stageFlags = stages
        };
        bindings[1] = new VkDescriptorSetLayoutBinding
        {
            binding = 1,
            descriptorType = VkDescriptorType.DescriptorTypeSampledImage,
            descriptorCount = MaxCubes,
            stageFlags = stages
        };
        bindings[2] = new VkDescriptorSetLayoutBinding
        {
            binding = 2,
            descriptorType = VkDescriptorType.DescriptorTypeSampler,
            descriptorCount = MaxSamplers,
            stageFlags = stages
        };
        bindings[3] = new VkDescriptorSetLayoutBinding
        {
            binding = 3,
            descriptorType = VkDescriptorType.DescriptorTypeStorageImage,
            descriptorCount = MaxStorageImages,
            stageFlags = stages
        };

        var bindingFlags = stackalloc VkDescriptorBindingFlagBits[4];
        bindingFlags[0] = VkDescriptorBindingFlagBits.DescriptorBindingPartiallyBoundBit | VkDescriptorBindingFlagBits.DescriptorBindingUpdateAfterBindBit;
        bindingFlags[1] = VkDescriptorBindingFlagBits.DescriptorBindingPartiallyBoundBit | VkDescriptorBindingFlagBits.DescriptorBindingUpdateAfterBindBit;
        bindingFlags[2] = VkDescriptorBindingFlagBits.DescriptorBindingPartiallyBoundBit;
        bindingFlags[3] = VkDescriptorBindingFlagBits.DescriptorBindingPartiallyBoundBit | VkDescriptorBindingFlagBits.DescriptorBindingUpdateAfterBindBit;

        var flagsInfo = new VkDescriptorSetLayoutBindingFlagsCreateInfo
        {
            sType = VkStructureType.StructureTypeDescriptorSetLayoutBindingFlagsCreateInfo,
            bindingCount = 4,
            pBindingFlags = bindingFlags
        };

        var layoutInfo = new VkDescriptorSetLayoutCreateInfo
        {
            sType = VkStructureType.StructureTypeDescriptorSetLayoutCreateInfo,
            pNext = &flagsInfo,
            flags = VkDescriptorSetLayoutCreateFlagBits.DescriptorSetLayoutCreateUpdateAfterBindPoolBit,
            bindingCount = 4,
            pBindings = bindings
        };
        fixed (VkDescriptorSetLayout* pLayout = &_setLayout)
            VkGraphicsDevice.Check(Vk.CreateDescriptorSetLayout(vk.Device, &layoutInfo, null, pLayout),
                "vkCreateDescriptorSetLayout(bindless)");

        var poolSizes = stackalloc VkDescriptorPoolSize[3];
        poolSizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.DescriptorTypeSampledImage, descriptorCount = MaxTextures + MaxCubes };
        poolSizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.DescriptorTypeSampler, descriptorCount = MaxSamplers };
        poolSizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.DescriptorTypeStorageImage, descriptorCount = MaxStorageImages };

        var poolInfo = new VkDescriptorPoolCreateInfo
        {
            sType = VkStructureType.StructureTypeDescriptorPoolCreateInfo,
            flags = VkDescriptorPoolCreateFlagBits.DescriptorPoolCreateUpdateAfterBindBit,
            maxSets = 1,
            poolSizeCount = 3,
            pPoolSizes = poolSizes
        };
        fixed (VkDescriptorPool* pPool = &_pool)
            VkGraphicsDevice.Check(Vk.CreateDescriptorPool(vk.Device, &poolInfo, null, pPool),
                "vkCreateDescriptorPool(bindless)");

        var layout = _setLayout;
        var allocInfo = new VkDescriptorSetAllocateInfo
        {
            sType = VkStructureType.StructureTypeDescriptorSetAllocateInfo,
            descriptorPool = _pool,
            descriptorSetCount = 1,
            pSetLayouts = &layout
        };
        fixed (VkDescriptorSet* pSet = &_descriptorSet)
            VkGraphicsDevice.Check(Vk.AllocateDescriptorSets(vk.Device, &allocInfo, pSet),
                "vkAllocateDescriptorSets(bindless)");

        // Pre-populate all built-in Sampler presets at binding 2
        var samplerCount = Enum.GetValues<Sampler>().Length;
        var samplerInfos = stackalloc VkDescriptorImageInfo[samplerCount];
        for (var i = 0; i < samplerCount; i++)
            samplerInfos[i] = new VkDescriptorImageInfo { sampler = vk.GetSampler((Sampler)i) };

        var write = new VkWriteDescriptorSet
        {
            sType = VkStructureType.StructureTypeWriteDescriptorSet,
            dstSet = _descriptorSet,
            dstBinding = 2,
            dstArrayElement = 0,
            descriptorCount = (uint)samplerCount,
            descriptorType = VkDescriptorType.DescriptorTypeSampler,
            pImageInfo = samplerInfos
        };
        Vk.UpdateDescriptorSets(vk.Device, 1, &write, 0, null);
    }

    /// <summary>Points the sampler table's slot for <paramref name="sampler" /> at the device's current sampler.</summary>
    public void UpdateSampler(Sampler sampler)
    {
        var info = new VkDescriptorImageInfo { sampler = _vk.GetSampler(sampler) };
        var write = new VkWriteDescriptorSet
        {
            sType = VkStructureType.StructureTypeWriteDescriptorSet,
            dstSet = _descriptorSet,
            dstBinding = 2,
            dstArrayElement = (uint)sampler,
            descriptorCount = 1,
            descriptorType = VkDescriptorType.DescriptorTypeSampler,
            pImageInfo = &info
        };
        Vk.UpdateDescriptorSets(_vk.Device, 1, &write, 0, null);
    }

    public int RegisterTexture(VkTextureResource res, bool isCube)
    {
        int slot;
        lock (_lock)
        {
            if (res.BindlessSlot >= 0)
            {
                slot = res.BindlessSlot;
            }
            else if (isCube)
            {
                slot = _freeCubeSlots.Count > 0 ? _freeCubeSlots.Dequeue() : _nextCubeSlot++;
                if (slot >= MaxCubes) throw new InvalidOperationException("Bindless cube table is full.");
            }
            else
            {
                slot = _freeTexSlots.Count > 0 ? _freeTexSlots.Dequeue() : _nextTexSlot++;
                if (slot >= MaxTextures) throw new InvalidOperationException("Bindless texture table is full.");
            }
            res.BindlessSlot = slot;
            res.BindlessIsCube = isCube;
        }

        UpdateTextureDescriptor(slot, res.View, isCube);
        return slot;
    }

    public void UpdateTextureDescriptor(int slot, VkImageView view, bool isCube)
    {
        if (view == VkImageView.Zero) return;
        var imgInfo = new VkDescriptorImageInfo
        {
            imageView = view,
            imageLayout = VkImageLayout.ImageLayoutShaderReadOnlyOptimal
        };
        var write = new VkWriteDescriptorSet
        {
            sType = VkStructureType.StructureTypeWriteDescriptorSet,
            dstSet = _descriptorSet,
            dstBinding = isCube ? 1u : 0u,
            dstArrayElement = (uint)slot,
            descriptorCount = 1,
            descriptorType = VkDescriptorType.DescriptorTypeSampledImage,
            pImageInfo = &imgInfo
        };
        Vk.UpdateDescriptorSets(_vk.Device, 1, &write, 0, null);
    }

    public void UnregisterTexture(int slot, bool isCube)
    {
        if (slot < 0) return;
        lock (_lock)
        {
            if (isCube) _freeCubeSlots.Enqueue(slot);
            else _freeTexSlots.Enqueue(slot);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_pool != VkDescriptorPool.Zero) Vk.DestroyDescriptorPool(_vk.Device, _pool, null);
        if (_setLayout != VkDescriptorSetLayout.Zero) Vk.DestroyDescriptorSetLayout(_vk.Device, _setLayout, null);
    }
}
