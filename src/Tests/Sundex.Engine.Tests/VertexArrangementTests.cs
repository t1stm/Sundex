using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Abstract;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Engine.Tests;

public class VertexArrangementTests
{
    [StructLayout(LayoutKind.Sequential)]
    private record struct TestVertex(Vector3 Position, Vector2 Uv, uint Color) : IVertexData
    {
        public static void DescribeLayout(VertexBufferLayout layout)
        {
            layout.Push(VertexFormat.Float, 3);
            layout.Push(VertexFormat.Float, 2);
            layout.Push(VertexFormat.NormalizedByte, 4);
        }
    }

    [Theory]
    [InlineData(VertexArrangement.AoS, 0)]
    [InlineData(VertexArrangement.SoA, 0)]
    [InlineData(VertexArrangement.AoSoA, 4)]
    [InlineData(VertexArrangement.AoSoA, 8)]
    [InlineData(VertexArrangement.AoSoA, 16)]
    [InlineData(VertexArrangement.AoSoA, 64)]
    public void Indexer_And_AddressOf_MatchRawBytes(VertexArrangement arrangement, int blockSize)
    {
        const int count = 73;
        using var stream = new VertexStream<TestVertex>(VertexStepRate.Instance, arrangement, blockSize);
        stream.Resize(count);

        for (var i = 0; i < count; i++)
        {
            stream[i] = new TestVertex(
                new Vector3(i, i * 2.5f, -i),
                new Vector2(i * 0.1f, i * 0.2f),
                (uint)(0xFF000000u + (uint)i));
        }

        var raw = stream.RawBytes;
        var cap = stream.ElementCapacity;
        var layout = stream.Layout;

        for (var i = 0; i < count; i++)
        {
            var expected = stream[i];
            var pos = MemoryMarshal.Read<Vector3>(raw.Slice(layout.AddressOf(0, i, cap), 12));
            var uv = MemoryMarshal.Read<Vector2>(raw.Slice(layout.AddressOf(1, i, cap), 8));
            var col = MemoryMarshal.Read<uint>(raw.Slice(layout.AddressOf(2, i, cap), 4));

            Assert.Equal(expected.Position, pos);
            Assert.Equal(expected.Uv, uv);
            Assert.Equal(expected.Color, col);
        }
    }

    [Fact]
    public void Writer_AoS_Records_AliasesBytesAndEmitsDirtyRange()
    {
        using var stream = new VertexStream<TestVertex>(VertexStepRate.Vertex, VertexArrangement.AoS);
        stream.Resize(10);
        stream.Uploaded();

        using (var writer = stream.Write())
        {
            var span = writer.Records(3, 2);
            span[0] = new TestVertex(new Vector3(1, 2, 3), new Vector2(4, 5), 6);
            span[1] = new TestVertex(new Vector3(7, 8, 9), new Vector2(10, 11), 12);
        }

        Assert.Equal(new Vector3(1, 2, 3), stream[3].Position);
        Assert.Equal(new Vector3(7, 8, 9), stream[4].Position);

        var sink = new RecordingSink();
        stream.CollectUploads(ref sink);
        var update = Assert.Single(sink.Updates);
        Assert.Equal(3 * 24, update.Offset);
        Assert.Equal(2 * 24, update.Length);
    }

    [Fact]
    public void Writer_SoA_Column_AliasesBytesAndEmitsPerColumnDirtyRanges()
    {
        using var stream = new VertexStream<TestVertex>(VertexStepRate.Instance, VertexArrangement.SoA);
        stream.Resize(20);
        stream.Uploaded();

        using (var writer = stream.Write())
        {
            var uvs = writer.Column<Vector2>(1, 5, 3);
            uvs[0] = new Vector2(1.5f, 2.5f);
            uvs[2] = new Vector2(3.5f, 4.5f);
        }

        Assert.Equal(new Vector2(1.5f, 2.5f), stream[5].Uv);
        Assert.Equal(new Vector2(3.5f, 4.5f), stream[7].Uv);

        var sink = new RecordingSink();
        stream.CollectUploads(ref sink);
        var update = Assert.Single(sink.Updates);
        Assert.Equal(stream.Layout.AddressOf(1, 5, stream.ElementCapacity), update.Offset);
        Assert.Equal(3 * 8, update.Length);
    }

    [Fact]
    public void Writer_AoSoA_Block_AliasesBytesAndEmitsDirtyBlockRange()
    {
        using var stream = new VertexStream<TestVertex>(VertexStepRate.Instance, VertexArrangement.AoSoA, 4);
        stream.Resize(10);
        stream.Uploaded();

        using (var writer = stream.Write())
        {
            var colors = writer.Block<uint>(2, 1);
            colors[2] = 0xDEADBEEFu; // element 4 + 2 = 6
        }

        Assert.Equal(0xDEADBEEFu, stream[6].Color);

        var sink = new RecordingSink();
        stream.CollectUploads(ref sink);
        var update = Assert.Single(sink.Updates);
        Assert.Equal(4 * 24, update.Offset);
        Assert.Equal(4 * 24, update.Length);
    }

    [Fact]
    public void Resize_SoA_PreservesExistingRecordsAcrossCapacityBoundary()
    {
        using var stream = new VertexStream<TestVertex>(VertexStepRate.Instance, VertexArrangement.SoA);
        stream.Resize(10); // EffectiveCapacity = 16
        for (var i = 0; i < 10; i++)
            stream[i] = new TestVertex(new Vector3(i, 0, 0), new Vector2(0, i), (uint)i);

        stream.Resize(25); // EffectiveCapacity = 32
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(new Vector3(i, 0, 0), stream[i].Position);
            Assert.Equal(new Vector2(0, i), stream[i].Uv);
            Assert.Equal((uint)i, stream[i].Color);
        }
    }

    [Fact]
    public void Pipeline_ResolvesLocationsAndRejectsOverlaps()
    {
        var s0 = new VertexBufferLayout().Push(VertexFormat.Float, 3); // loc 0
        var s1 = new VertexBufferLayout(VertexStepRate.Instance)
            .Push(VertexFormat.Float, 4, location: 1, columns: 4) // locs 1..4
            .Push(VertexFormat.NormalizedByte, 4); // loc 5

        var pipeline = new Pipeline(new PipelineDescription(Shader.Dummy, [s0, s1]));
        Assert.Equal(0, pipeline.VertexBuffers[0].GetElements()[0].Location);
        Assert.Equal([1, 2, 3, 4, 5], [.. pipeline.VertexBuffers[1].GetElements().Select(e => e.Location)]);

        var overlap = new VertexBufferLayout(VertexStepRate.Instance).Push(VertexFormat.Float, 4, location: 0);
        var ex = Assert.Throws<ArgumentException>(() =>
            new Pipeline(new PipelineDescription(Shader.Dummy, [s0, overlap])));
        Assert.Contains("stream 0", ex.Message);
        Assert.Contains("stream 1", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(12)]
    [InlineData(128)]
    public void Layout_RejectsInvalidAoSoABlockSize(int blockSize)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VertexBufferLayout.Of<TestVertex>(VertexStepRate.Instance, VertexArrangement.AoSoA, blockSize));
    }

    [Fact]
    public void Layout_RejectsDivisorAboveOneOnVertexRate()
    {
        var layout = new VertexBufferLayout(VertexStepRate.Vertex) { Divisor = 2 }
            .Push(VertexFormat.Float, 3);
        Assert.Throws<InvalidOperationException>(() =>
            new Pipeline(new PipelineDescription(Shader.Dummy, [layout])));
    }

    [Fact]
    public void SetData_AgainBeforeTheUpload_UploadsOnlyTheNewerData()
    {
        using var buffer = new GpuBuffer<int>(BufferUsage.Storage);
        buffer.SetData(new int[1000]);
        buffer.SetData([1, 2, 3]);
        var sink = new RecordingSink();
        buffer.CollectUploads(ref sink);
        Assert.Equal(3 * sizeof(int), sink.ReplacedCapacity);

        buffer.Uploaded();
        sink = new RecordingSink();
        buffer.CollectUploads(ref sink);
        Assert.Null(sink.ReplacedCapacity);
    }

    private struct RecordingSink : IUploadSink
    {
        public RecordingSink() { }
        public List<(int Offset, int Length)> Updates { get; } = [];
        public int? ReplacedCapacity { get; private set; }

        public void Replace(ReadOnlySpan<byte> data, int byteCapacity) => ReplacedCapacity = byteCapacity;
        public void Update(int byteOffset, ReadOnlySpan<byte> data) => Updates.Add((byteOffset, data.Length));
    }
}
