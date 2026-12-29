// The relief of walls and other objects: patches of their surface, divided more finely the closer they are, that stand out
// as the material's height texture says. They lie on the surface that the object itself draws, which shows where they end.
module wall_relief;

import sundex;
import sundex_bindless;
import r3d_common;
import r3d_occlusion;

// As in GpuWallRelief.
public struct ReliefPatch
{
    public float4 Position[3]; // w = u
    public float4 Normal[3];   // w = v
    public float4 Tangent[3];
    public uint   Material;
    public uint   HeightTex;
    public float  Depth;
    public float  Length;
    public uint   Borders; // bits 0 to 2 for the sides across from the corners, 3 to 5 for the corners
    public float  Reach;
    public float  UvPerMetre;
    public float  Pad;
};

[[vk::binding(10, 0)]] public StructuredBuffer<ReliefPatch> ReliefPatches;
[[vk::binding(11, 0)]] public StructuredBuffer<uint2> ReliefPieces; // the patch, and where on it

public static const uint PieceSides = 8u;
public static const uint PieceVertices = 45u;
public static const uint PieceTriangles = 64u;

static const float Detail = 0.009;
static const float Finest = 0.016;
static const float BorderWidth = 0.04;

public struct ReliefVertex
{
    public float3 Position;
    public float3 Normal;
    public float4 Tangent;
    public float2 Uv;
};

// The patch at `at`, in steps of 1/sides from its first corner to the second and third.
ReliefVertex reliefPoint(ReliefPatch p, int2 at, float sides)
{
    float2 bc = float2(at) / sides;
    float3 share = float3(1.0 - bc.x - bc.y, bc);
    ReliefVertex v;
    precise float3 base = p.Position[0].xyz * share.x + p.Position[1].xyz * share.y + p.Position[2].xyz * share.z;
    v.Uv = float2(p.Position[0].w, p.Normal[0].w) * share.x + float2(p.Position[1].w, p.Normal[1].w) * share.y + float2(p.Position[2].w, p.Normal[2].w) * share.z;
    v.Normal = normalize(p.Normal[0].xyz * share.x + p.Normal[1].xyz * share.y + p.Normal[2].xyz * share.z);
    v.Tangent = float4(p.Tangent[0].xyz * share.x + p.Tangent[1].xyz * share.y + p.Tangent[2].xyz * share.z, p.Tangent[0].w);

    // It goes back to the surface where that ends, so that corners stay closed.
    float3 sideLengths = float3(length(p.Position[2].xyz - p.Position[1].xyz), length(p.Position[0].xyz - p.Position[2].xyz), length(p.Position[1].xyz - p.Position[0].xyz));
    float area = length(cross(p.Position[1].xyz - p.Position[0].xyz, p.Position[2].xyz - p.Position[0].xyz));
    float inside = BorderWidth;
    for (uint i = 0u; i < 3u; i++)
    {
        if ((p.Borders & (1u << i)) != 0u) inside = min(inside, share[i] * area / max(sideLengths[i], 1e-5));
        if ((p.Borders & (8u << i)) != 0u) inside = min(inside, length(base - p.Position[i].xyz));
    }
    float distance = length(base - Frame.CameraPosNear.xyz);
    float fade = smoothstep(0.0, BorderWidth, inside) * (1.0 - smoothstep(0.65 * p.Reach, p.Reach, distance));
    float height = 0.0;
    if (fade > 0.0)
    {
        float footprint = max(distance * Detail, Finest * 0.5) * p.UvPerMetre;
        height = sxTextures[NonUniformResourceIndex(p.HeightTex - 1u)].SampleGrad(sxSamplers[RepeatSampler], v.Uv, float2(footprint, 0.0), float2(0.0, footprint)).r;
    }
    v.Position = base + v.Normal * (fade * (height * p.Depth + 0.001));
    return v;
}

public ReliefVertex reliefVertex(ReliefPatch p, uint place, uint index)
{
    int row = 0;
    int column = int(index);
    while (column > int(PieceSides) - row)
    {
        column -= int(PieceSides) - row + 1;
        row++;
    }
    int2 piece = int2(place & 0xFFu, (place >> 8u) & 0xFFu) * int(PieceSides);
    uint finer = (place >> 16u) & 0xFFu;
    int2 at = (place >> 24u) != 0u ? piece + int(PieceSides) - int2(column, row) : piece + int2(column, row);
    float sides = float(PieceSides << finer);
    ReliefVertex v = reliefPoint(p, at, sides);
    if (finer == 0u || all((at & 1) == 0)) return v;

    // Halfway along a triangle of the next coarser pieces, it moves onto that before they take over.
    float taken = 2.0 * p.Length / (sides * Detail); // how far away they do
    float slide = smoothstep(0.75 * taken, taken, length(v.Position - Frame.CameraPosNear.xyz));
    if (slide <= 0.0) return v;
    int2 along = all((at & 1) == 1) ? int2(1, -1) : at & 1;
    float3 coarse = 0.5 * (reliefPoint(p, at - along, sides).Position + reliefPoint(p, at + along, sides).Position);
    v.Position = lerp(v.Position, coarse, slide);
    return v;
}

public uint3 reliefTriangle(uint index)
{
    // Row r has 15 - 2r triangles, which point up and down in turn.
    uint row = 0u;
    while (index >= 2u * (PieceSides - row) - 1u)
    {
        index -= 2u * (PieceSides - row) - 1u;
        row++;
    }
    uint first = row * (PieceSides + 1u) - row * (row - 1u) / 2u + index / 2u;
    uint above = first + PieceSides - row + 1u;
    return (index & 1u) == 0u ? uint3(first, first + 1u, above) : uint3(first + 1u, above + 1u, above);
}

// Conservative world-space AABB test for a relief piece against a Hi-Z pyramid.
public bool ReliefPieceOccluded(uint group, Sampler2D hiz, float4x4 viewProj, float4 info)
{
    if (info.x <= 0.0) return false;
    uint2 piece = ReliefPieces[group];
    ReliefPatch p = ReliefPatches[piece.x];
    uint place = piece.y;
    float2 baseCell = float2(float(place & 0xFFu), float((place >> 8u) & 0xFFu));
    float step = 1.0 / float(1u << ((place >> 16u) & 0xFFu));
    bool turned = (place >> 24u) != 0u;
    float2 bc0 = (baseCell + (turned ? float2(1.0, 1.0) : float2(0.0, 0.0))) * step;
    float2 bc1 = (baseCell + (turned ? float2(0.0, 1.0) : float2(1.0, 0.0))) * step;
    float2 bc2 = (baseCell + (turned ? float2(1.0, 0.0) : float2(0.0, 1.0))) * step;
    float3 c0 = p.Position[0].xyz * (1.0 - bc0.x - bc0.y) + p.Position[1].xyz * bc0.x + p.Position[2].xyz * bc0.y;
    float3 c1 = p.Position[0].xyz * (1.0 - bc1.x - bc1.y) + p.Position[1].xyz * bc1.x + p.Position[2].xyz * bc1.y;
    float3 c2 = p.Position[0].xyz * (1.0 - bc2.x - bc2.y) + p.Position[1].xyz * bc2.x + p.Position[2].xyz * bc2.y;
    float pad = p.Depth + 0.01;
    float3 boxMin = min(c0, min(c1, c2)) - pad;
    float3 boxMax = max(c0, max(c1, c2)) + pad;
    return HiZOccludesBox(hiz, info, viewProj, boxMin, boxMax);
}
