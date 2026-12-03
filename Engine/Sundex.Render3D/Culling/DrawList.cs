using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D;

/// <summary>One frame's culling result for a view: indirect commands per batch, and the instance IDs they draw.</summary>
internal sealed class DrawList : IDisposable
{
    public GpuOnlyBuffer? Commands { get; private set; }
    public GpuOnlyBuffer? InstanceIds { get; private set; }
    public GpuOnlyBuffer? Counters { get; private set; }

    /// <summary>Whether the commands are mesh task dispatches rather than indexed draws.</summary>
    public bool MeshPath { get; private set; }

    public void Resize(SceneBatches batches, bool meshPath)
    {
        Dispose();
        MeshPath = meshPath;
        var batchCount = Math.Max(1, batches.BatchCount);
        var words = meshPath ? SceneBatches.MeshCommandWords : SceneBatches.VertexCommandWords;
        Commands = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, batchCount * words * sizeof(uint));
        InstanceIds = new GpuOnlyBuffer(BufferUsage.Storage, Math.Max(1, batches.InstanceCount) * sizeof(uint));
        Counters = new GpuOnlyBuffer(BufferUsage.Storage, batchCount * sizeof(uint));
    }

    public void Reset(ICommandList commands, SceneBatches batches)
    {
        if (Commands is null || batches.BatchCount == 0) return;
        if (MeshPath)
        {
            // cull_finalize writes the commands from the counters.
            commands.FillBuffer(Counters!, 0, batches.BatchCount * sizeof(uint), 0);
        }
        else
        {
            commands.CopyBuffer(batches.VertexTemplate, 0, Commands, 0, batches.BatchCount * SceneBatches.VertexCommandWords * sizeof(uint));
        }
    }

    public void Dispose()
    {
        Commands?.Dispose();
        InstanceIds?.Dispose();
        Counters?.Dispose();
    }
}
