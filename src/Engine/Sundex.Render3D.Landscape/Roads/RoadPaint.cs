using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Roads;

/// <summary>As in <c>road_forward.slang</c>.</summary>
internal enum PaintKind : uint
{
    /// <summary>A dashed curve from A over B to C.</summary>
    Guide = 0,

    /// <summary>A line from A to C where cars stop.</summary>
    Bar = 1,

    /// <summary>A row of teeth from A to C where cars give way.</summary>
    Teeth = 2,

    /// <summary>An arrow around A that points along B, with the <see cref="RoadTurns" /> in its flags.</summary>
    Arrow = 3,

    /// <summary>What marks a lane for buses, around A and along B.</summary>
    Bus = 4,

    /// <summary>What marks a lane for bikes.</summary>
    Bike = 5
}

/// <summary>Something painted on roads that isn't a line along one, as the GPU reads it. Places are in the level.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RoadPaint
{
    public Vector2 A, B, C;
    public float Width, Length;
    public PaintKind Kind;
    public uint Flags;
    public Vector2 Pad;

    public readonly (Vector2 Min, Vector2 Max) Bounds
    {
        get
        {
            var isMark = Kind >= PaintKind.Arrow;
            var reach = new Vector2(isMark ? Length : Width);
            return isMark ? (A - reach, A + reach)
                : (Vector2.ComponentMin(Vector2.ComponentMin(A, B), C) - reach, Vector2.ComponentMax(Vector2.ComponentMax(A, B), C) + reach);
        }
    }

    private const float ArrowLength = 5f;

    // How far before a crosswalk cars stop.
    private const float BeforeCrosswalk = 1.2f;

    /// <summary>All paint that may lie on a road, with its junctions.</summary>
    public static RoadPaint[] Of(RoadLinks road, IReadOnlyList<RoadJunction> junctions)
    {
        var paint = new List<RoadPaint>();
        var claimed = new HashSet<Guid>();
        foreach (var junction in junctions)
        {
            // Others have no say where cars wait for them.
            foreach (var arm in junction.Arms)
                if (arm.Road == road) AddArm(junction, arm, paint, claimed, junctions);
            if (junction.Settings is { GuideLines: true }) AddGuides(junction, paint);
        }
        var path = road.Path;
        if (!path.Profile.LaneLines || path.Profile.HasRails) return [.. paint];

        foreach (var detail in path.Profile.Details)
        {
            if (detail.Kind != RoadDetailKind.Crosswalk || claimed.Contains(detail.Id)) continue;
            foreach (var forward in (ReadOnlySpan<bool>)[true, false])
                AddWait(road, forward, detail.Along - (detail.Size + BeforeCrosswalk) * (forward ? 1f : -1f), PaintKind.Bar, paint, onlyOwnLanes: true);
        }
        var lanes = path.Profile.Lanes;
        for (var i = 0; i < lanes.Count; i++)
        {
            if (lanes[i].Kind is not (RoadLaneKind.Bus or RoadLaneKind.Bike)) continue;
            const float every = 60f;
            var count = Math.Max(1, (int)(path.Length / every));
            for (var n = 0; n < count; n++)
                if ((n + 0.5f) * path.Length / count is var along && !IsTaken(path, junctions, along, 3f))
                    AddMark(road, i, along, lanes[i].Direction != RoadLaneDirection.Backward, lanes[i].Kind == RoadLaneKind.Bus ? PaintKind.Bus : PaintKind.Bike, 0u, paint);
        }
        return [.. paint];
    }

    private static bool IsTaken(RoadPath path, IReadOnlyList<RoadJunction> junctions, float along, float reach)
    {
        if (!path.Closed && (along < reach || along > path.Length - reach)) return true;
        foreach (var junction in junctions)
        foreach (var part in junction.Parts)
            if (part.Road.Path == path && along > part.From - reach && along < part.To + reach) return true;
        return false;
    }

    // Where cars wait before a junction, and the arrows on the way there.
    private static void AddArm(RoadJunction junction, JunctionArm arm, List<RoadPaint> paint, HashSet<Guid> claimed, IReadOnlyList<RoadJunction> around)
    {
        var path = arm.Path;
        var onwards = arm.Forward ? 1f : -1f;
        // How far before the junction cars wait: at its edge, or before the crosswalk there.
        var before = 0.3f;
        var atCrosswalk = false;
        foreach (var detail in path.Profile.Details)
        {
            if (detail.Kind != RoadDetailKind.Crosswalk || (arm.Along - detail.Along) * onwards is not (> -6f and < 14f and var away)) continue;
            claimed.Add(detail.Id);
            (before, atCrosswalk) = (MathF.Max(before, away + detail.Size + BeforeCrosswalk), true);
        }
        if (arm.In.Length == 0) return;
        var control = junction.Settings?.Control ?? JunctionControl.Auto;
        var isJoint = junction.IsJoint;
        // Nobody waits in the middle of a large crossing.
        if (control == JunctionControl.Signals && around.Any(j => j != junction && !j.IsJoint && j.Settings?.Control == JunctionControl.Signals &&
                                                                  j.Parts.Any(p => p.Road == arm.Road && (arm.Along - (arm.Forward ? p.To : p.From)) * onwards is > 0f and < 30f))) isJoint = true;
        PaintKind? wait = control switch
        {
            JunctionControl.Signals when !isJoint => PaintKind.Bar,
            JunctionControl.Stop when arm.Yields && !junction.IsJoint => PaintKind.Bar,
            JunctionControl.Auto or JunctionControl.Yield when arm.Yields && !junction.IsJoint => PaintKind.Teeth,
            _ => atCrosswalk ? PaintKind.Bar : null
        };
        if (wait is { } kind && (junction.Settings?.StopLines ?? true) && (path.Profile.LaneLines || control != JunctionControl.Auto))
            AddWait(arm.Road, arm.Forward, arm.Along - before * onwards, kind, paint, onlyOwnLanes: false);

        // ponytail: arrows stop where the road does, even when the one before it is only there to be another width.
        var there = RoadTurns.None;
        foreach (var (_, turn) in junction.TurnsOf(arm)) there |= turn;
        var asked = junction.Settings?.Arrows;
        if (asked == false || asked is null && !path.Profile.LaneLines) return;
        const RoadTurns aside = RoadTurns.Left | RoadTurns.Right;
        if (asked is null && !Array.Exists(arm.In, p => (p.Lane.Turns & (isJoint ? (RoadTurns)15 : there & aside)) != 0)) return;
        var placed = 0;
        for (var away = before + 1.5f + ArrowLength * 0.5f; away < 50f && placed < (isJoint ? 1 : 2); away += 1f)
        {
            var along = path.Wrap(arm.Along - away * onwards);
            if (IsTaken(path, around, along, ArrowLength * 0.5f + 0.3f) || isJoint && path.Length < 25f) continue;
            for (var i = 0; i < arm.In.Length; i++)
            {
                var port = arm.In[i];
                if (port.Lane.Kind == RoadLaneKind.Bike) continue;
                var turns = asked is null ? port.Lane.Turns : RoadTurns.None;
                if (asked == true)
                    foreach (var connection in junction.Connections)
                        if (connection.From.Ref == port.Ref && !connection.ByChange) turns |= connection.Turn;
                if (turns != RoadTurns.None) AddMark(arm.Road, port.Ref.Lane, along, arm.Forward, PaintKind.Arrow, (uint)turns, paint);
            }
            placed++;
            away += 22f;
        }
    }

    // Across the lanes that lead one way.
    private static void AddWait(RoadLinks road, bool forward, float along, PaintKind kind, List<RoadPaint> paint, bool onlyOwnLanes)
    {
        var path = road.Path;
        along = path.Wrap(along);
        if (along < 0f || along > path.Length) return;
        var lanes = path.Profile.Lanes;
        for (var i = 0; i < lanes.Count; i++)
        {
            if (!Leads(i)) continue;
            var last = i;
            while (last + 1 < lanes.Count && Leads(last + 1)) last++;
            var (left, right) = (road.EdgeAt(i, along) + 0.15f, road.EdgeAt(last + 1, along) - 0.15f);
            if (right - left > 0.3f)
            {
                var (a, c) = (path.PointAt(along, forward ? left : right), path.PointAt(along, forward ? right : left));
                paint.Add(new RoadPaint { A = a, B = (a + c) * 0.5f, C = c, Width = kind == PaintKind.Bar ? 0.4f : 0.6f, Length = (c - a).Length, Kind = kind });
            }
            i = last;
        }

        bool Leads(int i) => lanes[i].Runs(forward) && !(onlyOwnLanes && lanes[i].Direction == RoadLaneDirection.Both);
    }

    private static void AddMark(RoadLinks road, int lane, float along, bool forward, PaintKind kind, uint flags, List<RoadPaint> paint)
    {
        var path = road.Path;
        var (left, right) = (road.EdgeAt(lane, along), road.EdgeAt(lane + 1, along));
        if (right - left < 0.8f) return;
        var direction = path.PlaceAt(along, 0f).Direction;
        paint.Add(new RoadPaint
        {
            A = path.PointAt(along, (left + right) * 0.5f), B = forward ? direction : -direction, Width = MathF.Min(1f, (right - left) / 3f),
            Length = kind == PaintKind.Arrow ? ArrowLength * 0.6f : 2.4f, Kind = kind, Flags = flags
        });
    }

    // The edges of the ways through the junction.
    private static void AddGuides(RoadJunction junction, List<RoadPaint> paint)
    {
        var drawn = new List<(Vector2, Vector2)>();
        foreach (var way in junction.Connections)
        {
            if (way.ByChange || way.From.Lane.Kind == RoadLaneKind.Bike) continue;
            var (into, outOf) = ((way.B - way.A).Normalized(), (way.D - way.C).Normalized());
            if (!float.IsFinite(into.X) || !float.IsFinite(outOf.X)) continue;
            Add(-0.5f);
            if (way.Turn is RoadTurns.Left or RoadTurns.UTurn) Add(0.5f);

            void Add(float side)
            {
                var a = way.A + new Vector2(-into.Y, into.X) * way.From.Width * side;
                var d = way.D + new Vector2(-outOf.Y, outOf.X) * way.To.Width * side;
                if ((d - a).LengthSquared < 4f || drawn.Exists(o => (o.Item1 - a).LengthSquared + (o.Item2 - d).LengthSquared < 0.5f)) return;
                drawn.Add((a, d));
                var (b, c) = RoadJunction.Handles(a, into, d, outOf);
                // Two halves, each as a curve with a single point in between.
                var (ab, bc, cd) = ((a + b) * 0.5f, (b + c) * 0.5f, (c + d) * 0.5f);
                var (abc, bcd) = ((ab + bc) * 0.5f, (bc + cd) * 0.5f);
                var middle = (abc + bcd) * 0.5f;
                Half(a, ab, abc, middle);
                Half(middle, bcd, cd, d);
            }
        }

        void Half(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
        {
            var q = (3f * (b + c) - a - d) * 0.25f;
            var length = 0f;
            var last = a;
            for (var i = 1; i <= 8; i++)
            {
                var t = i / 8f;
                var at = Vector2.Lerp(Vector2.Lerp(a, q, t), Vector2.Lerp(q, d, t), t);
                length += (at - last).Length;
                last = at;
            }
            paint.Add(new RoadPaint { A = a, B = q, C = d, Width = 0.12f, Length = length, Kind = PaintKind.Guide });
        }
    }
}
