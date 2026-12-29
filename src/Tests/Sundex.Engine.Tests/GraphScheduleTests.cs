using OpenTK.Graphics.Vulkan;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Tests;

/// <summary>Which passes async compute runs at the same time, and what waits for what. Nothing here runs on a GPU.</summary>
public class GraphScheduleTests
{
    /// <summary>A pass by what it does: on the compute queue, recorded in parallel, allowed to overlap, and its accesses.</summary>
    private readonly record struct Pass(string Name, bool Compute, bool Parallel, bool Overlaps, bool SideEffects,
        BufferHandle[] Reads, BufferHandle[] Writes, TextureHandle[] Tested);

    private readonly RenderGraph _graph = new();
    private readonly List<ScheduleStep> _steps = [];

    private BufferHandle Buffer() => _graph.CreateBuffer(new TransientBuffer(BufferUsage.Storage, 64));

    private void Add(string name, bool compute = false, bool parallel = false, bool overlaps = false, bool sideEffects = true,
        BufferHandle[]? reads = null, BufferHandle[]? writes = null, TextureHandle[]? tested = null, TextureHandle[]? sampled = null) =>
        _graph.AddPass(name, compute ? PassQueue.AsyncCompute : PassQueue.Graphics,
            (new Pass(name, compute, parallel, overlaps, sideEffects, reads ?? [], writes ?? [], tested ?? []), Sampled: sampled ?? []),
            static (ref PassBuilder b, in (Pass Pass, TextureHandle[] Sampled) s) =>
            {
                foreach (var buffer in s.Pass.Reads) b.Read(buffer);
                foreach (var buffer in s.Pass.Writes) b.Write(buffer);
                foreach (var texture in s.Pass.Tested) b.Depth(texture, readOnly: true);
                foreach (var texture in s.Sampled) b.Read(texture);
                if (s.Pass.Parallel) b.Parallel();
                if (s.Pass.Overlaps) b.OverlapsCompute();
                if (s.Pass.SideEffects) b.SideEffects();
            },
            static (ICommandList _, in PassResources _, in (Pass, TextureHandle[]) _) => { });

    /// <summary>The steps as text: names of passes, <c>c(...)</c> for a batch, <c>p(...)</c> for parallel ones and <c>join/n</c>.</summary>
    private string Schedule(bool hasComputeQueue = true, bool serialize = false)
    {
        _graph.Compile();
        GraphSchedule.Build(_graph, hasComputeQueue, serialize, _steps);
        return string.Join(" ", _steps.Select(step => step.Kind switch
        {
            ScheduleStepKind.Join => $"join/{step.Count}",
            ScheduleStepKind.Compute => $"c({Names(step)})",
            ScheduleStepKind.Parallel => $"p({Names(step)})",
            _ => Names(step)
        }));

        string Names(ScheduleStep step) =>
            string.Join(" ", Enumerable.Range(step.First, step.Count).Select(i => _graph.Passes[_graph.CurrentCompiled.LivePassIndices[i]].Name));
    }

    [Fact]
    public void ComputePassesInARow_AreOneBatch_AndTheWaitIsBeforeTheFirstReader()
    {
        BufferHandle depth = Buffer(), clusters = Buffer(), light = Buffer(), shadow = Buffer();
        Add("Depth", writes: [depth]);
        Add("Bounds", compute: true, reads: [depth], writes: [clusters]);
        Add("Lights", compute: true, reads: [clusters], writes: [light]);
        Add("Shadow", overlaps: true, writes: [shadow]);
        Add("Tiles", overlaps: true, reads: [shadow]);
        Add("Forward", overlaps: true, reads: [light, shadow]);
        Add("Tonemap", overlaps: true, reads: [light]);
        Assert.Equal("Depth c(Bounds Lights) Shadow Tiles join/2 Forward Tonemap", Schedule());
    }

    [Fact]
    public void AGraphicsPass_WaitsToWriteWhatABatchReadsOrWrites()
    {
        BufferHandle read = Buffer(), written = Buffer();
        Add("Compute", compute: true, reads: [read], writes: [written]);
        Add("Reader", overlaps: true, reads: [read]);
        Add("Writer", overlaps: true, writes: [read]);
        Assert.Equal("c(Compute) Reader join/1 Writer", Schedule());

        _graph.Reset();
        (read, written) = (Buffer(), Buffer());
        Add("Compute", compute: true, reads: [read], writes: [written]);
        Add("Reader", overlaps: true, reads: [read]);
        Add("Writer", overlaps: true, writes: [written]);
        Assert.Equal("c(Compute) Reader join/1 Writer", Schedule());
    }

    /// <summary>Drawing with a depth buffer moves it to another layout, even if the pass doesn't write it.</summary>
    [Fact]
    public void ADepthAttachmentThatIsOnlyTested_CountsAsWritten()
    {
        var depth = _graph.CreateTexture(new TransientTexture(8, 8, TextureFormat.Depth32Float));
        Add("Compute", compute: true, sampled: [depth]);
        Add("Clouds", overlaps: true, sampled: [depth]);
        Add("Sky", overlaps: true, tested: [depth]);
        Assert.Equal("c(Compute) Clouds join/1 Sky", Schedule());
    }

    [Fact]
    public void TwoImportsOfATexture_AreTheSameTexture()
    {
        using var texture = new GPUTexture { Width = 8, Height = 8, Format = TextureFormat.R32Float };
        using var other = new GPUTexture { Width = 8, Height = 8, Format = TextureFormat.R32Float };
        Add("Compute", compute: true, sampled: [_graph.Import(texture)]);
        Add("Other", overlaps: true, tested: [_graph.Import(other)]);
        Add("Same", overlaps: true, tested: [_graph.Import(texture)]);
        Assert.Equal("c(Compute) Other join/1 Same", Schedule());
    }

    /// <summary>A batch is submitted after all graphics passes before it, so it needs no wait of its own to read their output.</summary>
    [Fact]
    public void ABatch_GoesAfterTheOverlappedPassThatItReads_AndTheEarlierBatchStillRuns()
    {
        BufferHandle first = Buffer(), shadow = Buffer(), second = Buffer();
        Add("Compute1", compute: true, writes: [first]);
        Add("Shadow", overlaps: true, writes: [shadow]);
        Add("Compute2", compute: true, reads: [shadow], writes: [second]);
        Add("Sky", overlaps: true);
        Add("Reader", overlaps: true, reads: [first]);
        Assert.Equal("c(Compute1) Shadow c(Compute2) Sky join/1 Reader", Schedule());
    }

    [Fact]
    public void PassesThatDontSayTheyCanOverlap_Wait()
    {
        Add("Compute", compute: true);
        Add("Custom");
        Add("Compute2", compute: true);
        Add("Shadow", overlaps: true);
        Add("Custom2");
        Assert.Equal("c(Compute) join/0 Custom c(Compute2) Shadow join/1 Custom2", Schedule());
    }

    [Fact]
    public void ABatchThatNothingReads_IsWaitedForAtTheEnd()
    {
        Add("Compute", compute: true);
        Add("Shadow", overlaps: true);
        Assert.Equal("c(Compute) Shadow join/1", Schedule());

        _graph.Reset();
        Add("Shadow", overlaps: true);
        Add("Compute", compute: true);
        Assert.Equal("Shadow c(Compute) join/0", Schedule());
    }

    [Fact]
    public void ParallelPasses_WaitTogether_AndNeverHoldAComputePass()
    {
        var shared = Buffer();
        Add("A", parallel: true, overlaps: true);
        Add("Compute", compute: true, parallel: true, writes: [shared]);
        Add("B", parallel: true, overlaps: true);
        Add("C", parallel: true, overlaps: true);
        Add("D", overlaps: true);
        Add("E", parallel: true, overlaps: true);
        Add("F", parallel: true, overlaps: true, reads: [shared]);
        Assert.Equal("p(A) c(Compute) p(B C) D join/3 p(E F)", Schedule());
        Assert.Equal("p(A Compute B C) D p(E F)", Schedule(hasComputeQueue: false));
    }

    [Fact]
    public void CulledPasses_NeitherBatchNorWait()
    {
        BufferHandle dead = Buffer(), live = Buffer();
        Add("Compute", compute: true, writes: [live]);
        Add("DeadReader", sideEffects: false, reads: [live], writes: [dead]);
        Add("DeadCompute", compute: true, sideEffects: false, writes: [dead]);
        Add("Compute2", compute: true, reads: [live]);
        Add("Shadow", overlaps: true);
        Assert.Equal("c(Compute Compute2) Shadow join/1", Schedule());
        Assert.Equal(2, _graph.CurrentCompiled.CulledPassCount);
    }

    [Fact]
    public void OnePassAtATime_WaitsAfterEachComputePass()
    {
        Add("Compute", compute: true);
        Add("Compute2", compute: true);
        Add("Shadow", overlaps: true);
        Assert.Equal("c(Compute) join/0 c(Compute2) join/0 Shadow", Schedule(serialize: true));
    }

    [Fact]
    public void WithoutAComputeQueue_PassesStayInTheirOrder()
    {
        Add("A");
        Add("Compute", compute: true);
        Add("B", parallel: true);
        Add("C");
        Assert.Equal("A Compute p(B) C", Schedule(hasComputeQueue: false));
        Assert.Equal("A Compute p(B) C", Schedule(hasComputeQueue: false, serialize: true));
    }

    /// <summary>
    ///     Random graphs, run by what the steps promise: a batch starts after everything before it on both queues, and graphics
    ///     passes start after the batches before the last join. Passes that conflict must then have an order.
    /// </summary>
    [Fact]
    public void ConflictingPasses_NeverOverlap()
    {
        var random = new Random(4);
        var (overlaps, joins) = (0, 0);
        for (var round = 0; round < 3000; round++)
        {
            _graph.Reset();
            var buffers = new BufferHandle[random.Next(1, 9)];
            for (var i = 0; i < buffers.Length; i++) buffers[i] = Buffer();
            var passes = new Pass[random.Next(1, 14)];
            for (var i = 0; i < passes.Length; i++)
            {
                BufferHandle[] Some() => [.. buffers.Where(_ => random.Next(buffers.Length + 1) == 0)];
                var compute = random.Next(3) == 0;
                passes[i] = new Pass($"{i}", compute, random.Next(4) == 0, random.Next(5) > 0, random.Next(4) > 0, Some(), Some(), []);
                Add(passes[i].Name, compute, passes[i].Parallel, passes[i].Overlaps, passes[i].SideEffects, passes[i].Reads, passes[i].Writes);
            }
            Schedule(serialize: round % 10 == 0);

            var live = _graph.CurrentCompiled.LivePassIndices;
            var next = 0;
            var waited = 0; // passes of batches that graphics has waited for, by their place in live
            for (var s = 0; s < _steps.Count; s++)
            {
                var step = _steps[s];
                Assert.Equal(next, step.First);
                if (step.Kind == ScheduleStepKind.Join)
                {
                    joins++;
                    waited = step.First;
                    continue;
                }
                for (var i = step.First; i < step.First + step.Count; i++, next++)
                {
                    var pass = passes[live[i]];
                    Assert.Equal(step.Kind == ScheduleStepKind.Compute, pass.Compute);
                    Assert.Equal(step.Kind == ScheduleStepKind.Parallel, pass.Parallel && !pass.Compute);
                    if (pass.Compute) continue;
                    for (var c = waited; c < step.First; c++)
                    {
                        var other = passes[live[c]];
                        if (!other.Compute) continue;
                        overlaps++;
                        Assert.True(pass.Overlaps);
                        Assert.Empty(pass.Writes.Intersect(other.Writes.Concat(other.Reads)));
                        Assert.Empty(pass.Reads.Intersect(other.Writes));
                    }
                }
            }
            Assert.Equal(live.Count, next);
            // Whatever comes after the graph has no compute work left beside it.
            Assert.DoesNotContain(Enumerable.Range(waited, live.Count - waited), i => passes[live[i]].Compute);
        }
        Assert.True(overlaps > 1000 && joins > 1000, $"{overlaps} overlaps and {joins} joins.");
    }

    /// <summary>A queue without graphics takes no graphics stages. They become all commands, which reach what the batch waited for.</summary>
    [Fact]
    public void BarriersForTheComputeQueue_NameNoGraphicsStages()
    {
        const VkPipelineStageFlagBits2 compute = VkPipelineStageFlagBits2.PipelineStage2ComputeShaderBit;
        const VkAccessFlagBits2 write = VkAccessFlagBits2.Access2ShaderStorageWriteBit;
        const VkAccessFlagBits2 anything = VkAccessFlagBits2.Access2MemoryReadBit | VkAccessFlagBits2.Access2MemoryWriteBit;
        const VkPipelineStageFlagBits2 all = VkPipelineStageFlagBits2.PipelineStage2AllCommandsBit;
        Assert.Equal((compute, write), VkGraphicsDevice.ForComputeQueue(compute, write));
        Assert.Equal(default, VkGraphicsDevice.ForComputeQueue(0, 0));
        Assert.Equal((all, anything), VkGraphicsDevice.ForComputeQueue(compute | VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit, write));
        Assert.Equal((all, default(VkAccessFlagBits2)), VkGraphicsDevice.ForComputeQueue(VkPipelineStageFlagBits2.PipelineStage2FragmentShaderBit, 0));
        foreach (var stage in (VkPipelineStageFlagBits2[])
                 [
                     VkPipelineStageFlagBits2.PipelineStage2VertexInputBit, VkPipelineStageFlagBits2.PipelineStage2IndexInputBit,
                     VkPipelineStageFlagBits2.PipelineStage2VertexShaderBit, VkPipelineStageFlagBits2.PipelineStage2TaskShaderBitExt,
                     VkPipelineStageFlagBits2.PipelineStage2MeshShaderBitExt, VkPipelineStageFlagBits2.PipelineStage2EarlyFragmentTestsBit,
                     VkPipelineStageFlagBits2.PipelineStage2LateFragmentTestsBit, VkPipelineStageFlagBits2.PipelineStage2ColorAttachmentOutputBit,
                     VkPipelineStageFlagBits2.PipelineStage2AllGraphicsBit, VkPipelineStageFlagBits2.PipelineStage2BlitBit,
                     VkPipelineStageFlagBits2.PipelineStage2FragmentShadingRateAttachmentBitKhr
                 ])
            Assert.Equal(all, VkGraphicsDevice.ForComputeQueue(stage | compute, write).Stages);
    }
}
