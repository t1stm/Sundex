using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe partial class VkPipelineManager(VkGraphicsDevice vk, VkPipelineCacheStore cache) : IDisposable
{
    private readonly ConditionalWeakTable<Pipeline, ConcurrentDictionary<VkPipelineKey, VkPipeline>> _table = new();
    private readonly ConditionalWeakTable<ComputePipeline, ConcurrentDictionary<int, VkPipeline>> _computeTable = new();
    private readonly List<VkPipeline> _allPipelines = [];
    private readonly Lock _lock = new();

    public VkPipeline GetOrCreateCompute(ComputePipeline pipeline, VkShaderResource shader)
    {
        var map = _computeTable.GetValue(pipeline, static _ => new ConcurrentDictionary<int, VkPipeline>());
        if (map.TryGetValue(shader.Version, out var existing))
            return existing;

        var created = CreateComputePipeline(pipeline, shader);
        if (!map.TryAdd(shader.Version, created))
        {
            Vk.DestroyPipeline(vk.Device, created, null);
            return map[shader.Version];
        }

        lock (_lock) _allPipelines.Add(created);
        return created;
    }

    private VkPipeline CreateComputePipeline(ComputePipeline pipeline, VkShaderResource shader)
    {
        if (shader.ComputeModule == VkShaderModule.Zero)
            throw new InvalidOperationException($"Shader '{pipeline.Shader.Location}' has no compute entry point.");

        VkSpecializationMapEntry[] entries = [];
        uint[] data = [];
        AppendUserConstants(pipeline.Constants, shader.Reflection, ref entries, ref data, out _, out _);

        var entryPtr = Marshal.StringToHGlobalAnsi(shader.ComputeEntry);
        try
        {
            fixed (VkSpecializationMapEntry* pEntries = entries)
            fixed (uint* pData = data)
            {
                var specInfo = new VkSpecializationInfo
                {
                    mapEntryCount = (uint)entries.Length,
                    pMapEntries = entries.Length > 0 ? pEntries : null,
                    dataSize = (nuint)(data.Length * sizeof(uint)),
                    pData = data.Length > 0 ? pData : null
                };
                var subgroupSize = pipeline.FixedSubgroupSize ? vk.Capabilities.ComputeSubgroupSize : 0;
                var subgroupInfo = new VkPipelineShaderStageRequiredSubgroupSizeCreateInfo
                {
                    sType = VkStructureType.StructureTypePipelineShaderStageRequiredSubgroupSizeCreateInfo,
                    requiredSubgroupSize = (uint)subgroupSize
                };
                var info = new VkComputePipelineCreateInfo
                {
                    sType = VkStructureType.StructureTypeComputePipelineCreateInfo,
                    stage = new VkPipelineShaderStageCreateInfo
                    {
                        sType = VkStructureType.StructureTypePipelineShaderStageCreateInfo,
                        pNext = subgroupSize > 0 ? &subgroupInfo : null,
                        stage = VkShaderStageFlagBits.ShaderStageComputeBit,
                        module = shader.ComputeModule,
                        pName = (byte*)entryPtr,
                        pSpecializationInfo = entries.Length > 0 ? &specInfo : null
                    },
                    layout = shader.ComputePipelineLayout
                };

                VkPipeline vkPipe;
                VkGraphicsDevice.Check(
                    Vk.CreateComputePipelines(vk.Device, cache.Handle, 1, &info, null, &vkPipe),
                    "vkCreateComputePipelines");
                return vkPipe;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(entryPtr);
        }
    }

    public VkPipeline GetOrCreate(
        Pipeline pipeline,
        VkShaderResource shader,
        in VkAttachmentFormats attachments,
        bool pulled)
    {
        var map = _table.GetValue(pipeline, static _ => new ConcurrentDictionary<VkPipelineKey, VkPipeline>());
        var key = new VkPipelineKey(attachments, pulled, shader.Version);
        if (map.TryGetValue(key, out var existing))
            return existing;

        var created = CreateGraphicsPipeline(pipeline, shader, attachments, pulled);
        if (!map.TryAdd(key, created))
        {
            Vk.DestroyPipeline(vk.Device, created, null);
            return map[key];
        }

        lock (_lock) _allPipelines.Add(created);
        return created;
    }

    private static void AppendUserConstants(
        ShaderConstants constants,
        ShaderReflection reflection,
        ref VkSpecializationMapEntry[] vertEntries,
        ref uint[] vertData,
        out VkSpecializationMapEntry[] fragEntries,
        out uint[] fragData)
    {
        fragEntries = [];
        fragData = [];
        if (constants.IsEmpty || reflection.Constants.Count == 0) return;

        var vEntries = new List<VkSpecializationMapEntry>(vertEntries);
        var vData = new List<uint>(vertData);
        var fEntries = new List<VkSpecializationMapEntry>();
        var fData = new List<uint>();

        foreach (var entry in constants.Entries)
        {
            foreach (var rc in reflection.Constants)
            {
                if (!string.Equals(rc.Name, entry.Name, StringComparison.Ordinal)) continue;
                vEntries.Add(new VkSpecializationMapEntry
                {
                    constantID = (uint)rc.ConstantId,
                    offset = (uint)(vData.Count * sizeof(uint)),
                    size = sizeof(uint)
                });
                vData.Add(entry.RawBits);

                fEntries.Add(new VkSpecializationMapEntry
                {
                    constantID = (uint)rc.ConstantId,
                    offset = (uint)(fData.Count * sizeof(uint)),
                    size = sizeof(uint)
                });
                fData.Add(entry.RawBits);
                break;
            }
        }

        vertEntries = [.. vEntries];
        vertData = [.. vData];
        fragEntries = [.. fEntries];
        fragData = [.. fData];
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var p in _allPipelines)
                if (p != VkPipeline.Zero)
                    Vk.DestroyPipeline(vk.Device, p, null);
            _allPipelines.Clear();
        }
    }
}
