using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

// Where a road meets others: a grid over its part of their shared surface, cut along the edges of the roadway, the curb and
// the sidewalk, and where the other roads' parts begin.
internal sealed partial class RoadMesh
{
    private enum Level
    {
        Own,
        Outside,
        Sidewalk,
        SidewalkEdge,
        Ramp
    }

    // Where a polygon was cut, so that walls can stand there.
    [Flags]
    private enum Cuts
    {
        None = 0,
        Inner = 1,
        Outer = 2
    }

    private record struct SharedCorner(float Along, float Side, Vector2 At, RoadLayout.Spot Spot, Cuts Cuts, int Vertex = -1)
    {
        public readonly float ValueOf(Level level) => level switch
        {
            Level.Own => Spot.Own,
            Level.Outside => Spot.Outside,
            Level.Sidewalk => Spot.Beside.Sidewalk,
            Level.Ramp => Spot.Outside - RoadProfile.CurbWidth - Spot.Beside.Ramp,
            _ => Spot.Outside - RoadProfile.CurbWidth - Spot.Beside.Sidewalk
        };
    }

    // The sharp edge of a curb is this wide, and as high.
    private const float Bevel = 0.02f;
    private const float FaceLean = 0.01f;
    // The roadway goes on below the face of the curb, which has gaps where it turns sharply.
    private const float UnderCurb = FaceLean + Bevel + 0.01f;
    // Neighbouring roads overlap by this much, so that nothing shows between them.
    private const float Overlap = 0.015f;

    private readonly List<SharedCorner> _cell = null!;
    private readonly List<SharedCorner> _part = null!;
    private readonly List<SharedCorner> _band = null!;
    private readonly List<SharedCorner> _spare = null!;

    private bool IsMeeting(int row) => _layout.IsMeeting(_path.Rows[row].Distance, _path.Rows[row + 1].Distance);

    // Meeting rows, with what the road is longer by at its ends.
    private void AddMeetings(int first, int last)
    {
        if (_layout.Meets.IsEmpty) return;
        var columns = MeetingColumns();
        if (_scratch.Near.Length < columns.Length)
            (_scratch.Near, _scratch.Far) = (new SharedCorner[columns.Length], new SharedCorner[columns.Length]);
        var (near, far) = (_scratch.Near, _scratch.Far);
        var lastFilled = float.NaN;
        if (first == 0)
        {
            // With a row where the roadway stops, which has corners there.
            AddExtension(-_layout.ReachPast(atStart: true), -_layout.Start.Extension);
            AddExtension(-_layout.Start.Extension, 0f);
        }
        for (var row = first; row < last; row++)
            if (IsMeeting(row))
                AddBetween(_path.Rows[row].Distance, _path.Rows[row + 1].Distance, row);
        if (last == _path.Rows.Length - 1)
        {
            AddExtension(_path.Length, _path.Length + _layout.Finish.Extension);
            AddExtension(_path.Length + _layout.Finish.Extension, _path.Length + _layout.ReachPast(atStart: false));
        }

        void AddExtension(float from, float to)
        {
            var count = (int)MathF.Ceiling(to - from);
            for (var i = 0; i < count; i++) AddBetween(float.Lerp(from, to, (float)i / count), float.Lerp(from, to, (i + 1f) / count), -1);
        }

        void AddBetween(float from, float to, int row)
        {
            if (lastFilled == from) (near, far) = (far, near);
            else Fill(near, from);
            Fill(far, to);
            lastFilled = to;
            _bridge = _path.Profile.BridgeAt(Math.Clamp((from + to) * 0.5f, 0f, _path.Length))?.Style;
            for (var i = 0; i < columns.Length - 1; i++)
            {
                if (row >= 0 && IsFine(row, i - (columns.Length - _columns.Length) / 2)) AddFine(from, to, columns[i], columns[i + 1]);
                else if (HidesWedge(near[i], near[i + 1], far[i], far[i + 1])) AddParts(near[i], near[i + 1], far[i], far[i + 1]);
                else AddCell(ref near[i], ref near[i + 1], ref far[i], ref far[i + 1]);
            }
        }

        void Fill(SharedCorner[] line, float along)
        {
            for (var i = 0; i < columns.Length; i++) line[i] = CornerAt(along, _layout.Across(along, columns[i]));
        }

        // Around the ends of roads, what's between them can be a wedge that no corner of a cell is in.
        bool HidesWedge(in SharedCorner a, in SharedCorner b, in SharedCorner c, in SharedCorner d)
        {
            if (MathF.Min(MathF.Min(a.Spot.Own, b.Spot.Own), MathF.Min(c.Spot.Own, d.Spot.Own)) >= 0f) return false;
            if (MathF.Min(MathF.Min(a.Spot.Outside, b.Spot.Outside), MathF.Min(c.Spot.Outside, d.Spot.Outside)) >= 0f || !_layout.IsNearEnds(a.At)) return false;
            if (MathF.Max(MathF.Max(a.Spot.Own, b.Spot.Own), MathF.Max(c.Spot.Own, d.Spot.Own)) > 0f) return true;
            for (var i = 0; i < 9; i++)
                if (Within(a, b, c, d, (i % 3 + 0.5f) / 3f, (i / 3 + 0.5f) / 3f).Spot.Own > 0f) return true;
            return false;
        }

        SharedCorner Within(in SharedCorner a, in SharedCorner b, in SharedCorner c, in SharedCorner d, float u, float v) =>
            CornerAt(float.Lerp(a.Along, c.Along, v), float.Lerp(float.Lerp(a.Side, b.Side, u), float.Lerp(c.Side, d.Side, u), v));

        void AddParts(in SharedCorner a, in SharedCorner b, in SharedCorner c, in SharedCorner d)
        {
            const int parts = 4;
            var grid = _scratch.Grid;
            for (var y = 0; y <= parts; y++)
            for (var x = 0; x <= parts; x++)
                grid[y * (parts + 1) + x] = Within(a, b, c, d, (float)x / parts, (float)y / parts);
            for (var y = 0; y < parts; y++)
            for (var x = 0; x < parts; x++)
            {
                var i = y * (parts + 1) + x;
                AddCell(ref grid[i], ref grid[i + 1], ref grid[i + parts + 1], ref grid[i + parts + 2]);
            }
        }

        void AddFine(float from, float to, float left, float right)
        {
            var grid = _scratch.Grid;
            for (var y = 0; y <= Fine; y++)
            for (var x = 0; x <= Fine; x++)
            {
                var along = float.Lerp(from, to, (float)y / Fine);
                grid[y * (Fine + 1) + x] = CornerAt(along, _layout.Across(along, float.Lerp(left, right, (float)x / Fine)));
            }
            for (var y = 0; y < Fine; y++)
            for (var x = 0; x < Fine; x++)
            {
                var a = y * (Fine + 1) + x;
                AddCell(ref grid[a], ref grid[a + 1], ref grid[a + Fine + 1], ref grid[a + Fine + 2]);
            }
        }
    }

    // Those of the roadway, and more beside it.
    private float[] MeetingColumns()
    {
        var more = (int)MathF.Ceiling(_layout.Reach / ColumnWidth);
        var columns = new float[_columns.Length + more * 2];
        _columns.CopyTo(columns, more);
        for (var i = 1; i <= more; i++)
        {
            columns[more - i] = -_path.HalfWidth - _layout.Reach * i / more;
            columns[^(more - i + 1)] = _path.HalfWidth + _layout.Reach * i / more;
        }
        return columns;
    }

    private SharedCorner CornerAt(float along, float side)
    {
        var at = _path.PointAt(along, side);
        return new SharedCorner(along, side, at, _layout.At(at, _path.PlaceAt(along, side)), Cuts.None);
    }

    private void AddCell(ref SharedCorner a, ref SharedCorner b, ref SharedCorner c, ref SharedCorner d)
    {
        // Where the inside of a bend folds over, nothing is left of it.
        if (MathF.Abs(Cross(b.At - a.At, d.At - a.At)) + MathF.Abs(Cross(d.At - a.At, c.At - a.At)) < 1e-4f) return;
        var cover = MathF.Max(MathF.Max(a.Spot.Cover, b.Spot.Cover), MathF.Max(c.Spot.Cover, d.Spot.Cover));
        if (MathF.Min(MathF.Min(a.Spot.Outside, b.Spot.Outside), MathF.Min(c.Spot.Outside, d.Spot.Outside)) > cover) return;
        // Most of a roadway is whole cells, which have their corners in common.
        Share(ref a);
        Share(ref b);
        Share(ref c);
        Share(ref d);
        _cell.Clear();
        _cell.AddRange((ReadOnlySpan<SharedCorner>)[a, b, d, c]);
        if (!Cut(_cell, Level.Own, -Overlap, below: false, Cuts.None)) return;

        if (Copy(_cell, _part) && Cut(_part, Level.Outside, UnderCurb, below: true, Cuts.None)) AddSurface(_part, RoadPart.Roadway);
        if (_cell.TrueForAll(p => p.Spot.Outside <= 0f)) return;

        if (_cell.Exists(p => p.Spot.Beside is { Sidewalk: < 0.3f, Shoulder: > 0.01f }) && Copy(_cell, _part) && Cut(_part, Level.Outside, 0f, below: false, Cuts.None))
        {
            // It ends where its width does, which differs from corner to corner.
            var width = 0f;
            foreach (ref readonly var p in CollectionsMarshal.AsSpan(_part)) width = MathF.Max(width, p.Spot.Beside.Shoulder);
            if (Cut(_part, Level.Outside, width, below: true, Cuts.None)) AddSurface(_part, RoadPart.Roadway, isShoulder: true);
        }

        if (!Cut(_cell, Level.Sidewalk, 0.012f, below: false, Cuts.None) || !Cut(_cell, Level.Outside, FaceLean + Bevel, below: false, Cuts.Inner)) return;
        if (Copy(_cell, _band) && Cut(_band, Level.Outside, RoadProfile.CurbWidth, below: true, Cuts.None))
        {
            AddSurface(_band, RoadPart.Curb);
            AddWalls(_band, Cuts.Inner);
        }
        if (!Cut(_cell, Level.Outside, RoadProfile.CurbWidth, below: false, Cuts.None) || !Cut(_cell, Level.SidewalkEdge, 0f, below: true, Cuts.Outer)) return;
        if (Copy(_cell, _band) && Cut(_band, Level.Ramp, 0f, below: true, Cuts.None)) AddSurface(_band, RoadPart.Sidewalk);
        if (Copy(_cell, _band) && Cut(_band, Level.Ramp, 0f, below: false, Cuts.None)) AddSurface(_band, RoadPart.Sidewalk);
        AddWalls(_cell, Cuts.Outer);

        void Share(ref SharedCorner corner)
        {
            if (corner.Vertex >= 0 || corner.Spot.Own < -Overlap || corner.Spot.Outside > UnderCurb) return;
            corner.Vertex = _vertices.Count;
            AddVertex(corner, RoadPart.Roadway, isShoulder: false);
        }

        static bool Copy(List<SharedCorner> from, List<SharedCorner> to)
        {
            to.Clear();
            to.AddRange(CollectionsMarshal.AsSpan(from));
            return true;
        }

    }

    private static float Cross(Vector2 u, Vector2 v) => u.X * v.Y - u.Y * v.X;

    // Keeps the part of a polygon where a value is below or above a limit. False when nothing is left.
    private bool Cut(List<SharedCorner> polygon, Level level, float limit, bool below, Cuts mark)
    {
        var sign = below ? 1f : -1f;
        var (any, all) = (false, true);
        foreach (ref readonly var p in CollectionsMarshal.AsSpan(polygon))
        {
            var inside = (p.ValueOf(level) - limit) * sign <= 0f;
            any |= inside;
            all &= inside;
        }
        if (all || !any) return any;

        _spare.Clear();
        for (var i = 0; i < polygon.Count; i++)
        {
            var (from, to) = (polygon[i], polygon[(i + 1) % polygon.Count]);
            var (u, v) = ((from.ValueOf(level) - limit) * sign, (to.ValueOf(level) - limit) * sign);
            if (u <= 0f) _spare.Add(from);
            if (u <= 0f == v <= 0f) continue;
            // An earlier cut that this side lies on goes on.
            _spare.Add(CrossingOf(from, to, u, v) with { Cuts = mark | from.Cuts & to.Cuts });
        }
        polygon.Clear();
        polygon.AddRange(CollectionsMarshal.AsSpan(_spare));
        return polygon.Count >= 3;

        SharedCorner CrossingOf(in SharedCorner a, in SharedCorner b, float u, float v)
        {
            // Both cells beside an edge have to find the same place on it.
            if (a.Along > b.Along || a.Along == b.Along && a.Side > b.Side) return CrossingOf(b, a, v, u);
            var (low, high, corner) = (0f, 1f, a);
            var kept = 0;
            for (var step = 0; step < 12; step++)
            {
                var t = Math.Clamp(low + (high - low) * u / (u - v), low, high);
                corner = CornerAt(float.Lerp(a.Along, b.Along, t), float.Lerp(a.Side, b.Side, t));
                var value = (corner.ValueOf(level) - limit) * sign;
                if (MathF.Abs(value) < 5e-4f) break;
                // Regula falsi that halves the value on the side that stays, so that both ends move.
                if (value <= 0f == u <= 0f)
                {
                    (low, u) = (t, value);
                    if (kept == 1) v *= 0.5f;
                    kept = 1;
                }
                else
                {
                    (high, v) = (t, value);
                    if (kept == -1) u *= 0.5f;
                    kept = -1;
                }
            }
            return corner;
        }
    }

    private void AddSurface(List<SharedCorner> polygon, RoadPart part, bool isShoulder = false)
    {
        if (_bridge is not null) AddSoffit(polygon);
        Span<int> vertices = stackalloc int[polygon.Count];
        for (var i = 0; i < vertices.Length; i++)
        {
            vertices[i] = part == RoadPart.Roadway && !isShoulder ? polygon[i].Vertex : -1;
            if (vertices[i] >= 0) continue;
            vertices[i] = _vertices.Count;
            AddVertex(polygon[i], part, isShoulder);
        }
        for (var i = 2; i < vertices.Length; i++)
        {
            var (a, b, c) = (polygon[0].At, polygon[i - 1].At, polygon[i].At);
            // In a bend so tight that its inside folds over, some would lie upside down.
            if (Cross(b - a, c - a) < 0f) _indices.AddRange((ReadOnlySpan<int>)[vertices[0], vertices[i - 1], vertices[i]]);
        }
    }

    private void AddVertex(in SharedCorner p, RoadPart part, bool isShoulder)
    {
        var isRoadway = part == RoadPart.Roadway && !isShoulder;
        var hole = isRoadway ? _path.PotholeDepth(p.Along, p.Side) : 0f;
        var rise = isRoadway ? 0f
            : isShoulder ? (p.Spot.Beside with { Sidewalk = 0f }).Rise(p.Spot.Outside)
            : part == RoadPart.Curb ? p.Spot.Beside.Curb : p.Spot.Beside.Rise(MathF.Max(p.Spot.Outside, RoadProfile.CurbWidth));
        _vertices.Add(new RoadVertex
        {
            Position = new Vector3(p.At.X, p.Spot.Height + rise - hole, p.At.Y),
            Along = p.Along,
            Normal = Vector3.Normalize(new Vector3(-p.Spot.Slope.X, 1f, -p.Spot.Slope.Y)),
            Side = p.Side,
            Direction = _path.PlaceAt(p.Along, p.Side).Direction,
            Part = (float)(part == RoadPart.Roadway && p.Spot.Yields ? RoadPart.YieldingRoadway : part),
            Extra = part switch
            {
                RoadPart.Roadway => isShoulder ? 0f : Math.Clamp(p.Spot.Beside.Sidewalk / 0.3f, 0f, 1f),
                RoadPart.Curb => p.Spot.Beside.Curb + p.Spot.Outside,
                _ => p.Spot.Outside - RoadProfile.CurbWidth
            },
            Edge = -p.Spot.Outside,
            Lines = Math.Clamp(p.Spot.Lines, -RoadLayout.LinesGoOn, RoadLayout.LinesGoOn)
        });
    }

    // The face of the curb along the inner cut, or the wall behind the sidewalk along the outer one.
    private void AddWalls(List<SharedCorner> polygon, Cuts cut)
    {
        var middle = Vector2.Zero;
        foreach (ref readonly var p in CollectionsMarshal.AsSpan(polygon)) middle += p.At / polygon.Count;
        for (var i = 0; i < polygon.Count; i++)
        {
            var (a, b) = (polygon[i], polygon[(i + 1) % polygon.Count]);
            if ((a.Cuts & b.Cuts & cut) == 0 || (b.At - a.At).LengthSquared < 1e-8f) continue;
            var step = Vector2.Normalize(b.At - a.At);
            var outward = new Vector2(step.Y, -step.X);
            if (Vector2.Dot(outward, middle - a.At) > 0f) outward = -outward;
            if (_bridge is not null && cut == Cuts.Outer)
            {
                AddMeetingEdge(a, b, outward);
                continue;
            }
            var rows = cut == Cuts.Inner ? 3 : 2;
            var start = _vertices.Count;
            foreach (ref readonly var p in (ReadOnlySpan<SharedCorner>)[a, b])
            {
                var direction = _path.PlaceAt(p.Along, p.Side).Direction;
                var (height, curb) = (p.Spot.Height, p.Spot.Beside.Curb);
                if (cut == Cuts.Inner)
                {
                    var bevel = MathF.Min(Bevel, curb * 0.5f);
                    AddWall(p, direction, outward * (FaceLean + Bevel), height, 0f);
                    AddWall(p, direction, outward * Bevel, height + curb - bevel, curb);
                    AddWall(p, direction, default, height + curb, curb + bevel);
                }
                else
                {
                    var top = height + p.Spot.Beside.Rise(RoadProfile.CurbWidth + p.Spot.Beside.Sidewalk);
                    AddWall(p, direction, default, top - SkirtDepth, SkirtDepth);
                    AddWall(p, direction, default, top, 0f);
                }
            }
            var turned = Vector3.Dot(Vector3.Cross(_vertices[start + rows].Position - _vertices[start].Position,
                _vertices[start + 1].Position - _vertices[start].Position), new Vector3(outward.X, 0f, outward.Y)) < 0f;
            for (var row = 0; row < rows - 1; row++)
            {
                var (from, to) = (start + row, start + rows + row);
                if (turned) (from, to) = (to, from);
                _indices.AddRange((ReadOnlySpan<int>)[from, to, from + 1, to, to + 1, from + 1]);
            }

            void AddWall(in SharedCorner p, Vector2 direction, Vector2 by, float height, float extra) => _vertices.Add(new RoadVertex
            {
                Position = new Vector3(p.At.X + by.X, height, p.At.Y + by.Y),
                Along = p.Along,
                Normal = new Vector3(outward.X, 0f, outward.Y),
                Side = p.Side,
                Direction = direction,
                Part = (float)RoadPart.Curb,
                Extra = extra,
                Edge = 0f,
                Lines = RoadLayout.LinesGoOn
            });
        }
    }
}
