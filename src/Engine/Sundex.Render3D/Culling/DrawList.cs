using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D;

/// <summary>One frame's culling result for a view: indirect commands for its batches, and the instance IDs they draw.</summary>
internal sealed class DrawList : IDisposable
{
    public GpuOnlyBuffer? Commands { get; private set; }
    public GpuOnlyBuffer? InstanceIds { get; private set; }

    /// <summary>
    ///     How many instances each batch draws, then the batch of each command on the mesh path, and then the number of
    ///     commands in each bucket. Only batches that draw something get a command.
    /// </summary>
    public GpuOnlyBuffer? Counters { get; private set; }

    public GpuOnlyBuffer? VisibleEntries { get; private set; }

    /// <summary>Whether the commands are mesh task dispatches rather than indexed draws.</summary>
    public bool MeshPath { get; private set; }

    /// <summary>Whether this draw list uses per-instance back-to-front sorting (transparents).</summary>
    public bool SortedPerInstance { get; private set; }

    public int SortedCapacity { get; private set; }
    public int SortedPow2Capacity { get; private set; }

    public void Resize(ICommandList commands, SceneBatches batches, bool meshPath)
    {
        Dispose();
        MeshPath = meshPath;
        SortedPerInstance = false;
        SortedCapacity = 0;
        SortedPow2Capacity = 0;
        var batchCount = Math.Max(1, batches.BatchCount);
        var words = meshPath ? SceneBatches.MeshCommandWords : SceneBatches.VertexCommandWords;
        var cmdBytes = batchCount * words * sizeof(uint);
        var counterBytes = (batchCount * 2 + batches.Buckets.Length) * sizeof(uint);
        Commands = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, cmdBytes);
        InstanceIds = new GpuOnlyBuffer(BufferUsage.Storage, Math.Max(1, batches.SlotCount) * sizeof(uint));
        Counters = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, counterBytes);
        if (batches.BatchCount == 0)
        {
            // Zero dummy buffers once on init or transition to empty so downstream passes never observe stale draws.
            commands.FillBuffer(Commands, 0, cmdBytes, 0);
            commands.FillBuffer(Counters, 0, counterBytes, 0);
        }
    }

    public void ResizeSorted(ICommandList commands, int maxInstances)
    {
        Dispose();
        MeshPath = false;
        SortedPerInstance = true;
        var capacity = Math.Max(1, maxInstances);
        var pow2 = 1;
        while (pow2 < capacity) pow2 <<= 1;
        SortedCapacity = capacity;
        SortedPow2Capacity = pow2;

        var cmdBytes = capacity * SceneBatches.VertexCommandWords * sizeof(uint);
        Commands = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, cmdBytes);
        InstanceIds = new GpuOnlyBuffer(BufferUsage.Storage, capacity * sizeof(uint));
        Counters = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, sizeof(uint));
        VisibleEntries = new GpuOnlyBuffer(BufferUsage.Storage, pow2 * 2 * sizeof(uint));

        commands.FillBuffer(Commands, 0, cmdBytes, 0);
        commands.FillBuffer(Counters, 0, sizeof(uint), 0);
    }

    public void Reset(ICommandList commands, SceneBatches batches)
    {
        if (Commands is null) return;
        if (SortedPerInstance)
        {
            commands.FillBuffer(Counters!, 0, sizeof(uint), 0);
            return;
        }
        if (batches.BatchCount == 0) return;
        // cull_finalize writes the commands from the counters.
        commands.FillBuffer(Counters!, 0, batches.BatchCount * sizeof(uint), 0);
    }

    public void Dispose()
    {
        Commands?.Dispose();
        InstanceIds?.Dispose();
        Counters?.Dispose();
        VisibleEntries?.Dispose();
        Commands = null;
        InstanceIds = null;
        Counters = null;
        VisibleEntries = null;
    }
}
