using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Render3D;

/// <summary>Per-light shading data uploaded to <see cref="LightTable.ShadeBuffer" />.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct LightShade
{
    /// <summary>Linear RGB color in xyz, intensity in w.</summary>
    public Vector4 ColorIntensity;

    /// <summary>
    ///     Spot cone encoding: xyz = unitDirection * spotScale, w = spotOffset, where
    ///     <c>spot = saturate(dot(-L, xyz) + w)</c>. Point lights store <c>(0, 0, 0, 1)</c>.
    /// </summary>
    public Vector4 SpotDirScale;
}

/// <summary>
///     The sun, the ambient light and the local point/spot lights. Local lights are stored SoA for position and radius,
///     which clustering reads, and AoS for color, intensity and cone attenuation.
/// </summary>
public sealed class LightTable : IDisposable
{
    /// <summary>
    ///     Converts luminous intensity in candela (cd) to linear shader units calibrated to Sundex's sun/moon
    ///     exposure range (140 cd lantern = 14.0 shader units, 1000 cd streetlamp = 100.0).
    /// </summary>
    public const float CandelaToLinear = 0.1f;

    public const int ClusterX = 16;
    public const int ClusterY = 9;
    public const int ClusterZ = 24;
    public const int TileCount = ClusterX * ClusterY;
    public const int TotalClusters = ClusterX * ClusterY * ClusterZ;
    public const int MaxLightsPerCluster = 64;

    // Must match RtLightGrid* in r3d_rt_hit.
    internal const int GridSize = 32;
    internal const float GridCellMeters = 16f;
    internal const int GridHeader = GridSize * GridSize + 1;

    private readonly List<Vector4> _bounds = [];
    private readonly List<LightShade> _shades = [];
    private uint[] _grid = new uint[GridHeader];
    private bool _dirty = true;
    private bool _clusterCountsZeroed;

    /// <summary>The direction sunlight travels.</summary>
    public Vector3 SunDirection { get; set; } = Vector3.Normalize(new Vector3(-0.45f, -0.82f, -0.35f));
    public Vector3 SunColor { get; set; } = new(1.0f, 0.96f, 0.88f);
    public float SunIntensity { get; set; } = 4f;
    public Vector3 AmbientSky { get; set; } = new(0.45f, 0.55f, 0.75f);
    public Vector3 AmbientGround { get; set; } = new(0.3f, 0.27f, 0.24f);
    public float AmbientIntensity { get; set; } = 0.35f;

    /// <summary>The view depth where the cluster grid's last slice starts.</summary>
    public float ClusterFar { get; set; } = 300f;

    public GpuBuffer<Vector4> BoundsBuffer { get; } =
        new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    public GpuBuffer<LightShade> ShadeBuffer { get; } =
        new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };

    /// <summary>
    ///     The lights over each 16 m square of the ground, for ray hits outside the view's clusters. The squares repeat
    ///     every 512 m, so a list can also hold lights that are far away. It starts with where each square's list begins,
    ///     then holds the lists.
    /// </summary>
    public GpuBuffer<uint> GridBuffer { get; } =
        new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    public GpuOnlyBuffer ClusterCountsBuffer { get; } =
        new(BufferUsage.Storage, TotalClusters * sizeof(uint));
    public GpuOnlyBuffer ClusterIndicesBuffer { get; } =
        new(BufferUsage.Storage, TotalClusters * MaxLightsPerCluster * sizeof(uint));
    public GpuOnlyBuffer ClusterDepthBoundsBuffer { get; } =
        new(BufferUsage.Storage, TileCount * 2 * sizeof(float));

    public int Count => _bounds.Count;

    /// <summary>Where lights changed a moment ago, as of the last <see cref="TrackChanges" />.</summary>
    internal LightChanges Changes { get; } = new();

    /// <summary>
    ///     Looks for lights that changed since the last call. Returns whether so many did that everything should take in new
    ///     light faster.
    /// </summary>
    internal bool TrackChanges(Vector3 camera, float dt) => Changes.Update(Bounds, CollectionsMarshal.AsSpan(_shades), camera, dt);

    /// <summary>
    ///     Tells that something other than these lights, such as an object that glows, lights up or darkens what's within
    ///     <paramref name="radius" /> meters, for ray traced light to forget what it was there.
    /// </summary>
    /// <param name="amount">How much of it changed since the last frame, from 0 to 1.</param>
    public void NoteChange(Vector3 center, float radius, float amount = 1f) => Changes.Note(center, radius, amount);

    /// <summary>The point and spot lights' positions, with their radius in W.</summary>
    public ReadOnlySpan<Vector4> Bounds => CollectionsMarshal.AsSpan(_bounds);

    /// <summary>The point and spot lights' colours, intensities, and spotlight cone parameters.</summary>
    public ReadOnlySpan<LightShade> Shades => CollectionsMarshal.AsSpan(_shades);

    public void Clear()
    {
        _bounds.Clear();
        _shades.Clear();
        _dirty = true;
    }

    /// <summary>
    ///     Adds a point light with luminous intensity in candela (<paramref name="intensityCandela" />) whose
    ///     inverse-square falloff is windowed to reach zero at <paramref name="radius" />.
    /// </summary>
    public void AddPointLight(Vector3 position, float radius, Vector3 color, float intensityCandela)
    {
        _bounds.Add(new Vector4(position, radius));
        _shades.Add(new LightShade
        {
            ColorIntensity = new Vector4(color, intensityCandela * CandelaToLinear),
            SpotDirScale = new Vector4(0f, 0f, 0f, 1f)
        });
        _dirty = true;
    }

    /// <summary>
    ///     Adds a spot light with luminous intensity in candela (<paramref name="intensityCandela" />) pointing along
    ///     <paramref name="direction" /> with inner/outer cone half-angles in degrees and inverse-square falloff
    ///     windowed to <paramref name="radius" />.
    /// </summary>
    public void AddSpotLight(
        Vector3 position,
        Vector3 direction,
        float radius,
        Vector3 color,
        float intensityCandela,
        float innerConeDegrees,
        float outerConeDegrees)
    {
        var dir = direction.LengthSquared > 1e-12f ? Vector3.Normalize(direction) : -Vector3.UnitY;
        var outerDeg = Math.Clamp(outerConeDegrees, 1f, 89f);
        var innerDeg = Math.Clamp(innerConeDegrees, 0.5f, outerDeg);
        var cosInner = MathF.Cos(MathHelper.DegreesToRadians(innerDeg));
        var cosOuter = MathF.Cos(MathHelper.DegreesToRadians(outerDeg));
        var scale = 1f / MathF.Max(cosInner - cosOuter, 1e-4f);
        var offset = -cosOuter * scale;

        _bounds.Add(new Vector4(position, radius));
        _shades.Add(new LightShade
        {
            ColorIntensity = new Vector4(color, intensityCandela * CandelaToLinear),
            SpotDirScale = new Vector4(dir * scale, offset)
        });
        _dirty = true;
    }

    public void SyncToGpu(ICommandList commands)
    {
        if (_dirty)
        {
            // An empty storage buffer can't be bound, so an empty table uploads one light of radius zero.
            if (_bounds.Count == 0)
            {
                BoundsBuffer.SetData([Vector4.Zero]);
                ShadeBuffer.SetData([default(LightShade)]);
            }
            else
            {
                BoundsBuffer.SetData(CollectionsMarshal.AsSpan(_bounds));
                ShadeBuffer.SetData(CollectionsMarshal.AsSpan(_shades));
            }
            var gridLength = BuildGrid(CollectionsMarshal.AsSpan(_bounds), ref _grid);
            GridBuffer.SetData(_grid.AsSpan(0, gridLength));
            _dirty = false;
        }
        // Binding uploads the buffers on the main queue, before the async clustering pass reads them.
        commands.SetStorageBuffer(2, BoundsBuffer, writable: false);
        commands.SetStorageBuffer(3, ShadeBuffer, writable: false);
        commands.SetStorageBuffer(4, ClusterCountsBuffer, writable: true);
        commands.SetStorageBuffer(5, ClusterIndicesBuffer, writable: true);
        commands.SetStorageBuffer(6, GridBuffer, writable: false);

        if (_bounds.Count == 0)
        {
            // Clear cluster counts once (and on transition from > 0 back to 0) so the ClusterLights pass can be skipped.
            if (!_clusterCountsZeroed)
            {
                commands.FillBuffer(ClusterCountsBuffer, 0, TotalClusters * sizeof(uint), 0);
                _clusterCountsZeroed = true;
            }
        }
        else
        {
            _clusterCountsZeroed = false;
        }
    }

    /// <summary>Fills <paramref name="grid" />, growing it if needed, and returns how much of it is used.</summary>
    internal static int BuildGrid(ReadOnlySpan<Vector4> bounds, ref uint[] grid)
    {
        // Count each square's lights, turn the counts into where each list ends, then fill the lists back to front, which
        // leaves where each one begins.
        Array.Clear(grid, 0, GridHeader);
        foreach (var light in bounds)
        {
            var (x, z, width, depth) = GridArea(light);
            for (var dz = 0; dz < depth; dz++)
            for (var dx = 0; dx < width; dx++)
                grid[GridCell(x + dx, z + dz)]++;
        }
        for (var c = 1; c < GridHeader; c++) grid[c] += grid[c - 1];
        var length = GridHeader + (int)grid[GridHeader - 1];
        if (grid.Length < length) Array.Resize(ref grid, Math.Max(length, grid.Length * 2));
        for (var i = bounds.Length - 1; i >= 0; i--)
        {
            var (x, z, width, depth) = GridArea(bounds[i]);
            for (var dz = 0; dz < depth; dz++)
            for (var dx = 0; dx < width; dx++)
                grid[GridHeader + (int)--grid[GridCell(x + dx, z + dz)]] = (uint)i;
        }
        return length;
    }

    private static int GridCell(int x, int z) => (z & (GridSize - 1)) * GridSize + (x & (GridSize - 1));

    // A light wider than the grid still takes each square once.
    private static (int X, int Z, int Width, int Depth) GridArea(Vector4 light)
    {
        var x = (int)MathF.Floor((light.X - light.W) / GridCellMeters);
        var z = (int)MathF.Floor((light.Z - light.W) / GridCellMeters);
        var width = (long)MathF.Floor((light.X + light.W) / GridCellMeters) - x + 1;
        var depth = (long)MathF.Floor((light.Z + light.W) / GridCellMeters) - z + 1;
        return (x, z, (int)Math.Min(width, GridSize), (int)Math.Min(depth, GridSize));
    }

    public void Dispose()
    {
        BoundsBuffer.Dispose();
        ShadeBuffer.Dispose();
        GridBuffer.Dispose();
        ClusterCountsBuffer.Dispose();
        ClusterIndicesBuffer.Dispose();
        ClusterDepthBoundsBuffer.Dispose();
    }
}
