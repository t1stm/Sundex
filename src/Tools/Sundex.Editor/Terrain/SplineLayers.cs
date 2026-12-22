using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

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
///     Keeps the terrain in step with the splines stamped into it. Every stamp is a layer over the ground. To change
///     one, the layers over it that reach into the same ground come off first, from the top down, and go back on in
///     the same order after it, so splines that cross stay right. What was sculpted or painted on top of a layer is
///     set aside when it comes off and put back when it's on again.
/// </summary>
public static class SplineLayers
{
    private readonly record struct Edit(int X, int Z, float Height, uint? Surface);

    private readonly record struct Area(int MinX, int MinZ, int MaxX, int MaxZ)
    {
        public bool Touches(in Area other) =>
            MinX <= other.MaxX && other.MinX <= MaxX && MinZ <= other.MaxZ && other.MinZ <= MaxZ;
    }

    /// <summary>Stamps a spline over everything else and returns the undo step, or null when it changed nothing.</summary>
    public static IUndoCommand? Stamp(World world, Level level, LevelSpline spline)
    {
        var steps = new List<IUndoCommand>();
        Change(world, level, spline, spline, SplineStampPlace.Top, steps);
        return steps.Count > 0 ? new CompositeUndoCommand($"Stamp spline {spline.Name}", steps) : null;
    }

    /// <summary>
    ///     Puts <paramref name="after" /> in the level in place of <paramref name="before" /> and brings the terrain
    ///     in step, adding what it did to <paramref name="steps" />.
    /// </summary>
    /// <param name="touched">Takes the spline's ID and those of the stamped splines that share ground with it.</param>
    public static void Change(World world, Level level, LevelSpline before, LevelSpline after, SplineStampPlace place,
        List<IUndoCommand> steps, List<Guid>? touched = null)
    {
        var old = before.Stamp;
        var corridor = place != SplineStampPlace.Remove && after.Points.Count >= 2 ? Corridor(after) : null;
        var others = level.Splines.FindAll(s => s.Stamp is not null && s.Id != before.Id);
        others.Sort((a, b) => a.Stamp!.Order.CompareTo(b.Stamp!.Order));
        var order = old is not null && place != SplineStampPlace.Top ? old.Order
            : Math.Max(old?.Order ?? -1, others.Count > 0 ? others[^1].Stamp!.Order : -1) + 1;

        // The ground that can change. A layer over it that has to come off adds its own.
        var areas = new List<Area>();
        if (old is { Samples.Count: > 0 }) areas.Add(AreaOf(old.Samples));
        if (corridor is { Count: > 0 }) areas.Add(AreaOf(corridor.Keys));
        var above = new List<LevelSpline>();
        foreach (var other in others)
        {
            if (old is null || other.Stamp!.Order < old.Order || !Touches(areas, other.Stamp)) continue;
            above.Add(other);
            areas.Add(AreaOf(other.Stamp.Samples));
        }
        if (touched is not null)
        {
            touched.Add(after.Id);
            foreach (var other in others)
                if (Touches(areas, other.Stamp!))
                    touched.Add(other.Id);
        }

        var brush = new TerrainBrush();
        brush.BeginStroke($"Stamp spline '{after.Name}'", 0f);
        var onTop = new List<Edit>[above.Count];
        for (var i = above.Count - 1; i >= 0; i--) onTop[i] = TakeOff(brush, level, above[i].Stamp!);
        var onOwn = old is null ? [] : TakeOff(brush, level, old);

        SplineStampSample[]? own = null;
        if (corridor is not null && place == SplineStampPlace.Keep) own = PutOn(brush, world, level, after, corridor);
        PutBack(brush, world, level, onOwn);
        for (var i = 0; i < above.Count; i++)
        {
            var samples = PutOn(brush, world, level, above[i], Corridor(above[i]));
            PutBack(brush, world, level, onTop[i]);
            Replace(level, above[i], above[i] with { Stamp = above[i].Stamp! with { Samples = samples } }, steps);
        }
        if (corridor is not null && place == SplineStampPlace.Top) own = PutOn(brush, world, level, after, corridor);
        if (brush.EndStroke(level) is { } chunks) steps.Add(chunks);

        var cleared = old?.Exclusions ?? [];
        IReadOnlyList<VegetationExclusion> clear = own is not null && after.ClearVegetation ? CorridorExclusions(after) : [];
        if (!clear.SequenceEqual(cleared)) ReplaceExclusions(level, after.Name, cleared, clear, others, steps);
        Replace(level, before, after with { Stamp = own is null ? null : new SplineStamp(own, clear, order) }, steps);
    }

    /// <summary>
    ///     Runs a terrain sculpt action (<paramref name="sculpt" />) over <paramref name="minXZ" />..<paramref name="maxXZ" />
    ///     while keeping any overlapping stamped splines cleanly stamped on top: takes off overlapping stamped layers,
    ///     sculpts the underlying ground, shifts touched control points by the sculpted height delta, and re-applies
    ///     the stamps in stack order.
    /// </summary>
    public static List<Guid> SculptUnderStamps(
        TerrainBrush brush,
        World world,
        Level level,
        Vector2 minXZ,
        Vector2 maxXZ,
        Action sculpt,
        Dictionary<Guid, LevelSpline>? originals = null)
    {
        var editArea = new Area(
            (int)MathF.Floor(minXZ.X) - 1,
            (int)MathF.Floor(minXZ.Y) - 1,
            (int)MathF.Ceiling(maxXZ.X) + 1,
            (int)MathF.Ceiling(maxXZ.Y) + 1);

        var stamped = new List<(LevelSpline Spline, Area Area)>();
        foreach (var sp in level.Splines)
        {
            if (sp.Stamp is not { Samples.Count: > 0 } stamp || sp.Points.Count < 2) continue;
            stamped.Add((sp, AreaOf(stamp.Samples)));
        }
        if (stamped.Count == 0)
        {
            sculpt();
            return [];
        }

        var areas = new List<Area> { editArea };
        var affected = new List<LevelSpline>();
        var taken = new bool[stamped.Count];
        bool added;
        do
        {
            added = false;
            for (var i = 0; i < stamped.Count; i++)
            {
                if (taken[i]) continue;
                var (sp, area) = stamped[i];
                var overlaps = false;
                for (var a = 0; a < areas.Count; a++)
                {
                    if (areas[a].Touches(area))
                    {
                        overlaps = true;
                        break;
                    }
                }
                if (!overlaps && areas.Count == 1)
                {
                    foreach (var pt in sp.Points)
                    {
                        if (pt.Position.X >= editArea.MinX && pt.Position.X <= editArea.MaxX &&
                            pt.Position.Z >= editArea.MinZ && pt.Position.Z <= editArea.MaxZ)
                        {
                            overlaps = true;
                            break;
                        }
                    }
                }
                if (!overlaps) continue;
                taken[i] = true;
                affected.Add(sp);
                areas.Add(area);
                added = true;
            }
        } while (added);

        if (affected.Count == 0)
        {
            sculpt();
            return [];
        }

        affected.Sort((a, b) => a.Stamp!.Order.CompareTo(b.Stamp!.Order));
        if (originals is not null)
        {
            foreach (var sp in affected)
                originals.TryAdd(sp.Id, sp);
        }

        var onTop = new List<Edit>[affected.Count];
        for (var i = affected.Count - 1; i >= 0; i--)
            onTop[i] = TakeOff(brush, level, affected[i].Stamp!);

        var groundBefore = new float[affected.Count][];
        for (var i = 0; i < affected.Count; i++)
        {
            var pts = affected[i].Points;
            var heights = new float[pts.Count];
            for (var p = 0; p < pts.Count; p++)
                heights[p] = brush.ReadWorldHeight(world, level, pts[p].Position.X, pts[p].Position.Z);
            groundBefore[i] = heights;
        }

        sculpt();

        var range = level.HeightRange;
        var updatedIds = new List<Guid>(affected.Count);
        for (var i = 0; i < affected.Count; i++)
        {
            var sp = affected[i];
            var pts = sp.Points;
            List<LevelSplinePoint>? nextPts = null;
            for (var p = 0; p < pts.Count; p++)
            {
                var pt = pts[p];
                var afterH = brush.ReadWorldHeight(world, level, pt.Position.X, pt.Position.Z);
                var deltaH = afterH - groundBefore[i][p];
                if (MathF.Abs(deltaH) <= 1e-4f) continue;
                nextPts ??= [.. pts];
                var nextY = Math.Clamp(pt.Position.Y + deltaH, range.Min, range.Max);
                nextPts[p] = pt with { Position = new Vector3(pt.Position.X, nextY, pt.Position.Z) };
            }

            var updated = nextPts is not null ? sp with { Points = nextPts } : sp;
            var samples = PutOn(brush, world, level, updated, Corridor(updated));
            PutBack(brush, world, level, onTop[i]);
            updated = updated with { Stamp = updated.Stamp! with { Samples = samples } };

            var idx = level.Splines.FindIndex(s => s.Id == sp.Id);
            if (idx >= 0) level.Splines[idx] = updated;
            updatedIds.Add(sp.Id);
        }

        return updatedIds;
    }

    /// <summary>
    ///     Makes the stamps of <paramref name="from" /> right for <paramref name="baked" />, whose chunks hold the
    ///     generated ground too.
    /// </summary>
    public static void Rebase(World world, Level from, LevelBounds bounds, Level baked)
    {
        if (!from.Splines.Exists(s => s.Stamp is not null)) return;
        var bare = new World(new Level { Generator = from.Generator, Seed = from.Seed, HeightRange = from.HeightRange });
        var ground = Level.BakeFixedToFlat(bare, bounds, outside: from.Outside);
        var layers = baked.Splines.FindAll(s => s.Stamp is not null);
        layers.Sort((a, b) => b.Stamp!.Order.CompareTo(a.Stamp!.Order));
        var covered = new HashSet<(int, int)>();
        foreach (var layer in layers)
        {
            var samples = new SplineStampSample[layer.Stamp!.Samples.Count];
            for (var i = 0; i < samples.Length; i++)
            {
                var sample = layer.Stamp.Samples[i];
                var height = world.EvalBaseHeight(sample.X, sample.Z);
                // Only the top layer shows, so only its surface was baked with the ground's.
                var bakedSurface = covered.Add((sample.X, sample.Z)) &&
                                   TerrainBrush.ReadSample(from, sample.X, sample.Z).Surface == sample.SurfaceAfter;
                samples[i] = sample with
                {
                    HeightBefore = sample.HeightBefore + height,
                    HeightAfter = sample.HeightAfter + height,
                    SurfaceBefore = sample.SurfaceBefore != 0u ? sample.SurfaceBefore
                        : TerrainBrush.ReadSample(ground, sample.X, sample.Z).Surface,
                    SurfaceAfter = bakedSurface ? TerrainBrush.ReadSample(baked, sample.X, sample.Z).Surface : sample.SurfaceAfter
                };
            }
            baked.Splines[baked.Splines.IndexOf(layer)] = layer with { Stamp = layer.Stamp with { Samples = samples } };
        }
    }

    /// <summary>Replaces a material that's being deleted in every spline and stamp that uses it.</summary>
    public static void RemapMaterial(Level level, byte oldId, byte newId, List<IUndoCommand> steps)
    {
        foreach (var spline in level.Splines.ToArray())
        {
            var stamp = spline.Stamp;
            if (stamp is not null)
            {
                var samples = new SplineStampSample[stamp.Samples.Count];
                for (var i = 0; i < samples.Length; i++)
                    samples[i] = stamp.Samples[i] with
                    {
                        SurfaceBefore = LevelChunk.RemapSurface(stamp.Samples[i].SurfaceBefore, oldId, newId),
                        SurfaceAfter = LevelChunk.RemapSurface(stamp.Samples[i].SurfaceAfter, oldId, newId)
                    };
                if (!samples.AsSpan().SequenceEqual((stamp.Samples as SplineStampSample[] ?? [.. stamp.Samples]).AsSpan()))
                    stamp = stamp with { Samples = samples };
            }
            var after = spline with
            {
                MaterialId = spline.MaterialId == oldId ? newId : spline.MaterialId,
                BankMaterialId = spline.BankMaterialId == oldId ? newId : spline.BankMaterialId,
                Stamp = stamp
            };
            if (after != spline) Replace(level, spline, after, steps);
        }
    }

    // Takes a layer off and returns what was edited on top of it.
    private static List<Edit> TakeOff(TerrainBrush brush, Level level, SplineStamp stamp)
    {
        var edits = new List<Edit>();
        foreach (var sample in stamp.Samples)
        {
            var (height, surface) = brush.Read(level, sample.X, sample.Z);
            uint? painted = surface != sample.SurfaceAfter ? surface : null;
            if (height != sample.HeightAfter || painted is not null)
                edits.Add(new Edit(sample.X, sample.Z, height - sample.HeightAfter, painted));
            brush.SetSample(level, sample.X, sample.Z, sample.HeightBefore, sample.SurfaceBefore);
        }
        return edits;
    }

    private static void PutBack(TerrainBrush brush, World world, Level level, List<Edit> edits)
    {
        foreach (var edit in edits)
        {
            if (edit.Height != 0f)
                brush.SetHeightSample(world, level, edit.X, edit.Z,
                    world.EvalBaseHeight(edit.X, edit.Z) + brush.Read(level, edit.X, edit.Z).HeightDelta + edit.Height);
            if (edit.Surface is { } surface) brush.SetSurfaceSample(level, edit.X, edit.Z, surface);
        }
    }

    // Grades the corridor to the spline, blending into the ground over its shoulders, and paints it. A river carves
    // its channel below that.
    private static SplineStampSample[] PutOn(TerrainBrush brush, World world, Level level, LevelSpline spline,
        Dictionary<(int X, int Z), (float Distance, float Height)> corridor)
    {
        var halfRoad = HalfRoad(spline);
        var shoulder = MathF.Max(OuterRadius(spline) - halfRoad, 1e-4f);
        var range = level.HeightRange;
        var hasRoadMaterial = level.Materials[spline.MaterialId] is { Paintable: true };
        var bankMaterial = spline.BankMaterialId is { } bank && level.Materials[bank] is { Paintable: true } ? bank : (byte?)null;
        var samples = new List<SplineStampSample>(corridor.Count);
        foreach (var ((x, z), (distance, graded)) in corridor)
        {
            var (heightBefore, surfaceBefore) = brush.Read(level, x, z);
            var target = graded;
            var weight = 1f;
            if (distance > halfRoad)
            {
                var inner = 1f - Math.Clamp((distance - halfRoad) / shoulder, 0f, 1f);
                weight = inner * inner * (3f - 2f * inner);
            }
            else if (spline.Kind == SplineKind.River)
            {
                // The banks come in here and there.
                var narrow = 1f + 0.45f * AutoPaint.ValueNoise(x / 6f, z / 6f, 7151);
                var across = MathF.Min(distance / halfRoad * narrow, 1f);
                target -= MathF.Max(0f, spline.ChannelDepth) * (1f - across * across);
            }

            var ground = world.EvalBaseHeight(x, z);
            var height = Math.Clamp(float.Lerp(ground + heightBefore, target, weight), range.Min, range.Max);
            if (!brush.SetSample(level, x, z, height - ground, surfaceBefore)) continue;
            if (distance <= halfRoad)
            {
                if (hasRoadMaterial) brush.PaintSample(level, x, z, spline.MaterialId, 1f);
            }
            else if (bankMaterial is { } bankId) brush.PaintSample(level, x, z, bankId, weight);
            else if (hasRoadMaterial) brush.PaintSample(level, x, z, spline.MaterialId, weight * 0.85f);

            var (heightAfter, surfaceAfter) = brush.Read(level, x, z);
            samples.Add(new SplineStampSample(x, z, heightBefore, heightAfter, surfaceBefore, surfaceAfter));
        }
        return [.. samples];
    }

    // Every sample the spline's stamp reaches, with its distance from the middle and the road's height there.
    // ponytail: walks a box around each step of the spline, so it slows with the square of the width. A river at the
    // widest settings costs the most; mark the samples per row instead if dragging one lags.
    private static Dictionary<(int X, int Z), (float Distance, float Height)> Corridor(LevelSpline spline)
    {
        var line = LevelSplineMath.SamplePolyline(spline, stepsPerSegment: 28);
        var outer = OuterRadius(spline);
        var nearest = new Dictionary<(int X, int Z), (float DistanceSquared, int Step, float Alpha)>();
        for (var i = 0; i < line.Count - 1; i++)
        {
            var a = line[i].Position.Xz;
            var along = line[i + 1].Position.Xz - a;
            var lengthSquared = along.LengthSquared;
            var min = Vector2.ComponentMin(a, a + along) - new Vector2(outer);
            var max = Vector2.ComponentMax(a, a + along) + new Vector2(outer);
            for (var z = (int)MathF.Ceiling(min.Y); z <= max.Y; z++)
            for (var x = (int)MathF.Ceiling(min.X); x <= max.X; x++)
            {
                var offset = new Vector2(x, z) - a;
                var alpha = lengthSquared > 1e-10f ? Math.Clamp(Vector2.Dot(offset, along) / lengthSquared, 0f, 1f) : 0f;
                var distanceSquared = (offset - along * alpha).LengthSquared;
                if (distanceSquared >= outer * outer) continue;
                ref var best = ref CollectionsMarshal.GetValueRefOrAddDefault(nearest, (x, z), out var known);
                if (!known || distanceSquared < best.DistanceSquared) best = (distanceSquared, i, alpha);
            }
        }

        var corridor = new Dictionary<(int X, int Z), (float Distance, float Height)>(nearest.Count);
        foreach (var (at, (distanceSquared, step, alpha)) in nearest)
        {
            var a = line[step];
            var b = line[step + 1];
            var t = float.Lerp(a.SegmentIndex == b.SegmentIndex ? a.SegmentT : 0f, b.SegmentT, alpha);
            corridor[at] = (MathF.Sqrt(distanceSquared), LevelSplineMath.EvaluateGradedHeight(spline, b.SegmentIndex, t));
        }
        return corridor;
    }

    // The boxes along the corridor that keep grass and trees off it.
    private static List<VegetationExclusion> CorridorExclusions(LevelSpline spline)
    {
        var halfRoad = HalfRoad(spline);
        var line = LevelSplineMath.SampleBySpacing(spline, MathF.Max(2f, halfRoad * 1.5f));
        var boxes = new List<VegetationExclusion>(line.Count);
        for (var i = 0; i < line.Count - 1; i++)
        {
            var a = line[i].Position.Xz;
            var b = line[i + 1].Position.Xz;
            var along = b - a;
            var length = along.Length;
            if (length < 0.1f) continue;
            boxes.Add(VegetationExclusion.FromCenterHalfExtentsYaw((a + b) * 0.5f,
                new Vector2(length * 0.5f + 0.5f, halfRoad + 0.5f), MathF.Atan2(along.Y, along.X)));
        }
        return boxes;
    }

    // Splines over the same ground can need the same box, which stays in the level once, until none of them needs it.
    private static void ReplaceExclusions(Level level, string splineName, IReadOnlyList<VegetationExclusion> old,
        IReadOnlyList<VegetationExclusion> wanted, List<LevelSpline> others, List<IUndoCommand> steps)
    {
        var before = level.VegetationExclusions.ToArray();
        level.VegetationExclusions.RemoveAll(box => Contains(old, box) && !others.Exists(s => Contains(s.Stamp!.Exclusions, box)));
        foreach (var box in wanted)
            if (!Contains(level.VegetationExclusions, box))
                level.VegetationExclusions.Add(box);
        if (level.VegetationExclusions.SequenceEqual(before)) return;
        level.NotifyExclusionsChanged();
        steps.Add(new ExclusionsEditCommand(level, $"Clear vegetation along {splineName}", before, level.VegetationExclusions.ToArray()));
    }

    private static bool Contains(IReadOnlyList<VegetationExclusion> list, in VegetationExclusion box)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var e = list[i];
            if (MathF.Abs(e.CenterX - box.CenterX) < 1e-2f &&
                MathF.Abs(e.CenterZ - box.CenterZ) < 1e-2f &&
                MathF.Abs(e.HalfExtentX - box.HalfExtentX) < 1e-2f &&
                MathF.Abs(e.HalfExtentZ - box.HalfExtentZ) < 1e-2f &&
                MathF.Abs(e.CosYaw - box.CosYaw) < 1e-3f &&
                MathF.Abs(e.SinYaw - box.SinYaw) < 1e-3f)
                return true;
        }
        return false;
    }

    private static void Replace(Level level, LevelSpline before, LevelSpline after, List<IUndoCommand> steps)
    {
        var index = level.Splines.FindIndex(s => s.Id == before.Id);
        if (index < 0) return;
        level.Splines[index] = after;
        steps.Add(new SplineEditCommand(level, before, after, index, () => { }));
    }

    private static float HalfRoad(LevelSpline spline) => MathF.Max(0.25f, spline.Width * 0.5f);

    private static float OuterRadius(LevelSpline spline) => HalfRoad(spline) + MathF.Max(0f, spline.BlendWidth);

    private static bool Touches(List<Area> areas, SplineStamp stamp)
    {
        if (stamp.Samples.Count == 0) return false;
        var area = AreaOf(stamp.Samples);
        foreach (var other in areas)
            if (other.Touches(area))
                return true;
        return false;
    }

    private static Area AreaOf(IReadOnlyList<SplineStampSample> samples)
    {
        var area = new Area(int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
        for (var i = 0; i < samples.Count; i++) area = Include(area, samples[i].X, samples[i].Z);
        return area;
    }

    private static Area AreaOf(Dictionary<(int X, int Z), (float, float)>.KeyCollection samples)
    {
        var area = new Area(int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
        foreach (var (x, z) in samples) area = Include(area, x, z);
        return area;
    }

    private static Area Include(in Area area, int x, int z) =>
        new(Math.Min(area.MinX, x), Math.Min(area.MinZ, z), Math.Max(area.MaxX, x), Math.Max(area.MaxZ, z));
}
