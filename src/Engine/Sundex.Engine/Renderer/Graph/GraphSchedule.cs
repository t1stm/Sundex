namespace Sundex.Engine.Renderer.Graph;

internal enum ScheduleStepKind
{
    /// <summary>One pass on the graphics queue.</summary>
    Graphics,

    /// <summary>Passes on the graphics queue that are recorded side by side.</summary>
    Parallel,

    /// <summary>
    ///     A batch of passes for the compute queue, submitted together. It waits for all graphics passes before it and for the
    ///     batches before it. The graphics passes after it run at the same time until a <see cref="Join" />.
    /// </summary>
    Compute,

    /// <summary>What follows on the graphics queue waits for all batches so far. <see cref="ScheduleStep.Count" /> is how many passes before it don't.</summary>
    Join
}

/// <param name="Kind">What to do.</param>
/// <param name="First">The place of the first pass in <see cref="CompiledGraph.LivePassIndices" />, for a join of the pass after it.</param>
/// <param name="Count">How many passes.</param>
internal readonly record struct ScheduleStep(ScheduleStepKind Kind, int First, int Count);

/// <summary>Decides which passes of a compiled graph run at the same time on the graphics and the compute queue.</summary>
internal static class GraphSchedule
{
    /// <summary>
    ///     Fills <paramref name="steps" /> in the order to record them in. Without a compute queue, all passes run on the graphics
    ///     queue. With <paramref name="serialize" />, each compute pass is a batch that the next pass waits for.
    /// </summary>
    public static void Build(RenderGraph graph, bool hasComputeQueue, bool serialize, List<ScheduleStep> steps)
    {
        steps.Clear();
        var live = graph.CurrentCompiled.LivePassIndices;
        var passes = graph.Passes;
        var running = -1; // the first pass of the batches that no graphics pass has waited for
        var overlapping = 0; // graphics passes since the last batch
        for (var i = 0; i < live.Count;)
        {
            var count = 1;
            if (IsCompute(i))
            {
                while (!serialize && i + count < live.Count && IsCompute(i + count)) count++;
                steps.Add(new ScheduleStep(ScheduleStepKind.Compute, i, count));
                if (serialize) steps.Add(new ScheduleStep(ScheduleStepKind.Join, i + count, 0));
                else if (running < 0) running = i;
                overlapping = 0;
                i += count;
                continue;
            }

            var parallel = passes[live[i]].IsParallel;
            while (parallel && i + count < live.Count && passes[live[i + count]].IsParallel && !IsCompute(i + count)) count++;
            if (running >= 0)
            {
                if (MustWait(graph, running, i, count))
                {
                    steps.Add(new ScheduleStep(ScheduleStepKind.Join, i, overlapping));
                    running = -1;
                }
                else overlapping += count;
            }
            steps.Add(new ScheduleStep(parallel ? ScheduleStepKind.Parallel : ScheduleStepKind.Graphics, i, count));
            i += count;
        }

        // What the frame records after the graph can read anything, and the next frame reuses the graph's textures.
        if (running >= 0) steps.Add(new ScheduleStep(ScheduleStepKind.Join, live.Count, overlapping));
        return;

        bool IsCompute(int at) => hasComputeQueue && passes[live[at]].Queue == PassQueue.AsyncCompute;
    }

    /// <summary>Whether one of the graphics passes can't run beside the compute passes from <paramref name="running" /> up to them.</summary>
    private static bool MustWait(RenderGraph graph, int running, int first, int count)
    {
        var live = graph.CurrentCompiled.LivePassIndices;
        var passes = graph.Passes;
        for (var i = first; i < first + count; i++)
        {
            var pass = passes[live[i]];
            if (!pass.OverlapsCompute) return true;
            for (var c = running; c < first; c++)
                if (passes[live[c]].Queue == PassQueue.AsyncCompute && Conflict(graph, pass, passes[live[c]])) return true;
        }
        return false;
    }

    private static bool Conflict(RenderGraph graph, RenderGraph.PassRecord a, RenderGraph.PassRecord b)
    {
        var accesses = graph.Accesses;
        for (var i = a.AccessStart; i < a.AccessStart + a.AccessCount; i++)
        for (var j = b.AccessStart; j < b.AccessStart + b.AccessCount; j++)
            if ((Writes(accesses[i]) || Writes(accesses[j])) && IsSame(graph, accesses[i].ResourceIndex, accesses[j].ResourceIndex))
                return true;
        return false;
    }

    // An attachment is moved to another layout, also when the pass only tests against it.
    private static bool Writes(in GraphResourceAccess access) =>
        access.Access != GraphAccessKind.Read || access.IsColorAttachment || access.IsDepthAttachment;

    // Each import of a resource has its own index.
    private static bool IsSame(RenderGraph graph, int a, int b)
    {
        if (a == b) return true;
        var x = graph.Resources[a];
        var y = graph.Resources[b];
        return x.IsImported && y.IsImported && x.Kind == y.Kind && x.ImportedTexture == y.ImportedTexture &&
               x.ImportedBuffer == y.ImportedBuffer && x.ImportedAccelerationStructure == y.ImportedAccelerationStructure;
    }
}
