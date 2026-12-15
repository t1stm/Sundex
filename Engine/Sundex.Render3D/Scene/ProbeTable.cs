using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Render3D;

/// <summary>Feature flags on a <see cref="ProbeRecord" />.</summary>
[Flags]
public enum ProbeFlags : uint
{
    None = 0,
    HasSh = 1u << 0,
    HasSpecular = 1u << 1,
    IsSphere = 1u << 2
}

/// <summary>
///     9-coefficient L2 Spherical Harmonics RGB irradiance (already convolved with the cosine lobe / pi so
///     <see cref="Evaluate" /> matches <c>fallbackAmbient</c> units directly).
/// </summary>
public readonly struct SphericalHarmonicsL2
{
    public readonly Vector3 C0, C1, C2, C3, C4, C5, C6, C7, C8;

    public SphericalHarmonicsL2(
        Vector3 c0, Vector3 c1, Vector3 c2,
        Vector3 c3, Vector3 c4, Vector3 c5,
        Vector3 c6, Vector3 c7, Vector3 c8)
    {
        C0 = c0; C1 = c1; C2 = c2;
        C3 = c3; C4 = c4; C5 = c5;
        C6 = c6; C7 = c7; C8 = c8;
    }

    /// <summary>Constant isotropic irradiance/pi across all directions.</summary>
    public static SphericalHarmonicsL2 FromConstant(Vector3 irradianceOverPi) =>
        new(irradianceOverPi / 0.282095f, default, default, default, default, default, default, default, default);

    public float[] ToFloatArray() =>
    [
        C0.X, C0.Y, C0.Z, C1.X, C1.Y, C1.Z, C2.X, C2.Y, C2.Z,
        C3.X, C3.Y, C3.Z, C4.X, C4.Y, C4.Z, C5.X, C5.Y, C5.Z,
        C6.X, C6.Y, C6.Z, C7.X, C7.Y, C7.Z, C8.X, C8.Y, C8.Z
    ];

    public static SphericalHarmonicsL2 FromFloatArray(ReadOnlySpan<float> v)
    {
        if (v.Length < 27) return default;
        return new SphericalHarmonicsL2(
            new Vector3(v[0], v[1], v[2]),
            new Vector3(v[3], v[4], v[5]),
            new Vector3(v[6], v[7], v[8]),
            new Vector3(v[9], v[10], v[11]),
            new Vector3(v[12], v[13], v[14]),
            new Vector3(v[15], v[16], v[17]),
            new Vector3(v[18], v[19], v[20]),
            new Vector3(v[21], v[22], v[23]),
            new Vector3(v[24], v[25], v[26]));
    }

    public Vector3 Evaluate(Vector3 n)
    {
        var res =
            C0 * 0.282095f +
            C1 * (0.488603f * n.Y) +
            C2 * (0.488603f * n.Z) +
            C3 * (0.488603f * n.X) +
            C4 * (1.092548f * n.X * n.Y) +
            C5 * (1.092548f * n.Y * n.Z) +
            C6 * (0.315392f * (3f * n.Z * n.Z - 1f)) +
            C7 * (1.092548f * n.X * n.Z) +
            C8 * (0.546274f * (n.X * n.X - n.Y * n.Y));
        return Vector3.ComponentMax(res, Vector3.Zero);
    }
}

/// <summary>
///     224-byte GPU record for one interior reflection and diffuse SH irradiance probe, read via BDA from
///     <c>FrameData.ProbeTableAddr</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct ProbeRecord
{
    /// <summary>World-to-local matrix mapping the probe influence volume to <c>[-0.5, 0.5]^3</c>.</summary>
    public Matrix4 InvTransform;

    /// <summary>World-space cubemap capture origin in xyz; fade blend distance (meters) in w.</summary>
    public Vector4 PositionAndBlend;

    /// <summary>OBB half-extents in meters in xyz; overall probe intensity multiplier in w.</summary>
    public Vector4 HalfExtentsAndIntensity;

    /// <summary>Bindless <c>sxCubes[]</c> index plus one (0 = no specular cubemap).</summary>
    public uint SpecularCubeIdx;

    /// <summary>Highest valid mip index in the pre-filtered specular cubemap.</summary>
    public uint MaxMip;

    /// <summary><see cref="ProbeFlags" /> bitmask.</summary>
    public uint Flags;

    /// <summary>Higher priority overrides lower priority probes in overlapping regions.</summary>
    public uint Priority;

    // 9 RGB L2 SH coefficients packed into 7 float4 vectors (27 floats + 1 pad float).
    public Vector4 Sh0, Sh1, Sh2, Sh3, Sh4, Sh5, Sh6;

    public void SetSh(in SphericalHarmonicsL2 sh)
    {
        Sh0 = new Vector4(sh.C0.X, sh.C0.Y, sh.C0.Z, sh.C1.X);
        Sh1 = new Vector4(sh.C1.Y, sh.C1.Z, sh.C2.X, sh.C2.Y);
        Sh2 = new Vector4(sh.C2.Z, sh.C3.X, sh.C3.Y, sh.C3.Z);
        Sh3 = new Vector4(sh.C4.X, sh.C4.Y, sh.C4.Z, sh.C5.X);
        Sh4 = new Vector4(sh.C5.Y, sh.C5.Z, sh.C6.X, sh.C6.Y);
        Sh5 = new Vector4(sh.C6.Z, sh.C7.X, sh.C7.Y, sh.C7.Z);
        Sh6 = new Vector4(sh.C8.X, sh.C8.Y, sh.C8.Z, 0f);
    }
}

/// <summary>
///     Scene table of interior reflection + L2 SH irradiance probes binned into the 16×9×24 cluster grid.
/// </summary>
public sealed class ProbeTable : IDisposable
{
    public const int MaxProbesPerCluster = 4;

    private readonly List<(ProbeRecord Record, Vector4 Sphere, uint Priority, int Order)> _entries = [];
    private ProbeRecord[] _sortedRecords = [];
    private Vector4[] _sortedBounds = [];
    private bool _dirty = true;
    private bool _clusterCountsZeroed;

    public GpuBuffer<ProbeRecord> RecordsBuffer { get; } =
        new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };

    public GpuBuffer<Vector4> BoundsBuffer { get; } =
        new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };

    public GpuOnlyBuffer ClusterCountsBuffer { get; } =
        new(BufferUsage.Storage, LightTable.TotalClusters * sizeof(uint));

    public GpuOnlyBuffer ClusterIndicesBuffer { get; } =
        new(BufferUsage.Storage, LightTable.TotalClusters * MaxProbesPerCluster * sizeof(uint));

    public int Count => _entries.Count;

    public void Clear()
    {
        _entries.Clear();
        _dirty = true;
    }

    /// <summary>
    ///     Adds a box or sphere reflection/irradiance probe.
    /// </summary>
    public int AddProbe(
        Vector3 center,
        Vector3 halfExtents,
        Quaternion rotation,
        float blendDistance,
        uint priority,
        int specularCubeBindlessIndex,
        int maxMip,
        SphericalHarmonicsL2? sh = null,
        bool isSphere = false,
        float intensity = 1f,
        Vector3? captureOrigin = null)
    {
        var safeHalf = Vector3.ComponentMax(halfExtents, new Vector3(0.1f));
        var model =
            Matrix4.CreateScale(safeHalf * 2f)
            * Matrix4.CreateFromQuaternion(rotation)
            * Matrix4.CreateTranslation(center);
        var invTransform = model.Inverted();
        var boundRadius = isSphere
            ? MathF.Max(safeHalf.X, MathF.Max(safeHalf.Y, safeHalf.Z))
            : safeHalf.Length;

        var flags = ProbeFlags.None;
        if (sh.HasValue) flags |= ProbeFlags.HasSh;
        if (specularCubeBindlessIndex >= 0) flags |= ProbeFlags.HasSpecular;
        if (isSphere) flags |= ProbeFlags.IsSphere;

        var record = new ProbeRecord
        {
            InvTransform = invTransform,
            PositionAndBlend = new Vector4(captureOrigin ?? center, MathF.Max(blendDistance, 0.01f)),
            HalfExtentsAndIntensity = new Vector4(safeHalf, MathF.Max(intensity, 0f)),
            SpecularCubeIdx = specularCubeBindlessIndex >= 0 ? (uint)specularCubeBindlessIndex + 1u : 0u,
            MaxMip = (uint)Math.Max(0, maxMip),
            Flags = (uint)flags,
            Priority = priority
        };
        if (sh.HasValue)
            record.SetSh(sh.Value);

        var idx = _entries.Count;
        _entries.Add((record, new Vector4(center, boundRadius), priority, idx));
        _dirty = true;
        return idx;
    }

    public void SyncToGpu(ICommandList commands)
    {
        if (_dirty)
        {
            if (_entries.Count == 0)
            {
                RecordsBuffer.SetData([default(ProbeRecord)]);
                BoundsBuffer.SetData([Vector4.Zero]);
            }
            else
            {
                // Sort descending by Priority so the top-2 overlapping probes are always evaluated first.
                var ordered = _entries
                    .OrderByDescending(static e => e.Priority)
                    .ThenBy(static e => e.Order)
                    .ToArray();
                if (_sortedRecords.Length != ordered.Length)
                {
                    _sortedRecords = new ProbeRecord[ordered.Length];
                    _sortedBounds = new Vector4[ordered.Length];
                }
                for (var i = 0; i < ordered.Length; i++)
                {
                    _sortedRecords[i] = ordered[i].Record;
                    _sortedBounds[i] = ordered[i].Sphere;
                }
                RecordsBuffer.SetData(_sortedRecords);
                BoundsBuffer.SetData(_sortedBounds);
            }
            _dirty = false;
        }

        commands.SetStorageBuffer(2, RecordsBuffer, writable: false);
        commands.SetStorageBuffer(3, BoundsBuffer, writable: false);
        commands.SetStorageBuffer(4, ClusterCountsBuffer, writable: true);
        commands.SetStorageBuffer(5, ClusterIndicesBuffer, writable: true);

        if (_entries.Count == 0)
        {
            if (!_clusterCountsZeroed)
            {
                commands.FillBuffer(ClusterCountsBuffer, 0, LightTable.TotalClusters * sizeof(uint), 0);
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
        RecordsBuffer.Dispose();
        BoundsBuffer.Dispose();
        ClusterCountsBuffer.Dispose();
        ClusterIndicesBuffer.Dispose();
    }
}
