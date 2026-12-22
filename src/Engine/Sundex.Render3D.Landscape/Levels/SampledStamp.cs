using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     The stamp of a spline as levels used to keep it: every sample it graded or painted, before and after, and the
///     vegetation exclusions along it. Their chunks held the ground with the splines in it. <see cref="Upgrade" /> gives
///     such a level the ground under its splines back.
/// </summary>
internal sealed record SampledStamp(SampledStamp.Sample[] Samples, VegetationExclusion[] Exclusions, int Order)
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Sample(int X, int Z, float HeightBefore, float HeightAfter, uint SurfaceBefore, uint SurfaceAfter);

    private const int Version = -2;
    private const int HeaderBytes = 16;

    // The first format started with its sample count, which is never negative, and kept only the height a stamp added.
    private const int FirstHeaderBytes = 12;
    private const int FirstSampleBytes = 20;
    private const int FirstFormatOrder = -1;

    /// <summary>
    ///     Reads a stamp from its base64 string, and the channel depth that the first format kept there. Throws
    ///     <see cref="InvalidDataException" /> on anything else.
    /// </summary>
    internal static SampledStamp Decode(string text, out float? channelDepth)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(text);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("A spline's stamp isn't valid base64.", ex);
        }

        channelDepth = null;
        if (bytes.Length < FirstHeaderBytes) throw new InvalidDataException("A spline's stamp is truncated.");
        var first = BitConverter.ToInt32(bytes, 0) >= 0;
        if (!first && (BitConverter.ToInt32(bytes, 0) != Version || bytes.Length < HeaderBytes))
            throw new InvalidDataException("A spline's stamp has an unknown version.");
        var header = first ? FirstHeaderBytes : HeaderBytes;
        var sampleSize = first ? FirstSampleBytes : Unsafe.SizeOf<Sample>();
        var exclusionSize = Unsafe.SizeOf<VegetationExclusion>();
        var sampleCount = BitConverter.ToInt32(bytes, first ? 0 : 4);
        var exclusionCount = BitConverter.ToInt32(bytes, first ? 4 : 8);
        if (sampleCount < 0 || exclusionCount < 0 ||
            bytes.Length != header + (long)sampleCount * sampleSize + (long)exclusionCount * exclusionSize)
            throw new InvalidDataException("A spline's stamp has the wrong length.");

        Sample[] samples;
        if (first)
        {
            var depth = BitConverter.ToSingle(bytes, 8);
            channelDepth = float.IsFinite(depth) && depth > 0f ? depth : null;
            samples = new Sample[sampleCount];
            for (var i = 0; i < sampleCount; i++)
            {
                var at = header + i * sampleSize;
                samples[i] = new Sample(BitConverter.ToInt32(bytes, at), BitConverter.ToInt32(bytes, at + 4),
                    0f, BitConverter.ToSingle(bytes, at + 8),
                    BitConverter.ToUInt32(bytes, at + 12), BitConverter.ToUInt32(bytes, at + 16));
            }
        }
        else
        {
            samples = MemoryMarshal.Cast<byte, Sample>(bytes.AsSpan(header, sampleCount * sampleSize)).ToArray();
        }
        foreach (var sample in samples)
            if (!float.IsFinite(sample.HeightBefore) || !float.IsFinite(sample.HeightAfter))
                throw new InvalidDataException("A spline's stamp has a non-finite height.");
        var exclusions = MemoryMarshal.Cast<byte, VegetationExclusion>(
            bytes.AsSpan(header + sampleCount * sampleSize, exclusionCount * exclusionSize)).ToArray();
        return new SampledStamp(samples, exclusions, first ? FirstFormatOrder : BitConverter.ToInt32(bytes, 12));
    }

    /// <summary>
    ///     Takes the splines out of the chunks of a level that was saved with them in it. What was edited on top of them
    ///     stays there.
    /// </summary>
    /// <param name="stamps">The stamps that the level's splines had, by spline.</param>
    public static void Upgrade(Level level, Dictionary<Guid, SampledStamp> stamps)
    {
        level.VegetationExclusions.RemoveAll(box => stamps.Values.Any(stamp => Array.Exists(stamp.Exclusions, e => IsSame(e, box))));
        level.NotifyExclusionsChanged();
        var layers = CompleteFirstFormat(level, stamps);

        var chunks = level.Chunks.ToDictionary(c => c.Coord, c => c.CloneBuffers());
        var saved = level.Chunks.ToDictionary(c => c.Coord);
        // From the top down: what differs from the top one's result was edited on it, and the ground is what the lowest found.
        var onTop = new Dictionary<Vector2i, (float[] Heights, uint[] Surfaces)>();
        var covered = new Dictionary<(int X, int Z), (float Height, uint Surface)>();
        var editedBetween = new HashSet<(int X, int Z)>();
        foreach (var layer in layers)
        foreach (var sample in layer.Samples)
        {
            var coord = new Vector2i(LevelChunk.FloorDiv32(sample.X), LevelChunk.FloorDiv32(sample.Z));
            var i = (LevelChunk.Mod32(sample.Z) << 5) | LevelChunk.Mod32(sample.X);
            ref var ground = ref CollectionsMarshal.GetValueRefOrAddDefault(chunks, coord, out var known);
            if (!known) ground = LevelChunk.CreateEmptyBuffers();
            if (covered.TryGetValue((sample.X, sample.Z), out var above))
            {
                if (IsEdited(above.Height, above.Surface, sample)) editedBetween.Add((sample.X, sample.Z));
            }
            else if (IsEdited(ground.HeightDelta[i], ground.Surface[i], sample))
            {
                ref var edits = ref CollectionsMarshal.GetValueRefOrAddDefault(onTop, coord, out var any);
                if (!any) edits = LevelChunk.CreateEmptyBuffers();
                edits.Heights[i] = ground.HeightDelta[i] - sample.HeightAfter;
                if (ground.Surface[i] != sample.SurfaceAfter) edits.Surfaces[i] = ground.Surface[i] == 0u ? LevelChunk.NoPaint : ground.Surface[i];
            }
            covered[(sample.X, sample.Z)] = (sample.HeightBefore, sample.SurfaceBefore);
            (ground.HeightDelta[i], ground.Surface[i]) = (sample.HeightBefore, sample.SurfaceBefore);
        }

        level.LoadChunks(chunks.Select(c => new LevelChunk(c.Key, c.Value.HeightDelta, c.Value.Surface, 0)),
            onTop.Select(c => new LevelChunk(c.Key, c.Value.Heights, c.Value.Surfaces, 0)));
        level.SyncSplines();
        if (editedBetween.Count == 0) return;

        // There's no place between two splines any more, so an edit there goes on top of both, as far as it shows.
        foreach (var places in editedBetween.GroupBy(p => new Vector2i(LevelChunk.FloorDiv32(p.X), LevelChunk.FloorDiv32(p.Z))))
        {
            if (level.TryGetChunk(places.Key) is not { } chunk) continue;
            var was = saved.GetValueOrDefault(places.Key);
            var (heights, surfaces) = chunk.CloneBuffers();
            foreach (var (x, z) in places)
            {
                var i = (LevelChunk.Mod32(z) << 5) | LevelChunk.Mod32(x);
                (heights[i], surfaces[i]) = was is null ? (0f, 0u) : (was.HeightDelta[i], was.Surface[i]);
            }
            level.TrySetChunk(places.Key, new LevelChunk(places.Key, heights, surfaces, 0));
        }

        static bool IsEdited(float height, uint surface, in Sample sample) =>
            MathF.Abs(height - sample.HeightAfter) > 2e-4f || surface != sample.SurfaceAfter;
    }

    // Reads the heights under stamps in the first format off the terrain, and puts all in order from the top down. Sculpting
    // already done on top of one in the first format counts as ground.
    private static List<SampledStamp> CompleteFirstFormat(Level level, Dictionary<Guid, SampledStamp> stamps)
    {
        var layers = new List<SampledStamp>();
        var addedAbove = new Dictionary<(int X, int Z), float>();
        for (var i = level.Splines.Count - 1; i >= 0; i--)
        {
            if (!stamps.TryGetValue(level.Splines[i].Id, out var stamp)) continue;
            if (stamp.Order == FirstFormatOrder)
            {
                var samples = new Sample[stamp.Samples.Length];
                for (var n = 0; n < samples.Length; n++)
                {
                    var sample = stamp.Samples[n];
                    addedAbove.TryGetValue((sample.X, sample.Z), out var above);
                    var after = level.SampleHeightDeltaGrid(sample.X, sample.Z) - above;
                    addedAbove[(sample.X, sample.Z)] = above + sample.HeightAfter;
                    samples[n] = sample with { HeightBefore = after - sample.HeightAfter, HeightAfter = after };
                }
                stamp = stamp with { Samples = samples, Order = i };
            }
            layers.Add(stamp);
            level.Splines[i] = level.Splines[i] with { Stamp = SplineGround.OrderFor(level.Splines[i], stamp.Order) };
        }
        layers.Sort((a, b) => b.Order.CompareTo(a.Order));
        return layers;
    }

    private static bool IsSame(in VegetationExclusion a, in VegetationExclusion b) =>
        MathF.Abs(a.CenterX - b.CenterX) < 1e-2f && MathF.Abs(a.CenterZ - b.CenterZ) < 1e-2f &&
        MathF.Abs(a.HalfExtentX - b.HalfExtentX) < 1e-2f && MathF.Abs(a.HalfExtentZ - b.HalfExtentZ) < 1e-2f &&
        MathF.Abs(a.CosYaw - b.CosYaw) < 1e-3f && MathF.Abs(a.SinYaw - b.SinYaw) < 1e-3f;
}
