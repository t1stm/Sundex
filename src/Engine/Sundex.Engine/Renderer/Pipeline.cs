using Sundex.Engine.Renderer.Shaders;

namespace Sundex.Engine.Renderer;

public enum CompareOp { Never, Less, LessOrEqual, Equal, GreaterOrEqual, Greater, Always }
public enum CullMode { None, Back, Front }
public enum BlendMode { Alpha, Opaque, Additive, Premultiplied }
public enum PrimitiveTopology { Triangles, TriangleStrip, Lines, LineStrip, Points }

public readonly record struct DepthState(
    bool Test = false,
    bool Write = false,
    CompareOp Compare = CompareOp.GreaterOrEqual);

public readonly record struct RasterState(
    CullMode Cull = CullMode.None,
    bool DepthClamp = false,
    bool Wireframe = false,
    bool DepthBias = false);

public readonly record struct ShaderConstantValue(string Name, uint RawBits);

public readonly struct ShaderConstants : IEquatable<ShaderConstants>
{
    private readonly ShaderConstantValue[]? _entries;

    private ShaderConstants(ShaderConstantValue[] entries) => _entries = entries;

    public ReadOnlySpan<ShaderConstantValue> Entries => _entries ?? ReadOnlySpan<ShaderConstantValue>.Empty;
    public bool IsEmpty => _entries is null || _entries.Length == 0;

    public ShaderConstants With(string name, bool value) => WithRaw(name, value ? 1u : 0u);
    public ShaderConstants With(string name, int value) => WithRaw(name, unchecked((uint)value));
    public ShaderConstants With(string name, uint value) => WithRaw(name, value);
    public ShaderConstants With(string name, float value) => WithRaw(name, BitConverter.SingleToUInt32Bits(value));

    private ShaderConstants WithRaw(string name, uint rawBits)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var list = _entries is null ? new List<ShaderConstantValue>(1) : new List<ShaderConstantValue>(_entries);
        var idx = list.FindIndex(e => string.Equals(e.Name, name, StringComparison.Ordinal));
        var entry = new ShaderConstantValue(name, rawBits);
        if (idx >= 0) list[idx] = entry;
        else list.Add(entry);
        list.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return new ShaderConstants([.. list]);
    }

    public bool Equals(ShaderConstants other)
    {
        var a = Entries;
        var b = other.Entries;
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    public override bool Equals(object? obj) => obj is ShaderConstants other && Equals(other);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        foreach (var e in Entries) hc.Add(e);
        return hc.ToHashCode();
    }

    public static bool operator ==(ShaderConstants left, ShaderConstants right) => left.Equals(right);
    public static bool operator !=(ShaderConstants left, ShaderConstants right) => !left.Equals(right);
}

public readonly record struct PipelineDescription(
    Shader Shader,
    VertexBufferLayout[] VertexBuffers,
    BlendMode Blend = BlendMode.Alpha,
    PrimitiveTopology Topology = PrimitiveTopology.Triangles,
    VertexFetch Fetch = VertexFetch.PreferFixedFunction)
{
    public DepthState Depth { get; init; }
    public RasterState Raster { get; init; }
    public ShaderConstants Constants { get; init; }

    /// <summary>Whether it follows <see cref="PassDescription.ShadingRate" />. Others shade every pixel.</summary>
    public bool CoarseShading { get; init; }
}

public sealed class Pipeline
{
    public Pipeline(PipelineDescription description)
    {
        Shader = description.Shader;
        Blend = description.Blend;
        Topology = description.Topology;
        Fetch = description.Fetch;
        Depth = description.Depth;
        Raster = description.Raster;
        Constants = description.Constants;
        CoarseShading = description.CoarseShading;

        var resolvedStreams = new VertexBufferLayout[description.VertexBuffers.Length];
        var usedByStream = new Dictionary<int, int>();
        var nextLocation = 0;

        for (var streamIndex = 0; streamIndex < description.VertexBuffers.Length; streamIndex++)
        {
            var layout = description.VertexBuffers[streamIndex];
            layout.Validate();

            var sourceElements = layout.GetElements();
            var resolvedElements = new VertexBufferElement[sourceElements.Count];
            for (var i = 0; i < sourceElements.Count; i++)
            {
                var element = sourceElements[i];
                var location = element.Location >= 0 ? element.Location : nextLocation;
                if (usedByStream.TryGetValue(location, out var otherStream))
                {
                    throw new ArgumentException(
                        $"Vertex attribute location {location} is declared by both stream {otherStream} and stream {streamIndex}.",
                        nameof(description));
                }

                usedByStream[location] = streamIndex;
                resolvedElements[i] = element with { Location = location };
                nextLocation = location + 1;
            }

            resolvedStreams[streamIndex] = layout.SnapshotWithResolvedLocations(resolvedElements);
        }

        VertexBuffers = resolvedStreams;
        HasInstanceAttributes = Array.Exists(VertexBuffers, layout => layout.StepRate == VertexStepRate.Instance);
    }

    public Shader Shader { get; }
    public BlendMode Blend { get; }
    public PrimitiveTopology Topology { get; }
    public VertexFetch Fetch { get; }
    public DepthState Depth { get; }
    public RasterState Raster { get; }
    public ShaderConstants Constants { get; }
    public bool CoarseShading { get; }
    internal VertexBufferLayout[] VertexBuffers { get; }
    internal bool HasInstanceAttributes { get; }

    public void Warm(IGraphicsDevice device, in AttachmentSignature signature) =>
        device.WarmPipeline(this, signature);
}

public sealed class ComputePipeline(Shader shader, ShaderConstants constants = default)
{
    public Shader Shader { get; } = shader;
    public ShaderConstants Constants { get; } = constants;

    /// <summary>
    ///     Whether the shader runs at <see cref="DeviceCapabilities.ComputeSubgroupSize" /> rather than at a size the
    ///     driver picks.
    /// </summary>
    public bool FixedSubgroupSize { get; init; }

    /// <summary>
    ///     Whether <see cref="ICommandList.Dispatch" /> gives the work to the GPU in slices, one after the other. For long
    ///     jobs such as baking a texture: a phone resets its GPU when it is busy with one submission for about two seconds.
    /// </summary>
    public bool Sliced { get; init; }
}
