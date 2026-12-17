using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Renderer.Debug;

namespace Sundex.Engine.Backends.Vulkan;

internal sealed unsafe class VkGpuTimer : GpuTimer
{
    private const int SlotCount = 4;
    private readonly VkGraphicsDevice _vk;
    private readonly VkCommandList _commands;
    private readonly VkQueryPool _pool;
    private readonly bool[] _pending = new bool[SlotCount];
    private int _next;
    private bool _running;
    private bool _disposed;

    public VkGpuTimer(VkGraphicsDevice vk, VkCommandList commands)
    {
        _vk = vk;
        _commands = commands;
        var info = new VkQueryPoolCreateInfo
        {
            sType = VkStructureType.StructureTypeQueryPoolCreateInfo,
            queryType = VkQueryType.QueryTypeTimestamp,
            queryCount = SlotCount * 2
        };
        fixed (VkQueryPool* pPool = &_pool)
            VkGraphicsDevice.Check(Vk.CreateQueryPool(vk.Device, &info, null, pPool), "vkCreateQueryPool");
    }

    public override void Begin(ICommandList commandList)
    {
        Validate(commandList);
        if (_running) throw new InvalidOperationException("The timer is already running.");
        Collect();
        if (_pending[_next]) return;

        var first = (uint)(_next * 2);
        Vk.ResetQueryPool(_vk.Device, _pool, first, 2);
        Vk.CmdWriteTimestamp2(_commands.MainCommandBuffer,
            VkPipelineStageFlagBits2.PipelineStage2TopOfPipeBit, _pool, first);
        _running = true;
    }

    public override void End(ICommandList commandList)
    {
        Validate(commandList);
        if (!_running) return;

        var second = (uint)(_next * 2 + 1);
        Vk.CmdWriteTimestamp2(_commands.MainCommandBuffer,
            VkPipelineStageFlagBits2.PipelineStage2BottomOfPipeBit, _pool, second);
        _pending[_next] = true;
        _next = (_next + 1) % SlotCount;
        _running = false;
    }

    public override void Collect()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var results = stackalloc ulong[4]; // [ts0, avail0, ts1, avail1]
        for (var i = 0; i < SlotCount; i++)
        {
            if (!_pending[i]) continue;
            var res = Vk.GetQueryPoolResults(
                _vk.Device,
                _pool,
                (uint)(i * 2),
                2,
                4 * sizeof(ulong),
                results,
                2 * sizeof(ulong),
                VkQueryResultFlagBits.QueryResult64Bit | VkQueryResultFlagBits.QueryResultWithAvailabilityBit);

            if (res == VkResult.NotReady) continue;
            VkGraphicsDevice.Check(res, "vkGetQueryPoolResults");
            if (results[1] == 0 || results[3] == 0) continue;

            var delta = results[2] - results[0];
            Samples.Add(delta * (double)_vk.TimestampPeriod / 1_000_000.0);
            _pending[i] = false;
        }
    }

    public override void Dispose()
    {
        if (_disposed) return;
        if (_running) End(_commands);
        _disposed = true;
        var pool = _pool;
        if (pool != VkQueryPool.Zero)
            _vk.Retire(() => Vk.DestroyQueryPool(_vk.Device, pool, null));
    }

    private void Validate(ICommandList commandList)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!ReferenceEquals(commandList, _commands))
            throw new ArgumentException("The command list belongs to a different graphics device.", nameof(commandList));
    }
}
