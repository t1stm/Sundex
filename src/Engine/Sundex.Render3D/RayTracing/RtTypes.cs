using System.Globalization;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.RayTracing;

namespace Sundex.Render3D;

/// <summary>Ray-tracing debug and ground-truth visualization modes for <see cref="ReferenceRenderer3D" />.</summary>
public enum RtDebugMode : uint
{
    Off = 0,
    PrimaryNormals = 1,
    GeometryKind = 2,
    ReferencePathTracer = 3,

    /// <summary>
    ///     Averages the indirect light of <see cref="RtGiQuality.PathTraced" /> over up to 512 frames of a still camera instead of
    ///     denoising it. With a <see cref="RtPathSettings.CacheFrom" /> above <see cref="RtPathSettings.MaxHits" />, it's what
    ///     the mode should look like, on the same picture.
    /// </summary>
    AveragedPaths = 4
}

/// <summary>Runtime quality tier for ray-traced global illumination in <see cref="ReferenceRenderer3D" />.</summary>
public enum RtGiQuality : uint
{
    Off = 0,
    CacheOnly = 1,
    FinalGatherHalfRes = 2,
    FinalGatherFullRes = 3,
    PathTraced = 4
}

/// <summary>How the final gather spends its rays on each pixel that it traces.</summary>
public enum RtGatherMode : uint
{
    /// <summary>1 ray by day and up to 4 in the dark.</summary>
    Rays4 = 0,

    /// <summary>1 ray by day and up to 2 in the dark.</summary>
    Rays2 = 1,

    /// <summary>1 ray at any time. Pixels keep and share what these find, and check it with a second ray (ReSTIR GI).</summary>
    Reuse = 2
}

/// <summary>How <see cref="RtGiQuality.PathTraced" /> follows its paths.</summary>
public readonly record struct RtPathSettings()
{
    /// <summary>Surfaces that a path hits at most.</summary>
    public uint MaxHits { get; init; } = 4;

    /// <summary>The first hit where the radiance cache may end a path. Above <see cref="MaxHits" /> it isn't used at all.</summary>
    public uint CacheFrom { get; init; } = 1;

    /// <summary>How many samples a cell of the cache needs to end a path there.</summary>
    public float CacheSamples { get; init; } = 8f;

    /// <summary>Paths per pixel. In the dark there is one more.</summary>
    public uint Paths { get; init; } = 1;

    /// <summary>
    ///     The part of the rays that go where the cache's cells got their light from, up to 0.9. The average stays the same and
    ///     less of it is noise, in rooms above all.
    /// </summary>
    public float GuideChance { get; init; } = 0.5f;

    /// <summary>Whether multi-bounce paths are shared spatiotemporally via ReSTIR PT reconnection resampling.</summary>
    public bool Restir { get; init; } = true;

    /// <summary>Reads the numbers above in their order, separated by commas. Missing ones keep their defaults.</summary>
    internal static RtPathSettings Parse(string value)
    {
        var defaults = new RtPathSettings();
        var parts = value.Split(',');
        float Number(int i, float fallback) =>
            i < parts.Length && float.TryParse(parts[i], CultureInfo.InvariantCulture, out var number) && number >= 0f ? number : fallback;
        return new RtPathSettings
        {
            MaxHits = (uint)Number(0, defaults.MaxHits),
            CacheFrom = (uint)Number(1, defaults.CacheFrom),
            CacheSamples = Number(2, defaults.CacheSamples),
            Paths = (uint)Number(3, defaults.Paths),
            GuideChance = Number(4, defaults.GuideChance),
            Restir = Number(5, defaults.Restir ? 1f : 0f) > 0.5f
        };
    }
}

/// <summary>Geometry producer kind stored in the low 4 bits of <see cref="RtGeometryRecord.KindAndFlags" />.</summary>
public enum RtGeometryKind : uint
{
    MeshPool = 0,
    TreeStem = 1,
    TreeLeaf = 2,
    Terrain = 3,
    VistaProxy = 4
}

/// <summary>Per-geometry ray-tracing flags stored in bits 4..7 of <see cref="RtGeometryRecord.KindAndFlags" />.</summary>
[Flags]
public enum RtGeometryFlags : uint
{
    None = 0,
    Index16 = 1u << 4,
    DoubleSided = 1u << 5,
    ThinTransmissive = 1u << 6,
    AlphaTested = 1u << 7,
    ThinDielectric = 1u << 16
}

/// <summary>Shared 8-bit TLAS instance visibility masks used by <see cref="RtSceneManager" /> and custom RT providers.</summary>
public static class RtRayMask
{
    public const byte MeshPool = 0x01;
    public const byte Terrain = 0x02;
    public const byte TreeStem = 0x04;
    public const byte TreeLeaf = 0x08;
    public const byte VistaProxy = 0x10;
    public const byte MeshPoolNoShadow = 0x20;

    /// <summary>
    ///     Full-detail trees for the point and spot lights' shadow rays, which see these and not <see cref="TreeStem" /> and
    ///     <see cref="TreeLeaf" />: those can be coarse stand-ins, whose solid crowns would swallow the light.
    /// </summary>
    public const byte TreeStemDetail = 0x40;
    public const byte TreeLeafDetail = 0x80;

    /// <summary>What <see cref="RtSceneManager.LightTlas" /> holds. Must cover LightShadowMask in r3d_rt_light_shadows.slang.</summary>
    public const byte LightShadows = MeshPool | Terrain | TreeStemDetail | TreeLeafDetail;

    /// <summary>What <see cref="RtSceneManager.Tlas" /> holds. RT_MASK_ALL in r3d_rt_common.slang.</summary>
    public const byte Bounces = 0x3F;

    public const byte All = 0xFF;
}

/// <summary>
///     Packed 24-byte vertex emitted by procedural BLAS producers (Terrain, Trees, Vista Proxies).
///     Binary-identical to <c>RtVertex</c> in <c>r3d_rt_common.slang</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 24)]
public struct RtVertex
{
    public Vector3 Position;
    public uint PackedOctNormal; // 16x2 snorm octahedral normal (matches MeshAttributes)
    public uint PackedHalfUV;    // 16x2 IEEE half UV
    public uint PackedTintAo;    // rgba8: rgb tint variation, a = prebaked crown/clump AO

    public static uint PackOctNormal(Vector3 normal)
    {
        var oct = CookedMesh.EncodeOctahedral(normal);
        return (uint)(ushort)oct.X | ((uint)(ushort)oct.Y << 16);
    }

    public static uint PackHalfUV(Vector2 uv)
    {
        var u = BitConverter.HalfToUInt16Bits((Half)uv.X);
        var v = BitConverter.HalfToUInt16Bits((Half)uv.Y);
        return u | ((uint)v << 16);
    }

    public static uint PackTintAo(byte r, byte g, byte b, byte ao) =>
        r | ((uint)g << 8) | ((uint)b << 16) | ((uint)ao << 24);
}

/// <summary>
///     Unified GPU hit-data record, one per (TLAS instance + BLAS geometryIndex), indexed by
///     <c>q.CommittedInstanceID() + q.CommittedGeometryIndex()</c>.
///     Binary-identical to <c>RtGeometryRecord</c> (80 bytes, std430 stride 80) in <c>r3d_rt_common.slang</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 80)]
public struct RtGeometryRecord
{
    public ulong PositionAddr;   // offset 0:  float3 positions (MeshPool) or RtVertex stream
    public ulong AttributeAddr;  // offset 8:  MeshAttributes (0 when using interleaved RtVertex)
    public ulong IndexAddr;      // offset 16: uint32 or uint16 indices (0 = non-indexed)
    public uint FirstVertex;     // offset 24: base vertex offset
    public uint FirstIndex;      // offset 28: base index offset
    public uint MaterialId;      // offset 32: MaterialTable index or procedural material/atlas slot
    public uint KindAndFlags;    // offset 36: bits 0..3 kind, 4..7 flags, 8..15 extra
    public uint Pad0;            // offset 40: explicit padding aligning DequantScale to 16 bytes
    public uint Pad1;            // offset 44
    public Vector4 DequantScale; // offset 48: xyz = scale, w = posMode
    public Vector4 DequantOffset;// offset 64: xyz = offset, w = unused

    public static uint PackKindAndFlags(RtGeometryKind kind, RtGeometryFlags flags = RtGeometryFlags.None, byte extra = 0) =>
        ((uint)kind & 0xFu) | ((uint)flags & 0xFFFF00F0u) | ((uint)extra << 8);

    public static RtGeometryKind UnpackKind(uint kindAndFlags) => (RtGeometryKind)(kindAndFlags & 0xFu);
    public static RtGeometryFlags UnpackFlags(uint kindAndFlags) => (RtGeometryFlags)(kindAndFlags & 0xFFFF00F0u);
    public static byte UnpackExtra(uint kindAndFlags) => (byte)((kindAndFlags >> 8) & 0xFFu);

    /// <summary>
    ///     Builds a <see cref="TlasInstanceData" /> from an OpenTK row-vector world transform
    ///     (translation in M41..M43), transposing into Vulkan's 3×4 row-major column-vector layout.
    /// </summary>
    public static TlasInstanceData CreateTlasInstance(
        in Matrix4 worldTransform,
        ulong blasDeviceAddress,
        uint customIndex = 0,
        byte mask = RtRayMask.MeshPool,
        GeometryInstanceFlags flags = GeometryInstanceFlags.None) => new()
    {
        Row0 = new Vector4(worldTransform.M11, worldTransform.M21, worldTransform.M31, worldTransform.M41),
        Row1 = new Vector4(worldTransform.M12, worldTransform.M22, worldTransform.M32, worldTransform.M42),
        Row2 = new Vector4(worldTransform.M13, worldTransform.M23, worldTransform.M33, worldTransform.M43),
        CustomIndexAndMask = TlasInstanceData.PackCustomIndexAndMask(customIndex, mask),
        SbtOffsetAndFlags = TlasInstanceData.PackSbtOffsetAndFlags(0u, flags),
        BlasDeviceAddress = blasDeviceAddress
    };
}
