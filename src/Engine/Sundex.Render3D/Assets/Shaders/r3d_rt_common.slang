// Unified ray-tracing hit-data contract shared by MeshPool/GpuScene and custom IRtGeometryProvider producers.
// Self-contained module (declares no descriptor bindings or push constants) so any compute shader can import it.
module r3d_rt_common;

// GeometryKind values stored in bits 0..3 of RtGeometryRecord.KindAndFlags.
public static const uint RT_KIND_MESH_POOL   = 0u;
public static const uint RT_KIND_TREE_STEM   = 1u;
public static const uint RT_KIND_TREE_LEAF   = 2u;
public static const uint RT_KIND_TERRAIN     = 3u;
public static const uint RT_KIND_VISTA_PROXY = 4u;

// GeometryFlags bits stored in bits 4..7 of RtGeometryRecord.KindAndFlags.
public static const uint RT_FLAG_INDEX16           = 1u << 4;
public static const uint RT_FLAG_DOUBLE_SIDED      = 1u << 5;
public static const uint RT_FLAG_THIN_TRANSMISSIVE = 1u << 6;
public static const uint RT_FLAG_ALPHA_TESTED      = 1u << 7;
public static const uint RT_FLAG_THIN_DIELECTRIC   = 1u << 16;

// Shared 8-bit TLAS instance visibility masks.
public static const uint RT_MASK_MESH_POOL   = 0x01u;
public static const uint RT_MASK_TERRAIN     = 0x02u;
public static const uint RT_MASK_TREE_STEM   = 0x04u;
public static const uint RT_MASK_TREE_LEAF   = 0x08u;
public static const uint RT_MASK_VISTA_PROXY = 0x10u;
public static const uint RT_MASK_ALL         = 0x3Fu; // without the detail trees, which would double the ones above
// Full-detail trees, for the point and spot lights' shadow rays only.
public static const uint RT_MASK_TREE_STEM_DETAIL = 0x40u;
public static const uint RT_MASK_TREE_LEAF_DETAIL = 0x80u;

// Per-light shading data matching LightTable.LightShade (32 bytes).
public struct RtLightShade
{
    public float4 ColorIntensity; // rgb color, intensity
    public float4 SpotDirScale;   // xyz = unitDir * scale, w = offset; (0,0,0,1) for point light
};

// Packed 24-byte vertex emitted by procedural BLAS producers (Terrain, Trees, Proxies).
// Uses scalar PosX/PosY/PosZ so std430 StructuredBuffer<RtVertex> keeps an exact 24-byte ArrayStride
// (float3 would round std430 struct alignment up to 32 bytes), while exposing a float3 Position property.
public struct RtVertex
{
    public float PosX;            // offset 0
    public float PosY;            // offset 4
    public float PosZ;            // offset 8
    public uint  PackedOctNormal; // offset 12: 16x2 snorm octahedral normal (matches MeshAttributes)
    public uint  PackedHalfUV;    // offset 16: 16x2 half UV
    public uint  PackedTintAo;    // offset 20: rgba8 (rgb tint variation, a = prebaked crown/clump AO)

    public property float3 Position
    {
        get { return float3(PosX, PosY, PosZ); }
        set { PosX = newValue.x; PosY = newValue.y; PosZ = newValue.z; }
    }
};

// One entry per (TLAS instance + BLAS geometryIndex), indexed by:
//   uint recIdx = q.CommittedInstanceID() + q.CommittedGeometryIndex();
// Binary-identical to C# RtGeometryRecord (80 bytes, std430 stride 80).
public struct RtGeometryRecord
{
    public uint64_t PositionAddr;   // offset 0:  float3 positions (MeshPool) or RtVertex stream
    public uint64_t AttributeAddr;  // offset 8:  MeshAttributes (0 when using interleaved RtVertex)
    public uint64_t IndexAddr;      // offset 16: uint32 or uint16 indices (0 = non-indexed)
    public uint     FirstVertex;    // offset 24: base vertex offset (for MeshPool shared buffers)
    public uint     FirstIndex;     // offset 28: base index offset
    public uint     MaterialId;     // offset 32: MaterialTable index, or procedural material/atlas slot
    public uint     KindAndFlags;   // offset 36: bits 0..3 kind, 4..7 flags, 8..15 extra
    public uint     Pad0;           // offset 40: explicit padding aligning DequantScale to 16 bytes
    public uint     Pad1;           // offset 44
    public float4   DequantScale;   // offset 48: For quantized CookedMesh positions (xyz = scale, w = posMode)
    public float4   DequantOffset;  // offset 64: xyz = offset, w = unused
};

public uint PackRtKindAndFlags(uint kind, uint flags, uint extra = 0u)
{
    return (kind & 0xFu) | (flags & 0xFFFF00F0u) | ((extra & 0xFFu) << 8u);
}

public uint RtRecordKind(RtGeometryRecord rec) { return rec.KindAndFlags & 0xFu; }
public uint RtRecordFlags(RtGeometryRecord rec) { return rec.KindAndFlags & 0xFFFF00F0u; }
public uint RtRecordExtra(RtGeometryRecord rec) { return (rec.KindAndFlags >> 8u) & 0xFFu; }
public bool RtRecordHasFlag(RtGeometryRecord rec, uint flag) { return (rec.KindAndFlags & flag) != 0u; }

public float3 UnpackRtOctNormal(uint packed)
{
    float2 e = max(float2(float(int(packed << 16) >> 16), float(int(packed) >> 16)) / 32767.0, -1.0);
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    if (n.z < 0.0)
        n.xy = (1.0 - abs(n.yx)) * select(n.xy >= 0.0, float2(1.0), float2(-1.0));
    return normalize(n);
}

public uint PackRtOctNormal(float3 n)
{
    float len = length(n);
    float3 v = len > 1e-8 ? n / len : float3(0.0, 0.0, 1.0);
    float invSum = 1.0 / (abs(v.x) + abs(v.y) + abs(v.z));
    float2 oct = v.xy * invSum;
    if (v.z < 0.0)
        oct = (1.0 - abs(oct.yx)) * select(oct >= 0.0, float2(1.0), float2(-1.0));
    int ix = clamp(int(round(oct.x * 32767.0)), -32767, 32767);
    int iy = clamp(int(round(oct.y * 32767.0)), -32767, 32767);
    return (uint(ix) & 0xFFFFu) | ((uint(iy) & 0xFFFFu) << 16u);
}

// Decodes an IEEE half by hand, requiring no 16-bit shader capability.
public float RtHalfToFloat(uint h)
{
    uint sign = (h & 0x8000u) << 16u;
    uint exponent = (h >> 10u) & 0x1Fu;
    uint mantissa = h & 0x3FFu;
    if (exponent == 0u) return asfloat(sign) + (sign != 0u ? -1.0 : 1.0) * float(mantissa) * 5.9604645e-8;
    if (exponent == 31u) return asfloat(sign | 0x7F800000u | (mantissa << 13u));
    return asfloat(sign | ((exponent + 112u) << 23u) | (mantissa << 13u));
}

// Encodes an IEEE half by hand, requiring no 16-bit shader capability.
public uint RtFloatToHalf(float f)
{
    uint bits = asuint(f);
    uint sign = (bits >> 16u) & 0x8000u;
    uint exp = (bits >> 23u) & 0xFFu;
    uint mant = bits & 0x7FFFFFu;
    if (exp == 255u) return sign | 0x7C00u | (mant != 0u ? 0x0200u : 0u);
    int newExp = int(exp) - 112;
    if (newExp <= 0)
    {
        if (newExp < -10) return sign;
        mant = (mant | 0x800000u) >> uint(1 - newExp);
        return sign | ((mant + 0x1000u) >> 13u);
    }
    if (newExp >= 31) return sign | 0x7C00u;
    return sign | ((uint(newExp) << 10u) + ((mant + 0x1000u) >> 13u));
}

public uint PackRtHalfUV(float2 uv)
{
    return (RtFloatToHalf(uv.x) & 0xFFFFu) | ((RtFloatToHalf(uv.y) & 0xFFFFu) << 16u);
}

public float2 UnpackRtHalfUV(uint packed)
{
    return float2(RtHalfToFloat(packed & 0xFFFFu), RtHalfToFloat(packed >> 16u));
}

public uint PackRtTintAo(float4 rgba)
{
    uint4 c = uint4(round(saturate(rgba) * 255.0));
    return (c.x & 0xFFu) | ((c.y & 0xFFu) << 8u) | ((c.z & 0xFFu) << 16u) | ((c.w & 0xFFu) << 24u);
}

public float4 UnpackRtTintAo(uint packed)
{
    return float4(
        float(packed & 0xFFu),
        float((packed >> 8u) & 0xFFu),
        float((packed >> 16u) & 0xFFu),
        float((packed >> 24u) & 0xFFu)) * (1.0 / 255.0);
}

// Reads a 16-bit index via 32-bit word BDA access so no Int16 SPIR-V capability is required.
uint LoadRtIndex16(uint64_t indexAddr, uint index)
{
    uint* words = (uint*)indexAddr;
    uint word = words[index >> 1u];
    return (word >> ((index & 1u) * 16u)) & 0xFFFFu;
}

public uint3 LoadRtTriangleIndices(RtGeometryRecord rec, uint primId)
{
    if (rec.IndexAddr == 0ull)
    {
        uint v0 = rec.FirstVertex + primId * 3u;
        return uint3(v0, v0 + 1u, v0 + 2u);
    }

    uint baseIdx = rec.FirstIndex + primId * 3u;
    if (RtRecordHasFlag(rec, RT_FLAG_INDEX16))
    {
        return uint3(
            LoadRtIndex16(rec.IndexAddr, baseIdx),
            LoadRtIndex16(rec.IndexAddr, baseIdx + 1u),
            LoadRtIndex16(rec.IndexAddr, baseIdx + 2u)) + rec.FirstVertex;
    }

    uint* indices = (uint*)rec.IndexAddr;
    return uint3(indices[baseIdx], indices[baseIdx + 1u], indices[baseIdx + 2u]) + rec.FirstVertex;
}

public float3 LoadRtMeshPoolPosition(RtGeometryRecord rec, uint vertex)
{
    float* p = (float*)rec.PositionAddr;
    return float3(p[vertex * 3u], p[vertex * 3u + 1u], p[vertex * 3u + 2u]);
}

public void LoadRtMeshPoolAttributes(RtGeometryRecord rec, uint vertex, out float3 normal, out float4 tangent, out float2 uv)
{
    uint* a = (uint*)rec.AttributeAddr + vertex * 4u;
    normal = UnpackRtOctNormal(a[0]);
    tangent = float4(UnpackRtOctNormal(a[1]), asfloat(a[3]));
    uv = UnpackRtHalfUV(a[2]);
}

public void LoadRtMeshPoolNormalUV(RtGeometryRecord rec, uint vertex, out float3 normal, out float2 uv)
{
    uint* a = (uint*)rec.AttributeAddr + vertex * 4u;
    normal = UnpackRtOctNormal(a[0]);
    uv = UnpackRtHalfUV(a[2]);
}

public float4 LoadRtMeshPoolTangent(RtGeometryRecord rec, uint vertex)
{
    uint* a = (uint*)rec.AttributeAddr + vertex * 4u;
    return float4(UnpackRtOctNormal(a[1]), asfloat(a[3]));
}

public float3 LoadRtMeshPoolNormal(RtGeometryRecord rec, uint vertex)
{
    uint* a = (uint*)rec.AttributeAddr + vertex * 4u;
    return UnpackRtOctNormal(a[0]);
}

public float2 LoadRtMeshPoolUV(RtGeometryRecord rec, uint vertex)
{
    uint* a = (uint*)rec.AttributeAddr + vertex * 4u;
    return UnpackRtHalfUV(a[2]);
}

// Per-vertex material slot offset packed into the low 16 bits of attribute word 3 by CookedMesh.MergeSubmeshes (0 otherwise).
public uint LoadRtMeshPoolMaterialId(RtGeometryRecord rec, uint vertex)
{
    if (rec.AttributeAddr == 0ull) return rec.MaterialId;
    uint* a = (uint*)rec.AttributeAddr + vertex * 4u;
    return rec.MaterialId + (a[3] & 0xFFFFu);
}

public RtVertex LoadRtVertex(RtGeometryRecord rec, uint vertex)
{
    uint* w = (uint*)rec.PositionAddr + vertex * 6u;
    RtVertex v;
    v.Position = float3(asfloat(w[0]), asfloat(w[1]), asfloat(w[2]));
    v.PackedOctNormal = w[3];
    v.PackedHalfUV = w[4];
    v.PackedTintAo = w[5];
    return v;
}

public void LoadRtVertexPosNormal(RtGeometryRecord rec, uint vertex, out float3 pos, out float3 normal)
{
    uint* w = (uint*)rec.PositionAddr + vertex * 6u;
    pos = float3(asfloat(w[0]), asfloat(w[1]), asfloat(w[2]));
    normal = UnpackRtOctNormal(w[3]);
}

public float2 LoadRtVertexUV(RtGeometryRecord rec, uint vertex)
{
    uint* w = (uint*)rec.PositionAddr + vertex * 6u;
    return UnpackRtHalfUV(w[4]);
}

// Transforms an object-space point using RayQuery's 3x4 row-major object-to-world matrix.
public float3 RtTransformPoint3x4(float3 p, float3x4 m)
{
    return mul(m, float4(p, 1.0));
}

// Sign of det(upper-3x3(objToWorld)): -1 for mirrored instances, +1 otherwise.
public float RtMatrixDetSign3x4(float3x4 m)
{
    return dot(m[0].xyz, cross(m[1].xyz, m[2].xyz)) < 0.0 ? -1.0 : 1.0;
}

// Signed cofactor of the upper-left 3x3 of objToWorld: preserves outward normal direction under both
// non-uniform scale and negative-determinant (mirrored) transforms.
public float3x3 RtNormalMatrix3x4(float3x4 m)
{
    float3 r0 = m[0].xyz;
    float3 r1 = m[1].xyz;
    float3 r2 = m[2].xyz;
    float3 c0 = cross(r1, r2);
    float s = dot(r0, c0) < 0.0 ? -1.0 : 1.0;
    return float3x3(c0 * s, cross(r2, r0) * s, cross(r0, r1) * s);
}

// Transforms an object-space normal using the cofactor of the upper-left 3x3 of objToWorld,
// staying accurate under non-uniform scale.
public float3 RtTransformNormal3x4(float3 n, float3x4 m)
{
    float3 tn = mul(RtNormalMatrix3x4(m), n);
    float lenSq = dot(tn, tn);
    return lenSq > 1e-12 ? tn * rsqrt(lenSq) : float3(0.0, 1.0, 0.0);
}

// Reconstructs interpolated world-space position and smooth shading normal from any RtGeometryRecord hit.
public float3 RtInterpolateHitNormal(
    RtGeometryRecord rec,
    uint primId,
    float2 bary,
    float3x4 objToWorld,
    out float3 worldPos)
{
    float3 w = float3(1.0 - bary.x - bary.y, bary.x, bary.y);
    uint3 tri = LoadRtTriangleIndices(rec, primId);

    float3 localPos;
    float3 localN;
    if (RtRecordKind(rec) == RT_KIND_MESH_POOL && rec.AttributeAddr != 0ull)
    {
        float3 p0 = LoadRtMeshPoolPosition(rec, tri.x);
        float3 p1 = LoadRtMeshPoolPosition(rec, tri.y);
        float3 p2 = LoadRtMeshPoolPosition(rec, tri.z);
        localPos = p0 * w.x + p1 * w.y + p2 * w.z;

        float3 n0 = LoadRtMeshPoolNormal(rec, tri.x);
        float3 n1 = LoadRtMeshPoolNormal(rec, tri.y);
        float3 n2 = LoadRtMeshPoolNormal(rec, tri.z);
        localN = n0 * w.x + n1 * w.y + n2 * w.z;
    }
    else
    {
        float3 p0, p1, p2, n0, n1, n2;
        LoadRtVertexPosNormal(rec, tri.x, p0, n0);
        LoadRtVertexPosNormal(rec, tri.y, p1, n1);
        LoadRtVertexPosNormal(rec, tri.z, p2, n2);
        localPos = p0 * w.x + p1 * w.y + p2 * w.z;
        localN = n0 * w.x + n1 * w.y + n2 * w.z;
    }

    worldPos = RtTransformPoint3x4(localPos, objToWorld);
    return RtTransformNormal3x4(localN, objToWorld);
}

// Reconstructs interpolated texture coordinates from any RtGeometryRecord hit.
public float2 RtInterpolateHitUV(RtGeometryRecord rec, uint primId, float2 bary)
{
    float3 w = float3(1.0 - bary.x - bary.y, bary.x, bary.y);
    uint3 tri = LoadRtTriangleIndices(rec, primId);

    if (RtRecordKind(rec) == RT_KIND_MESH_POOL && rec.AttributeAddr != 0ull)
    {
        float2 u0 = LoadRtMeshPoolUV(rec, tri.x);
        float2 u1 = LoadRtMeshPoolUV(rec, tri.y);
        float2 u2 = LoadRtMeshPoolUV(rec, tri.z);
        return u0 * w.x + u1 * w.y + u2 * w.z;
    }

    float2 u0 = LoadRtVertexUV(rec, tri.x);
    float2 u1 = LoadRtVertexUV(rec, tri.y);
    float2 u2 = LoadRtVertexUV(rec, tri.z);
    return u0 * w.x + u1 * w.y + u2 * w.z;
}
