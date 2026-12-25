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
    private readonly List<string>[] _names = new List<string>[VkGraphicsDevice.FramesInFlight];
    private readonly long[] _frames = new long[VkGraphicsDevice.FramesInFlight];
    private int _slot;

    public VkPassMarks(VkGraphicsDevice vk)
    {
        _vk = vk;
        for (var i = 0; i < _names.Length; i++) _names[i] = [];
        var info = new VkBufferCreateInfo
        {
            sType = VkStructureType.StructureTypeBufferCreateInfo,
            size = (ulong)(_names.Length * 2 * sizeof(uint)),
            usage = VkBufferUsageFlagBits.BufferUsageTransferDstBit,
            sharingMode = VkSharingMode.SharingModeExclusive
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
        _names[slot].Clear();
        Marks.Slice(slot * 2, 2).Clear();
    }

    public void BeginPass(VkCommandBuffer commands, string name)
    {
        _names[_slot].Add(name);
        Write(commands, VkPipelineStageFlagBits.PipelineStageTopOfPipeBit, 0);
    }

    public void EndPass(VkCommandBuffer commands) => Write(commands, VkPipelineStageFlagBits.PipelineStageBottomOfPipeBit, 1);

    /// <summary>What the GPU had started and finished of each frame that isn't done, for the log.</summary>
    public string Describe()
    {
        var text = new StringBuilder();
        foreach (var slot in Enumerable.Range(0, _names.Length).OrderBy(slot => _frames[slot]))
        {
            var names = _names[slot];
            var started = Math.Clamp((int)Marks[slot * 2], 0, names.Count);
            var finished = Math.Clamp((int)Marks[slot * 2 + 1], 0, names.Count);
            if (names.Count == 0 || finished >= names.Count) continue;
            text.Append($"Frame {_frames[slot]}: finished {finished} of {names.Count} passes, up to {(finished > 0 ? names[finished - 1] : "none")}. ");
            text.Append(started > finished ? $"Started and not finished: {string.Join(", ", names[finished..started])}. " : "Started no other. ");
        }
        return text.Length > 0 ? text.ToString() : "The GPU finished every pass";
    }

    private void Write(VkCommandBuffer commands, VkPipelineStageFlagBits stage, int place) =>
        Vk.CmdWriteBufferMarkerAMD(commands, stage, _buffer, (ulong)((_slot * 2 + place) * sizeof(uint)), (uint)_names[_slot].Count);

    public void Dispose()
    {
        if (Current == this) Current = null;
        Vk.DestroyBuffer(_vk.Device, _buffer, null);
        _vk.Allocator?.Free(_memory);
    }
}
