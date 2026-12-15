// Importance-sampled GGX specular cubemap prefilter from 6 flat HDR faces into a target mip buffer.
static const float Pi = 3.14159265359;

struct PrefilterPush
{
    uint SrcSize;
    uint DstSize;
    float Roughness;
    uint SampleCount;
};
[[vk::push_constant]] ConstantBuffer<PrefilterPush> Push;
[[vk::binding(2, 0)]] StructuredBuffer<float4> SrcFaces;
[[vk::binding(3, 0)]] RWStructuredBuffer<float4> DstMip;

float3 FaceUvToDir(uint face, float u, float v)
{
    switch (face)
    {
    case 0u: return normalize(float3( 1.0, -v, -u));
    case 1u: return normalize(float3(-1.0, -v,  u));
    case 2u: return normalize(float3( u,  1.0,  v));
    case 3u: return normalize(float3( u, -1.0, -v));
    case 4u: return normalize(float3( u, -v,  1.0));
    default: return normalize(float3(-u, -v, -1.0));
    }
}

float3 SampleSrcCube(float3 dir)
{
    float3 a = abs(dir);
    uint face;
    float ma, sc, tc;
    if (a.x >= a.y && a.x >= a.z)
    {
        ma = a.x;
        if (dir.x >= 0.0) { face = 0u; sc = -dir.z; tc = -dir.y; }
        else              { face = 1u; sc =  dir.z; tc = -dir.y; }
    }
    else if (a.y >= a.x && a.y >= a.z)
    {
        ma = a.y;
        if (dir.y >= 0.0) { face = 2u; sc =  dir.x; tc =  dir.z; }
        else              { face = 3u; sc =  dir.x; tc = -dir.z; }
    }
    else
    {
        ma = a.z;
        if (dir.z >= 0.0) { face = 4u; sc =  dir.x; tc = -dir.y; }
        else              { face = 5u; sc = -dir.x; tc = -dir.y; }
    }
    float u = saturate((sc / max(ma, 1e-6)) * 0.5 + 0.5);
    float v = saturate((tc / max(ma, 1e-6)) * 0.5 + 0.5);
    float fx = u * float(Push.SrcSize) - 0.5;
    float fy = v * float(Push.SrcSize) - 0.5;
    int x0 = clamp(int(floor(fx)), 0, int(Push.SrcSize) - 1);
    int y0 = clamp(int(floor(fy)), 0, int(Push.SrcSize) - 1);
    int x1 = min(x0 + 1, int(Push.SrcSize) - 1);
    int y1 = min(y0 + 1, int(Push.SrcSize) - 1);
    float tx = saturate(fx - float(x0));
    float ty = saturate(fy - float(y0));
    uint baseIdx = face * Push.SrcSize * Push.SrcSize;
    float3 c00 = SrcFaces[baseIdx + uint(y0) * Push.SrcSize + uint(x0)].rgb;
    float3 c10 = SrcFaces[baseIdx + uint(y0) * Push.SrcSize + uint(x1)].rgb;
    float3 c01 = SrcFaces[baseIdx + uint(y1) * Push.SrcSize + uint(x0)].rgb;
    float3 c11 = SrcFaces[baseIdx + uint(y1) * Push.SrcSize + uint(x1)].rgb;
    return lerp(lerp(c00, c10, tx), lerp(c01, c11, tx), ty);
}

float RadicalInverseVdc(uint bits)
{
    bits = (bits << 16u) | (bits >> 16u);
    bits = ((bits & 0x55555555u) << 1u) | ((bits & 0xAAAAAAAAu) >> 1u);
    bits = ((bits & 0x33333333u) << 2u) | ((bits & 0xCCCCCCCCu) >> 2u);
    bits = ((bits & 0x0F0F0F0Fu) << 4u) | ((bits & 0xF0F0F0F0u) >> 4u);
    bits = ((bits & 0x00FF00FFu) << 8u) | ((bits & 0xFF00FF00u) >> 8u);
    return float(bits) * 2.3283064365386963e-10;
}

float3 ImportanceSampleGgx(float2 xi, float3 N, float roughness)
{
    float a = roughness * roughness;
    float phi = 2.0 * Pi * xi.x;
    float cosTheta = sqrt((1.0 - xi.y) / max(1.0 + (a * a - 1.0) * xi.y, 1e-6));
    float sinTheta = sqrt(saturate(1.0 - cosTheta * cosTheta));
    float3 H = float3(cos(phi) * sinTheta, sin(phi) * sinTheta, cosTheta);
    float3 up = abs(N.z) < 0.999 ? float3(0.0, 0.0, 1.0) : float3(1.0, 0.0, 0.0);
    float3 tangent = normalize(cross(up, N));
    float3 bitangent = cross(N, tangent);
    return normalize(tangent * H.x + bitangent * H.y + N * H.z);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.DstSize || tid.y >= Push.DstSize || tid.z >= 6u) return;
    float u = ((float(tid.x) + 0.5) / float(Push.DstSize)) * 2.0 - 1.0;
    float v = ((float(tid.y) + 0.5) / float(Push.DstSize)) * 2.0 - 1.0;
    float3 N = FaceUvToDir(tid.z, u, v);

    float3 result;
    if (Push.Roughness <= 0.001)
    {
        result = SampleSrcCube(N);
    }
    else
    {
        float3 accum = float3(0.0);
        float totalW = 0.0;
        uint count = max(Push.SampleCount, 1u);
        for (uint i = 0u; i < count; i++)
        {
            float2 xi = float2(float(i) / float(count), RadicalInverseVdc(i));
            float3 H = ImportanceSampleGgx(xi, N, Push.Roughness);
            float3 L = normalize(2.0 * dot(N, H) * H - N);
            float ndotl = max(dot(N, L), 0.0);
            if (ndotl > 0.0)
            {
                accum += SampleSrcCube(L) * ndotl;
                totalW += ndotl;
            }
        }
        result = accum / max(totalW, 1e-5);
    }

    uint dstIdx = (tid.z * Push.DstSize + tid.y) * Push.DstSize + tid.x;
    DstMip[dstIdx] = float4(result, 1.0);
}
