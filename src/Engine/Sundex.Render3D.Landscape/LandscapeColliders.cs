using System.Collections.Concurrent;
using OpenTK.Mathematics;
using Sundex.Physics;

namespace Sundex.Render3D.Landscape;

/// <summary>What a shape a <see cref="LandscapeColliders" /> or <see cref="Levels.LevelPhysics" /> made stands for.</summary>
public enum ColliderKind : byte
{
    None,
    Terrain,
    Tree,
    LevelObject,
    LevelVolume,
    Water
}

/// <summary>
///     Streams a <see cref="World" />'s ground and tree trunks into a <see cref="PhysicsWorld" /> around the points
///     <see cref="Update" /> is given: one static body per 32 m chunk with a height field matching
///     <see cref="World.HeightAt" /> and a capsule per trunk. A chunk is rebuilt when a level edit changes it and dropped
///     once no point is near it. Call it from the thread that steps the physics world.
/// </summary>
public sealed class LandscapeColliders(PhysicsWorld physics, World world) : IDisposable
{
    private const int Points = (int)World.ChunkSize + 1;

    // Heights are stored in 16 bits. Every chunk uses the same step and starts at a multiple of it, so neighbours
    // round the heights they share the same way.
    private const float HeightStep = 1f / 128f;
    private const float HeightSpan = 65535f * HeightStep;

    private readonly Dictionary<Vector2i, Patch> _patches = [];
    private readonly ConcurrentDictionary<(Vector2i Coord, long Revision), float[]> _prefetchedHeights = new();
    private readonly ConcurrentDictionary<(Vector2i Coord, long Revision), byte> _prefetchInFlight = new();
    private readonly List<Vector2i> _stale = [];
    private readonly List<TreeTrunkInfo> _trunks = [];
    private readonly float[] _heights = new float[Points * Points];
    private int _stamp;

    public PhysicsWorld Physics { get; } = physics;
    public World World { get; } = world;

    /// <summary>How far around each point, in metres, the ground and trees are kept.</summary>
    public float Margin { get; set; } = 12f;

    /// <summary>Whether tree trunks collide.</summary>
    public bool Trees { get; set; } = true;

    /// <summary>Chunks with colliders now.</summary>
    public int ChunkCount => _patches.Count;

    /// <summary>Makes sure the ground and trees near each of <paramref name="points" /> collide, and drops the rest.</summary>
    public void Update(ReadOnlySpan<Vector3> points)
    {
        _stamp++;
        var builtAny = false;
        foreach (var point in points)
        {
            var min = ChunkOf(point.X - Margin, point.Z - Margin);
            var max = ChunkOf(point.X + Margin, point.Z + Margin);
            for (var z = min.Y; z <= max.Y; z++)
            for (var x = min.X; x <= max.X; x++)
                if (Require(new Vector2i(x, z)))
                    builtAny = true;

            // Only schedule background halo prefetches when active chunks actually changed,
            // keeping steady-state frames strictly zero-allocation.
            if (builtAny)
            {
                for (var z = min.Y - 1; z <= max.Y + 1; z++)
                for (var x = min.X - 1; x <= max.X + 1; x++)
                {
                    if (x >= min.X && x <= max.X && z >= min.Y && z <= max.Y) continue;
                    PrefetchAsync(new Vector2i(x, z));
                }
            }
        }

        foreach (var (coord, patch) in _patches)
            if (patch.Stamp != _stamp)
                _stale.Add(coord);
        foreach (var coord in _stale)
        {
            _patches.Remove(coord, out var patch);
            patch!.Dispose(Physics);
        }
        _stale.Clear();
    }

    /// <summary>Drops every chunk, as after the world switches level.</summary>
    public void Clear()
    {
        foreach (var patch in _patches.Values) patch.Dispose(Physics);
        _patches.Clear();
        _prefetchedHeights.Clear();
        _prefetchInFlight.Clear();
    }

    public void Dispose() => Clear();

    /// <summary>The shape user data that marks <paramref name="kind" />.</summary>
    public static ulong UserData(ColliderKind kind) => (ulong)kind << 56;

    public static ColliderKind KindOf(ulong userData) => (ColliderKind)(userData >> 56);

    private static Vector2i ChunkOf(float x, float z) =>
        new((int)MathF.Floor(x / World.ChunkSize), (int)MathF.Floor(z / World.ChunkSize));

    private bool Require(Vector2i coord)
    {
        var revision = Revision(coord);
        if (_patches.TryGetValue(coord, out var patch))
        {
            patch.Stamp = _stamp;
            if (patch.Revision == revision) return false;
            patch.Dispose(Physics);
        }

        patch = Build(coord, revision);
        patch.Stamp = _stamp;
        _patches[coord] = patch;
        return true;
    }

    private static (float Min, float Max) HeightBounds(ReadOnlySpan<float> heights)
    {
        float min = float.MaxValue, max = float.MinValue;
        foreach (var height in heights)
        {
            min = MathF.Min(min, height);
            max = MathF.Max(max, height);
        }
        min = MathF.Floor(min) - 1f;
        // ponytail: a chunk with a drop over 511 m gets coarser steps than its neighbours.
        return (min, MathF.Max(min + HeightSpan, max + 1f));
    }

    // Changes when an edit touches the chunk or a neighbour, the world switches level, or tree placement changes.
    private long Revision(Vector2i coord) => HashCode.Combine(World.GetNeighborhoodRevision(coord),
        World.LevelGeneration, World.ActivePlacement.Features, Trees);

    private void PrefetchAsync(Vector2i coord)
    {
        if (_patches.ContainsKey(coord) || World.IsChunkOutsideVoid(coord)) return;
        var revision = Revision(coord);
        var key = (coord, revision);
        if (_prefetchedHeights.ContainsKey(key) || !_prefetchInFlight.TryAdd(key, 0)) return;
        if (_prefetchedHeights.Count > 64) _prefetchedHeights.Clear();
        var world = World;
        _ = Streaming.Run(() =>
        {
            try
            {
                var buf = new float[Points * Points];
                var ox = coord.X * (int)World.ChunkSize;
                var oz = coord.Y * (int)World.ChunkSize;
                for (var z = 0; z < Points; z++)
                for (var x = 0; x < Points; x++)
                    buf[z * Points + x] = world.EvalHeight(ox + x, oz + z);
                _prefetchedHeights[key] = buf;
            }
            catch
            {
                // Best-effort prefetch; Build will evaluate synchronously if needed.
            }
            finally
            {
                _prefetchInFlight.TryRemove(key, out _);
            }
        });
    }

    private Patch Build(Vector2i coord, long revision)
    {
        var patch = new Patch { Revision = revision };
        if (World.IsChunkOutsideVoid(coord)) return patch;

        var ox = coord.X * (int)World.ChunkSize;
        var oz = coord.Y * (int)World.ChunkSize;
        float[] heights;
        if (_prefetchedHeights.TryRemove((coord, revision), out var cached))
        {
            heights = cached;
        }
        else
        {
            for (var z = 0; z < Points; z++)
            for (var x = 0; x < Points; x++)
                _heights[z * Points + x] = World.EvalHeight(ox + x, oz + z);
            heights = _heights;
        }

        var (minHeight, maxHeight) = HeightBounds(heights);
        // Raised half a storage step, since Box3D rounds heights down.
        var halfStep = (maxHeight - minHeight) / 65535f * 0.5f;
        var origin = new Vector3(ox, halfStep, oz);
        patch.Body = Physics.CreateBody(BodyType.Static, (Vector3d)origin, UserData(ColliderKind.Terrain));
        patch.Field = PhysicsHeightField.Create(heights, Points, Points, Vector3.One, minHeight, maxHeight);
        Physics.AddHeightField(patch.Body, patch.Field, new ShapeOptions
        {
            Category = CollisionLayers.Terrain,
            UserData = UserData(ColliderKind.Terrain)
        });

        if (!Trees) return patch;
        _trunks.Clear();
        World.QueryTreeTrunks(new Vector2(ox, oz), new Vector2(ox + World.ChunkSize, oz + World.ChunkSize), _trunks);
        var options = new ShapeOptions { Category = CollisionLayers.Trees, UserData = UserData(ColliderKind.Tree) };
        foreach (var trunk in _trunks)
        {
            // From where the trunk meets the ground to its top; branches and crowns don't collide.
            var radius = MathF.Max(trunk.Radius, 0.05f);
            var foot = trunk.Position - origin;
            var top = MathF.Max(trunk.Height - radius, radius);
            Physics.AddCapsule(patch.Body, foot + new Vector3(0f, radius, 0f), foot + new Vector3(0f, top, 0f), radius,
                options);
        }
        return patch;
    }

    private sealed class Patch
    {
        public BodyId Body;
        public PhysicsHeightField? Field;
        public long Revision;
        public int Stamp;

        public void Dispose(PhysicsWorld physics)
        {
            if (!Body.IsNull) physics.DestroyBody(Body);
            Field?.Dispose();
            Body = default;
            Field = null;
        }
    }
}
