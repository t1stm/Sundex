using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Render3D.Landscape.Levels;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Water;

/// <summary>The triangles of one piece of a lake or river.</summary>
/// <param name="IsFar">It lies on ground that isn't cut for the river, or is coarser than what's around it.</param>
internal sealed record WaterMesh(WaterVertex[] Vertices, uint[] Indices, Vector3 Center, Vector3 Extent, bool IsFar);

/// <summary>
///     The lakes and rivers around the camera as meshes that get coarser with distance. Pieces are built on other threads, and
///     what was there stays until all that replaces it is done.
/// </summary>
internal sealed class WaterStream(World world) : IDisposable
{
    // Big lakes are split into quarters down to this size, each with this many cells along a side.
    private const float SmallestTile = 128f;
    private const int TileCells = 32;
    private const float SmallLake = 384f;
    private const float LakeDetailRange = 600f;

    // Rivers are split into stretches of this many rows, and far away into eight times that.
    private const int StretchRows = 64;
    private const int LongRows = StretchRows * 8;
    private const float RiverDetailRange = 300f;

    // Within what Level.ComposeAround cuts.
    private const float RiverCutRange = 1100f;

    // New water this close is waited for.
    private const float FirstRange = 500f;
    private const int UploadsPerFrame = 16;

    private readonly record struct Key(int Level, int X, int Z);

    private sealed class Piece : IDisposable
    {
        public required Task<WaterMesh> Building;
        public readonly GpuBuffer<WaterVertex> Vertices = new(BufferUsage.Vertex) { Placement = MemoryPlacement.DeviceMapped };
        public readonly GpuBuffer<uint> Indices = new(BufferUsage.Index) { Placement = MemoryPlacement.DeviceMapped };
        public bool IsUploaded;

        public WaterMesh Mesh => Building.GetAwaiter().GetResult();

        public void Upload()
        {
            if (Mesh.Indices.Length > 0)
            {
                Vertices.SetData(Mesh.Vertices);
                Indices.SetData(Mesh.Indices);
            }
            IsUploaded = true;
        }

        public void Dispose()
        {
            Vertices.Dispose();
            Indices.Dispose();
        }
    }

    // The rows of points a river is made of, and what each stretch of it covers.
    private sealed class RiverRows
    {
        public readonly List<SplineSample> Samples;
        public readonly float Spacing;
        public readonly (Vector2 Min, Vector2 Max)[] Bounds;

        public RiverRows(LevelSpline spline)
        {
            Spacing = WaterMeshBuilder.RiverSpacing(spline);
            Samples = LevelSplineMath.SampleBySpacing(spline, Spacing);
            Bounds = new (Vector2 Min, Vector2 Max)[(Math.Max(0, Samples.Count - 1) + StretchRows - 1) / StretchRows];
            for (var i = 0; i < Bounds.Length; i++)
            {
                var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
                for (var row = i * StretchRows; row <= Math.Min(Samples.Count - 1, (i + 1) * StretchRows); row++)
                {
                    min = Vector2.ComponentMin(min, Samples[row].Position.Xz);
                    max = Vector2.ComponentMax(max, Samples[row].Position.Xz);
                }
                Bounds[i] = (min - new Vector2(spline.Width * 0.5f), max + new Vector2(spline.Width * 0.5f));
            }
        }
    }

    private sealed class Item(object shape, Vector2 min, Vector2 max, float range)
    {
        public readonly object Shape = shape;
        public readonly Vector2 Min = min;
        public readonly Vector2 Max = max;
        public readonly float Range = range;
        public int Body;
        public bool IsNear;
        public Task<RiverRows>? Rows;
        public readonly Dictionary<Key, Piece> Pieces = [];
        public List<Key> Shown = [];
        public List<Key> Wanted = [];

        public void Release()
        {
            foreach (var piece in Pieces.Values) piece.Dispose();
            Pieces.Clear();
            Shown.Clear();
            Wanted.Clear();
            Rows = null;
            IsNear = false;
        }
    }

    private WaterSpatialIndex? _index;
    private readonly List<Item> _items = [];
    private Vector2 _selectedAt = new(float.NaN);
    private bool _isCutEverywhere;
    private bool _isWaiting;

    /// <summary>What to draw, with the number of the body it belongs to.</summary>
    public readonly List<(int Body, WaterMesh Mesh, GpuBuffer<WaterVertex> Vertices, GpuBuffer<uint> Indices)> Drawn = [];

    public void Update(Level level, WaterSpatialIndex index, Vector2 camera)
    {
        var changed = !ReferenceEquals(index, _index) || level.IsCutEverywhere != _isCutEverywhere;
        if (changed) TakeUp(index, level.IsCutEverywhere);
        if (!changed && !_isWaiting && (camera - _selectedAt).LengthSquared <= 16f * 16f) return;

        _isWaiting = false;
        _selectedAt = camera;
        var uploads = 0;
        var shownChanged = changed;
        foreach (var item in _items)
        {
            var distance = Distance(camera, item.Min, item.Max);
            if (distance > item.Range * (item.IsNear ? 1.1f : 1f))
            {
                shownChanged |= item.Shown.Count > 0;
                if (item.IsNear) item.Release();
                continue;
            }
            var wait = !item.IsNear && distance < FirstRange;
            item.IsNear = true;
            if (!Select(item, camera, wait))
            {
                _isWaiting = true;
                continue;
            }
            if (CollectionsMarshal.AsSpan(item.Wanted).SequenceEqual(CollectionsMarshal.AsSpan(item.Shown))) continue;

            var ready = true;
            foreach (var key in item.Wanted)
            {
                if (!item.Pieces.TryGetValue(key, out var piece)) item.Pieces[key] = piece = Start(item, index, key);
                if (piece.IsUploaded) continue;
                if (!wait && (!piece.Building.IsCompleted || uploads >= UploadsPerFrame))
                {
                    ready = false;
                    continue;
                }
                piece.Upload();
                uploads++;
            }
            if (!ready)
            {
                _isWaiting = true;
                continue;
            }
            foreach (var key in item.Shown.Union(item.Pieces.Keys).Except(item.Wanted).ToArray())
                if (item.Pieces.Remove(key, out var gone)) gone.Dispose();
            (item.Shown, item.Wanted) = (item.Wanted, item.Shown);
            shownChanged = true;
        }
        if (!shownChanged) return;

        Drawn.Clear();
        foreach (var item in _items)
        foreach (var key in item.Shown)
            if (item.Pieces[key] is { Mesh.Indices.Length: > 0 } piece)
                Drawn.Add((item.Body, piece.Mesh, piece.Vertices, piece.Indices));
    }

    // Apart from Update, which would otherwise allocate the closure for each item.
    private Piece Start(Item item, WaterSpatialIndex index, Key key) => new() { Building = Streaming.Run(() => Build(item, index, key)) };

    private void TakeUp(WaterSpatialIndex index, bool isCutEverywhere)
    {
        var had = new Dictionary<object, Item>(ReferenceEqualityComparer.Instance);
        foreach (var item in _items)
            if (isCutEverywhere != _isCutEverywhere && item.Shape is WaterSpatialIndex.River) item.Release();
            else had[item.Shape] = item;
        (_index, _isCutEverywhere) = (index, isCutEverywhere);
        _items.Clear();
        for (var i = 0; i < index.Shapes.Length; i++)
        {
            if (index.Shapes[i] is not { } shape) continue;
            // A river fades out over the lakes it runs into, which may have changed too.
            if (!had.Remove(shape, out var item) || shape is WaterSpatialIndex.River && had.Count > 0 && Meets(item, had.Values))
            {
                item?.Release();
                item = shape switch
                {
                    WaterSpatialIndex.Lake lake => new Item(lake, lake.MinXZ, lake.MaxXZ, SeenFrom((lake.MaxXZ - lake.MinXZ).Length)),
                    WaterSpatialIndex.River river => new Item(river, river.MinXZ, river.MaxXZ, SeenFrom(river.HalfWidth * 2f)),
                    _ => throw new InvalidOperationException($"Water can't be drawn as {shape}.")
                };
            }
            item.Body = i;
            _items.Add(item);
        }
        foreach (var gone in had.Values) gone.Release();

        static bool Meets(Item river, IEnumerable<Item> lakes)
        {
            foreach (var lake in lakes)
                if (lake.Shape is WaterSpatialIndex.Lake && lake.Min.X <= river.Max.X && lake.Min.Y <= river.Max.Y && lake.Max.X >= river.Min.X &&
                    lake.Max.Y >= river.Min.Y) return true;
            return false;
        }

        // About as far as it's a pixel wide, but not past the end of the terrain.
        static float SeenFrom(float size) => Math.Clamp(size * 1000f, 1200f, 14_000f);
    }

    // Finds the pieces that suit the camera. False while the shape of a river is still being worked out.
    private bool Select(Item item, Vector2 camera, bool wait)
    {
        item.Wanted.Clear();
        if (item.Shape is WaterSpatialIndex.Lake)
        {
            var size = MathF.Max(item.Max.X - item.Min.X, item.Max.Y - item.Min.Y);
            if (size <= SmallLake)
            {
                item.Wanted.Add(new Key(Distance(camera, item.Min, item.Max) < LakeDetailRange ? 0 : 1, 0, 0));
                return true;
            }
            var root = 2;
            while (TileSize(root) < size) root++;
            SelectTiles(new Key(root, 0, 0));
            return true;
        }

        var spline = ((WaterSpatialIndex.River)item.Shape).Spline;
        item.Rows ??= Streaming.Run(() => new RiverRows(spline));
        if (!wait && !item.Rows.IsCompleted) return false;
        var bounds = item.Rows.GetAwaiter().GetResult().Bounds;
        for (var from = 0; from < bounds.Length; from += LongRows / StretchRows)
        {
            var to = Math.Min(bounds.Length, from + LongRows / StretchRows);
            var nearest = float.MaxValue;
            for (var i = from; i < to; i++) nearest = MathF.Min(nearest, Distance(camera, bounds[i].Min, bounds[i].Max));
            if (nearest > item.Range) continue;
            if (nearest > RiverCutRange) item.Wanted.Add(new Key(3, from, 0));
            else
                for (var i = from; i < to; i++)
                {
                    var distance = Distance(camera, bounds[i].Min, bounds[i].Max);
                    item.Wanted.Add(new Key(distance < RiverDetailRange ? 0 : distance < RiverCutRange ? 1 : 2, i, 0));
                }
        }
        return true;

        void SelectTiles(Key tile)
        {
            var size = TileSize(tile.Level);
            var min = item.Min + new Vector2(tile.X, tile.Z) * size;
            if (min.X >= item.Max.X || min.Y >= item.Max.Y) return;
            if (tile.Level == 2 || Distance(camera, min, min + new Vector2(size)) >= size * 2f)
            {
                item.Wanted.Add(tile);
                return;
            }
            for (var i = 0; i < 4; i++) SelectTiles(new Key(tile.Level - 1, tile.X * 2 + (i & 1), tile.Z * 2 + (i >> 1)));
        }
    }

    private static float TileSize(int level) => SmallestTile * (1 << (level - 2));

    private WaterMesh Build(Item item, WaterSpatialIndex index, Key key)
    {
        List<WaterVertex> vertices = [];
        List<uint> indices = [];
        LevelWaterBody body;
        var isFar = key.Level > 0;
        if (item.Shape is WaterSpatialIndex.Lake lake)
        {
            body = lake.Body;
            if (key.Level == 0) WaterMeshBuilder.AppendLakeMesh(body, vertices, indices);
            else
            {
                var size = key.Level == 1 ? MathF.Max(item.Max.X - item.Min.X, item.Max.Y - item.Min.Y) : TileSize(key.Level);
                WaterMeshBuilder.AppendLakeTile(lake, item.Min + new Vector2(key.X, key.Z) * size, size, key.Level == 1 ? 16 : TileCells,
                    vertices, indices);
                isFar = size > SmallestTile * 2f;
            }
        }
        else
        {
            var river = (WaterSpatialIndex.River)item.Shape;
            body = river.Body;
            var rows = item.Rows!.GetAwaiter().GetResult();
            var step = key.Level switch { 0 => 1, 1 => 8, _ => 32 };
            var first = key.X * StretchRows;
            var last = Math.Min(rows.Samples.Count - 1, first + (key.Level == 3 ? LongRows : StretchRows));
            var ground = key.Level >= 2 && !_isCutEverywhere ? world : null;
            isFar = key.Level >= 2;
            WaterMeshBuilder.AppendRiverRows(body, river.Spline, rows.Samples, rows.Spacing, first, last, step, index, ground, vertices, indices);
        }
        var (center, extent) = GpuWater.WaveBounds(CollectionsMarshal.AsSpan(vertices), body.WaveScale);
        return new WaterMesh([.. vertices], [.. indices], center, extent, isFar);
    }

    private static float Distance(Vector2 at, Vector2 min, Vector2 max) => (Vector2.Clamp(at, min, max) - at).Length;

    public void Clear()
    {
        foreach (var item in _items) item.Release();
        _items.Clear();
        Drawn.Clear();
        _index = null;
        _selectedAt = new Vector2(float.NaN);
    }

    public void Dispose() => Clear();
}
