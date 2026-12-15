// GPU compute linear-blend skinning pass.
// Reads immutable bind-pose positions/attributes/joints/weights and per-frame 3x4 joint skin matrices,
// saves previous skinned positions for exact skeletal motion vectors (TAA/FSR3), and writes deformed
// positions and re-encoded octahedral normal/tangent attributes directly into MeshPool's vertex region.

struct SkinMatrix
{
    float4 Row0;
    float4 Row1;
    float4 Row2;
};

struct SkinPush
{
    uint VertexCount;
    uint DstFirstVertex;
    uint JointOffset;
    uint FirstFrame;
};
[[vk::push_constant]] ConstantBuffer<SkinPush> Push;

[[vk::binding(2, 0)]] RWStructuredBuffer<float> OutPositions;
[[vk::binding(3, 0)]] RWStructuredBuffer<uint4> OutAttributes;
[[vk::binding(4, 0)]] RWStructuredBuffer<float> OutPrevPositions;
[[vk::binding(5, 0)]] StructuredBuffer<SkinMatrix> JointPalette;
[[vk::binding(6, 0)]] StructuredBuffer<float> BindPositions;
[[vk::binding(7, 0)]] StructuredBuffer<uint4> BindAttributes;
[[vk::binding(8, 0)]] StructuredBuffer<uint2> BindJoints;
[[vk::binding(9, 0)]] StructuredBuffer<uint> BindWeights;

float3 DecodeOctahedral(uint packed)
{
    float2 e = max(float2(float(int(packed << 16) >> 16), float(int(packed) >> 16)) / 32767.0, -1.0);
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    if (n.z < 0.0)
        n.xy = (1.0 - abs(n.yx)) * select(n.xy >= 0.0, float2(1.0), float2(-1.0));
    return normalize(n);
}

uint EncodeOctahedral(float3 v)
{
    float len = length(v);
    v = len > 1e-8 ? v / len : float3(0.0, 0.0, 1.0);
    float invSum = 1.0 / max(abs(v.x) + abs(v.y) + abs(v.z), 1e-8);
    float2 o = v.xy * invSum;
    if (v.z < 0.0)
        o = (1.0 - abs(o.yx)) * select(o >= 0.0, float2(1.0), float2(-1.0));
    int2 q = clamp(int2(round(o * 32767.0)), int2(-32767), int2(32767));
    return (uint(q.x) & 0xFFFFu) | ((uint(q.y) & 0xFFFFu) << 16u);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint v = tid.x;
    if (v >= Push.VertexCount) return;

    uint2 jPacked = BindJoints[v];
    uint j0 = Push.JointOffset + (jPacked.x & 0xFFFFu);
    uint j1 = Push.JointOffset + (jPacked.x >> 16u);
    uint j2 = Push.JointOffset + (jPacked.y & 0xFFFFu);
    uint j3 = Push.JointOffset + (jPacked.y >> 16u);

    uint wPacked = BindWeights[v];
    float w0 = float(wPacked & 0xFFu) * (1.0 / 255.0);
    float w1 = float((wPacked >> 8u) & 0xFFu) * (1.0 / 255.0);
    float w2 = float((wPacked >> 16u) & 0xFFu) * (1.0 / 255.0);
    float w3 = float((wPacked >> 24u) & 0xFFu) * (1.0 / 255.0);

    SkinMatrix m0 = JointPalette[j0];
    SkinMatrix m1 = JointPalette[j1];
    SkinMatrix m2 = JointPalette[j2];
    SkinMatrix m3 = JointPalette[j3];

    float4 r0 = m0.Row0 * w0 + m1.Row0 * w1 + m2.Row0 * w2 + m3.Row0 * w3;
    float4 r1 = m0.Row1 * w0 + m1.Row1 * w1 + m2.Row1 * w2 + m3.Row1 * w3;
    float4 r2 = m0.Row2 * w0 + m1.Row2 * w1 + m2.Row2 * w2 + m3.Row2 * w3;

    uint srcBase = v * 3u;
    float4 bindPos = float4(BindPositions[srcBase + 0u], BindPositions[srcBase + 1u], BindPositions[srcBase + 2u], 1.0);
    float3 skinnedPos = float3(dot(bindPos, r0), dot(bindPos, r1), dot(bindPos, r2));

    uint dstVert = Push.DstFirstVertex + v;
    uint dstBase = dstVert * 3u;

    if (Push.FirstFrame != 0u)
    {
        OutPrevPositions[dstBase + 0u] = skinnedPos.x;
        OutPrevPositions[dstBase + 1u] = skinnedPos.y;
        OutPrevPositions[dstBase + 2u] = skinnedPos.z;
    }
    else
    {
        OutPrevPositions[dstBase + 0u] = OutPositions[dstBase + 0u];
        OutPrevPositions[dstBase + 1u] = OutPositions[dstBase + 1u];
        OutPrevPositions[dstBase + 2u] = OutPositions[dstBase + 2u];
    }

    OutPositions[dstBase + 0u] = skinnedPos.x;
    OutPositions[dstBase + 1u] = skinnedPos.y;
    OutPositions[dstBase + 2u] = skinnedPos.z;

    uint4 bindAttr = BindAttributes[v];
    float3 bindNormal = DecodeOctahedral(bindAttr.x);
    float3 bindTangent = DecodeOctahedral(bindAttr.y);

    // Cofactor of the blended 3x3 skinning matrix keeps normals orthogonal under non-uniform bone scale.
    float3 c0 = cross(r1.xyz, r2.xyz);
    float3 c1 = cross(r2.xyz, r0.xyz);
    float3 c2 = cross(r0.xyz, r1.xyz);
    float3 skinnedNormal = float3(dot(bindNormal, c0), dot(bindNormal, c1), dot(bindNormal, c2));
    float nLen = length(skinnedNormal);
    skinnedNormal = nLen > 1e-8 ? skinnedNormal / nLen : float3(0.0, 1.0, 0.0);

    float3 skinnedTangent = float3(dot(bindTangent, r0.xyz), dot(bindTangent, r1.xyz), dot(bindTangent, r2.xyz));
    skinnedTangent -= skinnedNormal * dot(skinnedNormal, skinnedTangent);
    float tLen = length(skinnedTangent);
    if (tLen > 1e-8)
    {
        skinnedTangent /= tLen;
    }
    else
    {
        float3 up = abs(skinnedNormal.y) < 0.99 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
        skinnedTangent = normalize(cross(up, skinnedNormal));
    }

    OutAttributes[dstVert] = uint4(
        EncodeOctahedral(skinnedNormal),
        EncodeOctahedral(skinnedTangent),
        bindAttr.z,
        bindAttr.w);
}
