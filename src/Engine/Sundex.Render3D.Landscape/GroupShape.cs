using System.Runtime.InteropServices;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.AssetManagement.Helpers;

namespace Sundex.Render3D.Landscape;

/// <summary>
///     The triangles of one group of a mesh shader. Where the GPU has no mesh shaders, each group is an instance of an
///     indexed draw instead, and the shader's vertex stage places the same vertices.
/// </summary>
internal sealed class GroupShape : IDisposable
{
    private const int ArgsBytes = 5 * sizeof(uint);

    private readonly GpuBuffer<ushort>? _indices;
    private readonly GpuOnlyBuffer? _args;
    private readonly ComputePipeline? _writeArgs;
    private readonly bool _hasMeshShaders;

    /// <param name="indices">Three vertices per triangle.</param>
    /// <param name="writeArgs">Runs group_draw_args.</param>
    /// <param name="indirectDraws">How many indirect draws <see cref="PrepareIndirect" /> can hold.</param>
    private GroupShape(ReadOnlySpan<ushort> indices, bool hasMeshShaders, ComputePipeline? writeArgs = null, int indirectDraws = 0)
    {
        _hasMeshShaders = hasMeshShaders;
        IndexCount = indices.Length;
        if (hasMeshShaders) return;
        _indices = new GpuBuffer<ushort>(BufferUsage.Index) { Placement = MemoryPlacement.Device };
        _indices.SetData(indices);
        if (indirectDraws == 0) return;
        _args = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Indirect, indirectDraws * ArgsBytes);
        _writeArgs = writeArgs;
    }

    public int IndexCount { get; }

    /// <summary>Two triangles per cell, wound like the ground: from the third corner to the second.</summary>
    private static ushort[] Ground(int cells)
    {
        var indices = new List<ushort>();
        for (var z = 0; z < cells; z++)
        for (var x = 0; x < cells; x++)
        {
            var a = z * (cells + 1) + x;
            Add(indices, a + cells + 1, a + cells + 2, a + 1);
            Add(indices, a + cells + 1, a + 1, a);
        }
        return [.. indices];
    }

    /// <summary>Two triangles per cell of a stem's tube, as StemTubeTriangle in tree_stems.slang winds them.</summary>
    private static ushort[] Tube(int sides, int rows)
    {
        var indices = new List<ushort>();
        for (var row = 0; row < rows; row++)
        for (var side = 0; side < sides; side++)
        {
            var a = row * (sides + 1) + side;
            Add(indices, a, a + 1, a + sides + 2);
            Add(indices, a, a + sides + 2, a + sides + 1);
        }
        return [.. indices];
    }

    /// <summary>Strips of <paramref name="segments" /> quads, each with two vertices per row.</summary>
    private static ushort[] Strips(int count, int segments = 1)
    {
        var indices = new List<ushort>();
        for (var strip = 0; strip < count; strip++)
        for (var segment = 0; segment < segments; segment++)
        {
            var a = strip * (segments + 1) * 2 + segment * 2;
            Add(indices, a, a + 1, a + 3);
            Add(indices, a, a + 3, a + 2);
        }
        return [.. indices];
    }

    /// <summary>Quads whose corners go around.</summary>
    private static ushort[] Quads(int count)
    {
        var indices = new List<ushort>();
        for (var a = 0; a < count * 4; a += 4)
        {
            Add(indices, a, a + 1, a + 2);
            Add(indices, a, a + 2, a + 3);
        }
        return [.. indices];
    }

    /// <summary>Triangles that share no vertices, for shaders that look their corners up themselves.</summary>
    private static ushort[] Separate(int triangles)
    {
        var indices = new ushort[triangles * 3];
        for (var i = 0; i < indices.Length; i++) indices[i] = (ushort)i;
        return indices;
    }

    public void Draw(ICommandList commands, int groups)
    {
        if (_hasMeshShaders)
        {
            commands.DrawMeshTasks(groups);
            return;
        }
        commands.SetIndexBuffer(_indices!);
        commands.DrawIndexed(IndexCount, groups);
    }

    /// <summary>
    ///     Reads the group counts at <paramref name="byteOffset" /> for the indirect draw <paramref name="draw" />. Call
    ///     it outside of passes, after the counts are written.
    /// </summary>
    public void PrepareIndirect(ICommandList commands, GpuBuffer groups, int byteOffset, int draw = 0)
    {
        if (_hasMeshShaders) return;
        commands.SetComputePipeline(_writeArgs!);
        commands.SetStorageBuffer(0, groups, writable: false);
        commands.SetStorageBuffer(1, _args!, writable: true);
        commands.PushConstants(new ArgsPush { Source = (uint)byteOffset / sizeof(uint), Target = (uint)(draw * ArgsBytes) / sizeof(uint), Indices = (uint)IndexCount });
        commands.Dispatch(1);
    }

    /// <summary>Draws the group counts at <paramref name="byteOffset" />, which <see cref="PrepareIndirect" /> has read.</summary>
    public void DrawIndirect(ICommandList commands, GpuBuffer groups, int byteOffset, int draw = 0)
    {
        if (_hasMeshShaders) commands.DrawMeshTasksIndirect(groups, byteOffset);
        else DrawInstances(commands, _args!, draw * ArgsBytes);
    }

    /// <summary>Draws the arguments of an indexed draw that a shader has written.</summary>
    public void DrawInstances(ICommandList commands, GpuBuffer arguments, int byteOffset)
    {
        commands.SetIndexBuffer(_indices!);
        commands.DrawIndexedIndirect(arguments, byteOffset, 1);
    }

    public void Dispose()
    {
        _indices?.Dispose();
        _args?.Dispose();
    }

    private static void Add(List<ushort> indices, int a, int b, int c) => indices.AddRange([(ushort)a, (ushort)b, (ushort)c]);

    /// <summary>The shapes of the landscape's groups.</summary>
    public sealed class Set : IDisposable
    {
        public Set(bool hasMeshShaders, ShaderPool shaders)
        {
            HasMeshShaders = hasMeshShaders;
            var writeArgs = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/group_draw_args"));
            GroundTile = new(Ground(8), hasMeshShaders);
            Grass = [NewGrass(3, 1), NewGrass(2, 1), NewGrass(1, 2)];
            DistantTrees = new(Strips(64), hasMeshShaders, writeArgs, 1);
            Particles = new(Strips(64), hasMeshShaders);
            Shrub = new(Separate(60), hasMeshShaders);
            ReliefPiece = new(Separate(64), hasMeshShaders);
            Leaves = new(Quads(16), hasMeshShaders);
            Stem = new(Tube(8, 2), hasMeshShaders);
            StemShadow = new(Tube(4, 1), hasMeshShaders);

            GroupShape NewGrass(int segments, int draws) => new(Strips(32, segments), hasMeshShaders, writeArgs, draws);
        }

        public bool HasMeshShaders { get; }
        public GroupShape GroundTile { get; }

        /// <summary>Per level of detail: blades with three, two and one segments.</summary>
        public GroupShape[] Grass { get; }

        public GroupShape DistantTrees { get; }

        /// <summary>64 quads.</summary>
        public GroupShape Particles { get; }

        public GroupShape Shrub { get; }
        public GroupShape ReliefPiece { get; }
        public GroupShape Leaves { get; }

        /// <summary>As large as GridSides and GridRows in tree_stems.slang.</summary>
        public GroupShape Stem { get; }

        /// <summary>As large as ShadowGridSides in tree_stems.slang.</summary>
        public GroupShape StemShadow { get; }

        public void Dispose()
        {
            GroupShape[] shapes = [GroundTile, .. Grass, DistantTrees, Particles, Shrub, ReliefPiece, Leaves, Stem, StemShadow];
            foreach (var shape in shapes) shape.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ArgsPush
    {
        public uint Source;
        public uint Target;
        public uint Indices;
    }
}
