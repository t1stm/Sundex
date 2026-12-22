using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

// What a road stands on where it's off the ground: the deck, its railings or barriers, piers and the walls at its ends.
internal sealed partial class RoadMesh
{
    private const float Barrier = 0.3f; // how wide the foot of a railing is
    private const float LongestSpan = 25f;
    private const float Foundation = 3f; // how far the piers go into the ground, which may be dug away later
    private const int ColumnSides = 12;

    // Set while a meeting's cells on a bridge are built.
    private bool _onBridge;

    private bool IsBridge(int row) => _path.IsBridge((_path.Rows[row].Distance + _path.Rows[row + 1].Distance) * 0.5f);

    // A wide sidewalk is for people, who get a railing. Beside a narrow one there's a concrete barrier.
    private static float BarrierHeight(float sidewalk) => sidewalk > RoadProfile.BridgeSidewalk + 0.2f ? 0.18f : 0.95f;

    private static bool HasRailing(float sidewalk) => BarrierHeight(sidewalk) < 0.5f;

    // The slab reaches out over the beams under it. Where roads meet it's as deep everywhere.
    private float OverhangAt(float along, float half)
    {
        const int taper = 6;
        var overhang = MathF.Min(1.3f, half * 0.3f);
        for (var by = 0; by < taper; by++)
            if (_layout.IsMeeting(along - by, along + by)) return overhang * by / taper;
        return overhang;
    }

    // The edge and the underside of the deck between two rows.
    private void AddDeck(int row, bool right)
    {
        var (near, far) = (SectionAt(row), SectionAt(row + 1));
        for (var i = 0; i < near.Length - 1; i++) AddBand(row, right, near[i], near[i + 1], far[i], far[i + 1], RoadPart.Concrete);

        var width = _path.Profile.SidewalkAt(right, _path.Rows[row].Distance);
        if (!HasRailing(width)) return;
        foreach (var (height, half, thick) in (ReadOnlySpan<(float, float, float)>)[(1.1f, 0.04f, 0.03f), (0.8f, 0.02f, 0.02f), (0.5f, 0.02f, 0.02f)])
        {
            var (a, b) = (RailAt(row, height), RailAt(row + 1, height));
            AddBand(row, right, a + new Vector2(-half, -thick), a + new Vector2(-half, thick), b + new Vector2(-half, -thick), b + new Vector2(-half, thick), RoadPart.Steel);
            AddBand(row, right, a + new Vector2(-half, thick), a + new Vector2(half, thick), b + new Vector2(-half, thick), b + new Vector2(half, thick), RoadPart.Steel);
            AddBand(row, right, a + new Vector2(half, thick), a + new Vector2(half, -thick), b + new Vector2(half, thick), b + new Vector2(half, -thick), RoadPart.Steel);
            AddBand(row, right, a + new Vector2(half, -thick), a + new Vector2(-half, -thick), b + new Vector2(half, -thick), b + new Vector2(-half, -thick), RoadPart.Steel);
        }
        if (row % 2 == 0)
        {
            var place = _path.Rows[row];
            var post = RailAt(row, 0f);
            var side = (_path.HalfWidth + post.X) * (right ? 1f : -1f);
            AddPost(RoadPath.Offset(place, side), place.Along, place.Height + post.Y + 0.1f, place.Height + post.Y + 1.1f);
        }

        // How far from the roadway's edge, and how high, from the foot of the barrier outwards and around to the middle below.
        Vector2[] SectionAt(int at)
        {
            var along = _path.Rows[at].Distance;
            var sidewalk = _path.Profile.SidewalkAt(right, along);
            var edge = RoadProfile.CurbWidth + sidewalk;
            var foot = SidewalkRise(along, right, sidewalk - Barrier);
            var top = SidewalkRise(along, right, sidewalk) + BarrierHeight(_path.Profile.SidewalkAt(right, _path.Rows[row].Distance));
            var overhang = OverhangAt(along, _path.HalfWidth + edge);
            return
            [
                new Vector2(edge - Barrier, foot), new Vector2(edge - Barrier + 0.04f, top), new Vector2(edge, top), new Vector2(edge, -0.3f),
                new Vector2(edge - overhang, -0.3f - 0.1f * overhang), new Vector2(edge - overhang, -RoadProfile.DeckDepth), new Vector2(-_path.HalfWidth, -RoadProfile.DeckDepth)
            ];
        }

        Vector2 RailAt(int at, float height)
        {
            var along = _path.Rows[at].Distance;
            var sidewalk = _path.Profile.SidewalkAt(right, along);
            return new Vector2(RoadProfile.CurbWidth + sidewalk - Barrier * 0.5f, SidewalkRise(along, right, sidewalk) + height);
        }
    }

    // One flat face between two rows, from a to b on the near one and from c to d on the far one. It faces to the left of a to b.
    private void AddBand(int row, bool right, Vector2 a, Vector2 b, Vector2 c, Vector2 d, RoadPart part)
    {
        if ((b - a).LengthSquared + (d - c).LengthSquared < 1e-6f) return;
        var step = b - a + d - c;
        var facing = Vector2.Normalize(new Vector2(-step.Y, step.X));
        var start = _vertices.Count;
        AddCorner(row, right, new Corner(a.X, a.Y, facing, part, 0f));
        AddCorner(row, right, new Corner(b.X, b.Y, facing, part, (b - a).Length));
        AddCorner(row + 1, right, new Corner(c.X, c.Y, facing, part, 0f));
        AddCorner(row + 1, right, new Corner(d.X, d.Y, facing, part, (d - c).Length));
        if (right) AddQuad(start, start + 1, start + 2, start + 3);
        else AddQuad(start + 1, start, start + 3, start + 2);
    }

    private void AddPost(Vector2 at, Vector2 along, float bottom, float top) =>
        AddBox(at, along * 0.035f, new Vector2(-along.Y, along.X) * 0.025f, bottom, top, RoadPart.Steel, hasEnds: false);

    // An upright box around a point, reaching as far as the two ways to its sides.
    private void AddBox(Vector2 at, Vector2 forward, Vector2 aside, float bottom, float top, RoadPart part, bool hasEnds)
    {
        ReadOnlySpan<Vector2> corners = [at - forward - aside, at - forward + aside, at + forward + aside, at + forward - aside];
        for (var i = 0; i < 4; i++)
        {
            var (a, b) = (corners[i], corners[(i + 1) % 4]);
            var step = b - a;
            var width = step.Length;
            var direction = step / width;
            var outward = i switch { 0 => -forward, 1 => aside, 2 => forward, _ => -aside };
            AddFace(new Vector3(a.X, bottom, a.Y), new Vector3(b.X, bottom, b.Y), new Vector3(a.X, top, a.Y), new Vector3(b.X, top, b.Y),
                Vector3.Normalize(new Vector3(outward.X, 0f, outward.Y)), direction, new Vector2(0f, 0f), new Vector2(top - bottom, width), part);
        }
        if (!hasEnds) return;
        var size = new Vector2(aside.Length * 2f, forward.Length * 2f);
        foreach (var isTop in (ReadOnlySpan<bool>)[false, true])
        {
            var y = isTop ? top : bottom;
            AddFace(new Vector3(corners[0].X, y, corners[0].Y), new Vector3(corners[1].X, y, corners[1].Y), new Vector3(corners[3].X, y, corners[3].Y),
                new Vector3(corners[2].X, y, corners[2].Y), isTop ? Vector3.UnitY : -Vector3.UnitY, Vector2.Normalize(forward), default, size, part);
        }
    }

    // Four corners, a and b below c and d, wound to face along the normal.
    private void AddFace(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal, Vector2 direction, Vector2 from, Vector2 to, RoadPart part)
    {
        var start = _vertices.Count;
        Add(a, from.X, from.Y);
        Add(b, from.X, to.Y);
        Add(c, to.X, from.Y);
        Add(d, to.X, to.Y);
        if (Vector3.Dot(Vector3.Cross(b - a, c - a), normal) > 0f) _indices.AddRange([start, start + 1, start + 2, start + 1, start + 3, start + 2]);
        else _indices.AddRange([start, start + 2, start + 1, start + 1, start + 2, start + 3]);

        void Add(Vector3 position, float extra, float along) => AddPlain(position, normal, direction, extra, along, part);
    }

    private void AddPlain(Vector3 position, Vector3 normal, Vector2 direction, float extra, float along, RoadPart part) => _vertices.Add(new RoadVertex
    {
        Position = position, Along = along, Normal = normal, Direction = direction, Part = (float)part, Extra = extra, Lines = RoadLayout.LinesGoOn
    });

    // The piers between two rows, and the walls that the deck lies on at both ends of a bridge.
    private void AddSupports(float from, float to)
    {
        foreach (var bridge in _path.Profile.Bridges)
        {
            var (start, end) = (MathF.Max(0f, bridge.From), MathF.Min(_path.Length, bridge.To));
            if (end - start < 1f) continue;
            foreach (var along in (ReadOnlySpan<float>)[start, end])
                // The bridge may go on as another road's.
                if (IsHere(along) && !(bridge.From < 0f && along <= 0f) && !(bridge.To > _path.Length && along >= _path.Length) && !(along <= 0f && _layout.Start.Goes) && !(along >= _path.Length && _layout.Finish.Goes)) AddAbutment(along, along == start);
            var spans = (int)MathF.Ceiling((end - start) / LongestSpan);
            for (var i = 1; i < spans; i++)
                if (PlaceFor(start + (end - start) * i / spans, (end - start) / spans) is { } along && IsHere(along)) AddPier(along);
        }

        bool IsHere(float along) => along >= from && (along < to || along >= _path.Length && to >= _path.Length);

        // Beside the road that runs under it there, if there's room.
        float? PlaceFor(float along, float span)
        {
            var place = along;
            foreach (var (first, last) in _layout.Under)
                if (place > first && place < last) place = place - first < last - place ? first : last;
            foreach (var (first, last) in _layout.Under)
                if (place > first && place < last) return null;
            return MathF.Abs(place - along) < span * 0.5f ? place : null;
        }
    }

    private float GroundBelow(Vector2 at) => _groundAt?.Invoke(at.X, at.Y) ?? float.MinValue;

    private void AddAbutment(float along, bool isStart)
    {
        var (at, direction) = _path.At(along);
        var place = _path.PlaceAt(along, 0f);
        var (left, right) = (_path.CoverAt(false, along) - 0.05f, _path.CoverAt(true, along) - 0.05f);
        var aside = new Vector2(-direction.Y, direction.X);
        var middle = at.Xz + aside * ((right - left) * 0.5f) + direction * (isStart ? 0.35f : -0.35f);
        var ground = MathF.Min(GroundBelow(middle - aside * ((left + right) * 0.5f)), GroundBelow(middle + aside * ((left + right) * 0.5f)));
        var bottom = MathF.Max(place.Height - 60f, MathF.Min(ground, place.Height - 1.5f) - Foundation);
        AddBox(middle, direction * 0.4f, aside * ((left + right) * 0.5f), bottom, place.Height - 0.28f, RoadPart.Concrete, hasEnds: false);
    }

    private void AddPier(float along)
    {
        var (at, direction) = _path.At(along);
        var (left, right) = (_path.CoverAt(false, along), _path.CoverAt(true, along));
        var aside = new Vector2(-direction.Y, direction.X);
        var middle = at.Xz + aside * ((right - left) * 0.5f);
        var half = (left + right) * 0.5f;
        var top = at.Y - RoadProfile.DeckDepth;
        // Low bridges need none.
        if (top - GroundBelow(middle) < 1.5f) return;
        const float cap = 0.7f;
        AddBox(middle, direction * 0.75f, aside * (half * 0.78f), top - cap, top + 0.05f, RoadPart.Concrete, hasEnds: true);
        var columns = half < 5f ? 1 : half < 10f ? 2 : 3;
        for (var i = 0; i < columns; i++)
        {
            var foot = middle + aside * (columns == 1 ? 0f : half * 0.55f * (i * 2f / (columns - 1) - 1f));
            AddColumn(foot, half < 5f ? 0.65f : 0.55f, MathF.Max(top - 100f, GroundBelow(foot) - Foundation), top - cap);
        }
    }

    private void AddColumn(Vector2 at, float radius, float bottom, float top)
    {
        var start = _vertices.Count;
        for (var i = 0; i <= ColumnSides; i++)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.Tau / ColumnSides);
            var out3 = new Vector3(cos, 0f, sin);
            var foot = new Vector3(at.X, 0f, at.Y) + out3 * radius;
            AddPlain(foot with { Y = bottom }, out3, new Vector2(-sin, cos), 0f, i * MathF.Tau / ColumnSides * radius, RoadPart.Concrete);
            AddPlain(foot with { Y = top }, out3, new Vector2(-sin, cos), top - bottom, i * MathF.Tau / ColumnSides * radius, RoadPart.Concrete);
        }
        for (var i = 0; i < ColumnSides; i++)
        {
            var a = start + i * 2;
            _indices.AddRange([a, a + 1, a + 2, a + 2, a + 1, a + 3]);
        }
    }

    // Where roads meet on a bridge, every piece of their surface has the underside of the deck below it.
    private void AddSoffit(List<SharedCorner> polygon)
    {
        var start = _vertices.Count;
        foreach (ref readonly var p in CollectionsMarshal.AsSpan(polygon))
            AddPlain(new Vector3(p.At.X, p.Spot.Height - RoadProfile.Lift - RoadProfile.DeckDepth, p.At.Y), -Vector3.UnitY, _path.PlaceAt(p.Along, p.Side).Direction,
                p.Side, p.Along, RoadPart.Concrete);
        for (var i = 2; i < polygon.Count; i++)
        {
            var (a, b, c) = (polygon[0].At, polygon[i - 1].At, polygon[i].At);
            if (Cross(b - a, c - a) < 0f) _indices.AddRange([start, start + i, start + i - 1]);
        }
    }

    // The barrier or railing over the edge of the deck there, and the edge itself.
    private void AddMeetingEdge(SharedCorner a, SharedCorner b, Vector2 outward)
    {
        var sidewalk = MathF.Min(a.Spot.Beside.Sidewalk, b.Spot.Beside.Sidewalk);
        var height = BarrierHeight(sidewalk);
        var (from, to) = (TopOf(a), TopOf(b));
        var inward = -outward * Barrier;
        var direction = Vector2.Normalize(b.At - a.At);
        var length = (b.At - a.At).Length;
        var out3 = new Vector3(outward.X, 0f, outward.Y);
        AddFace(At(a, BottomOf(a), default), At(b, BottomOf(b), default), At(a, from + height, default), At(b, to + height, default), out3, direction, default,
            new Vector2(height + RoadProfile.DeckDepth, length), RoadPart.Concrete);
        AddFace(At(a, from - 0.02f, inward), At(b, to - 0.02f, inward), At(a, from + height, inward), At(b, to + height, inward), -out3, direction, default,
            new Vector2(height, length), RoadPart.Concrete);
        AddFace(At(a, from + height, default), At(b, to + height, default), At(a, from + height, inward), At(b, to + height, inward),
            Vector3.UnitY, direction, default, new Vector2(Barrier, length), RoadPart.Concrete);
        if (!HasRailing(sidewalk)) return;
        var middle = inward * 0.5f;
        foreach (var (rail, thick) in (ReadOnlySpan<(float, float)>)[(1.1f, 0.03f), (0.8f, 0.02f), (0.5f, 0.02f)])
        {
            var half = outward * thick;
            Rail(middle + half, rail - thick, rail + thick, out3);
            Rail(middle - half, rail - thick, rail + thick, -out3);
            foreach (var isTop in (ReadOnlySpan<bool>)[false, true])
            {
                var up = isTop ? rail + thick : rail - thick;
                AddFace(At(a, from + up, middle - half), At(b, to + up, middle - half), At(a, from + up, middle + half), At(b, to + up, middle + half),
                    isTop ? Vector3.UnitY : -Vector3.UnitY, direction, default, new Vector2(thick * 2f, length), RoadPart.Steel);
            }
        }
        // About every two metres along the road.
        if (MathF.Floor(a.Along * 0.5f) != MathF.Floor(b.Along * 0.5f)) AddPost(a.At + middle, direction, from + 0.1f, from + 1.1f);

        void Rail(Vector2 by, float low, float high, Vector3 normal) =>
            AddFace(At(a, from + low, by), At(b, to + low, by), At(a, from + high, by), At(b, to + high, by), normal, direction, default,
                new Vector2(high - low, length), RoadPart.Steel);

        static float BottomOf(in SharedCorner p) => p.Spot.Height - RoadProfile.Lift - RoadProfile.DeckDepth;
        static float TopOf(in SharedCorner p) => p.Spot.Height + p.Spot.Beside.Rise(RoadProfile.CurbWidth + p.Spot.Beside.Sidewalk);
        static Vector3 At(in SharedCorner p, float height, Vector2 by) => new(p.At.X + by.X, height, p.At.Y + by.Y);
    }
}
