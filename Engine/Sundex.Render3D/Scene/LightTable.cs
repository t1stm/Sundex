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

    private readonly List<Vector4> _bounds = [];
    private readonly List<LightShade> _shades = [];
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
    public GpuOnlyBuffer ClusterCountsBuffer { get; } =
        new(BufferUsage.Storage, TotalClusters * sizeof(uint));
    public GpuOnlyBuffer ClusterIndicesBuffer { get; } =
        new(BufferUsage.Storage, TotalClusters * MaxLightsPerCluster * sizeof(uint));
    public GpuOnlyBuffer ClusterDepthBoundsBuffer { get; } =
        new(BufferUsage.Storage, TileCount * 2 * sizeof(float));

    public int Count => _bounds.Count;

    /// <summary>The point and spot lights' positions, with their radius in W.</summary>
    public ReadOnlySpan<Vector4> Bounds => CollectionsMarshal.AsSpan(_bounds);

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
            _dirty = false;
        }
        // Binding uploads the buffers on the main queue, before the async clustering pass reads them.
        commands.SetStorageBuffer(2, BoundsBuffer, writable: false);
        commands.SetStorageBuffer(3, ShadeBuffer, writable: false);
        commands.SetStorageBuffer(4, ClusterCountsBuffer, writable: true);
        commands.SetStorageBuffer(5, ClusterIndicesBuffer, writable: true);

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

    public void Dispose()
    {
        BoundsBuffer.Dispose();
        ShadeBuffer.Dispose();
        ClusterCountsBuffer.Dispose();
        ClusterIndicesBuffer.Dispose();
        ClusterDepthBoundsBuffer.Dispose();
    }
}
