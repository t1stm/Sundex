using System.Diagnostics;
using System.Numerics;
using Sundex.Engine.Renderer.Abstract;

namespace Sundex.Engine.Renderer;

public enum VertexStepRate { Vertex, Instance }
public enum VertexFormat { Float, UInt, UShort, Byte, NormalizedByte, Half, SignedNormalizedShort }

/// <summary>How a stream arranges its attributes in memory.</summary>
public enum VertexArrangement
{
    /// <summary>Array of structures: one record per element, attributes interleaved. The default.</summary>
    AoS,

    /// <summary>Structure of arrays: one packed column per attribute, columns back to back.</summary>
    SoA,

    /// <summary>Array of structures of arrays: SoA inside blocks of <see cref="VertexBufferLayout.BlockSize" /> elements.</summary>
    AoSoA
}

/// <summary>
///     Who reads a pipeline's vertex streams: the GPU's fixed-function vertex input, or loads the backend
///     generates into the vertex shader. Either way the vertex shader keeps its <c>[[vk::location(N)]]</c>
///     input fields and the draw code doesn't change. This doesn't select manual pulling, where a shader
///     calls stream accessors itself and the pipeline binds no streams.
/// </summary>
public enum VertexFetch
{
    /// <summary>
    ///     The default. Per stream, fixed-function vertex input when it can express the stream, generated
    ///     loads otherwise.
    /// </summary>
    PreferFixedFunction,

    /// <summary>
    ///     Every stream is read by generated loads, for comparing the two paths on the same data.
    /// </summary>
    ShaderGenerated
}

public readonly record struct VertexBufferElement(
    VertexFormat Format,
    int Count,
    int Offset,
    int Location,
    string? Name = null);

public sealed class VertexBufferLayout(VertexStepRate stepRate = VertexStepRate.Vertex)
{
    private readonly List<VertexBufferElement> _elements = [];
    private IReadOnlyList<VertexBufferElement>? _view;
    private int _stride;

    public VertexStepRate StepRate { get; } = stepRate;
    public VertexArrangement Arrangement { get; init; } = VertexArrangement.AoS;

    /// <summary>Elements per AoSoA block: a power of two from 4 to 64. Unused by the other arrangements.</summary>
    public int BlockSize { get; init; }

    /// <summary>Instances that share one element. Instance-rate layouts only.</summary>
    public int Divisor { get; init; } = 1;

    /// <summary>
    ///     Appends an attribute of <paramref name="count" /> components (1 to 4) in <paramref name="format" />.
    ///     Without a location, it takes the one after the previous element's last location, counting across
    ///     the pipeline's streams as today. <paramref name="columns" /> above 1 appends a matrix of that many
    ///     columns, one location each, and needs an instance-rate layout. <paramref name="name" /> names the
    ///     attribute in manual-pulling accessors.
    /// </summary>
    public VertexBufferLayout Push(VertexFormat format, int count, int location = -1, int columns = 1,
        string? name = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 4);
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(columns, 4);
        ArgumentOutOfRangeException.ThrowIfLessThan(location, -1);
        if (columns > 1 && StepRate != VertexStepRate.Instance)
            throw new InvalidOperationException("Matrix attributes require an instance-rate layout.");

        var size = FormatSize(format);
        for (var column = 0; column < columns; column++)
        {
            var resolved = location < 0 ? -1 : location + column;
            _elements.Add(new VertexBufferElement(format, count, _stride, resolved, name));
            _stride += count * size;
        }
        return this;
    }

    public VertexBufferLayout Pad(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        _stride += bytes;
        return this;
    }

    /// <summary>A layout filled by <typeparamref name="T" />'s DescribeLayout.</summary>
    public static VertexBufferLayout Of<T>(VertexStepRate stepRate = VertexStepRate.Vertex,
        VertexArrangement arrangement = VertexArrangement.AoS, int blockSize = 0)
        where T : unmanaged, IVertexData
    {
        var layout = new VertexBufferLayout(stepRate)
        {
            Arrangement = arrangement,
            BlockSize = blockSize
        };
        T.DescribeLayout(layout);
        layout.Validate();
        return layout;
    }

    public IReadOnlyList<VertexBufferElement> GetElements() => _view ??= _elements.AsReadOnly();
    public int GetStride() => _stride;

    internal int RecordSize
    {
        get
        {
            var sum = 0;
            foreach (var element in _elements) sum += element.Count * FormatSize(element.Format);
            return sum;
        }
    }

    internal static int FormatSize(VertexFormat format) => format switch
    {
        VertexFormat.Float => sizeof(float),
        VertexFormat.UInt => sizeof(uint),
        VertexFormat.UShort => sizeof(ushort),
        VertexFormat.Byte => sizeof(byte),
        VertexFormat.NormalizedByte => sizeof(byte),
        VertexFormat.Half => sizeof(ushort),
        VertexFormat.SignedNormalizedShort => sizeof(short),
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    internal int AttributeSize(int attribute) =>
        _elements[attribute].Count * FormatSize(_elements[attribute].Format);

    internal int AttributePrefix(int attribute)
    {
        var sum = 0;
        for (var i = 0; i < attribute; i++)
            sum += _elements[i].Count * FormatSize(_elements[i].Format);
        return sum;
    }

    internal int EffectiveCapacity(int capacity) => Arrangement switch
    {
        VertexArrangement.AoS => capacity,
        VertexArrangement.SoA => capacity == 0 ? 0 : (capacity + 15) / 16 * 16,
        VertexArrangement.AoSoA => capacity == 0 ? 0 : (capacity + BlockSize - 1) / BlockSize * BlockSize,
        _ => throw new UnreachableException()
    };

    internal int ByteSize(int capacity) => Arrangement == VertexArrangement.AoS
        ? capacity * _stride
        : EffectiveCapacity(capacity) * RecordSize;

    internal int AddressOf(int attribute, int element, int capacity)
    {
        var attrSize = AttributeSize(attribute);
        return Arrangement switch
        {
            VertexArrangement.AoS => element * _stride + _elements[attribute].Offset,
            VertexArrangement.SoA => EffectiveCapacity(capacity) * AttributePrefix(attribute) + element * attrSize,
            VertexArrangement.AoSoA =>
                (element >> BitOperations.Log2((uint)BlockSize)) * BlockSize * RecordSize +
                BlockSize * AttributePrefix(attribute) +
                (element & (BlockSize - 1)) * attrSize,
            _ => throw new UnreachableException()
        };
    }

    internal void Validate()
    {
        switch (Divisor)
        {
            case < 1:
                throw new ArgumentOutOfRangeException(nameof(Divisor), "Divisor must be at least 1.");
            case > 1 when StepRate != VertexStepRate.Instance:
                throw new InvalidOperationException("Divisor above 1 requires an instance-rate layout.");
        }
        if (Arrangement == VertexArrangement.AoSoA &&
            (BlockSize < 4 || BlockSize > 64 || !BitOperations.IsPow2(BlockSize)))
            throw new ArgumentOutOfRangeException(nameof(BlockSize),
                "AoSoA BlockSize must be a power of two between 4 and 64.");
    }

    internal VertexBufferLayout Snapshot() => SnapshotWithResolvedLocations(_elements);

    internal VertexBufferLayout SnapshotWithResolvedLocations(IReadOnlyList<VertexBufferElement> resolved)
    {
        var snapshot = new VertexBufferLayout(StepRate)
        {
            Arrangement = Arrangement,
            BlockSize = BlockSize,
            Divisor = Divisor,
            _stride = _stride
        };
        snapshot._elements.AddRange(resolved);
        return snapshot;
    }
}
