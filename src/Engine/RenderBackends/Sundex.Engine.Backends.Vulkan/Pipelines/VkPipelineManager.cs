using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe partial class VkPipelineManager(VkGraphicsDevice vk, VkPipelineCacheStore cache) : IDisposable
{
    private readonly ConditionalWeakTable<Pipeline, ConcurrentDictionary<VkPipelineKey, Lazy<VkPipeline>>> _table = new();
    private readonly ConditionalWeakTable<ComputePipeline, ConcurrentDictionary<int, Lazy<VkPipeline>>> _computeTable = new();
    private readonly List<VkPipeline> _allPipelines = [];
    private readonly List<Task> _warming = [];
    private readonly Lock _lock = new();

    /// <summary>Compiles the pipeline, or waits for the worker thread that <see cref="Warm(ComputePipeline, VkShaderResource)" /> compiles it on.</summary>
    public VkPipeline GetOrCreateCompute(ComputePipeline pipeline, VkShaderResource shader) =>
        LazyCompute(pipeline, shader).Value;

    public void Warm(ComputePipeline pipeline, VkShaderResource shader) => Warm(LazyCompute(pipeline, shader));

    public void Warm(Pipeline pipeline, VkShaderResource shader, in VkAttachmentFormats attachments, bool pulled) =>
        Warm(LazyGraphics(pipeline, shader, in attachments, pulled));

    private void Warm(Lazy<VkPipeline> pipeline)
    {
        if (pipeline.IsValueCreated) return;
        // A failed compile throws again where the pipeline is first used.
        var task = Task.Run(() => pipeline.Value);
        lock (_lock)
        {
            _warming.RemoveAll(static t => t.IsCompleted);
            _warming.Add(task);
        }
    }

    /// <summary>Waits until no worker thread uses a shader module or the device.</summary>
    public void WaitForWarming()
    {
        Task[] warming;
        lock (_lock)
        {
            warming = [.. _warming];
            _warming.Clear();
        }
        foreach (var task in warming)
            task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
    }

    private Lazy<VkPipeline> LazyCompute(ComputePipeline pipeline, VkShaderResource shader)
    {
        var map = _computeTable.GetValue(pipeline, static _ => new ConcurrentDictionary<int, Lazy<VkPipeline>>());
        return map.TryGetValue(shader.Version, out var existing) ? existing : Add(this, map, pipeline, shader);

        // Its own function, as the lambda's captures are allocated on every call.
        static Lazy<VkPipeline> Add(VkPipelineManager manager, ConcurrentDictionary<int, Lazy<VkPipeline>> map,
            ComputePipeline pipeline, VkShaderResource shader) =>
            map.GetOrAdd(shader.Version, new Lazy<VkPipeline>(() => manager.Compile(() => manager.CreateComputePipeline(pipeline, shader))));
    }

    // The shader compilers of phones need more stack than a thread of the pool has. Overflowing it ends the app.
    private const int CompileStack = 16 * 1024 * 1024;

    private VkPipeline Compile(Func<VkPipeline> create)
    {
        if (!Thread.CurrentThread.IsThreadPoolThread) return Track(create());
        VkPipeline created = default;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                created = create();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }, CompileStack) { IsBackground = true, Name = "Pipeline" };
        thread.Start();
        thread.Join();
        failure?.Throw();
        return Track(created);
    }

    private VkPipeline Track(VkPipeline created)
    {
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
                    flags = pipeline.Sliced ? VkPipelineCreateFlagBits.PipelineCreateDispatchBaseBit : 0,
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
        bool pulled) =>
        LazyGraphics(pipeline, shader, in attachments, pulled).Value;

    /// <summary>For how many different passes the pipeline was compiled.</summary>
    public int VariantCount(Pipeline pipeline) => _table.TryGetValue(pipeline, out var map) ? map.Count : 0;

    private Lazy<VkPipeline> LazyGraphics(Pipeline pipeline, VkShaderResource shader, in VkAttachmentFormats attachments, bool pulled)
    {
        var map = _table.GetValue(pipeline, static _ => new ConcurrentDictionary<VkPipelineKey, Lazy<VkPipeline>>());
        var key = new VkPipelineKey(attachments, pulled, shader.Version);
        return map.TryGetValue(key, out var existing) ? existing : Add(this, map, key, pipeline, shader);

        static Lazy<VkPipeline> Add(VkPipelineManager manager, ConcurrentDictionary<VkPipelineKey, Lazy<VkPipeline>> map,
            VkPipelineKey key, Pipeline pipeline, VkShaderResource shader) =>
            map.GetOrAdd(key, new Lazy<VkPipeline>(() =>
                manager.Compile(() => manager.CreateGraphicsPipeline(pipeline, shader, key.Attachments, key.Pulled))));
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
