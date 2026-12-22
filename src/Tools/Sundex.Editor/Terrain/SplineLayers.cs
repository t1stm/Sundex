using System.Runtime.InteropServices;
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
///     Keeps the terrain in step with the splines stamped into it. Every stamp is a layer over the ground, paved roads over
///     all others. To change one, the layers come off the ground that changes, from the top down, and go back on in order,
///     so splines that cross stay right. What was sculpted or painted on top of a layer is set aside when it comes off and
///     put back when it's on again.
///     <para>
///         Where splines meet, one takes the other's height: a painted one the paved road's, else the later one the earlier
///         one's. Rivers keep their own.
///     </para>
/// </summary>
public static class SplineLayers
{
    private readonly record struct Edit(int X, int Z, float Height, uint? Surface);

    // The ground that changes, as cells of 8 m.
    private sealed class Region
    {
        private const int Shift = 3;

        private readonly HashSet<(int X, int Z)> _cells = [];
        private int _minX = int.MaxValue, _minZ = int.MaxValue, _maxX = int.MinValue, _maxZ = int.MinValue;
        private bool[]? _grid;

        public bool IsEmpty => _cells.Count == 0;
        public (int X, int Z) Min => (_minX << Shift, _minZ << Shift);
        public (int X, int Z) Max => ((_maxX + 1 << Shift) - 1, (_maxZ + 1 << Shift) - 1);

        public void Add(Vector2 min, Vector2 max)
        {
            var (x0, z0, x1, z1) = ((int)MathF.Floor(min.X) >> Shift, (int)MathF.Floor(min.Y) >> Shift,
                (int)MathF.Ceiling(max.X) >> Shift, (int)MathF.Ceiling(max.Y) >> Shift);
            for (var z = z0; z <= z1; z++)
            for (var x = x0; x <= x1; x++)
                _cells.Add((x, z));
            (_minX, _minZ, _maxX, _maxZ) = (Math.Min(_minX, x0), Math.Min(_minZ, z0), Math.Max(_maxX, x1), Math.Max(_maxZ, z1));
            _grid = null;
        }

        public bool Contains(int x, int z)
        {
            (x, z) = (x >> Shift, z >> Shift);
            if (x < _minX || x > _maxX || z < _minZ || z > _maxZ) return false;
            var width = _maxX - _minX + 1;
            if (_grid is null)
            {
                _grid = new bool[width * (_maxZ - _minZ + 1)];
                foreach (var cell in _cells) _grid[(cell.Z - _minZ) * width + cell.X - _minX] = true;
            }
            return _grid[(z - _minZ) * width + x - _minX];
        }
    }

    // A stamped spline while its layer is off the ground that changes: which of its samples lie there, and what was edited on
    // top of them.
    private sealed class Layer(LevelSpline? before, LevelSpline after)
    {
        public LevelSpline? Before { get; } = before;
        public LevelSpline After { get; set; } = after;
        public bool Stays { get; init; } = true;
        public bool EditsGoUnder { get; init; }
        public List<int> Inside { get; } = [];
        public List<Edit> OnTop { get; } = [];
        public int OldOrder => Before?.Stamp?.Order ?? -1;
        public int NewOrder => After.Stamp?.Order ?? -1;
    }

    // Added to the order of a paved road, whose ground nothing may dig away.
    private const int Paved = 1 << 20;

    private static int OrderFor(LevelSpline spline, int order) => order % Paved + (spline.Road is null ? 0 : Paved);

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
        var brush = new TerrainBrush();
        brush.BeginStroke($"Stamp spline '{after.Name}'", 0f);
        var cleared = before.Stamp?.Exclusions ?? [];
        var changed = new List<(LevelSpline Before, LevelSpline After)>();
        Change(brush, world, level, [(before, after)], place, changed, touched);
        if (brush.EndStroke(level) is { } chunks) steps.Add(chunks);

        var others = level.Splines.FindAll(s => s.Stamp is not null && s.Id != before.Id);
        IReadOnlyList<VegetationExclusion> clear = place != SplineStampPlace.Remove && after is { Points.Count: >= 2, ClearVegetation: true }
            ? CorridorExclusions(after) : [];
        if (!clear.SequenceEqual(cleared)) ReplaceExclusions(level, after.Name, cleared, clear, others, steps);
        var found = false;
        foreach (var (from, to) in changed)
        {
            found |= from.Id == before.Id;
            Replace(level, from, from.Id == before.Id && to.Stamp is { } stamp ? to with { Stamp = stamp with { Exclusions = clear } } : to, steps);
        }
        if (!found) Replace(level, before, after, steps);
    }

    // Works out what else changes with the edited splines and where, and grades that ground again. Gives the splines that
    // changed, which it leaves to the caller to put in the level.
    private static void Change(TerrainBrush brush, World world, Level level, List<(LevelSpline Before, LevelSpline After)> edits,
        SplineStampPlace place, List<(LevelSpline Before, LevelSpline After)> changed, List<Guid>? touched)
    {
        var top = -1;
        foreach (var spline in level.Splines)
            if (spline.Stamp is { } stamp) top = Math.Max(top, stamp.Order % Paved);

        var layers = new List<Layer>();
        foreach (var spline in level.Splines)
            if (spline.Stamp is { } stamp && !edits.Exists(e => e.Before.Id == spline.Id))
                layers.Add(new Layer(spline, OrderFor(spline, stamp.Order) == stamp.Order ? spline
                    : spline with { Stamp = stamp with { Order = OrderFor(spline, stamp.Order) } }));
        foreach (var (before, after) in edits)
        {
            var stays = place != SplineStampPlace.Remove && after.Points.Count >= 2;
            var order = OrderFor(after, before.Stamp is { } old && place != SplineStampPlace.Top ? old.Order : top + 1);
            layers.Add(new Layer(before, after with { Even = true, Stamp = new SplineStamp([], [], order) })
            {
                Stays = stays, EditsGoUnder = place == SplineStampPlace.Top
            });
        }

        // From the splines that give their height to those that take it.
        layers.Sort((a, b) => (a.NewOrder < Paved, a.NewOrder).CompareTo((b.NewOrder < Paved, b.NewOrder)));
        var region = new Region();
        var sources = layers.FindAll(l => l.OldOrder != l.NewOrder || edits.Exists(e => e.Before.Id == l.After.Id));
        var moved = new List<Layer>();
        var lowest = int.MaxValue;
        for (var i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            var isEdit = edits.Exists(e => e.Before.Id == layer.After.Id);
            if (isEdit || sources.Exists(m => MayMeet(layer.After, m)) || moved.Exists(m => MayMeet(layer.After, m)))
            {
                var joins = layer.Stays ? JoinsOf(layer.After, layers, i) : [];
                if (!joins.AsSpan().SequenceEqual([.. layer.After.Joins])) layer.After = layer.After with { Joins = joins, Even = true };
            }
            if (!isEdit && layer.OldOrder == layer.NewOrder && ReferenceEquals(layer.After.Joins, layer.Before!.Joins)) continue;
            moved.Add(layer);
            lowest = Math.Min(lowest, Math.Min(layer.Before?.Stamp is null ? int.MaxValue : layer.OldOrder, layer.NewOrder));
            AddDifference(region, layer, place == SplineStampPlace.Top && isEdit);
        }
        if (region.IsEmpty)
        {
            foreach (var layer in moved) changed.Add((layer.Before!, layer.After with { Stamp = layer.Before!.Stamp }));
            return;
        }

        // What lies under everything that changed may stay on.
        layers.RemoveAll(layer => !moved.Contains(layer) && layer.OldOrder < lowest && layer.NewOrder < lowest);
        TakeOff(brush, level, layers, region);
        PutOn(brush, world, level, layers, region);
        foreach (var layer in layers)
        {
            var isMoved = moved.Contains(layer);
            if (!isMoved && layer.Inside.Count == 0 && ReferenceEquals(layer.After.Stamp!.Samples, layer.Before!.Stamp!.Samples)) continue;
            if (touched?.Contains(layer.After.Id) == false) touched.Add(layer.After.Id);
            changed.Add((layer.Before!, layer.Stays ? layer.After : layer.After with { Stamp = null, Joins = [] }));
        }
    }

    /// <summary>
    ///     Runs a terrain sculpt action (<paramref name="sculpt" />) over <paramref name="minXZ" />..<paramref name="maxXZ" />
    ///     on the ground under the stamped splines there, which are graded over it again. A painted spline or a river moves up
    ///     and down with its control points; a paved road holds its height.
    /// </summary>
    /// <param name="originals">
    ///     Takes the splines as they were before the stroke. Give each step of a stroke the same one: what's in it already is
    ///     the stroke's own and changes in place.
    /// </param>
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
        var region = new Region();
        region.Add(minXZ - new Vector2(2f), maxXZ + new Vector2(2f));
        var layers = new List<Layer>();
        foreach (var spline in level.Splines)
            if (spline.Stamp is { Samples.Count: > 0 } && spline.Points.Count >= 2)
                layers.Add(new Layer(spline, spline));
        TakeOff(brush, level, layers, region);
        layers.RemoveAll(layer => layer.Inside.Count == 0);

        var points = new List<(LevelSpline Spline, int Point, float Ground)>();
        foreach (var layer in layers)
            for (var p = 0; p < layer.After.Points.Count && layer.After.Road is null; p++)
                if (layer.After.Points[p].Position is var at && at.X >= minXZ.X - 1f && at.X <= maxXZ.X + 1f && at.Z >= minXZ.Y - 1f && at.Z <= maxXZ.Y + 1f)
                    points.Add((layer.After, p, brush.ReadWorldHeight(world, level, at.X, at.Z)));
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

        PutOn(brush, world, level, layers, region, originals);
        var touched = new List<Guid>(layers.Count);
        foreach (var layer in layers)
        {
            touched.Add(layer.After.Id);
            Put(layer.Before!, layer.After);
        }
        if (edits.Count == 0) return touched;

        var changed = new List<(LevelSpline Before, LevelSpline After)>();
        for (var i = 0; i < edits.Count; i++)
        {
            var before = level.FindSpline(edits[i].Before.Id)!;
            edits[i] = (before, before with { Points = edits[i].After.Points });
        }
        Change(brush, world, level, edits, SplineStampPlace.Keep, changed, touched);
        foreach (var (before, after) in changed)
            Put(before, after.Stamp is { } stamp ? after with { Stamp = stamp with { Exclusions = before.Stamp!.Exclusions } } : after);
        return touched;

        void Put(LevelSpline before, LevelSpline after)
        {
            originals?.TryAdd(before.Id, before);
            if (ReferenceEquals(before, after)) return;
            level.Splines[level.Splines.FindIndex(s => s.Id == before.Id)] = after;
        }
    }

    /// <summary>The height of the ground at a place without the splines stamped into it.</summary>
    public static float GroundUnder(World world, Level level, Vector2 at)
    {
        var (x, z) = ((int)MathF.Round(at.X), (int)MathF.Round(at.Y));
        var (height, lowest) = (TerrainBrush.ReadSample(level, x, z).HeightDelta, int.MaxValue);
        foreach (var spline in level.Splines)
        {
            if (spline.Stamp is not { } stamp || stamp.Order >= lowest) continue;
            foreach (ref readonly var sample in Span(stamp.Samples))
                if (sample.X == x && sample.Z == z)
                    (height, lowest) = (sample.HeightBefore, stamp.Order);
        }
        return world.EvalBaseHeight(x, z) + height;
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
                Road = spline.Road?.WithoutMaterial(oldId),
                Stamp = stamp
            };
            if (after != spline) Replace(level, spline, after, steps);
        }
    }

    // Takes the layers off the region, from the top down.
    private static void TakeOff(TerrainBrush brush, Level level, List<Layer> layers, Region region)
    {
        layers.Sort((a, b) => b.OldOrder.CompareTo(a.OldOrder));
        foreach (var layer in layers)
        {
            if (layer.Before?.Stamp is not { } stamp) continue;
            var samples = Span(stamp.Samples);
            for (var i = 0; i < samples.Length; i++)
            {
                ref readonly var sample = ref samples[i];
                if (!region.Contains(sample.X, sample.Z)) continue;
                layer.Inside.Add(i);
                var (height, surface) = brush.Read(level, sample.X, sample.Z);
                uint? painted = surface != sample.SurfaceAfter ? surface : null;
                if (height != sample.HeightAfter || painted is not null)
                    layer.OnTop.Add(new Edit(sample.X, sample.Z, height - sample.HeightAfter, painted));
                brush.SetSample(level, sample.X, sample.Z, sample.HeightBefore, sample.SurfaceBefore);
            }
        }
    }

    // Puts them on it again, from the bottom up, each with what was edited on top of it.
    private static void PutOn(TerrainBrush brush, World world, Level level, List<Layer> layers, Region region,
        Dictionary<Guid, LevelSpline>? own = null)
    {
        foreach (var layer in layers)
            if (layer.EditsGoUnder) PutBack(brush, world, level, layer.OnTop);
        layers.Sort((a, b) => a.NewOrder.CompareTo(b.NewOrder));
        // The paved roads under each other, with those that stayed on.
        var roads = new List<RoadPath>();
        foreach (var spline in level.Splines)
            if (spline is { Road: not null, Stamp: not null } && !layers.Exists(l => l.After.Id == spline.Id) &&
                layers.Exists(l => l.After.Road is not null && MayMeet(spline, l)) && RoadPath.Create(spline) is { } below)
                roads.Add(below);
        foreach (var layer in layers)
        {
            if (layer.Stays)
            {
                var road = RoadPath.Create(layer.After);
                var samples = PutOn(brush, world, level, layer.After, Corridor(layer.After, region), road, roads);
                if (road is not null) roads.Add(road);
                if (samples.Count > 0 || layer.Inside.Count > 0)
                    layer.After = Merge(layer, samples, own?.ContainsKey(layer.After.Id) == true);
                else if (layer.Before?.Stamp is { } stamp)
                    layer.After = layer.After with { Stamp = layer.After.Stamp! with { Samples = stamp.Samples, Exclusions = stamp.Exclusions } };
            }
            if (!layer.EditsGoUnder) PutBack(brush, world, level, layer.OnTop);
        }
    }

    // The layer's spline with the samples in the region replaced.
    private static LevelSpline Merge(Layer layer, List<SplineStampSample> samples, bool inPlace)
    {
        var spline = layer.After;
        var old = layer.Before?.Stamp;
        var kept = (old?.Samples.Count ?? 0) - layer.Inside.Count;
        if (inPlace && samples.Count == layer.Inside.Count && spline.Stamp!.Samples is SplineStampSample[] array)
        {
            for (var i = 0; i < samples.Count; i++) array[layer.Inside[i]] = samples[i];
            return spline;
        }
        var merged = new SplineStampSample[kept + samples.Count];
        if (old is not null)
        {
            var from = Span(old.Samples);
            var (next, to) = (0, 0);
            for (var i = 0; i <= layer.Inside.Count; i++)
            {
                var end = i < layer.Inside.Count ? layer.Inside[i] : from.Length;
                from[next..end].CopyTo(merged.AsSpan(to));
                (to, next) = (to + end - next, end + 1);
            }
        }
        samples.CopyTo(merged, kept);
        return spline with { Stamp = new SplineStamp(merged, old?.Exclusions ?? [], spline.Stamp!.Order) };
    }

    private static ReadOnlySpan<SplineStampSample> Span(IReadOnlyList<SplineStampSample> samples) =>
        samples as SplineStampSample[] ?? [.. samples];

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

    private readonly record struct Grade(float Ground, float Target, float Weight, bool UnderRoad);

    // Grades the corridor to the spline, blending into the ground over its shoulders, and paints it. A river carves
    // its channel below that.
    private static List<SplineStampSample> PutOn(TerrainBrush brush, World world, Level level, LevelSpline spline,
        Dictionary<(int X, int Z), (float Distance, float Height)> corridor, RoadPath? paved, List<RoadPath> under)
    {
        var halfRoad = HalfRoad(spline);
        var shoulder = MathF.Max(OuterRadius(spline) - halfRoad, 1e-4f);
        var range = level.HeightRange;
        var hasRoadMaterial = level.Materials[spline.MaterialId] is { Paintable: true };
        var bankMaterial = spline.BankMaterialId is { } bank && level.Materials[bank] is { Paintable: true } ? bank : (byte?)null;
        var samples = new List<SplineStampSample>(corridor.Count);
        KeyValuePair<(int X, int Z), (float Distance, float Height)>[] places = [.. corridor];
        var grades = new Grade[places.Length];
        Parallel.For(0, places.Length, i => grades[i] = GradeAt(places[i].Key.X, places[i].Key.Z, places[i].Value.Distance, places[i].Value.Height));
        for (var i = 0; i < places.Length; i++)
        {
            var (x, z) = places[i].Key;
            var distance = places[i].Value.Distance;
            var (ground, target, weight, underRoad) = grades[i];
            var (heightBefore, surfaceBefore) = brush.Read(level, x, z);
            // Another paved road keeps its bed, and the ground beside it that slopes up to its edge.
            if (paved is not null)
                foreach (var road in under)
                    if ((road.TryLocate(new Vector2(x, z), out var along, out var side) || side != 0f) &&
                        MathF.Abs(side) < road.CoverAt(side > 0f, along) + 1.5f)
                        target = MathF.Min(target, ground + heightBefore);
            var height = Math.Clamp(float.Lerp(ground + heightBefore, target, weight), range.Min, range.Max);
            if (!brush.SetSample(level, x, z, height - ground, surfaceBefore)) continue;
            if (paved is not null)
            {
                // Grass grows up to the pavement unless its bank has a material.
                if (underRoad && hasRoadMaterial) brush.PaintSample(level, x, z, spline.MaterialId, 1f);
                else if (!underRoad && bankMaterial is { } verge) brush.PaintSample(level, x, z, verge, weight);
            }
            else if (distance <= halfRoad)
            {
                if (hasRoadMaterial) brush.PaintSample(level, x, z, spline.MaterialId, 1f);
            }
            else if (bankMaterial is { } bankId) brush.PaintSample(level, x, z, bankId, weight);
            else if (hasRoadMaterial) brush.PaintSample(level, x, z, spline.MaterialId, weight * 0.85f);

            var (heightAfter, surfaceAfter) = brush.Read(level, x, z);
            samples.Add(new SplineStampSample(x, z, heightBefore, heightAfter, surfaceBefore, surfaceAfter));
        }
        return samples;

        Grade GradeAt(int x, int z, float distance, float target)
        {
            var weight = 1f;
            var underRoad = false;
            if (paved is not null)
            {
                // The ground is dug out under the road and meets the edge of its sidewalk or shoulder.
                var onRoad = paved.TryLocate(new Vector2(x, z), out var along, out var side);
                // Its own height there: the corridor's is off by the bend of its pieces, which shows where the road is steep.
                if (onRoad || side != 0f) target = paved.At(along).Position.Y;
                underRoad = onRoad && MathF.Abs(side) < paved.CoverAt(side > 0f, along) - 1f;
                target += paved.GroundRise(along, side, beyondEnd: !onRoad && MathF.Abs(side) <= paved.CoverAt(side > 0f, along));
            }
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
            return new Grade(world.EvalBaseHeight(x, z), target, weight, underRoad);
        }
    }

    // Every sample of the region the spline's stamp reaches, with its distance from the middle and the road's height there.
    // ponytail: walks a box around each step of the spline, so it slows with the square of the width. A river at the
    // widest settings costs the most; mark the samples per row instead if dragging one lags.
    private static Dictionary<(int X, int Z), (float Distance, float Height)> Corridor(LevelSpline spline, Region region)
    {
        var line = LevelSplineMath.SamplePolyline(spline, StepsPerSegment);
        var outer = OuterRadius(spline);
        var nearest = new Dictionary<(int X, int Z), (float DistanceSquared, int Step, float Alpha)>();
        for (var i = 0; i < line.Count - 1; i++)
        {
            var a = line[i].Position.Xz;
            var along = line[i + 1].Position.Xz - a;
            var lengthSquared = along.LengthSquared;
            var min = Vector2.ComponentMin(a, a + along) - new Vector2(outer);
            var max = Vector2.ComponentMax(a, a + along) + new Vector2(outer);
            var (x0, x1) = (Math.Max((int)MathF.Ceiling(min.X), region.Min.X), Math.Min((int)MathF.Floor(max.X), region.Max.X));
            var (z0, z1) = (Math.Max((int)MathF.Ceiling(min.Y), region.Min.Z), Math.Min((int)MathF.Floor(max.Y), region.Max.Z));
            for (var z = z0; z <= z1; z++)
            for (var x = x0; x <= x1; x++)
            {
                if (!region.Contains(x, z)) continue;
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
        // Grass grows up to the edge of a paved road.
        var halfRoad = HalfRoad(spline) - (spline.Road is null ? 0f : Verge + 0.3f);
        var spacing = MathF.Max(2f, halfRoad * 1.5f);
        var line = LevelSplineMath.SamplePolyline(spline, StepsPerSegment);
        var boxes = new List<VegetationExclusion>(line.Count);
        // Every segment is divided on its own, so that the boxes of the others stay when one is reshaped.
        for (var first = 0; first < line.Count - 1; first += StepsPerSegment)
        for (var (from, step) = (first, first + 1); step <= first + StepsPerSegment; step++)
        {
            if (step < first + StepsPerSegment && line[step].Distance - line[from].Distance < spacing) continue;
            var a = line[from].Position.Xz;
            var b = line[step].Position.Xz;
            from = step;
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

    // Level ground beside a paved road, so that a slope doesn't start under its edge.
    private const float Verge = 1f;

    // Half of what the spline covers. With a sidewalk on one side only, the other side is graded as wide.
    private static float HalfRoad(LevelSpline spline)
    {
        var half = MathF.Max(0.25f, spline.Width * 0.5f);
        if (spline.Road is not { } road) return half;
        var sidewalk = MathF.Max(road.LeftSidewalk, road.RightSidewalk);
        foreach (var stretch in road.Stretches)
            sidewalk = MathF.Max(sidewalk, MathF.Max(stretch.LeftSidewalk ?? 0f, stretch.RightSidewalk ?? 0f));
        return half + Verge + MathF.Max(road.Shoulder, sidewalk > 0f ? sidewalk + RoadProfile.CurbWidth : 0f);
    }

    private static float OuterRadius(LevelSpline spline) => HalfRoad(spline) + MathF.Max(0f, spline.BlendWidth);

    // The spline is compared and graded in this many pieces per segment.
    private const int StepsPerSegment = 28;

    // Adds the ground where the layer's stamp changes: along the part of the spline that isn't as it was.
    private static void AddDifference(Region region, Layer layer, bool everywhere)
    {
        var before = layer.Before is { Stamp: not null, Points.Count: >= 2 } stamped ? stamped : null;
        var after = layer.Stays ? layer.After : null;
        List<SplineSample> from = before is null ? [] : LevelSplineMath.SamplePolyline(before, StepsPerSegment);
        List<SplineSample> to = after is null ? [] : LevelSplineMath.SamplePolyline(after, StepsPerSegment);
        var (start, end) = (0, 0);
        if (!everywhere && before is not null && after is not null && layer.OldOrder == layer.NewOrder && SameSection(before, after))
        {
            while (start < from.Count && start < to.Count && Same(start, start)) start++;
            while (end < Math.Min(from.Count, to.Count) - start && Same(from.Count - 1 - end, to.Count - 1 - end)) end++;
            if (!KeepsPlaces(before.Road, after.Road)) (start, end) = (0, 0);
            else if (start == from.Count && start == to.Count) return;
        }
        if (before is not null) Add(from, OuterRadius(before));
        if (after is not null) Add(to, OuterRadius(after));

        void Add(List<SplineSample> line, float reach)
        {
            for (var i = Math.Max(0, start - 1); i < Math.Min(line.Count - 1, line.Count - end); i++)
            {
                var (a, b) = (line[i].Position.Xz, line[i + 1].Position.Xz);
                region.Add(Vector2.ComponentMin(a, b) - new Vector2(reach), Vector2.ComponentMax(a, b) + new Vector2(reach));
            }
        }

        // Whether the stretches and crosswalks outside the changed part are where they were.
        bool KeepsPlaces(RoadProfile? was, RoadProfile? now)
        {
            if (was is null || now is null || start == from.Count && RoadProfile.ShareGround(was, now)) return true;
            if (was.Stretches.Count + was.Details.Count + now.Stretches.Count + now.Details.Count == 0) return true;
            if (was.Stretches.Count != now.Stretches.Count || RoadPath.Create(before) is not { } old || RoadPath.Create(after) is not { } road) return false;
            var (untouched, rest) = (LengthOf(from, 0, start - 1), LengthOf(from, from.Count - end, from.Count - 1));
            for (var i = 0; i < was.Stretches.Count; i++)
            {
                var (a, b) = (was.Stretches[i], now.Stretches[i]);
                if (a.LeftSidewalk != b.LeftSidewalk || a.RightSidewalk != b.RightSidewalk || !Keeps(a.From, b.From) || !Keeps(a.To, b.To)) return false;
            }
            var (d, e) = (0, 0);
            while (true)
            {
                while (d < was.Details.Count && was.Details[d].Kind != RoadDetailKind.Crosswalk) d++;
                while (e < now.Details.Count && now.Details[e].Kind != RoadDetailKind.Crosswalk) e++;
                if (d == was.Details.Count || e == now.Details.Count) return d == was.Details.Count && e == now.Details.Count;
                if (was.Details[d].Size != now.Details[e].Size || !Keeps(was.Details[d++].Along, now.Details[e++].Along)) return false;
            }

            bool Keeps(float a, float b)
            {
                const float slack = 1f;
                var (left, leftNow) = (old.Length - a, road.Length - b);
                return a <= untouched + slack && MathF.Abs(a - b) < 0.05f || left <= rest + slack && MathF.Abs(left - leftNow) < 0.05f ||
                       a > untouched - slack && b > untouched - slack && left > rest - slack && leftNow > rest - slack;
            }
        }

        static float LengthOf(List<SplineSample> line, int first, int last)
        {
            var length = 0f;
            for (var i = Math.Max(first, 0); i < last; i++) length += (line[i + 1].Position.Xz - line[i].Position.Xz).Length;
            return length;
        }

        bool Same(int i, int j) => (from[i].Position.Xz - to[j].Position.Xz).LengthSquared < 1e-8f &&
            MathF.Abs(LevelSplineMath.EvaluateGradedHeight(before, from[i].SegmentIndex, from[i].SegmentT) -
                      LevelSplineMath.EvaluateGradedHeight(after, to[j].SegmentIndex, to[j].SegmentT)) < 1e-4f;
    }

    private static bool SameSection(LevelSpline a, LevelSpline b) =>
        a.Width == b.Width && a.BlendWidth == b.BlendWidth && a.Kind == b.Kind && a.MaterialId == b.MaterialId &&
        a.BankMaterialId == b.BankMaterialId && a.ChannelDepth == b.ChannelDepth && RoadProfile.ShareGround(WithoutPlaces(a.Road), WithoutPlaces(b.Road));

    private static RoadProfile? WithoutPlaces(RoadProfile? road) => road is null ? null : road with { Stretches = [], Details = [] };

    // Whether a spline could reach the ground of one that changed.
    private static bool MayMeet(LevelSpline spline, Layer changed)
    {
        var (min, max) = BoundsOf(spline);
        return Overlaps(changed.After) || changed.Before is { } before && Overlaps(before);

        bool Overlaps(LevelSpline other)
        {
            var (otherMin, otherMax) = BoundsOf(other);
            return min.X <= otherMax.X && otherMin.X <= max.X && min.Y <= otherMax.Y && otherMin.Y <= max.Y;
        }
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
        var reach = new Vector2(HalfRoad(spline));
        return (min - reach, max + reach);
    }

    // The heights that the layer's spline takes from those before it in the list where it runs over them.
    private static SplineJoin[] JoinsOf(LevelSpline spline, List<Layer> layers, int index)
    {
        if (spline.Kind == SplineKind.River) return [];
        var givers = new List<(LevelSpline Spline, List<SplineSample> Line, float Reach)>();
        var bounds = new Layer(null, spline);
        for (var i = 0; i < index; i++)
        {
            var other = layers[i].After;
            if (!layers[i].Stays || other.Kind == SplineKind.River || !MayMeet(other, bounds)) continue;
            // A paved road runs just under the other's roadway, whose surface is the one to see.
            var reach = spline.Road is not null && other.Road is not null ? other.Width * 0.5f : HalfRoad(other);
            givers.Add((other, LevelSplineMath.SamplePolyline(other, StepsPerSegment), reach));
        }
        if (givers.Count == 0) return [];

        const float spacing = 3f;
        var longest = 0f;
        for (var i = 1; i < spline.Points.Count; i++)
            longest = MathF.Max(longest, (spline.Points[i].Position - spline.Points[i - 1].Position).Xz.Length);
        if (spline.Closed) longest = MathF.Max(longest, (spline.Points[0].Position - spline.Points[^1].Position).Xz.Length);
        var steps = Math.Clamp((int)longest, 8, 512);
        var line = LevelSplineMath.SamplePolyline(spline, steps);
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
                if (!LevelSplineMath.ClosestPointXZ(otherLine, other, line[i].Position.Xz, out var distance, out var height, out _, out _, out _)) continue;
                if (distance > reach)
                {
                    clear[giver] = line[i].Distance + distance - reach;
                    continue;
                }
                if (spline.Road is not null && other.Road is not null) height -= RoadPath.Camber * spline.Width * 0.5f + 0.01f;
                join = new SplineJoin((float)i / steps, height);
                break;
            }
            // The first and last of a run, those at points, and enough in between to follow the other's slope.
            if (join is { } at && (pending is null && last == float.MinValue || i % steps == 0 || line[i].Distance - last >= spacing))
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
    }
}
