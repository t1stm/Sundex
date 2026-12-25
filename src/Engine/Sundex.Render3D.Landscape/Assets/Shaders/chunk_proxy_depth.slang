// Distant chunk aggregate proxy — Depth pass.
// Renders LOD3+ chunks past the grass screen-footprint cutoff as a single batched mesh draw
// (4 sub-tiles of 8x8 quads = 16x16 conforming canopy shell per 32m chunk, zero per-patch buffers).
import sundex;
import r3d_common;
import world_terrain;
import grass_common;
import seasons;

public struct ChunkProxyDraw
{
    public float4 originAndLayer; // xy = chunk origin XZ, z = chunkSize (32), w = VRAM array layer
    public float4 params;         // x = lod2StartFade, y = lod2Cutoff, z = canopyOccupancy, w = unused
};

[[vk::binding(10, 0)]] StructuredBuffer<ChunkProxyDraw> Proxies;
[[vk::binding(11, 0)]] ConstantBuffer<GrassDrawUniforms> DrawInfo;
[[vk::binding(15, 0)]] Sampler2DArray SplatAtlas;
[[vk::binding(16, 0)]] Sampler2DArray WorldHeight;
[[vk::binding(17, 0)]] Sampler2DArray ProxyAtlas;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;

struct ProxyDepthVertex
{
    float4 Pos : SV_Position;
    float Cover : TEXCOORD0;
#ifndef DEPTH_ONLY
    float3 Normal : TEXCOORD1;
    float3 WorldPos : TEXCOORD2;
#endif
};

static const uint TileCells = 8u;
static const uint TileVertsSide = 9u; // 81 verts, 128 tris per sub-tile (4 sub-tiles per chunk)

ProxyDepthVertex proxyVertex(uint group, uint lane)
{
    uint subTile = group & 15u;
    ChunkProxyDraw p = Proxies[group >> 4u];
    float chunkSize = p.originAndLayer.z;
    float layer = p.originAndLayer.w;
    uint tileOx = (subTile & 3u) * TileCells;
    uint tileOz = (subTile >> 2u) * TileCells;

    uint lx = lane % TileVertsSide;
    uint lz = lane / TileVertsSide;
    float2 uv = float2(float(tileOx + lx), float(tileOz + lz)) * (1.0 / 32.0);
    float2 worldXZ = p.originAndLayer.xy + uv * chunkSize;

    float3 n;
    float cover;
    float3 worldPos = groundedProxyVertex(worldXZ, Frame.CameraPosNear.xyz, uv, layer, p.params.xy,
        DrawInfo, WorldHeight, SplatAtlas, VistaAtlas, ProxyAtlas, n, cover);

    ProxyDepthVertex o;
    o.Pos = ViewClip(worldPos);
    o.Cover = cover;
#ifndef DEPTH_ONLY
    o.Normal = n;
    o.WorldPos = worldPos;
#endif
    return o;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(128, 1, 1)]
void meshMain(
    uint3 groupId : SV_GroupID,
    uint gtid : SV_GroupIndex,
    OutputVertices<ProxyDepthVertex, 81> verts,
    OutputIndices<uint3, 128> tris)
{
    uint chunkIdx = groupId.x >> 4u;
    if (chunkIdx >= DrawInfo.counts.x)
    {
        SetMeshOutputCounts(0u, 0u);
        return;
    }

    SetMeshOutputCounts(81u, 128u);
    if (gtid < 81u) verts[gtid] = proxyVertex(groupId.x, gtid);

    uint quad = gtid >> 1u;
    uint qx = quad & 7u;
    uint qz = quad >> 3u;
    uint a = qz * TileVertsSide + qx;
    uint b = a + 1u;
    uint c = a + TileVertsSide;
    uint d = c + 1u;
    // Counter-clockwise seen from above (matching World terrain winding).
    tris[gtid] = (gtid & 1u) == 0u ? uint3(c, d, b) : uint3(c, b, a);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
ProxyDepthVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    return proxyVertex(group, vertex);
}

#ifdef DEPTH_ONLY
[shader("fragment")]
void fragmentMain(ProxyDepthVertex i)
{
    if (!proxyCoversPixel(i.Pos.xy, i.Cover, DrawInfo.vistaFeatures)) discard;
}
#else
[shader("fragment")]
float4 fragmentMain(ProxyDepthVertex i) : SV_Target0
{
    if (!proxyCoversPixel(i.Pos.xy, i.Cover, DrawInfo.vistaFeatures)) discard;
    float3 n = normalize(i.Normal);
    float snowCover = seasonGroundSnowCover(DrawInfo.seasonParams.x, i.WorldPos.y, n.y, 0.0, 0.5, DrawInfo.seasonParams.w);
    return float4(n, lerp(0.90, 0.65, snowCover));
}
#endif
