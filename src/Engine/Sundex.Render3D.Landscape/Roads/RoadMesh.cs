using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>Which part of a road a vertex belongs to, as in <c>road_forward.slang</c>.</summary>
public enum RoadPart
{
    Roadway = 0,
    Curb = 1,
    Sidewalk = 2,

    /// <summary>A roadway near one that goes first, where cars wait.</summary>
    YieldingRoadway = 3,
    Rail = 4,

    /// <summary>The deck, piers and barriers of a bridge.</summary>
    Concrete = 5,
    Steel = 6,

    /// <summary>Blocks in courses. Past <see cref="RoadMesh.ArchRing" />, <see cref="RoadVertex.Extra" /> is how far a stone of an arch's ring is from the opening.</summary>
    Stone = 7,
    Wood = 8
}

[StructLayout(LayoutKind.Sequential)]
internal struct RoadVertex
{
    public Vector3 Position;
    public float Along;
    public Vector3 Normal;
    public float Side;
    public Vector2 Direction;
    public float Part;

    /// <summary>On the roadway, 1 beside a curb. On a curb, the distance over its profile. On a sidewalk, the distance from the curb. On a rail, 0 on top, 1 on its sides and 2 in the groove beside it. On a bridge's concrete and steel, metres across, with <see cref="Along" /> the other way.</summary>
    public float Extra;

    /// <summary>How far the edge of the roadway is, below 0 beside it.</summary>
    public float Edge;

    /// <summary>As <see cref="RoadLayout.Spot.Lines" />.</summary>
    public float Lines;
}

/// <summary>A piece of a road that's drawn, culled and collided with as one.</summary>
internal readonly record struct RoadChunk(
    int FirstRow, int LastRow, int FirstVertex, int VertexCount, int FirstIndex, int IndexCount, Vector3 Min, Vector3 Max,
    int FirstDetail, int DetailCount, bool IsBridge);

/// <summary>
///     The triangles of a <see cref="RoadLayout" />: roadway, shoulders, curbs, sidewalks and bridges. They're coarse except around the
///     potholes, which are dents in the mesh.
/// </summary>
internal sealed partial class RoadMesh
{
    private const int RowsPerChunk = 16;
    private const float ColumnWidth = 0.9f;
    private const int Fine = 10; // pieces per side of a cell with a pothole in it
    private const float SkirtDepth = 0.5f;

    private readonly RoadLayout _layout;
    private readonly RoadPath _path;
    // What a chunk is built in, which the next one takes over.
    private sealed class Scratch
    {
        private const int Most = 128; // kept, which is as many as a long road has chunks
        private static readonly ConcurrentBag<Scratch> Unused = [];

        public readonly List<RoadVertex> Vertices = [];
        public readonly List<int> Indices = [];
        public readonly List<RoadDetail> Details = [];
        public readonly List<SharedCorner> Cell = [], Part = [], Band = [], Spare = [];
        public readonly SharedCorner[] Grid = new SharedCorner[(Fine + 1) * (Fine + 1)];
        public SharedCorner[] Near = [], Far = [];

        public static Scratch Take() => Unused.TryTake(out var scratch) ? scratch : new Scratch();

        public void Return()
        {
            Vertices.Clear();
            Indices.Clear();
            Details.Clear();
            if (Unused.Count < Most) Unused.Add(this);
        }
    }

    // Of a chunk while it's built.
    private readonly Scratch _scratch = null!;
    private readonly List<RoadVertex> _vertices = null!;
    private readonly List<int> _indices = null!;
    private RoadChunk _chunk;

    // Of the whole road. Borrowed, and longer than what's in them.
    private RoadVertex[] _allVertices = [];
    private int[] _allIndices = [];
    private int _vertexCount, _indexCount;
    private readonly List<RoadChunk> _chunks = [];
    private readonly List<RoadDetail> _details;
    private readonly float[] _columns;
    private readonly bool[] _fine;
    private readonly Func<float, float, float>? _groundAt;

    /// <param name="groundAt">The height of the ground at a place, which the piers of bridges go down to. Called from any thread.</param>
    public RoadMesh(RoadLayout layout, Func<float, float, float>? groundAt = null)
    {
        _groundAt = groundAt;
        _details = [];
        var path = layout.Path;
        (_layout, _path) = (layout, path);
        var half = Math.Max(1, (int)MathF.Ceiling((path.HalfWidth + layout.Widest) / ColumnWidth));
        _columns = new float[half * 2 + 1]; // the middle one is on the crown
        for (var i = 0; i < _columns.Length; i++) _columns[i] = path.HalfWidth * (i - half) / half;

        var rows = path.Rows;
        _fine = new bool[(rows.Length - 1) * (_columns.Length - 1)];
        foreach (ref readonly var hole in path.Potholes)
            for (var row = path.RowAt(hole.Along - hole.Reach); row < rows.Length - 1; row++)
            {
                if (rows[row].Distance > hole.Along + hole.Reach) break;
                for (var column = 0; column < _columns.Length - 1; column++)
                    if (_columns[column + 1] > hole.Side - hole.Reach && _columns[column] < hole.Side + hole.Reach)
                        _fine[row * (_columns.Length - 1) + column] = true;
            }

        var pieces = new RoadMesh[(rows.Length - 2) / RowsPerChunk + 1];
        Parallel.For(0, pieces.Length, Streaming.Parallel, i =>
        {
            pieces[i] = new RoadMesh(this);
            pieces[i].AddChunk(i * RowsPerChunk, Math.Min((i + 1) * RowsPerChunk, path.Rows.Length - 1));
        });
        var (vertices, indices) = (0, 0);
        foreach (var piece in pieces)
        {
            _chunks.Add(piece._chunk with { FirstVertex = vertices, FirstIndex = indices, FirstDetail = _details.Count });
            _details.AddRange(piece._details);
            vertices += piece._vertices.Count;
            indices += piece._indices.Count;
        }
        (_vertexCount, _indexCount) = (vertices, indices);
        (_allVertices, _allIndices) = (ArrayPool<RoadVertex>.Shared.Rent(vertices), ArrayPool<int>.Shared.Rent(indices));
        Parallel.For(0, pieces.Length, Streaming.Parallel, i =>
        {
            var chunk = _chunks[i];
            pieces[i]._vertices.CopyTo(_allVertices, chunk.FirstVertex);
            var to = _allIndices.AsSpan(chunk.FirstIndex);
            var from = CollectionsMarshal.AsSpan(pieces[i]._indices);
            for (var n = 0; n < from.Length; n++) to[n] = from[n] + chunk.FirstVertex;
            pieces[i]._scratch.Return();
        });
    }

    // One chunk of a road, built on its own.
    private RoadMesh(RoadMesh road)
    {
        (_layout, _path, _columns, _fine, _groundAt) = (road._layout, road._path, road._columns, road._fine, road._groundAt);
        _scratch = Scratch.Take();
        (_vertices, _indices, _details) = (_scratch.Vertices, _scratch.Indices, _scratch.Details);
        (_cell, _part, _band, _spare) = (_scratch.Cell, _scratch.Part, _scratch.Band, _scratch.Spare);
    }

    /// <summary>Gives its vertices and indices back. It has none from then on.</summary>
    public void Release()
    {
        ArrayPool<RoadVertex>.Shared.Return(_allVertices);
        ArrayPool<int>.Shared.Return(_allIndices);
        (_allVertices, _allIndices, _vertexCount, _indexCount) = ([], [], 0, 0);
    }

    public ReadOnlySpan<RoadVertex> Vertices => _allVertices.AsSpan(0, _vertexCount);

    /// <summary>Triangles, counter-clockwise from outside, that count vertices from the road's first.</summary>
    public ReadOnlySpan<int> Indices => _allIndices.AsSpan(0, _indexCount);

    public IReadOnlyList<RoadChunk> Chunks => _chunks;

    /// <summary>The details of every chunk, one after another; one that reaches into two chunks is there twice.</summary>
    public ReadOnlySpan<RoadDetail> Details => CollectionsMarshal.AsSpan(_details);

    private void AddChunk(int first, int last)
    {
        var (firstVertex, firstIndex, firstDetail) = (_vertices.Count, _indices.Count, _details.Count);
        AddRoadway(first, last);
        AddSide(first, last, right: false);
        AddSide(first, last, right: true);
        AddMeetings(first, last);
        AddRails(first, last);
        AddSupports(_path.Rows[first].Distance, _path.Rows[last].Distance);
        if (!_path.Closed && first == 0 && !_layout.Start.Joined) AddCap(0, forward: false);
        if (!_path.Closed && last == _path.Rows.Length - 1 && !_layout.Finish.Joined) AddCap(last, forward: true);

        var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        for (var i = firstVertex; i < _vertices.Count; i++)
        {
            min = Vector3.ComponentMin(min, _vertices[i].Position);
            max = Vector3.ComponentMax(max, _vertices[i].Position);
        }
        var (from, to) = (_path.Rows[first].Distance, _path.Rows[last].Distance);
        foreach (var detail in _path.Profile.Details)
            if (detail.Along + detail.Reach > from && detail.Along - detail.Reach < to)
                _details.Add(detail);
        _chunk = new RoadChunk(first, last, firstVertex, _vertices.Count - firstVertex, firstIndex, _indices.Count - firstIndex,
            min, max, firstDetail, _details.Count - firstDetail, HasBridge(first, last));
    }

    private bool HasBridge(int first, int last)
    {
        for (var row = first; row < last; row++)
            if (IsBridge(row)) return true;
        return false;
    }

    private bool IsFine(int row, int column) =>
        row >= 0 && column >= 0 && row < _path.Rows.Length - 1 && column < _columns.Length - 1 &&
        _fine[row * (_columns.Length - 1) + column];

    private void AddRoadway(int first, int last)
    {
        var grid = _vertices.Count;
        for (var row = first; row <= last; row++)
            foreach (var side in _columns)
                AddRoadwayVertex(row, 0f, side);

        for (var row = first; row < last; row++)
        for (var column = 0; column < _columns.Length - 1 && !IsMeeting(row); column++)
        {
            if (IsFine(row, column))
            {
                AddFineCell(row, column);
                continue;
            }
            var (left, near, right, far) = (IsFine(row, column - 1), IsFine(row - 1, column), IsFine(row, column + 1), IsFine(row + 1, column));
            if (left || near || right || far)
            {
                AddSeamCell(row, column, left, near, right, far);
                continue;
            }
            var a = grid + (row - first) * _columns.Length + column;
            AddQuad(a, a + 1, a + _columns.Length, a + _columns.Length + 1);
        }
    }

    private void AddFineCell(int row, int column)
    {
        var start = _vertices.Count;
        for (var y = 0; y <= Fine; y++)
        for (var x = 0; x <= Fine; x++)
            AddRoadwayVertex(row, (float)y / Fine, float.Lerp(_columns[column], _columns[column + 1], (float)x / Fine));
        for (var y = 0; y < Fine; y++)
        for (var x = 0; x < Fine; x++)
        {
            var a = start + y * (Fine + 1) + x;
            AddQuad(a, a + 1, a + Fine + 1, a + Fine + 2);
        }
    }

    // A coarse cell beside a fine one takes that one's vertices along their shared side, so no gap opens between them.
    private void AddSeamCell(int row, int column, bool left, bool near, bool right, bool far)
    {
        var (from, to) = (_columns[column], _columns[column + 1]);
        var centre = _vertices.Count;
        AddRoadwayVertex(row, 0.5f, (from + to) * 0.5f);
        var ring = _vertices.Count;
        for (var i = 0; i < Fine; i++)
            if (i == 0 || near) AddRoadwayVertex(row, 0f, float.Lerp(from, to, (float)i / Fine));
        for (var i = 0; i < Fine; i++)
            if (i == 0 || right) AddRoadwayVertex(row, (float)i / Fine, to);
        for (var i = Fine; i > 0; i--)
            if (i == Fine || far) AddRoadwayVertex(row, 1f, float.Lerp(from, to, (float)i / Fine));
        for (var i = Fine; i > 0; i--)
            if (i == Fine || left) AddRoadwayVertex(row, (float)i / Fine, from);
        var count = _vertices.Count - ring;
        for (var i = 0; i < count; i++)
            _indices.AddRange((ReadOnlySpan<int>)[centre, ring + i, ring + (i + 1) % count]);
    }

    private void AddRoadwayVertex(int row, float t, float side)
    {
        var rows = _path.Rows;
        var next = Math.Min(row + 1, rows.Length - 1);
        var along = float.Lerp(rows[row].Distance, rows[next].Distance, t);
        var direction = Vector2.Normalize(Vector2.Lerp(rows[row].Along, rows[next].Along, t));
        var camber = 0.02f * side / _path.HalfWidth;
        _vertices.Add(new RoadVertex
        {
            Position = _path.Point(along, side),
            Along = along,
            Normal = Lean(direction, float.Lerp(Grade(row), Grade(next), t), camber),
            Side = side,
            Direction = direction,
            Part = (float)RoadPart.Roadway,
            Extra = _path.Profile.SidewalkAt(side > 0f, along) > 0.01f ? 1f : 0f,
            Edge = _path.HalfWidth - MathF.Abs(side),
            Lines = RoadLayout.LinesGoOn
        });
    }

    // Everything beside the roadway, from its edge outwards.
    private void AddSide(int first, int last, bool right)
    {
        for (var row = first; row < last; row++)
        {
            if (IsMeeting(row)) continue;
            var near = _path.Profile.SidewalkAt(right, _path.Rows[row].Distance) > 0.01f;
            var far = _path.Profile.SidewalkAt(right, _path.Rows[row + 1].Distance) > 0.01f;
            if (near || far)
            {
                AddStrip(row, right, Section.Curb);
                AddStrip(row, right, Section.Sidewalk);
                if (IsBridge(row)) AddDeck(row, right);
                else AddStrip(row, right, Section.Skirt);
            }
            if ((!near || !far) && _path.Profile.Shoulder > 0.01f) AddStrip(row, right, Section.Shoulder);
        }
    }

    /// <summary>One point of a cross-section: how far from the roadway's edge, how high, which way it faces (out, up).</summary>
    private readonly record struct Corner(float Out, float Rise, Vector2 Facing, RoadPart Part, float Extra);

    private static readonly Vector2 Up = new(0f, 1f);

    private enum Section
    {
        Shoulder,
        Curb,
        Sidewalk,
        Skirt
    }

    private const int MostCorners = 4;

    // Puts the corners of a part of the cross-section into a span, and gives how many there are.
    private int CornersOf(Section section, float along, bool right, Span<Corner> corners) => section switch
    {
        Section.Shoulder => Shoulder(corners),
        Section.Curb => Curb(along, right, corners),
        Section.Sidewalk => Sidewalk(along, right, corners),
        _ => Skirt(along, right, corners)
    };

    private int Shoulder(Span<Corner> corners)
    {
        var width = _path.Profile.Shoulder;
        var slope = Vector2.Normalize(new Vector2(0.1f, width));
        corners[0] = new Corner(0f, RoadProfile.Lift, Up, RoadPart.Roadway, 0f);
        corners[1] = new Corner(width, -0.07f, slope, RoadPart.Roadway, 0f);
        return 2;
    }

    private int Curb(float along, bool right, Span<Corner> corners)
    {
        var height = _path.Profile.CurbAt(right, along);
        var bevel = MathF.Min(0.02f, height * 0.5f);
        var towardRoad = new Vector2(-1f, 0f);
        corners[0] = new Corner(0f, RoadProfile.Lift, towardRoad, RoadPart.Curb, 0f);
        corners[1] = new Corner(0.01f, RoadProfile.Lift + height - bevel, towardRoad, RoadPart.Curb, height);
        corners[2] = new Corner(0.01f + bevel, RoadProfile.Lift + height, Up, RoadPart.Curb, height + bevel);
        corners[3] = new Corner(RoadProfile.CurbWidth, RoadProfile.Lift + height, Up, RoadPart.Curb, height + RoadProfile.CurbWidth);
        return 4;
    }

    private int Sidewalk(float along, bool right, Span<Corner> corners)
    {
        var width = _path.Profile.SidewalkAt(right, along);
        var ramp = MathF.Min(RoadSide.Of(_path.Profile, right, along).Ramp, width);
        (corners[0], corners[1], corners[2]) = (At(0f), At(ramp), At(width));
        return 3;

        Corner At(float beyond) => new(RoadProfile.CurbWidth + beyond, SidewalkRise(along, right, beyond), Up, RoadPart.Sidewalk, beyond);
    }

    private int Skirt(float along, bool right, Span<Corner> corners)
    {
        var width = _path.Profile.SidewalkAt(right, along);
        var rise = SidewalkRise(along, right, width);
        var facing = new Vector2(1f, 0f);
        corners[0] = new Corner(RoadProfile.CurbWidth + width, rise, facing, RoadPart.Curb, 0f);
        corners[1] = new Corner(RoadProfile.CurbWidth + width, rise - SkirtDepth, facing, RoadPart.Curb, SkirtDepth);
        return 2;
    }

    private float SidewalkRise(float along, bool right, float beyond)
    {
        var side = _path.HalfWidth + RoadProfile.CurbWidth + beyond;
        return _path.Profile.SidewalkAt(right, along) > 0.01f
            ? _path.Rise(along, right ? side : -side)
            : RoadProfile.Lift + _path.Profile.CurbAt(right, along);
    }

    private void AddStrip(int row, bool right, Section section)
    {
        var rows = _path.Rows;
        Span<Corner> corners = stackalloc Corner[MostCorners];
        var start = _vertices.Count;
        var count = CornersOf(section, rows[row].Distance, right, corners);
        foreach (ref readonly var corner in corners[..count]) AddCorner(row, right, corner);
        CornersOf(section, rows[row + 1].Distance, right, corners);
        foreach (ref readonly var corner in corners[..count]) AddCorner(row + 1, right, corner);
        for (var i = 0; i < count - 1; i++)
        {
            var (a, b) = right ? (start + i, start + i + 1) : (start + i + 1, start + i);
            AddQuad(a, b, a + count, b + count);
        }
    }

    private void AddCorner(int rowIndex, bool right, in Corner corner)
    {
        var row = _path.Rows[rowIndex];
        var side = (_path.HalfWidth + corner.Out) * (right ? 1f : -1f);
        var at = RoadPath.Offset(row, side);
        var normal = Lean(row.Along, Grade(rowIndex), 0f);
        var outward = row.Right * (right ? 1f : -1f);
        _vertices.Add(new RoadVertex
        {
            Position = new Vector3(at.X, row.Height + corner.Rise, at.Y),
            Along = row.Distance,
            Normal = Vector3.Normalize(normal * corner.Facing.Y + new Vector3(outward.X, 0f, outward.Y) * corner.Facing.X),
            Side = side,
            Direction = row.Along,
            Part = (float)corner.Part,
            Extra = corner.Extra,
            Edge = -corner.Out,
            Lines = RoadLayout.LinesGoOn
        });
    }

    // Both rails, on whatever surface is there: high on ballast, and level with a street beside a groove for the wheels.
    private void AddRails(int first, int last)
    {
        if (!_path.Profile.HasRails) return;
        const float head = 0.07f, groove = 0.04f, foot = -0.03f;
        const int corners = 6;
        var rows = _path.Rows;
        foreach (var right in (ReadOnlySpan<bool>)[false, true])
        {
            var start = _vertices.Count;
            for (var row = first; row <= last; row++)
            {
                var place = rows[row];
                var middle = (_path.Profile.RailGauge + head) * (right ? 0.5f : -0.5f);
                var (height, inStreet) = SurfaceUnder(row, middle);
                var top = inStreet ? 0.012f : 0.09f;
                Add(inStreet ? -groove : 0f, inStreet ? 0.006f : foot, inStreet ? Up : new Vector2(-1f, 0f), inStreet ? 2f : 1f);
                Add(0f, inStreet ? 0.006f : top, inStreet ? Up : new Vector2(-1f, 0f), inStreet ? 2f : 1f);
                Add(0f, top, Up, 0f);
                Add(head, top, Up, 0f);
                Add(head, top, new Vector2(1f, 0f), 1f);
                Add(head, foot, new Vector2(1f, 0f), 1f);

                void Add(float outwards, float rise, Vector2 facing, float extra)
                {
                    var side = (_path.Profile.RailGauge * 0.5f + outwards) * (right ? 1f : -1f);
                    var at = RoadPath.Offset(place, side);
                    var outward = place.Right * (right ? 1f : -1f);
                    _vertices.Add(new RoadVertex
                    {
                        Position = new Vector3(at.X, height + rise, at.Y), Along = place.Distance,
                        Normal = Vector3.Normalize(Lean(place.Along, Grade(row), 0f) * facing.Y + new Vector3(outward.X, 0f, outward.Y) * facing.X),
                        Side = side, Direction = place.Along, Part = (float)RoadPart.Rail, Extra = extra, Lines = RoadLayout.LinesGoOn
                    });
                }
            }
            for (var row = 0; row < last - first; row++)
            for (var i = 0; i < corners; i += 2)
            {
                var a = start + row * corners + i;
                if (right) AddQuad(a, a + 1, a + corners, a + corners + 1);
                else AddQuad(a + 1, a, a + corners + 1, a + corners);
            }
        }

        (float Height, bool InStreet) SurfaceUnder(int row, float side)
        {
            var along = _path.Rows[row].Distance;
            var paved = _path.Profile.Surface is not { MaterialId: null, Texture: RoadTexture.Gravel };
            if (!_layout.IsMeeting(along, along)) return (_path.Point(along, side).Y, paved);
            var spot = _layout.At(RoadPath.Offset(_path.Rows[row], side), _path.PlaceAt(along, side));
            return (spot.Surface, paved || spot.Own < 0f);
        }
    }

    // A wall down from the road's end, so that it isn't hollow.
    private void AddCap(int rowIndex, bool forward)
    {
        var row = _path.Rows[rowIndex];
        var outline = new List<(float Side, float Rise)>();
        AddOutline(right: false);
        outline.Reverse();
        outline.Add((0f, _path.Rise(row.Distance, 0f)));
        AddOutline(right: true);

        var normal = new Vector3(row.Along.X, 0f, row.Along.Y) * (forward ? 1f : -1f);
        for (var i = 0; i < outline.Count - 1; i++)
        {
            var start = _vertices.Count;
            foreach (var (side, rise) in (ReadOnlySpan<(float, float)>)[outline[i], outline[i + 1]])
            {
                AddWall(side, rise);
                AddWall(side, -SkirtDepth);
            }
            if (forward) AddQuad(start, start + 2, start + 1, start + 3);
            else AddQuad(start + 1, start + 3, start, start + 2);
        }

        void AddOutline(bool right)
        {
            Span<Corner> corners = stackalloc Corner[MostCorners];
            foreach (var section in _path.Profile.SidewalkAt(right, row.Distance) > 0.01f
                         ? (ReadOnlySpan<Section>)[Section.Curb, Section.Sidewalk] : [Section.Shoulder])
                foreach (ref readonly var corner in corners[..CornersOf(section, row.Distance, right, corners)])
                    outline.Add(((_path.HalfWidth + corner.Out) * (right ? 1f : -1f), corner.Rise));
        }

        void AddWall(float side, float rise)
        {
            var at = RoadPath.Offset(row, side);
            _vertices.Add(new RoadVertex
            {
                Position = new Vector3(at.X, row.Height + rise, at.Y), Along = side, Normal = normal, Side = side,
                Direction = row.Right, Part = (float)RoadPart.Curb, Extra = -rise
            });
        }
    }

    // a and b are on the near row with b to the right, c and d beyond them.
    private void AddQuad(int a, int b, int c, int d) => _indices.AddRange((ReadOnlySpan<int>)[a, b, c, b, d, c]);

    private float Grade(int row)
    {
        var rows = _path.Rows;
        var (before, after) = (Math.Max(0, row - 1), Math.Min(rows.Length - 1, row + 1));
        return (rows[after].Height - rows[before].Height) / MathF.Max(1e-4f, rows[after].Distance - rows[before].Distance);
    }

    private static Vector3 Lean(Vector2 along, float grade, float camber) => Vector3.Normalize(new Vector3(
        -along.X * grade - along.Y * camber, 1f, -along.Y * grade + along.X * camber));
}
