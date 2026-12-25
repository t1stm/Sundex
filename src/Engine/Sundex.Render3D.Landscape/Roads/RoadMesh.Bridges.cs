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
    internal const float ArchRing = 100f;

    // The bridge that the cells of a meeting are on while they're built.
    private BridgeStyle? _bridge;

    private bool IsBridge(int row) => _path.IsBridge((_path.Rows[row].Distance + _path.Rows[row + 1].Distance) * 0.5f);

    // A wide sidewalk is for people, who get a railing. Beside a narrow one there's a concrete barrier.
    private static float BarrierHeight(float sidewalk) => sidewalk > RoadProfile.BridgeSidewalk + 0.2f ? 0.18f : 0.95f;

    private static bool HasRailing(float sidewalk) => BarrierHeight(sidewalk) < 0.5f;

    private BridgeStyle StyleAt(int row) => _path.Profile.BridgeAt((_path.Rows[row].Distance + _path.Rows[row + 1].Distance) * 0.5f)?.Style ?? BridgeStyle.Modern;

    private static RoadPart PartOf(BridgeStyle? style) => style switch { BridgeStyle.Stone => RoadPart.Stone, BridgeStyle.Wood => RoadPart.Wood, _ => RoadPart.Concrete };

    // How far down the edge of the deck goes where roads meet. That of a stone bridge ends inside its arches.
    private float MeetingDepth => _bridge switch { BridgeStyle.Stone => 0.5f, BridgeStyle.Wood => WoodDepth, _ => RoadProfile.DeckDepth };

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
        var style = StyleAt(row);
        var (near, far) = (SectionAt(row), SectionAt(row + 1));
        for (var i = 0; i < near.Length - 1; i++)
            AddBand(row, right, near[i], near[i + 1], far[i], far[i + 1], PartOf(style));
        if (style == BridgeStyle.Stone) return;

        var width = _path.Profile.SidewalkAt(right, _path.Rows[row].Distance);
        var isWood = style == BridgeStyle.Wood;
        if (!isWood && !HasRailing(width)) return;
        var part = isWood ? RoadPart.Wood : RoadPart.Steel;
        foreach (var (height, half, thick) in isWood
                     ? (ReadOnlySpan<(float, float, float)>)[(1.05f, 0.07f, 0.035f), (0.6f, 0.03f, 0.07f)]
                     : [(1.1f, 0.04f, 0.03f), (0.8f, 0.02f, 0.02f), (0.5f, 0.02f, 0.02f)])
        {
            var (a, b) = (RailAt(row, height), RailAt(row + 1, height));
            AddBand(row, right, a + new Vector2(-half, -thick), a + new Vector2(-half, thick), b + new Vector2(-half, -thick), b + new Vector2(-half, thick), part);
            AddBand(row, right, a + new Vector2(-half, thick), a + new Vector2(half, thick), b + new Vector2(-half, thick), b + new Vector2(half, thick), part);
            AddBand(row, right, a + new Vector2(half, thick), a + new Vector2(half, -thick), b + new Vector2(half, thick), b + new Vector2(half, -thick), part);
            AddBand(row, right, a + new Vector2(half, -thick), a + new Vector2(-half, -thick), b + new Vector2(half, -thick), b + new Vector2(-half, -thick), part);
        }
        if (row % 2 == 0)
        {
            var place = _path.Rows[row];
            var post = RailAt(row, 0f);
            var side = (_path.HalfWidth + post.X) * (right ? 1f : -1f);
            var at = RoadPath.Offset(place, side);
            if (isWood) AddBox(at, place.Along * 0.06f, new Vector2(-place.Along.Y, place.Along.X) * 0.05f, place.Height + post.Y, place.Height + post.Y + 1.12f, RoadPart.Wood, hasEnds: true);
            else AddPost(at, place.Along, place.Height + post.Y + 0.1f, place.Height + post.Y + 1.1f);
        }

        // How far from the roadway's edge, and how high, from the foot of the barrier outwards and around to the middle below.
        Vector2[] SectionAt(int at)
        {
            var along = _path.Rows[at].Distance;
            var sidewalk = _path.Profile.SidewalkAt(right, along);
            var edge = RoadProfile.CurbWidth + sidewalk;
            var foot = SidewalkRise(along, right, sidewalk - Barrier);
            var top = SidewalkRise(along, right, sidewalk) + (style == BridgeStyle.Stone ? 0.95f : BarrierHeight(_path.Profile.SidewalkAt(right, _path.Rows[row].Distance)));
            // The arches go on below the parapet.
            if (style == BridgeStyle.Stone)
                return
                [
                    new Vector2(edge - Barrier, foot), new Vector2(edge - Barrier + 0.02f, top - 0.18f), new Vector2(edge - Barrier - 0.05f, top - 0.16f), new Vector2(edge - Barrier - 0.05f, top),
                    new Vector2(edge + 0.05f, top), new Vector2(edge + 0.05f, top - 0.16f), new Vector2(edge, top - 0.18f), new Vector2(edge, -DeckEdge)
                ];
            if (style == BridgeStyle.Wood)
                return
                [
                    new Vector2(edge - Barrier, foot), new Vector2(edge - Barrier, foot + 0.14f), new Vector2(edge, foot + 0.14f), new Vector2(edge, -WoodDepth),
                    new Vector2(-_path.HalfWidth, -WoodDepth)
                ];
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
        if (Vector3.Dot(Vector3.Cross(b - a, c - a), normal) > 0f) _indices.AddRange((ReadOnlySpan<int>)[start, start + 1, start + 2, start + 1, start + 3, start + 2]);
        else _indices.AddRange((ReadOnlySpan<int>)[start, start + 2, start + 1, start + 1, start + 2, start + 3]);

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
                if (IsHere(along) && !(bridge.From < 0f && along <= 0f) && !(bridge.To > _path.Length && along >= _path.Length) && !(along <= 0f && _layout.Start.Goes) && !(along >= _path.Length && _layout.Finish.Goes)) AddAbutment(along, along == start, bridge.Style == BridgeStyle.Modern ? RoadPart.Concrete : RoadPart.Stone);
            if (bridge.Style == BridgeStyle.Stone)
            {
                AddArches(from, to, start, end);
                continue;
            }
            var spans = (int)MathF.Ceiling((end - start) / (bridge.Style == BridgeStyle.Wood ? 5f : LongestSpan));
            for (var i = 1; i < spans; i++)
                if (PlaceFor(start + (end - start) * i / spans, (end - start) / spans) is { } along && IsHere(along))
                    if (bridge.Style == BridgeStyle.Wood) AddTrestle(along);
                    else AddPier(along);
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

    private void AddAbutment(float along, bool isStart, RoadPart part)
    {
        var (at, direction) = _path.At(along);
        var place = _path.PlaceAt(along, 0f);
        var (left, right) = (_path.CoverAt(false, along) - 0.05f, _path.CoverAt(true, along) - 0.05f);
        var aside = new Vector2(-direction.Y, direction.X);
        var middle = at.Xz + aside * ((right - left) * 0.5f) + direction * (isStart ? 0.35f : -0.35f);
        var ground = MathF.Min(GroundBelow(middle - aside * ((left + right) * 0.5f)), GroundBelow(middle + aside * ((left + right) * 0.5f)));
        var bottom = MathF.Max(place.Height - 60f, MathF.Min(ground, place.Height - 1.5f) - Foundation);
        AddBox(middle, direction * 0.4f, aside * ((left + right) * 0.5f), bottom, place.Height - 0.28f, part, hasEnds: false);
    }

    private const float DeckEdge = 0.3f; // how far down the parapet of a stone bridge goes, to where its arches begin
    private const float WoodDepth = 0.42f;

    // The part of a stone bridge between from and to: walls down to the ground with arches through them.
    private void AddArches(float from, float to, float start, float end)
    {
        const float crownDepth = 0.72f, ring = 0.38f, proud = 0.05f;
        var room = 0f;
        for (var i = 0; i <= 16; i++)
        {
            var along = float.Lerp(start, end, i / 16f);
            room = MathF.Max(room, _path.PlaceAt(along, 0f).Height - crownDepth - LowestAt(along));
        }
        var spans = _layout.Under.Length > 0 ? 1 : Math.Clamp((int)MathF.Round((end - start) / Math.Clamp(room * 1.7f, 4f, 14f)), 1, 64);
        for (var i = 0; i < spans; i++)
        {
            var (first, last) = (float.Lerp(start, end, (float)i / spans), float.Lerp(start, end, (i + 1f) / spans));
            if (last <= from || first >= to) continue;
            var pier = Math.Clamp((last - first) * 0.09f, 0.4f, 1.1f);
            var (open, close) = (first + pier, last - pier);
            var (middle, half) = ((open + close) * 0.5f, (close - open) * 0.5f);
            var crown = _path.PlaceAt(middle, 0f).Height - crownDepth;
            var ground = float.MaxValue;
            for (var k = 0; k <= 8; k++) ground = MathF.Min(ground, LowestAt(float.Lerp(first, last, k / 8f)));
            var rise = Math.Clamp(crown - ground + 0.3f, half * 0.4f, half);
            var bottom = MathF.Min(ground, crown - rise) - Foundation;

            AddWalls(first, open, bottom);
            AddWalls(close, last, bottom);
            // The insides of the piers.
            foreach (var (along, sign) in (ReadOnlySpan<(float, float)>)[(open, 1f), (close, -1f)])
            {
                if (along < from || along >= to) continue;
                var (left, right, direction) = (Edge(along, false, proud), Edge(along, true, proud), _path.PlaceAt(along, 0f).Direction);
                AddFace(On(left, bottom), On(right, bottom), On(left, crown - rise), On(right, crown - rise), new Vector3(direction.X, 0f, direction.Y) * sign,
                    new Vector2(-direction.Y, direction.X), default, new Vector2(crown - rise - bottom, (right - left).Length), RoadPart.Stone);
            }

            var steps = Math.Clamp((int)(half * 5f), 12, 40);
            var arc = 0f;
            for (var k = 0; k < steps; k++)
            {
                // Even steps around the arch, so that it's as smooth where it's steep.
                var (a, b) = (PointOf(k, steps), PointOf(k + 1, steps));
                var length = (b - a).Length;
                arc += length;
                if ((a.X + b.X) * 0.5f < from || (a.X + b.X) * 0.5f >= to) continue;
                var (outA, outB) = (OutwardAt(k, steps), OutwardAt(k + 1, steps));
                var place = _path.PlaceAt((a.X + b.X) * 0.5f, 0f);
                var direction = new Vector3(place.Direction.X, 0f, place.Direction.Y);
                var inward = -(direction * (outA.X + outB.X) + Vector3.UnitY * (outA.Y + outB.Y)).Normalized();
                AddFace(On(Edge(a.X, false, proud), a.Y), On(Edge(b.X, false, proud), b.Y), On(Edge(a.X, true, proud), a.Y), On(Edge(b.X, true, proud), b.Y), inward,
                    place.Direction, new Vector2(0f, arc - length), new Vector2((Edge(a.X, true, proud) - Edge(a.X, false, proud)).Length, arc), RoadPart.Stone);
                var (topA, topB) = (a + outA * ring, b + outB * ring);
                foreach (var right in (ReadOnlySpan<bool>)[false, true])
                {
                    var outward = OutwardOf(place.Direction, right);
                    AddFace(On(Edge(a.X, right, 0f), a.Y), On(Edge(b.X, right, 0f), b.Y), On(Edge(a.X, right, 0f), HeightAt(a.X)), On(Edge(b.X, right, 0f), HeightAt(b.X)), outward,
                        place.Direction, new Vector2(0f, a.X), new Vector2(1f, b.X), RoadPart.Stone);
                    AddFace(On(Edge(a.X, right, proud), a.Y), On(Edge(b.X, right, proud), b.Y), On(Edge(topA.X, right, proud), topA.Y), On(Edge(topB.X, right, proud), topB.Y), outward,
                        place.Direction, new Vector2(ArchRing, arc - length), new Vector2(ArchRing + ring, arc), RoadPart.Stone);
                    AddFace(On(Edge(topA.X, right, 0f), topA.Y), On(Edge(topB.X, right, 0f), topB.Y), On(Edge(topA.X, right, proud), topA.Y), On(Edge(topB.X, right, proud), topB.Y), -inward,
                        place.Direction, new Vector2(ArchRing, arc - length), new Vector2(ArchRing + proud, arc), RoadPart.Stone);
                }
            }

            Vector2 PointOf(int k, int of)
            {
                var (sin, cos) = MathF.SinCos(MathF.PI * k / of);
                return new Vector2(middle - cos * half, crown - rise + sin * rise);
            }

            Vector2 OutwardAt(int k, int of)
            {
                var (sin, cos) = MathF.SinCos(MathF.PI * k / of);
                return new Vector2(-cos * rise, sin * half).Normalized();
            }
        }

        void AddWalls(float first, float last, float bottom)
        {
            (first, last) = (MathF.Max(first, from), MathF.Min(last, to));
            if (last - first < 1e-3f) return;
            var direction = _path.PlaceAt((first + last) * 0.5f, 0f).Direction;
            foreach (var right in (ReadOnlySpan<bool>)[false, true])
                AddFace(On(Edge(first, right, 0f), bottom), On(Edge(last, right, 0f), bottom), On(Edge(first, right, 0f), HeightAt(first)), On(Edge(last, right, 0f), HeightAt(last)),
                    OutwardOf(direction, right), direction, new Vector2(0f, first), new Vector2(1f, last), RoadPart.Stone);
        }

        static Vector3 OutwardOf(Vector2 direction, bool right) => new Vector3(-direction.Y, 0f, direction.X) * (right ? 1f : -1f);
        static Vector3 On(Vector2 at, float height) => new(at.X, height, at.Y);
        float HeightAt(float along) => _path.PlaceAt(along, 0f).Height - DeckEdge;
        Vector2 Edge(float along, bool right, float beyond) => _path.PointAt(along, (_path.CoverAt(right, along) + beyond) * (right ? 1f : -1f));
        float LowestAt(float along) => MathF.Max(_path.PlaceAt(along, 0f).Height - 60f, MathF.Min(GroundBelow(Edge(along, false, 0f)), GroundBelow(Edge(along, true, 0f))));
    }

    // Posts with a beam on top and braces crossing between them.
    private void AddTrestle(float along)
    {
        var (at, direction) = _path.At(along);
        var (left, right) = (_path.CoverAt(false, along), _path.CoverAt(true, along));
        var aside = new Vector2(-direction.Y, direction.X);
        var middle = at.Xz + aside * ((right - left) * 0.5f);
        var half = (left + right) * 0.5f;
        var top = at.Y - WoodDepth;
        if (top - GroundBelow(middle) < 0.4f) return;
        AddBox(middle, direction * 0.13f, aside * (half * 0.95f), top - 0.28f, top + 0.03f, RoadPart.Wood, hasEnds: true);
        var reach = half * 0.82f;
        var posts = half < 2.5f ? 2 : 3;
        for (var i = 0; i < posts; i++)
        {
            var foot = middle + aside * (reach * (i * 2f / (posts - 1) - 1f));
            AddBox(foot, direction * 0.12f, aside * 0.12f, MathF.Max(top - 60f, GroundBelow(foot) - 1.5f), top - 0.28f, RoadPart.Wood, hasEnds: false);
        }
        var low = MathF.Max(top - 60f, GroundBelow(middle)) + 0.25f;
        if (top - low < 1.2f) return;
        foreach (var sign in (ReadOnlySpan<float>)[-1f, 1f])
        {
            var by = direction * (0.15f * sign);
            AddBeam(new Vector3(middle.X + by.X - aside.X * reach * sign, low, middle.Y + by.Y - aside.Y * reach * sign),
                new Vector3(middle.X + by.X + aside.X * reach * sign, top - 0.35f, middle.Y + by.Y + aside.Y * reach * sign), new Vector3(direction.X, 0f, direction.Y) * 0.035f, 0.08f);
        }
    }

    // A straight plank between two points, reaching as far as thick to its flat sides and half to the others.
    private void AddBeam(Vector3 a, Vector3 b, Vector3 thick, float half)
    {
        var way = b - a;
        var edge = Vector3.Normalize(Vector3.Cross(way, thick)) * half;
        foreach (var (outward, beside) in (ReadOnlySpan<(Vector3, Vector3)>)[(thick, edge), (-thick, edge), (edge, thick), (-edge, thick)])
            AddFace(a + outward - beside, b + outward - beside, a + outward + beside, b + outward + beside, Vector3.Normalize(outward), Vector2.Normalize(way.Xz), default,
                new Vector2(beside.Length * 2f, way.Length), RoadPart.Wood);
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
            _indices.AddRange((ReadOnlySpan<int>)[a, a + 1, a + 2, a + 2, a + 1, a + 3]);
        }
    }

    // Where roads meet on a bridge, every piece of their surface has the underside of the deck below it.
    private void AddSoffit(List<SharedCorner> polygon)
    {
        var start = _vertices.Count;
        foreach (ref readonly var p in CollectionsMarshal.AsSpan(polygon))
            AddPlain(new Vector3(p.At.X, p.Spot.Height - RoadProfile.Lift - MeetingDepth, p.At.Y), -Vector3.UnitY, _path.PlaceAt(p.Along, p.Side).Direction,
                p.Side, p.Along, PartOf(_bridge));
        for (var i = 2; i < polygon.Count; i++)
        {
            var (a, b, c) = (polygon[0].At, polygon[i - 1].At, polygon[i].At);
            if (Cross(b - a, c - a) < 0f) _indices.AddRange((ReadOnlySpan<int>)[start, start + i, start + i - 1]);
        }
    }

    // The barrier or railing over the edge of the deck there, and the edge itself.
    private void AddMeetingEdge(SharedCorner a, SharedCorner b, Vector2 outward)
    {
        var sidewalk = MathF.Min(a.Spot.Beside.Sidewalk, b.Spot.Beside.Sidewalk);
        var height = _bridge switch { BridgeStyle.Stone => 0.95f, BridgeStyle.Wood => 0.14f, _ => BarrierHeight(sidewalk) };
        var (part, depth, isWood) = (PartOf(_bridge), MeetingDepth, _bridge == BridgeStyle.Wood);
        var (from, to) = (TopOf(a), TopOf(b));
        var inward = -outward * Barrier;
        var direction = Vector2.Normalize(b.At - a.At);
        var length = (b.At - a.At).Length;
        var out3 = new Vector3(outward.X, 0f, outward.Y);
        AddFace(At(a, BottomOf(a), default), At(b, BottomOf(b), default), At(a, from + height, default), At(b, to + height, default), out3, direction, default,
            new Vector2(height + depth, length), part);
        AddFace(At(a, from - 0.02f, inward), At(b, to - 0.02f, inward), At(a, from + height, inward), At(b, to + height, inward), -out3, direction, default,
            new Vector2(height, length), part);
        AddFace(At(a, from + height, default), At(b, to + height, default), At(a, from + height, inward), At(b, to + height, inward),
            Vector3.UnitY, direction, default, new Vector2(Barrier, length), part);
        if (_bridge == BridgeStyle.Stone || !isWood && !HasRailing(sidewalk)) return;
        var rails = isWood ? RoadPart.Wood : RoadPart.Steel;
        var middle = inward * 0.5f;
        foreach (var (rail, thick) in isWood ? (ReadOnlySpan<(float, float)>)[(1.05f, 0.05f), (0.6f, 0.05f)] : [(1.1f, 0.03f), (0.8f, 0.02f), (0.5f, 0.02f)])
        {
            var half = outward * thick;
            Rail(middle + half, rail - thick, rail + thick, out3);
            Rail(middle - half, rail - thick, rail + thick, -out3);
            foreach (var isTop in (ReadOnlySpan<bool>)[false, true])
            {
                var up = isTop ? rail + thick : rail - thick;
                AddFace(At(a, from + up, middle - half), At(b, to + up, middle - half), At(a, from + up, middle + half), At(b, to + up, middle + half),
                    isTop ? Vector3.UnitY : -Vector3.UnitY, direction, default, new Vector2(thick * 2f, length), rails);
            }
        }
        // About every two metres along the road.
        if (MathF.Floor(a.Along * 0.5f) != MathF.Floor(b.Along * 0.5f))
            if (isWood) AddBox(a.At + middle, direction * 0.06f, outward * 0.05f, from, from + 1.12f, RoadPart.Wood, hasEnds: true);
            else AddPost(a.At + middle, direction, from + 0.1f, from + 1.1f);

        void Rail(Vector2 by, float low, float high, Vector3 normal) =>
            AddFace(At(a, from + low, by), At(b, to + low, by), At(a, from + high, by), At(b, to + high, by), normal, direction, default,
                new Vector2(high - low, length), rails);

        float BottomOf(in SharedCorner p) => p.Spot.Height - RoadProfile.Lift - depth;
        static float TopOf(in SharedCorner p) => p.Spot.Height + p.Spot.Beside.Rise(RoadProfile.CurbWidth + p.Spot.Beside.Sidewalk);
        static Vector3 At(in SharedCorner p, float height, Vector2 by) => new(p.At.X + by.X, height, p.At.Y + by.Y);
    }
}
