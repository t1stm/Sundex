using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Editor.Terrain;

/// <summary>Where a change leaves a spline's stamp among the others.</summary>
public enum SplineStampPlace
{
    /// <summary>At the height it has in the stack, with the sculpting done on top of it kept.</summary>
    Keep,

    /// <summary>Over every other stamp and over sculpting, as stamping by hand does.</summary>
    Top,

    /// <summary>Out of the terrain, with the sculpting done on top of it kept.</summary>
    Remove
}

/// <summary>
///     Changes the splines stamped into the terrain, which <see cref="SplineGround" /> grades along them. Where splines meet,
///     one takes the other's height: a painted one the paved road's, else the later one the earlier one's. Rivers keep their
///     own.
/// </summary>
public static class SplineLayers
{
    /// <summary>Stamps a spline over everything else and returns the undo step, or null when it changed nothing.</summary>
    public static IUndoCommand? Stamp(Level level, LevelSpline spline)
    {
        var steps = new List<IUndoCommand>();
        Change(level, spline, spline, SplineStampPlace.Top, steps);
        return steps.Count > 0 ? new CompositeUndoCommand($"Stamp spline {spline.Name}", steps) : null;
    }

    /// <summary>
    ///     Puts <paramref name="after" /> in the level in place of <paramref name="before" /> and brings the terrain
    ///     in step, adding what it did to <paramref name="steps" />.
    /// </summary>
    /// <param name="touched">Takes the spline's ID and those of the stamped splines that share ground with it.</param>
    public static void Change(Level level, LevelSpline before, LevelSpline after, SplineStampPlace place,
        List<IUndoCommand> steps, List<Guid>? touched = null)
    {
        if (place == SplineStampPlace.Top && after.Points.Count >= 2 && level.PutEditsUnder(after) is { Count: > 0 } moved)
            steps.Add(new ChunkEditCommand(level, $"Stamp spline '{after.Name}'", moved));
        Change(level, [(before, after)], place, steps, touched);
    }

    /// <summary>The same for several splines at once, none of which goes on top of others.</summary>
    public static void Change(Level level, List<(LevelSpline Before, LevelSpline After)> edits, SplineStampPlace place,
        List<IUndoCommand> steps, List<Guid>? touched)
    {
        foreach (var (from, to) in Change(level, edits, place, touched))
        {
            var index = level.Splines.FindIndex(s => s.Id == from.Id);
            if (index < 0) continue;
            level.Splines[index] = to;
            steps.Add(new SplineEditCommand(level, from, to, index, () => { }));
        }
        level.SyncSplines();
    }

    // Works out what the splines become, and those that take their height from them. Leaves it to the caller to put them in
    // the level.
    private static List<(LevelSpline Before, LevelSpline After)> Change(Level level, List<(LevelSpline Before, LevelSpline After)> edits,
        SplineStampPlace place, List<Guid>? touched)
    {
        var top = SplineGround.TopOrder(level.Splines) + 1;
        var now = new Dictionary<Guid, LevelSpline>();
        var near = new HashSet<LevelSpline>();
        var queue = new PriorityQueue<LevelSpline, (bool, int)>();
        var queued = new HashSet<Guid>();
        foreach (var (before, edited) in edits)
        {
            var stays = place != SplineStampPlace.Remove && edited.Points.Count >= 2;
            var after = edited with
            {
                Even = true, Joins = stays ? edited.Joins : [],
                Stamp = stays ? SplineGround.OrderFor(edited, before.Stamp is { } old && place != SplineStampPlace.Top ? old : top) : null
            };
            now[before.Id] = after;
            queued.Add(before.Id);
            if (stays) queue.Enqueue(before, SplineGround.Rank(after));
            level.Stamps.Near(before, near);
            level.Stamps.Near(after, near);
        }
        EnqueueNear();

        // From the splines that give their height to those that take it.
        var givers = new List<LevelSpline>();
        while (queue.TryDequeue(out var before, out var rank))
        {
            var spline = now.GetValueOrDefault(before.Id, before);
            if (spline.Kind == SplineKind.River && spline.Joins.Count == 0) continue;
            near.Clear();
            level.Stamps.Near(spline, near);
            givers.Clear();
            foreach (var other in near)
                if (!now.ContainsKey(other.Id)) Give(other);
            foreach (var other in now.Values) Give(other);
            givers.Sort((a, b) => SplineGround.Rank(a).CompareTo(SplineGround.Rank(b)));
            var joins = spline.Kind == SplineKind.River ? [] : JoinsOf(spline, givers);
            if (AreSame(joins, spline.Joins)) continue;
            now[before.Id] = spline with { Joins = joins, Even = true };
            EnqueueNear();

            void Give(LevelSpline other)
            {
                if (other.Id != before.Id && other.Stamp is not null && other.Kind != SplineKind.River && SplineGround.Rank(other).CompareTo(rank) < 0)
                    givers.Add(other);
            }
        }

        var changed = new List<(LevelSpline Before, LevelSpline After)>();
        foreach (var (before, _) in edits) changed.Add((before, now[before.Id]));
        if (now.Count > edits.Count)
            foreach (var spline in level.Splines)
                if (now.TryGetValue(spline.Id, out var after) && !edits.Exists(e => e.Before.Id == spline.Id)) changed.Add((spline, after));
        if (touched is null) return changed;
        foreach (var id in queued.Union(now.Keys))
            if (!touched.Contains(id)) touched.Add(id);
        return changed;

        void EnqueueNear()
        {
            foreach (var spline in near)
                if (queued.Add(spline.Id)) queue.Enqueue(spline, SplineGround.Rank(spline));
        }
    }

    /// <summary>
    ///     Makes all stamped splines of a level take each other's height where they meet, as <see cref="Change(Level, LevelSpline, LevelSpline, SplineStampPlace, List{IUndoCommand}, List{Guid})" />
    ///     does for one. For levels whose splines weren't drawn one by one. Takes a while with many of them.
    /// </summary>
    public static void JoinAll(Level level)
    {
        level.SyncSplines();
        var order = new List<int>();
        for (var i = 0; i < level.Splines.Count; i++)
            if (level.Splines[i] is { Stamp: not null, Kind: not SplineKind.River, Points.Count: >= 2 }) order.Add(i);
        order.Sort((a, b) => SplineGround.Rank(level.Splines[a]).CompareTo(SplineGround.Rank(level.Splines[b])));
        var joined = new Dictionary<Guid, LevelSpline>();
        var near = new HashSet<LevelSpline>();
        var givers = new List<LevelSpline>();
        foreach (var i in order)
        {
            var spline = level.Splines[i];
            near.Clear();
            givers.Clear();
            level.Stamps.Near(spline, near);
            foreach (var other in near)
                if (other.Id != spline.Id && joined.TryGetValue(other.Id, out var giver)) givers.Add(giver);
            givers.Sort((a, b) => SplineGround.Rank(a).CompareTo(SplineGround.Rank(b)));
            joined[spline.Id] = spline with { Joins = JoinsOf(spline, givers), Even = true };
        }
        foreach (var i in order) level.Splines[i] = joined[level.Splines[i].Id];
        level.SyncSplines();
    }

    // Whether nothing to speak of changed. Otherwise a change would go on and on from road to road through a city.
    private static bool AreSame(SplineJoin[] joins, IReadOnlyList<SplineJoin> before)
    {
        if (joins.Length != before.Count) return false;
        for (var i = 0; i < joins.Length; i++)
            if (MathF.Abs(joins[i].At - before[i].At) > 1e-3f || MathF.Abs(joins[i].Height - before[i].Height) > 0.01f) return false;
        return true;
    }

    /// <summary>
    ///     Runs a terrain sculpt action (<paramref name="sculpt" />) over <paramref name="minXZ" />..<paramref name="maxXZ" />
    ///     on the ground under the stamped splines there. A painted spline or a river moves up and down with its control
    ///     points; a paved road holds its height.
    /// </summary>
    /// <param name="originals">Takes the splines as they were before the stroke. Give each step of a stroke the same one.</param>
    /// <returns>The splines that the brush reached.</returns>
    public static List<Guid> SculptUnderStamps(
        TerrainBrush brush,
        World world,
        Level level,
        Vector2 minXZ,
        Vector2 maxXZ,
        Action sculpt,
        Dictionary<Guid, LevelSpline>? originals = null)
    {
        brush.FlushFrame(level);
        level.MergeLooseEdits(minXZ, maxXZ);
        brush.Under = true;
        try
        {
            var near = new HashSet<LevelSpline>();
            level.Stamps.Near(minXZ - new Vector2(1f), maxXZ + new Vector2(1f), near);
            var touched = new List<Guid>();
            var points = new List<(LevelSpline Spline, int Point, float Ground)>();
            foreach (var spline in near)
            {
                if (!Reaches(spline, minXZ, maxXZ)) continue;
                touched.Add(spline.Id);
                for (var p = 0; p < spline.Points.Count && spline.Road is null; p++)
                    if (spline.Points[p].Position is var at && at.X >= minXZ.X - 1f && at.X <= maxXZ.X + 1f && at.Z >= minXZ.Y - 1f && at.Z <= maxXZ.Y + 1f)
                        points.Add((spline, p, brush.ReadWorldHeight(world, level, at.X, at.Z)));
            }
            sculpt();
            var edits = new List<(LevelSpline Before, LevelSpline After)>();
            foreach (var (spline, point, ground) in points)
            {
                var at = spline.Points[point].Position;
                var by = brush.ReadWorldHeight(world, level, at.X, at.Z) - ground;
                if (MathF.Abs(by) <= 1e-4f) continue;
                if (edits.Count == 0 || !ReferenceEquals(edits[^1].Before, spline)) edits.Add((spline, spline with { Points = spline.Points.ToArray() }));
                ((LevelSplinePoint[])edits[^1].After.Points)[point] = spline.Points[point] with
                {
                    Position = at with { Y = Math.Clamp(at.Y + by, level.HeightRange.Min, level.HeightRange.Max) }
                };
            }
            brush.FlushFrame(level);
            if (edits.Count == 0) return touched;

            foreach (var (before, after) in Change(level, edits, SplineStampPlace.Keep, touched))
            {
                originals?.TryAdd(before.Id, before);
                level.Splines[level.Splines.FindIndex(s => s.Id == before.Id)] = after;
            }
            level.SyncSplines();
            return touched;
        }
        finally
        {
            brush.Under = false;
        }
    }

    // Whether the spline's stamp reaches into a rectangle.
    private static bool Reaches(LevelSpline spline, Vector2 min, Vector2 max)
    {
        var reach = SplineGround.OuterRadius(spline);
        foreach (var sample in LevelSplineMath.SamplePolyline(spline, SplineGround.StepsPerSegment))
            if ((Vector2.Clamp(sample.Position.Xz, min, max) - sample.Position.Xz).LengthSquared <= reach * reach)
                return true;
        return false;
    }

    /// <summary>Replaces a material that's being deleted in every spline that uses it.</summary>
    public static void RemapMaterial(Level level, byte oldId, byte newId, List<IUndoCommand> steps)
    {
        for (var i = 0; i < level.Splines.Count; i++)
        {
            var spline = level.Splines[i];
            var after = spline with
            {
                MaterialId = spline.MaterialId == oldId ? newId : spline.MaterialId,
                BankMaterialId = spline.BankMaterialId == oldId ? newId : spline.BankMaterialId,
                Road = spline.Road?.WithoutMaterial(oldId)
            };
            if (after == spline) continue;
            level.Splines[i] = after;
            steps.Add(new SplineEditCommand(level, spline, after, i, () => { }));
        }
        level.SyncSplines();
    }

    // Whether one spline could reach the ground of another.
    private static bool MayMeet(LevelSpline a, LevelSpline b)
    {
        var ((min, max), (otherMin, otherMax)) = (BoundsOf(a), BoundsOf(b));
        return min.X <= otherMax.X && otherMin.X <= max.X && min.Y <= otherMax.Y && otherMin.Y <= max.Y;
    }

    // Around the spline and what it covers. A curve stays within the hull of its points and their tangents.
    private static (Vector2 Min, Vector2 Max) BoundsOf(LevelSpline spline)
    {
        var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        for (var i = 0; i < LevelSplineMath.SegmentCount(spline); i++)
        {
            LevelSplineMath.GetSegmentControls(spline, i, out var a, out var b, out var c, out var d);
            min = Vector2.ComponentMin(min, Vector2.ComponentMin(Vector2.ComponentMin(a.Xz, b.Xz), Vector2.ComponentMin(c.Xz, d.Xz)));
            max = Vector2.ComponentMax(max, Vector2.ComponentMax(Vector2.ComponentMax(a.Xz, b.Xz), Vector2.ComponentMax(c.Xz, d.Xz)));
        }
        var reach = new Vector2(SplineGround.HalfWidth(spline) + MathF.Abs(spline.Road?.Offset ?? 0f));
        return (min - reach, max + reach);
    }

    // Enough to follow its curves: segments of streets are often only a few metres long.
    private static int StepsOf(LevelSpline spline)
    {
        var longest = 0f;
        for (var i = 1; i < spline.Points.Count; i++)
            longest = MathF.Max(longest, (spline.Points[i].Position - spline.Points[i - 1].Position).Xz.Length);
        return spline.Closed ? SplineGround.StepsPerSegment : Math.Clamp((int)longest, 4, SplineGround.StepsPerSegment);
    }

    // The heights that a spline takes from the others, the first of them first, where it runs over them.
    private static SplineJoin[] JoinsOf(LevelSpline spline, List<LevelSpline> others)
    {
        var givers = new List<(LevelSpline Spline, SplineLine Line, float Reach)>();
        var alone = spline.Joins.Count > 0 ? spline with { Joins = [] } : spline;
        foreach (var other in others)
        {
            if (!MayMeet(other, spline)) continue;
            // A paved road runs just under the other's roadway, whose surface is the one to see.
            var reach = spline.Road is not null && other.Road is not null ? other.Width * 0.5f : SplineGround.HalfWidth(other);
            givers.Add((other, new SplineLine(other, StepsOf(other)), reach));
        }
        if (givers.Count == 0) return [];

        const float spacing = 3f;
        // About every metre, and at every point.
        var line = new List<(Vector2 Position, float Distance, float At)>();
        var (length, before) = (0f, spline.Points[0].Position.Xz);
        line.Add((before, 0f, 0f));
        for (var segment = 0; segment < LevelSplineMath.SegmentCount(spline); segment++)
        {
            var end = LevelSplineMath.EvaluatePosition(spline, segment, 1f).Xz;
            var steps = Math.Clamp((int)(end - before).Length, 2, 512);
            for (var step = 1; step <= steps; step++)
            {
                var at = LevelSplineMath.EvaluatePosition(spline, segment, (float)step / steps).Xz;
                length += (at - before).Length;
                before = at;
                line.Add((at, length, segment + (float)step / steps));
            }
        }
        var joins = new List<SplineJoin>();
        SplineJoin? pending = null;
        var last = float.MinValue;
        // How far along the spline each giver is out of reach for certain.
        var clear = new float[givers.Count];
        for (var i = 0; i < line.Count; i++)
        {
            SplineJoin? join = null;
            for (var giver = 0; giver < givers.Count; giver++)
            {
                if (line[i].Distance < clear[giver]) continue;
                var (other, otherLine, reach) = givers[giver];
                if (!otherLine.Closest(line[i].Position, out var distance, out var height, out var segment, out var part)) continue;
                if (distance > reach)
                {
                    clear[giver] = line[i].Distance + distance - reach;
                    continue;
                }
                if (RoadPath.AreApart(spline, line[i].At, HeightOf(line[i].At), other, segment + part, height)) continue;
                if (spline.Road is not null && other.Road is not null) height -= RoadPath.Camber * spline.Width * 0.5f + 0.01f;
                join = new SplineJoin(line[i].At, height);
                break;
            }
            // The first and last of a run, those at points, and enough in between to follow the other's slope.
            if (join is { } at && (pending is null && last == float.MinValue || line[i].At == MathF.Floor(line[i].At) || line[i].Distance - last >= spacing))
            {
                joins.Add(at);
                (pending, last) = (null, line[i].Distance);
            }
            else if (join is not null) pending = join;
            else
            {
                if (pending is { } end) joins.Add(end);
                (pending, last) = (null, float.MinValue);
            }
        }
        if (pending is { } final) joins.Add(final);
        return [.. joins];

        float HeightOf(float at)
        {
            var segment = Math.Min((int)at, LevelSplineMath.SegmentCount(spline) - 1);
            return LevelSplineMath.EvaluateGradedHeight(alone, segment, at - segment);
        }
    }
}
