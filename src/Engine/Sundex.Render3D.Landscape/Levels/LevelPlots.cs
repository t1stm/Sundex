using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Buildings;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     The outlines of a level's houses, with a floor painted in and around each that no plants grow on. The floors lie
///     under everything that's stamped, painted or sculpted. Plots with a height have a plain block standing on them,
///     which <see cref="BuildingMesh" /> shapes. Immutable.
/// </summary>
public sealed class LevelPlots
{
    /// <summary>
    ///     One house. The outline is in world XZ, without repeating its first point. The height is that of the block on it, in
    ///     metres above the lowest ground at its walls, or 0 when there's only the floor.
    /// </summary>
    public readonly record struct Plot(ReadOnlyMemory<Vector2> Outline, byte MaterialId, float Height = 0f);

    /// <summary>The buildings with their middle in a square of <see cref="CellSize" />, and how far their walls reach.</summary>
    internal readonly record struct Cell(int[] Buildings, Vector2 Min, Vector2 Max);

    /// <summary>How far the floor reaches past the walls, in metres, and how far plants stay away from them.</summary>
    public const float Yard = 2.5f;

    public const int MaxPlots = 1 << 21;
    public const int MaxPoints = 1024; // of one outline
    public const float MaxHeight = 1000f;
    internal const int CellSize = 128;

    private const uint Magic = 0x54_4F_4C_50; // "PLOT"
    private const uint Version = 2; // 1 had no heights
    private const float Step = 0.1f; // that points are rounded to
    private const float Farthest = 1e6f;

    private readonly Plot[] _plots;
    private readonly Dictionary<Vector2i, int[]> _byChunk = [];
    private readonly Dictionary<Vector2i, Cell> _cells = [];
    private readonly float _overhang; // how far a building reaches out of its cell at most
    private byte[]? _encoded;

    private LevelPlots(Plot[] plots)
    {
        _plots = plots;
        // Floors fray by a little, and the distance to a clearing is kept past its edge.
        const float reach = Yard + SplineGround.ClearBand;
        for (var i = 0; i < plots.Length; i++)
        {
            var (min, max) = Bounds(plots[i].Outline.Span);
            var (from, to) = (SplineGround.ChunkAt(min - new Vector2(reach)), SplineGround.ChunkAt(max + new Vector2(reach)));
            for (var z = from.Y; z <= to.Y; z++)
            for (var x = from.X; x <= to.X; x++)
            {
                ref var here = ref CollectionsMarshal.GetValueRefOrAddDefault(_byChunk, new Vector2i(x, z), out _);
                here = here is null ? [i] : [.. here, i];
            }
        }

        var cells = new Dictionary<Vector2i, List<int>>();
        for (var i = 0; i < plots.Length; i++)
        {
            if (plots[i].Height <= 0f) continue;
            var (min, max) = Bounds(plots[i].Outline.Span);
            (CollectionsMarshal.GetValueRefOrAddDefault(cells, CellAt((min + max) * 0.5f), out _) ??= []).Add(i);
        }
        foreach (var (at, buildings) in cells)
        {
            var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
            foreach (var i in buildings)
            {
                var (from, to) = Bounds(plots[i].Outline.Span);
                (min, max) = (Vector2.ComponentMin(min, from), Vector2.ComponentMax(max, to));
            }
            _cells[at] = new Cell([.. buildings], min, max);
            var corner = new Vector2(at.X, at.Y) * CellSize;
            var past = Vector2.ComponentMax(corner - min, max - corner - new Vector2(CellSize));
            _overhang = MathF.Max(_overhang, MathF.Max(past.X, past.Y));
        }
    }

    public ReadOnlySpan<Plot> All => _plots;

    internal int ChunkCount => _byChunk.Count;
    internal IEnumerable<Vector2i> Coords => _byChunk.Keys;
    internal bool Contains(Vector2i coord) => _byChunk.ContainsKey(coord);

    /// <summary>Whether any plot has a building on it.</summary>
    public bool HasBuildings => _cells.Count > 0;

    internal static Vector2i CellAt(Vector2 at) => new((int)MathF.Floor(at.X / CellSize), (int)MathF.Floor(at.Y / CellSize));
    internal bool TryGetCell(Vector2i at, out Cell cell) => _cells.TryGetValue(at, out cell);

    /// <summary>Adds the cells with walls between two corners to <paramref name="found" />.</summary>
    internal void FindCells(Vector2 min, Vector2 max, ICollection<Vector2i> found)
    {
        if (_cells.Count == 0) return;
        var (from, to) = (CellAt(min - new Vector2(_overhang)), CellAt(max + new Vector2(_overhang)));
        for (var z = from.Y; z <= to.Y; z++)
        for (var x = from.X; x <= to.X; x++)
            if (_cells.TryGetValue(new Vector2i(x, z), out var cell) && Overlaps(cell.Min, cell.Max, min, max)) found.Add(new Vector2i(x, z));
    }

    /// <summary>Adds the places in <see cref="All" /> of the buildings between two corners to <paramref name="found" />.</summary>
    public void FindBuildings(Vector2 min, Vector2 max, List<int> found)
    {
        var cells = new List<Vector2i>();
        FindCells(min, max, cells);
        foreach (var at in cells)
        foreach (var i in _cells[at].Buildings)
        {
            var (from, to) = Bounds(_plots[i].Outline.Span);
            if (Overlaps(from, to, min, max)) found.Add(i);
        }
    }

    private static bool Overlaps(Vector2 min, Vector2 max, Vector2 otherMin, Vector2 otherMax) =>
        min.X <= otherMax.X && max.X >= otherMin.X && min.Y <= otherMax.Y && max.Y >= otherMin.Y;

    /// <summary>Takes plots over, with their points and heights rounded to 10 cm.</summary>
    public static LevelPlots Create(IReadOnlyList<Plot> plots)
    {
        if (plots.Count > MaxPlots) throw new ArgumentException($"A level can have {MaxPlots} plots at most.", nameof(plots));
        var rounded = new Plot[plots.Count];
        for (var i = 0; i < rounded.Length; i++)
        {
            var outline = plots[i].Outline.ToArray();
            if (outline.Length is < 3 or > MaxPoints) throw new ArgumentException($"An outline needs 3 to {MaxPoints} points.", nameof(plots));
            foreach (ref var point in outline.AsSpan())
            {
                if (!(MathF.Abs(point.X) < Farthest && MathF.Abs(point.Y) < Farthest)) throw new ArgumentException("An outline is too far away.", nameof(plots));
                point = new Vector2(MathF.Round(point.X / Step), MathF.Round(point.Y / Step)) * Step;
            }
            if (plots[i].Height is not (>= 0f and <= MaxHeight)) throw new ArgumentException($"A building can be 0 to {MaxHeight} m high.", nameof(plots));
            rounded[i] = plots[i] with { Outline = outline, Height = MathF.Round(plots[i].Height / Step) * Step };
        }
        return new LevelPlots(rounded);
    }

    /// <summary>
    ///     Paints the floors in a chunk over <paramref name="surfaces" /> and marks where plants stay away in
    ///     <paramref name="clearing" />, as <see cref="LevelChunk.Clearing" /> has it.
    /// </summary>
    internal void Paint(Vector2i coord, SurfaceMaterialTable materials, uint[] surfaces, ref byte[]? clearing)
    {
        if (!_byChunk.TryGetValue(coord, out var here)) return;
        const float fray = 0.8f;
        const float reach = Yard + SplineGround.ClearBand;
        var corner = new Vector2(coord.X, coord.Y) * LevelChunk.Side;
        foreach (var index in here)
        {
            var outline = _plots[index].Outline.Span;
            var paint = materials[_plots[index].MaterialId] is { Paintable: true } ? _plots[index].MaterialId : (byte?)null;
            var (min, max) = Bounds(outline);
            var (x0, x1) = (Math.Max((int)MathF.Ceiling(min.X - corner.X - reach), 0), Math.Min((int)MathF.Floor(max.X - corner.X + reach), LevelChunk.Side - 1));
            var (z0, z1) = (Math.Max((int)MathF.Ceiling(min.Y - corner.Y - reach), 0), Math.Min((int)MathF.Floor(max.Y - corner.Y + reach), LevelChunk.Side - 1));
            for (var z = z0; z <= z1; z++)
            for (var x = x0; x <= x1; x++)
            {
                var at = corner + new Vector2(x, z);
                var distance = DistanceTo(outline, at);
                if (distance >= reach) continue;
                var i = (z << 5) | x;
                if (clearing is null) Array.Fill(clearing = new byte[LevelChunk.SampleCount], byte.MaxValue);
                clearing[i] = Math.Min(clearing[i], SplineGround.ClearingAt(distance - Yard));
                var past = distance - Yard + fray * (2f * SplineGround.ValueNoise(at.X / 2.5f, at.Y / 2.5f, 911) - 1f);
                var amount = RoadProfile.Smooth(0.5f - past / 1.6f);
                if (paint is { } material && amount > 0.002f) surfaces[i] = LevelChunk.BlendSurface(surfaces[i], material, amount);
            }
        }
    }

    // How far a place is from the walls, or 0 inside them.
    private static float DistanceTo(ReadOnlySpan<Vector2> outline, Vector2 at)
    {
        var (inside, nearest) = (false, float.MaxValue);
        var b = outline[^1];
        foreach (var a in outline)
        {
            if (a.Y > at.Y != b.Y > at.Y && at.X < (b.X - a.X) * (at.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
            var along = b - a;
            var t = Math.Clamp(Vector2.Dot(at - a, along) / MathF.Max(along.LengthSquared, 1e-6f), 0f, 1f);
            nearest = MathF.Min(nearest, (a + along * t - at).LengthSquared);
            b = a;
        }
        return inside ? 0f : MathF.Sqrt(nearest);
    }

    internal static (Vector2 Min, Vector2 Max) Bounds(ReadOnlySpan<Vector2> outline)
    {
        var (min, max) = (outline[0], outline[0]);
        foreach (var point in outline) (min, max) = (Vector2.ComponentMin(min, point), Vector2.ComponentMax(max, point));
        return (min, max);
    }

    /// <summary>Whether two levels have the same plots.</summary>
    public static bool Same(LevelPlots? a, LevelPlots? b) =>
        ReferenceEquals(a, b) || a is not null && b is not null && a._plots.Length == b._plots.Length && a.Encode().AsSpan().SequenceEqual(b.Encode());

    /// <summary>The file contents: a header, then the compressed plots, with each point relative to the one before it.</summary>
    public byte[] Encode()
    {
        if (_encoded is { } done) return done;
        using var stream = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], _plots.Length);
        stream.Write(header);
        using (var brotli = new BrotliStream(stream, CompressionLevel.Optimal, leaveOpen: true))
        using (var writer = new BinaryWriter(new BufferedStream(brotli)))
        {
            var (x, z) = (0, 0);
            foreach (var (outline, material, height) in _plots)
            {
                writer.Write(material);
                writer.Write7BitEncodedInt((int)MathF.Round(height / Step));
                writer.Write7BitEncodedInt(outline.Length);
                foreach (var point in outline.Span)
                {
                    var (nextX, nextZ) = ((int)MathF.Round(point.X / Step), (int)MathF.Round(point.Y / Step));
                    writer.Write7BitEncodedInt(ZigZag(nextX - x));
                    writer.Write7BitEncodedInt(ZigZag(nextZ - z));
                    (x, z) = (nextX, nextZ);
                }
            }
        }
        return _encoded = stream.ToArray();

        static int ZigZag(int value) => (value << 1) ^ (value >> 31);
    }

    /// <summary>Reads what <see cref="Encode" /> wrote, throwing <see cref="InvalidDataException" /> for anything else.</summary>
    public static LevelPlots Decode(byte[] file)
    {
        if (file.Length < 12 || BinaryPrimitives.ReadUInt32LittleEndian(file) != Magic) throw new InvalidDataException("Not a plots file.");
        if (BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(4)) is var version && version is not (1 or Version)) throw new InvalidDataException($"Unknown plots file version {version}.");
        var count = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(8));
        if (count is < 0 or > MaxPlots) throw new InvalidDataException("The plots file has an invalid number of plots.");
        // Not reserved up front, since the file may only claim to have that many.
        var plots = new List<Plot>();
        try
        {
            using var reader = new BinaryReader(new BufferedStream(new BrotliStream(new MemoryStream(file, 12, file.Length - 12), CompressionMode.Decompress)));
            var (x, z) = (0, 0);
            for (var i = 0; i < count; i++)
            {
                var material = reader.ReadByte();
                var height = version > 1 ? reader.Read7BitEncodedInt() * Step : 0f;
                if (height is not (>= 0f and <= MaxHeight)) throw new InvalidDataException("The plots file has an invalid height.");
                var length = reader.Read7BitEncodedInt();
                if (length is < 3 or > MaxPoints) throw new InvalidDataException("The plots file has an invalid outline.");
                var outline = new Vector2[length];
                for (var k = 0; k < length; k++)
                {
                    x = unchecked(x + Back(reader.Read7BitEncodedInt()));
                    z = unchecked(z + Back(reader.Read7BitEncodedInt()));
                    outline[k] = new Vector2(x, z) * Step;
                    if (!(MathF.Abs(outline[k].X) <= Farthest && MathF.Abs(outline[k].Y) <= Farthest)) throw new InvalidDataException("The plots file has an invalid outline.");
                }
                plots.Add(new Plot(outline, material, height));
            }
        }
        catch (Exception e) when (e is EndOfStreamException or FormatException or InvalidOperationException)
        {
            throw new InvalidDataException("The plots file is damaged.", e);
        }
        return new LevelPlots([.. plots]) { _encoded = file };

        static int Back(int value) => (int)((uint)value >> 1) ^ -(value & 1);
    }
}
