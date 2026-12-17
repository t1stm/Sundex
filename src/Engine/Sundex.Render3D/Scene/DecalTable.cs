using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Render3D;

/// <summary>Channel masks controlling which surface attributes a clustered decal modifies.</summary>
[Flags]
public enum DecalChannelMask : uint
{
    None = 0,
    Albedo = 1u << 0,
    Normal = 1u << 1,
    Roughness = 1u << 2,
    Emissive = 1u << 3,
    Metallic = 1u << 4,
    All = Albedo | Normal | Roughness | Metallic
}

/// <summary>
///     96-byte GPU record for one clustered projected OBB decal, read via BDA from <c>FrameData.DecalTableAddr</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct DecalRecord
{
    /// <summary>World-to-local matrix mapping the decal's OBB to the unit cube <c>[-0.5, 0.5]^3</c>.</summary>
    public Matrix4 InvModel;

    /// <summary>Bindless <c>sxTextures[]</c> index plus one (0 = no albedo texture).</summary>
    public uint AlbedoTex;

    /// <summary>Bindless <c>sxTextures[]</c> index plus one (0 = no normal map).</summary>
    public uint NormalTex;

    /// <summary>Bindless <c>sxTextures[]</c> index plus one (0 = no ORM texture; R=AO, G=Roughness, B=Metallic).</summary>
    public uint OrmTex;

    /// <summary>
    ///     Bit 0..7: sort priority (0..255); bit 8..15: cosine fade-angle threshold (0..255 -> 0..1);
    ///     bit 16..20: <see cref="DecalChannelMask" /> flags.
    /// </summary>
    public uint FlagsAndLayer;

    /// <summary>Linear RGB tint (or emissive color) and opacity in W.</summary>
    public Vector4 TintAndOpacity;

    public static uint PackFlagsAndLayer(byte priority, float fadeAngleCos, DecalChannelMask channels)
    {
        var cosByte = (uint)Math.Clamp((int)MathF.Round(Math.Clamp(fadeAngleCos, 0f, 1f) * 255f), 0, 255);
        return priority | (cosByte << 8) | (((uint)channels & 0xFFu) << 16);
    }
}

/// <summary>
///     Scene table of projected OBB decals binned into the 16×9×24 cluster froxel grid.
/// </summary>
public sealed class DecalTable : IDisposable
{
    public const int MaxDecalsPerCluster = 16;

    private readonly List<(DecalRecord Record, Vector4 Sphere, byte Priority, int Order)> _entries = [];
    private DecalRecord[] _sortedRecords = [];
    private Vector4[] _sortedBounds = [];
    private bool _dirty = true;
    private bool _clusterCountsZeroed;

    public GpuBuffer<DecalRecord> RecordsBuffer { get; } =
        new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };

    public GpuBuffer<Vector4> BoundsBuffer { get; } =
        new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };

    public GpuOnlyBuffer ClusterCountsBuffer { get; } =
        new(BufferUsage.Storage, LightTable.TotalClusters * sizeof(uint));

    public GpuOnlyBuffer ClusterIndicesBuffer { get; } =
        new(BufferUsage.Storage, LightTable.TotalClusters * MaxDecalsPerCluster * sizeof(uint));

    public int Count => _entries.Count;

    public void Clear()
    {
        _entries.Clear();
        _dirty = true;
    }

    /// <summary>
    ///     Adds a projected OBB decal whose local unit cube <c>[-0.5, 0.5]^3</c> is placed by <paramref name="modelMatrix" />
    ///     and projects along local <c>-Y</c>.
    /// </summary>
    public int AddDecal(
        in Matrix4 modelMatrix,
        Vector4 tintAndOpacity,
        int albedoBindlessIndex = -1,
        int normalBindlessIndex = -1,
        int ormBindlessIndex = -1,
        byte priority = 0,
        float fadeAngleCos = 0.25f,
        DecalChannelMask channels = DecalChannelMask.All)
    {
        var invModel = modelMatrix.Inverted();
        // Bounding sphere enclosing the unit cube [-0.5, 0.5]^3 transformed by modelMatrix.
        var center = modelMatrix.Row3.Xyz;
        var hx = modelMatrix.Row0.Xyz * 0.5f;
        var hy = modelMatrix.Row1.Xyz * 0.5f;
        var hz = modelMatrix.Row2.Xyz * 0.5f;
        var radius = (new Vector3(
            MathF.Abs(hx.X) + MathF.Abs(hy.X) + MathF.Abs(hz.X),
            MathF.Abs(hx.Y) + MathF.Abs(hy.Y) + MathF.Abs(hz.Y),
            MathF.Abs(hx.Z) + MathF.Abs(hy.Z) + MathF.Abs(hz.Z))).Length;

        var record = new DecalRecord
        {
            InvModel = invModel,
            AlbedoTex = albedoBindlessIndex >= 0 ? (uint)albedoBindlessIndex + 1u : 0u,
            NormalTex = normalBindlessIndex >= 0 ? (uint)normalBindlessIndex + 1u : 0u,
            OrmTex = ormBindlessIndex >= 0 ? (uint)ormBindlessIndex + 1u : 0u,
            FlagsAndLayer = DecalRecord.PackFlagsAndLayer(priority, fadeAngleCos, channels),
            TintAndOpacity = tintAndOpacity
        };

        var idx = _entries.Count;
        _entries.Add((record, new Vector4(center, radius), priority, idx));
        _dirty = true;
        return idx;
    }

    public void SyncToGpu(ICommandList commands)
    {
        if (_dirty)
        {
            if (_entries.Count == 0)
            {
                RecordsBuffer.SetData([default(DecalRecord)]);
                BoundsBuffer.SetData([Vector4.Zero]);
            }
            else
            {
                // Sort ascending by Priority (then insertion order) so later decals blend over earlier ones.
                var ordered = _entries
                    .OrderBy(static e => e.Priority)
                    .ThenBy(static e => e.Order)
                    .ToArray();
                if (_sortedRecords.Length != ordered.Length)
                {
                    _sortedRecords = new DecalRecord[ordered.Length];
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

        // Touch storage buffers so DeviceAddress and backing allocations are valid before clustering/forward reads.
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
