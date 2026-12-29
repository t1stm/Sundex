using System.Text;
using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Backends.Vulkan;

/// <summary>
///     Finds the render graph pass that the GPU stopped in. The GPU writes the number of each pass that it starts and
///     finishes to memory that the CPU can still read after the device is lost.
/// </summary>
internal sealed unsafe class VkPassMarks : IDisposable
{
    public const string Extension = "VK_AMD_buffer_marker";

    /// <summary>The marks of the running device, for the message of a failed call.</summary>
    public static VkPassMarks? Current { get; private set; }

    private readonly VkGraphicsDevice _vk;
    private readonly VkBuffer _buffer;
    private readonly VkMemoryAllocation _memory;
    // For each frame slot, the passes of the graphics queue and then those of the compute queue, which finish in their own order.
    private readonly List<string>[] _names = new List<string>[VkGraphicsDevice.FramesInFlight * 2];
    private readonly long[] _frames = new long[VkGraphicsDevice.FramesInFlight];
    private int _slot;

    public VkPassMarks(VkGraphicsDevice vk)
    {
        _vk = vk;
        for (var i = 0; i < _names.Length; i++) _names[i] = [];
        var families = stackalloc uint[3];
        var familyCount = vk.SharingFamilies(families);
        var info = new VkBufferCreateInfo
        {
            sType = VkStructureType.StructureTypeBufferCreateInfo,
            size = (ulong)(_names.Length * 2 * sizeof(uint)),
            usage = VkBufferUsageFlagBits.BufferUsageTransferDstBit,
            sharingMode = familyCount > 0 ? VkSharingMode.SharingModeConcurrent : VkSharingMode.SharingModeExclusive,
            queueFamilyIndexCount = familyCount,
            pQueueFamilyIndices = families
        };
        VkBuffer buffer;
        VkGraphicsDevice.Check(Vk.CreateBuffer(vk.Device, &info, null, &buffer), "vkCreateBuffer(marks)");
        _buffer = buffer;
        _memory = vk.Allocator!.AllocateBuffer(buffer, MemoryPlacement.Host, deviceAddress: false);
        VkGraphicsDevice.Check(Vk.BindBufferMemory(vk.Device, buffer, _memory.Memory, _memory.Offset), "vkBindBufferMemory(marks)");
        Current = this;
    }

    private Span<uint> Marks => new(_memory.MappedPtr, _names.Length * 2);

    /// <summary>Starts over for a frame slot whose last frame is done.</summary>
    public void BeginFrame(int slot, long frame)
    {
        _slot = slot;
        _frames[slot] = frame;
        _names[slot * 2].Clear();
        _names[slot * 2 + 1].Clear();
        Marks.Slice(slot * 4, 4).Clear();
    }

    public void BeginPass(VkCommandBuffer commands, string name, bool compute = false)
    {
        _names[_slot * 2 + (compute ? 1 : 0)].Add(name);
        Write(commands, VkPipelineStageFlagBits.PipelineStageTopOfPipeBit, 0, compute);
    }

    public void EndPass(VkCommandBuffer commands, bool compute = false) =>
        Write(commands, VkPipelineStageFlagBits.PipelineStageBottomOfPipeBit, 1, compute);

    /// <summary>What the GPU had started and finished of each frame that isn't done, for the log.</summary>
    public string Describe()
    {
        var text = new StringBuilder();
        foreach (var list in Enumerable.Range(0, _names.Length).OrderBy(list => _frames[list / 2]))
        {
            var names = _names[list];
            var started = Math.Clamp((int)Marks[list * 2], 0, names.Count);
            var finished = Math.Clamp((int)Marks[list * 2 + 1], 0, names.Count);
            if (names.Count == 0 || finished >= names.Count) continue;
            text.Append($"Frame {_frames[list / 2]}{(list % 2 == 1 ? " on the compute queue" : "")}: finished {finished} of {names.Count} passes, up to {(finished > 0 ? names[finished - 1] : "none")}. ");
            text.Append(started > finished ? $"Started and not finished: {string.Join(", ", names[finished..started])}. " : "Started no other. ");
        }
        return text.Length > 0 ? text.ToString() : "The GPU finished every pass";
    }

    private void Write(VkCommandBuffer commands, VkPipelineStageFlagBits stage, int place, bool compute)
    {
        var list = _slot * 2 + (compute ? 1 : 0);
        Vk.CmdWriteBufferMarkerAMD(commands, stage, _buffer, (ulong)((list * 2 + place) * sizeof(uint)), (uint)_names[list].Count);
    }

    public void Dispose()
    {
        if (Current == this) Current = null;
        Vk.DestroyBuffer(_vk.Device, _buffer, null);
        _vk.Allocator?.Free(_memory);
    }
}
