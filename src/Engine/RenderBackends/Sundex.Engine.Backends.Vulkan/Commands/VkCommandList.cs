using System.Text;
using OpenTK.Graphics.Vulkan;
using OpenTK.Mathematics;
using Serilog;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe partial class VkCommandList(VkGraphicsDevice device, ILogger logger, VkCommandBuffer? overrideCmd = null)
    : ICommandList, IRenderGraphExecutor
{
    private readonly Dictionary<int, (VkBuffer Buffer, ulong Offset, ulong Range)> _uniforms = [];
    private readonly Dictionary<int, (VkImageView View, VkSampler Sampler, bool IsDepth)> _textures = [];

    private readonly Dictionary<int, (VkBufferResource Resource, ulong Offset, ulong Range, bool Writable)>
        _storageBuffers = [];

    private readonly Dictionary<int, (VkImageView View, GPUTexture Texture)> _storageImages = [];
    private readonly Dictionary<int, VkAccelerationStructureKHR> _accelerationStructures = [];
    private readonly HashSet<GPUTexture> _writtenStorageImages = [];
    private readonly Stack<(PassDescription Pass, Box2i? Scissor)> _suspended = [];
    private (GpuBuffer? Buffer, VkBufferResource? Resource, int ByteOffset)[] _vertices = [];
    private VkBufferResource? _indexBuffer;
    private VkIndexType _indexType = VkIndexType.IndexTypeUint32;
    private Pipeline? _pipeline;
    private ComputePipeline? _computePipeline;
    private VkShaderResource? _shaderRes;
    private VkShaderResource? _computeShaderRes;
    private VkPipeline _boundPipeline;
    private VkPipeline _boundComputePipeline;
    private bool _pulled;
    private bool _computeDescriptorsDirty;
    private VkPipelineStageFlagBits2 _pendingBufWriteStage;
    private VkAccessFlagBits2 _pendingBufWriteAccess;
    private bool _pendingBufWriteVisibleToCompute;
    private VkAttachmentFormats _activeAttachments;
    private PassDescription _activePass;
    private Matrix4 _view;
    private bool _hasView;
    private bool _descriptorsDirty;
    private bool _skipPass;
    private bool _uploadBegun;
    private bool _uploadBarrierEmitted;
    private GPUTexture? _target;
    private Box2i? _scissor;

    internal bool InPass { get; private set; }

    internal bool InFrameEndSubmit { get; set; } = true;
    internal GPUTexture? LastPassTarget { get; private set; }
    internal Vector2i LastPassSize { get; private set; }

    private VkCommandBuffer? _subCmd = overrideCmd;
    private VkCommandList? _uploadsTo;

    internal bool IsSubCommandBuffer => _subCmd.HasValue;
    public Vector2i TargetSize { get; private set; }
    internal VkCommandBuffer MainCommandBuffer => _subCmd ?? device.CurrentFrame.CurrentMainCommandBuffer;

    /// <param name="uploadsTo">The list whose uploads run before this one, to put its uploads there instead of into <paramref name="cmd" />.</param>
    internal void ResetForSubCommandBuffer(VkCommandBuffer cmd, VkCommandList? uploadsTo = null)
    {
        _subCmd = cmd;
        _uploadsTo = uploadsTo;
        InPass = false;
        _skipPass = false;
        _suspended.Clear();
        _scissor = null;
        _target = null;
        _hasView = false;
        _uniforms.Clear();
        _textures.Clear();
        _storageBuffers.Clear();
        _storageImages.Clear();
        _accelerationStructures.Clear();
        _writtenStorageImages.Clear();
        _pipeline = null;
        _computePipeline = null;
        _shaderRes = null;
        _computeShaderRes = null;
        _boundPipeline = VkPipeline.Zero;
        _boundComputePipeline = VkPipeline.Zero;
        _indexBuffer = null;
        _pendingBufWriteStage = 0;
        _pendingBufWriteAccess = 0;
        _pendingBufWriteVisibleToCompute = false;
        _hasPendingAsWrite = false;
        // Prior main-segment commands already emit a full barrier before parallel worker command buffers execute.
        _uploadBarrierEmitted = true;
    }

    public void ExecuteGraph(RenderGraph graph) => device.RenderGraph.Execute(graph, this);

    internal VkCommandBuffer UploadCommandBuffer
    {
        get
        {
            if (_uploadsTo is not null) return _uploadsTo.UploadCommandBuffer;
            if (_subCmd.HasValue) return _subCmd.Value;
            var uploadCmd = device.CurrentFrame.CurrentUploadCommandBuffer;
            if (_uploadBegun) return uploadCmd;

            var begin = new VkCommandBufferBeginInfo
            {
                sType = VkStructureType.StructureTypeCommandBufferBeginInfo,
                flags = VkCommandBufferUsageFlagBits.CommandBufferUsageOneTimeSubmitBit
            };
            VkGraphicsDevice.Check(Vk.BeginCommandBuffer(uploadCmd, &begin),
                "vkBeginCommandBuffer(upload)");
            EmitUploadStartBarrier(uploadCmd);
            _uploadBegun = true;
            device.HasRecordedUploadsThisFrame = true;
            return uploadCmd;
        }
    }

    public void BeginFrame()
    {
        InPass = false;
        _skipPass = false;
        _suspended.Clear();
        _scissor = null;
        _target = null;
        LastPassTarget = null;
        LastPassSize = Vector2i.Zero;
        InFrameEndSubmit = true;
        _uploadBegun = false;
        _uploadBarrierEmitted = false;
        var begin = new VkCommandBufferBeginInfo
        {
            sType = VkStructureType.StructureTypeCommandBufferBeginInfo,
            flags = VkCommandBufferUsageFlagBits.CommandBufferUsageOneTimeSubmitBit
        };
        VkGraphicsDevice.Check(Vk.BeginCommandBuffer(MainCommandBuffer, &begin), "vkBeginCommandBuffer(main)");
        EmitUploadBarrier();
        _hasView = false;
        _uniforms.Clear();
        _textures.Clear();
        _storageBuffers.Clear();
        _storageImages.Clear();
        _accelerationStructures.Clear();
        _writtenStorageImages.Clear();
        _pipeline = null;
        _computePipeline = null;
        _shaderRes = null;
        _computeShaderRes = null;
        _boundPipeline = VkPipeline.Zero;
        _boundComputePipeline = VkPipeline.Zero;
        _indexBuffer = null;
        _pendingBufWriteStage = 0;
        _pendingBufWriteAccess = 0;
        _pendingBufWriteVisibleToCompute = false;
        _hasPendingAsWrite = false;
        // Prior main-segment commands already emit a full barrier before parallel worker command buffers execute.
        _uploadBarrierEmitted = true;
    }

    internal void FlushPendingForSplit()
    {
        FlushPendingBufferBarriersForPass();
        EmitAsToComputeBarrierIfNeeded();
    }

    internal void SplitMainSegmentForParallel()
    {
        FlushPendingForSplit();
        var barrier = new VkMemoryBarrier2
        {
            sType = VkStructureType.StructureTypeMemoryBarrier2,
            srcStageMask = VkPipelineStageFlagBits2.PipelineStage2AllCommandsBit,
            srcAccessMask = VkAccessFlagBits2.Access2MemoryWriteBit,
            dstStageMask = VkPipelineStageFlagBits2.PipelineStage2AllCommandsBit,
            dstAccessMask = VkAccessFlagBits2.Access2MemoryReadBit | VkAccessFlagBits2.Access2MemoryWriteBit
        };
        var dep = new VkDependencyInfo
        {
            sType = VkStructureType.StructureTypeDependencyInfo,
            memoryBarrierCount = 1,
            pMemoryBarriers = &barrier
        };
        Vk.CmdPipelineBarrier2(MainCommandBuffer, &dep);
        VkGraphicsDevice.Check(Vk.EndCommandBuffer(MainCommandBuffer), "vkEndCommandBuffer(main-split)");
        device.CurrentFrame.QueueGraphicsCommand(MainCommandBuffer);
    }

    internal void BeginNextMainSegment(bool resetUpload)
    {
        var frame = device.CurrentFrame;
        frame.AdvanceMainCommandBuffer();
        if (resetUpload && _uploadBegun)
        {
            frame.AdvanceUploadCommandBuffer();
            _uploadBegun = false;
            device.HasRecordedUploadsThisFrame = false;
        }

        _uploadBarrierEmitted = false;
        var begin = new VkCommandBufferBeginInfo
        {
            sType = VkStructureType.StructureTypeCommandBufferBeginInfo,
            flags = VkCommandBufferUsageFlagBits.CommandBufferUsageOneTimeSubmitBit
        };
        VkGraphicsDevice.Check(Vk.BeginCommandBuffer(MainCommandBuffer, &begin), "vkBeginCommandBuffer(main-next)");
        EmitUploadBarrier();
        _hasView = false;
        _pipeline = null;
        _computePipeline = null;
        _shaderRes = null;
        _computeShaderRes = null;
        _boundPipeline = VkPipeline.Zero;
        _boundComputePipeline = VkPipeline.Zero;
        _indexBuffer = null;
        _descriptorsDirty = true;
        _computeDescriptorsDirty = true;
        _pendingBufWriteStage = 0;
        _pendingBufWriteAccess = 0;
        _pendingBufWriteVisibleToCompute = false;
        _hasPendingAsWrite = false;
    }

    internal void ResumeAfterReadPixels()
    {
        _uploadBegun = false;
        _uploadBarrierEmitted = false;
        var begin = new VkCommandBufferBeginInfo
        {
            sType = VkStructureType.StructureTypeCommandBufferBeginInfo,
            flags = VkCommandBufferUsageFlagBits.CommandBufferUsageOneTimeSubmitBit
        };
        VkGraphicsDevice.Check(Vk.BeginCommandBuffer(MainCommandBuffer, &begin), "vkBeginCommandBuffer(main-resume)");
        EmitUploadBarrier();
        _hasView = false;
        _pipeline = null;
        _computePipeline = null;
        _shaderRes = null;
        _computeShaderRes = null;
        _boundPipeline = VkPipeline.Zero;
        _boundComputePipeline = VkPipeline.Zero;
        _indexBuffer = null;
        _descriptorsDirty = true;
        _computeDescriptorsDirty = true;
    }

    public void EndFrame()
    {
        if (InPass) throw new InvalidOperationException("EndPass must be called before EndFrame.");
    }

    public void FinishCommandBuffers()
    {
        if (_uploadBegun)
            VkGraphicsDevice.Check(Vk.EndCommandBuffer(device.CurrentFrame.CurrentUploadCommandBuffer),
                "vkEndCommandBuffer(upload)");
        VkGraphicsDevice.Check(Vk.EndCommandBuffer(MainCommandBuffer), "vkEndCommandBuffer(main)");
    }

    public void PushLabel(ReadOnlySpan<char> name)
    {
        if (!device.SupportsDebugUtils) return;
        Span<byte> bytes = stackalloc byte[Encoding.UTF8.GetMaxByteCount(name.Length) + 1];
        var len = Encoding.UTF8.GetBytes(name, bytes);
        bytes[len] = 0;
        fixed (byte* p = bytes)
        {
            var label = new VkDebugUtilsLabelEXT
            {
                sType = VkStructureType.StructureTypeDebugUtilsLabelExt,
                pLabelName = p
            };
            Vk.CmdBeginDebugUtilsLabelEXT(MainCommandBuffer, &label);
        }
    }

    public void PopLabel()
    {
        if (!device.SupportsDebugUtils) return;
        Vk.CmdEndDebugUtilsLabelEXT(MainCommandBuffer);
    }

    internal void InsertMarker(ReadOnlySpan<char> message)
    {
        if (!device.SupportsDebugUtils) return;
        Span<byte> bytes = stackalloc byte[Encoding.UTF8.GetMaxByteCount(message.Length) + 1];
        var len = Encoding.UTF8.GetBytes(message, bytes);
        bytes[len] = 0;
        fixed (byte* p = bytes)
        {
            var label = new VkDebugUtilsLabelEXT
            {
                sType = VkStructureType.StructureTypeDebugUtilsLabelExt,
                pLabelName = p
            };
            Vk.CmdInsertDebugUtilsLabelEXT(MainCommandBuffer, &label);
        }
    }

    private void RequirePass()
    {
        if (!InPass) throw new InvalidOperationException("Open a render pass before issuing commands.");
    }

    private void RequireOutsidePass()
    {
        if (InPass)
            throw new InvalidOperationException("Compute and buffer copy commands must run outside a render pass.");
    }
}
