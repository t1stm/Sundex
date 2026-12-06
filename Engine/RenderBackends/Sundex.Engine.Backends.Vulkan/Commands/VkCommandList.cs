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

    internal bool IsSubCommandBuffer => _subCmd.HasValue;
    public Vector2i TargetSize { get; private set; }
    internal VkCommandBuffer MainCommandBuffer => _subCmd ?? device.CurrentFrame.MainCommandBuffer;

    internal void ResetForSubCommandBuffer(VkCommandBuffer cmd)
    {
        _subCmd = cmd;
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
    }

    public void ExecuteGraph(RenderGraph graph) => device.RenderGraph.Execute(graph, this);

    internal VkCommandBuffer UploadCommandBuffer
    {
        get
        {
            if (_subCmd.HasValue) return _subCmd.Value;
            if (_uploadBegun) return device.CurrentFrame.UploadCommandBuffer;

            var begin = new VkCommandBufferBeginInfo
            {
                sType = VkStructureType.StructureTypeCommandBufferBeginInfo,
                flags = VkCommandBufferUsageFlagBits.CommandBufferUsageOneTimeSubmitBit
            };
            VkGraphicsDevice.Check(Vk.BeginCommandBuffer(device.CurrentFrame.UploadCommandBuffer, &begin),
                "vkBeginCommandBuffer(upload)");
            EmitUploadStartBarrier(device.CurrentFrame.UploadCommandBuffer);
            _uploadBegun = true;
            device.HasRecordedUploadsThisFrame = true;
            return device.CurrentFrame.UploadCommandBuffer;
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
        _pipeline = null;
        _shaderRes = null;
        _boundPipeline = VkPipeline.Zero;
        _indexBuffer = null;
        _descriptorsDirty = true;
    }

    public void EndFrame()
    {
        if (InPass) throw new InvalidOperationException("EndPass must be called before EndFrame.");
    }

    public void FinishCommandBuffers()
    {
        if (_uploadBegun)
            VkGraphicsDevice.Check(Vk.EndCommandBuffer(device.CurrentFrame.UploadCommandBuffer),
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
