using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Render3D;

/// <summary>
///     The sun, the ambient light and the point lights. Point lights are stored SoA for position and radius,
///     which clustering reads, and AoS for the rest.
/// </summary>
public sealed class LightTable : IDisposable
{
    public const int ClusterX = 16;
    public const int ClusterY = 9;
    public const int ClusterZ = 24;
    public const int TotalClusters = ClusterX * ClusterY * ClusterZ;
    public const int MaxLightsPerCluster = 64;

    private readonly List<Vector4> _bounds = [];
    private readonly List<Vector4> _shades = [];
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
    public GpuBuffer<Vector4> ShadeBuffer { get; } =
        new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    public GpuOnlyBuffer ClusterCountsBuffer { get; } =
        new(BufferUsage.Storage, TotalClusters * sizeof(uint));
    public GpuOnlyBuffer ClusterIndicesBuffer { get; } =
        new(BufferUsage.Storage, TotalClusters * MaxLightsPerCluster * sizeof(uint));

    public int Count => _bounds.Count;

    public void Clear()
    {
        _bounds.Clear();
        _shades.Clear();
        _dirty = true;
    }

    /// <summary>Adds a point light whose inverse-square falloff is windowed to reach zero at <paramref name="radius" />.</summary>
    public void AddPointLight(Vector3 position, float radius, Vector3 color, float intensity)
    {
        _bounds.Add(new Vector4(position, radius));
        _shades.Add(new Vector4(color, intensity));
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
                ShadeBuffer.SetData([Vector4.Zero]);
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
    }
}
