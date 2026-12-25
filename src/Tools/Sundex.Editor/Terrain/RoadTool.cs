using OpenTK.Mathematics;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Editor.Terrain;

/// <summary>Places, picks and draws what stands on a paved road.</summary>
public static class RoadTool
{
    private const int MaxScattered = 4096;
    private static readonly Vector4 DetailColor = new(1f, 0.72f, 0.25f, 0.55f);
    private static readonly Vector4 SelectedColor = Vector4.One;

    /// <summary>
    ///     Replaces the details scattered before with new ones, as many as the road's wear asks for. Those placed or changed by
    ///     hand stay. The same road always gets the same ones.
    /// </summary>
    public static RoadProfile Scatter(LevelSpline spline)
    {
        var road = spline.Road ?? RoadProfile.Country;
        var details = new List<RoadDetail>(road.Details.Count);
        foreach (var detail in road.Details)
            if (!detail.Scattered)
                details.Add(detail);
        if (RoadPath.Create(spline with { Road = road with { Details = details } }) is not { } path) return road with { Details = details };

        var random = new Random(BitConverter.ToInt32(spline.Id.ToByteArray()));
        var area = path.Length * path.HalfWidth * 2f / 700f; // in pieces of 100 m of a 7 m wide road
        var paved = road.Surface is { MaterialId: null, Texture: RoadTexture.Asphalt };
        var wear = Math.Clamp(road.Wear, 0f, 1f);
        Add(RoadDetailKind.Pothole, 14f * wear * wear);
        if (paved)
        {
            Add(RoadDetailKind.Patch, 6f * wear);
            Add(RoadDetailKind.Cracks, 8f * wear);
            Add(RoadDetailKind.Stain, 1f + 4f * wear);
        }
        return road with { Details = details };

        void Add(RoadDetailKind kind, float per100Metres)
        {
            var count = (int)MathF.Round(per100Metres * area);
            for (var i = 0; i < count && details.Count < MaxScattered; i++)
            {
                // Tyres wear a road out along their tracks, and water does along its edge.
                var along = (0.01f + 0.98f * random.NextSingle()) * path.Length;
                var side = path.HalfWidth * 0.86f * (random.NextSingle() * 2f - 1f);
                var size = 0.6f + 0.9f * random.NextSingle();
                var turn = random.NextSingle();
                var stretch = 0.7f + 0.9f * random.NextSingle();
                Span<byte> id = stackalloc byte[16];
                random.NextBytes(id);
                var usual = RoadDetail.Create(kind, along, side);
                var detail = usual with
                {
                    Id = new Guid(id), Size = usual.Size * size, Depth = usual.Depth * size, Stretch = stretch,
                    // Patches are cut along the road.
                    Rotation = MathF.Round(kind == RoadDetailKind.Patch ? turn * 8f - 4f : turn * 360f), Scattered = true
                };
                if (!Overlaps(detail)) details.Add(detail);
            }
        }

        bool Overlaps(in RoadDetail detail)
        {
            if (detail.Kind is RoadDetailKind.Cracks or RoadDetailKind.Stain) return false;
            foreach (var other in details)
            {
                if (other.Kind is RoadDetailKind.Cracks or RoadDetailKind.Stain) continue;
                var apart = other.Kind == RoadDetailKind.Crosswalk
                    ? MathF.Abs(other.Along - detail.Along)
                    : new Vector2(other.Along - detail.Along, other.Side - detail.Side).Length;
                if (apart < other.Size * MathF.Max(1f, other.Stretch) + detail.Size * MathF.Max(1f, detail.Stretch)) return true;
            }
            return false;
        }
    }

    /// <summary>
    ///     <paramref name="after" /> with its details, stretches and bridges where they were on the ground before the road was reshaped,
    ///     or, where the road isn't there anymore, as far between the same two points.
    /// </summary>
    public static LevelSpline KeepInPlace(LevelSpline before, LevelSpline after)
    {
        if (after.Road is not { } road || road.Details.Count + road.Stretches.Count + road.Bridges.Count == 0 ||
            RoadPath.Create(before) is not { } from || RoadPath.Create(after) is not { } to) return after;
        var details = new RoadDetail[road.Details.Count];
        for (var i = 0; i < details.Length; i++) details[i] = road.Details[i] with { Along = Moved(road.Details[i].Along) };
        var stretches = new RoadStretch[road.Stretches.Count];
        for (var i = 0; i < stretches.Length; i++)
            stretches[i] = road.Stretches[i] with { From = Moved(road.Stretches[i].From), To = Moved(road.Stretches[i].To) };
        var bridges = new RoadBridge[road.Bridges.Count];
        for (var i = 0; i < bridges.Length; i++) bridges[i] = road.Bridges[i] with { From = Moved(road.Bridges[i].From), To = Moved(road.Bridges[i].To) };
        return after with { Road = road with { Details = details, Stretches = stretches, Bridges = bridges } };

        float Moved(float along)
        {
            // A stretch may reach past the end.
            if (along <= 0f) return along;
            if (along >= from.Length) return along - from.Length + to.Length;
            if (to.TryLocate(from.At(along).Position.Xz, out var there, out var side) && MathF.Abs(side) < 0.3f)
                return MathF.Abs(there - along) < 0.01f ? along : there;
            var (old, now) = (from.PointDistances, to.PointDistances);
            if (old.Count != now.Count) return Math.Clamp(along, 0f, to.Length);
            var piece = 0;
            while (piece < old.Count - 2 && old[piece + 1] <= along) piece++;
            var share = (along - old[piece]) / MathF.Max(1e-3f, old[piece + 1] - old[piece]);
            return float.Lerp(now[piece], now[piece + 1], share);
        }
    }

    /// <summary>Where a detail goes when it's put at a place: a crosswalk spans the road and a drain sits against the curb.</summary>
    public static RoadDetail PlaceAt(RoadPath path, RoadDetail detail, float along, float side)
    {
        var inside = MathF.Max(0f, path.HalfWidth - detail.Size - 0.03f);
        side = detail.Kind switch
        {
            RoadDetailKind.Crosswalk => 0f,
            RoadDetailKind.Drain when MathF.Abs(side) > inside - 0.6f => inside * MathF.Sign(side),
            _ => Math.Clamp(side, -path.HalfWidth, path.HalfWidth)
        };
        return detail with { Along = Math.Clamp(along, 0f, path.Length), Side = side };
    }

    /// <summary>The smallest detail over a place on the road, or null.</summary>
    public static RoadDetail? Pick(RoadPath path, float along, float side)
    {
        RoadDetail? best = null;
        foreach (var detail in path.Profile.Details)
        {
            var apart = detail.Kind == RoadDetailKind.Crosswalk
                ? MathF.Abs(along - detail.Along)
                : new Vector2(along - detail.Along, side - detail.Side).Length;
            if (apart <= MathF.Max(0.35f, detail.Size) && (best is null || detail.Size < best.Value.Size)) best = detail;
        }
        return best;
    }

    /// <summary>Outlines a road's details near the camera.</summary>
    public static void Draw(DebugDraw3D debug, RoadPath path, Guid? selected, Vector3 camera)
    {
        foreach (var detail in path.Profile.Details)
        {
            var chosen = detail.Id == selected;
            if (!chosen && (path.At(detail.Along).Position - camera).Length > 80f) continue;
            var color = chosen ? SelectedColor : DetailColor;
            var width = chosen ? 2.5f : 1.5f;
            if (detail.Kind == RoadDetailKind.Crosswalk)
            {
                Span<Vector2> corners = [new(-1f, -1f), new(1f, -1f), new(1f, 1f), new(-1f, 1f)];
                for (var i = 0; i < 4; i++)
                    debug.Line(Corner(corners[i]), Corner(corners[(i + 1) % 4]), color, width: width);
                continue;

                Vector3 Corner(Vector2 c) => path.Point(detail.Along + c.Y * detail.Size, c.X * path.HalfWidth) + Vector3.UnitY * 0.05f;
            }

            const int steps = 20;
            var (sin, cos) = MathF.SinCos(MathHelper.DegreesToRadians(detail.Rotation));
            var before = Rim(0);
            for (var i = 1; i <= steps; i++)
            {
                var next = Rim(i);
                debug.Line(before, next, color, width: width);
                before = next;
            }

            Vector3 Rim(int step)
            {
                var (y, x) = MathF.SinCos(MathF.Tau * step / steps);
                x *= detail.Size * 1.1f;
                y *= detail.Size * 1.1f * detail.Stretch;
                return path.Point(detail.Along + x * sin + y * cos, detail.Side + x * cos - y * sin) + Vector3.UnitY * 0.05f;
            }
        }
    }
}
