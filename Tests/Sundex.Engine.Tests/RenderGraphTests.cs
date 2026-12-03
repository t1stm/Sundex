using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Graph;
using Sundex.Engine.Renderer.Textures;
using Sundex.Testing;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Engine.Tests;

public class RenderGraphTests
{
    private readonly record struct PassState(TextureHandle Color, BufferHandle Buf, AccelerationStructureHandle Tlas);

    [Fact]
    public void DeadPass_IsCulled_WhileImportedOutputAndSideEffectsSurvive()
    {
        var graph = new RenderGraph();
        var outputTex = new GPUTexture
        {
            Width = 64,
            Height = 64,
            Format = TextureFormat.Rgba8Unorm,
            Usage = TextureUsage.RenderTarget | TextureUsage.Sampled
        };

        var hOut = graph.Import(outputTex);
        var hDead = graph.CreateTexture(new TransientTexture(64, 64));
        var hLive = graph.CreateTexture(new TransientTexture(64, 64));

        var deadRan = false;
        var sideEffectRan = false;
        var liveRan = false;

        graph.AddPass("DeadPass", (hDead, 0),
            (ref PassBuilder b, in (TextureHandle Tex, int _) s) => b.Color(s.Tex),
            (ICommandList _, in PassResources _, in (TextureHandle Tex, int _) _) => deadRan = true);

        graph.AddPass("SideEffectPass", (hDead, 1),
            (ref PassBuilder b, in (TextureHandle Tex, int _) s) =>
            {
                b.Color(s.Tex);
                b.SideEffects();
            },
            (ICommandList _, in PassResources _, in (TextureHandle Tex, int _) _) => sideEffectRan = true);

        graph.AddPass("ProduceLive", (hLive, 2),
            (ref PassBuilder b, in (TextureHandle Tex, int _) s) => b.Color(s.Tex),
            (ICommandList _, in PassResources _, in (TextureHandle Tex, int _) _) => liveRan = true);

        graph.AddPass("Composite", (hLive, hOut),
            (ref PassBuilder b, in (TextureHandle Src, TextureHandle Dst) s) =>
            {
                b.Read(s.Src);
                b.Color(s.Dst);
            },
            (ICommandList _, in PassResources _, in (TextureHandle Src, TextureHandle Dst) _) => { });

        var commands = new RecordingCommandList();
        graph.Execute(commands);
        var compiled = graph.CurrentCompiled;

        Assert.Equal(1, compiled.CulledPassCount);
        Assert.Equal(3, compiled.ExecutedPasses.Count);
        Assert.False(deadRan);
        Assert.True(sideEffectRan);
        Assert.True(liveRan);
    }

    [Fact]
    public void NonOverlappingTransients_AliasMemory_WhileOverlappingDoNot()
    {
        var outputTex = new GPUTexture
        {
            Width = 128,
            Height = 128,
            Format = TextureFormat.Rgba8Unorm,
            Usage = TextureUsage.RenderTarget | TextureUsage.Sampled
        };

        // Case 1: sequential non-overlapping t0 ([0,1]) and t1 ([2,3]) -> outSeq
        var gSeq = new RenderGraph();
        var t0 = gSeq.CreateTexture(new TransientTexture(128, 128));
        var t1 = gSeq.CreateTexture(new TransientTexture(128, 128));
        var outSeq = gSeq.Import(outputTex);

        gSeq.AddPass("P0", t0, (ref PassBuilder b, in TextureHandle t) => b.Color(t),
            (ICommandList _, in PassResources _, in TextureHandle _) => { });
        gSeq.AddPass("P1", (t0, outSeq), (ref PassBuilder b, in (TextureHandle A, TextureHandle Dst) s) =>
        {
            b.Read(s.A);
            b.Color(s.Dst);
        }, (ICommandList _, in PassResources _, in (TextureHandle A, TextureHandle Dst) _) => { });
        gSeq.AddPass("P2", t1, (ref PassBuilder b, in TextureHandle t) => b.Color(t),
            (ICommandList _, in PassResources _, in TextureHandle _) => { });
        gSeq.AddPass("P3", (t1, outSeq), (ref PassBuilder b, in (TextureHandle A, TextureHandle Dst) s) =>
        {
            b.Read(s.A);
            b.Color(s.Dst);
        }, (ICommandList _, in PassResources _, in (TextureHandle A, TextureHandle Dst) _) => { });

        gSeq.Execute(new RecordingCommandList());
        var cSeq = gSeq.CurrentCompiled;
        var singleTexSize = cSeq.Aliases[0].Size;
        Assert.Equal(singleTexSize, cSeq.TotalTransientHeapBytes);
        Assert.Equal(cSeq.Aliases[0].Offset, cSeq.Aliases[1].Offset);

        // Case 2: overlapping lifetimes (t0 and t1 both read in P2)
        var gOvl = new RenderGraph();
        var o0 = gOvl.CreateTexture(new TransientTexture(128, 128));
        var o1 = gOvl.CreateTexture(new TransientTexture(128, 128));
        var outOvl = gOvl.Import(outputTex);

        gOvl.AddPass("P0", o0, (ref PassBuilder b, in TextureHandle t) => b.Color(t),
            (ICommandList _, in PassResources _, in TextureHandle _) => { });
        gOvl.AddPass("P1", o1, (ref PassBuilder b, in TextureHandle t) => b.Color(t),
            (ICommandList _, in PassResources _, in TextureHandle _) => { });
        gOvl.AddPass("P2", (o0, o1, outOvl), (ref PassBuilder b, in (TextureHandle A, TextureHandle B, TextureHandle C) s) =>
        {
            b.Read(s.A);
            b.Read(s.B);
            b.Color(s.C);
        }, (ICommandList _, in PassResources _, in (TextureHandle A, TextureHandle B, TextureHandle C) _) => { });

        gOvl.Execute(new RecordingCommandList());
        var cOvl = gOvl.CurrentCompiled;
        Assert.True(cOvl.TotalTransientHeapBytes >= singleTexSize * 2);
        Assert.NotEqual(cOvl.Aliases[0].Offset, cOvl.Aliases[1].Offset);
    }

    [Fact]
    public void Barriers_AreEmitted_ForTexture_Buffer_And_AccelerationStructure()
    {
        var graph = new RenderGraph();
        var outTex = graph.Import(new GPUTexture
        {
            Width = 32,
            Height = 32,
            Format = TextureFormat.Rgba8Unorm,
            Usage = TextureUsage.RenderTarget | TextureUsage.Sampled
        });
        var t = graph.CreateTexture(new TransientTexture(32, 32));
        var buf = graph.CreateBuffer(new TransientBuffer(BufferUsage.Storage, 1024));
        var tlas = graph.CreateAccelerationStructure();

        var state = new PassState(t, buf, tlas);

        graph.AddPass("ComputeWrite", PassQueue.AsyncCompute, state,
            (ref PassBuilder b, in PassState s) =>
            {
                b.Write(s.Buf, BufferAccess.StorageWrite);
                b.Write(s.Tlas);
            },
            (ICommandList _, in PassResources _, in PassState _) => { });

        graph.AddPass("DrawTransient", state,
            (ref PassBuilder b, in PassState s) =>
            {
                b.Read(s.Buf, BufferAccess.Storage);
                b.Read(s.Tlas);
                b.Color(s.Color, new Vector4(1, 0, 0, 1));
            },
            (ICommandList _, in PassResources _, in PassState _) => { });

        graph.AddPass("Present", (t, outTex),
            (ref PassBuilder b, in (TextureHandle Src, TextureHandle Dst) s) =>
            {
                b.Read(s.Src);
                b.Color(s.Dst);
            },
            (ICommandList _, in PassResources _, in (TextureHandle Src, TextureHandle Dst) _) => { });

        graph.Execute(new RecordingCommandList());
        var compiled = graph.CurrentCompiled;
        Assert.Contains(compiled.Barriers, b => b.Kind == GraphResourceKind.Buffer && b.PrevQueue == PassQueue.AsyncCompute);
        Assert.Contains(compiled.Barriers, b => b.Kind == GraphResourceKind.AccelerationStructure && b.PrevQueue == PassQueue.AsyncCompute);
        Assert.Contains(compiled.Barriers, b => b.Kind == GraphResourceKind.Texture);
    }

    [Fact]
    public void SteadyState_Execute_AllocatesZeroBytes()
    {
        var graph = new RenderGraph();
        var commands = new RecordingCommandList();
        var outTex = new GPUTexture
        {
            Width = 64,
            Height = 64,
            Format = TextureFormat.Rgba8Unorm,
            Usage = TextureUsage.RenderTarget | TextureUsage.Sampled
        };

        void BuildFrame()
        {
            var t = graph.CreateTexture(new TransientTexture(64, 64));
            var b = graph.CreateBuffer(new TransientBuffer(BufferUsage.Storage, 256));
            var o = graph.Import(outTex);

            graph.AddPass("WriteBuf", PassQueue.AsyncCompute, b,
                (ref PassBuilder pb, in BufferHandle bh) => pb.Write(bh, BufferAccess.StorageWrite),
                static (ICommandList _, in PassResources _, in BufferHandle _) => { });

            graph.AddPass("DrawT", (t, b),
                (ref PassBuilder pb, in (TextureHandle T, BufferHandle B) s) =>
                {
                    pb.Read(s.B, BufferAccess.Storage);
                    pb.Color(s.T);
                },
                static (ICommandList _, in PassResources _, in (TextureHandle T, BufferHandle B) _) => { });

            graph.AddPass("Out", (t, o),
                (ref PassBuilder pb, in (TextureHandle T, TextureHandle O) s) =>
                {
                    pb.Read(s.T);
                    pb.Color(s.O);
                },
                static (ICommandList _, in PassResources _, in (TextureHandle T, TextureHandle O) _) => { });
        }

        // Warm up schedule cache, pooled boxes, and resource pools
        for (var i = 0; i < 4; i++)
        {
            BuildFrame();
            graph.Execute(commands);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            BuildFrame();
            graph.Execute(commands);
        }
        var after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
    }
}
