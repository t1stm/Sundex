module perimeter_shrubs;

import r3d_common;
import tree_common;

public struct ShrubInstance
{
    public float3 Position;
    public uint Seed;
};

public static const uint ShrubVertices = 36u;
public static const uint ShrubTriangles = 60u;

public float shrubScale(ShrubInstance shrub)
{
    float width = 0.64 + 0.49 * float(shrub.Seed & 255u) / 255.0;
    float dist = length(shrub.Position - Frame.CameraPosNear.xyz);
    float projectedRadius = ProjectRadiusPx(shrub.Position, width, Frame.CameraPosNear.xyz, Frame.ScreenProj);
    return width * (1.0 - smoothstep(115.0, 168.0, dist)) * smoothstep(1.0, 3.0, projectedRadius);
}

public float3 shrubVertex(ShrubInstance shrub, float scale, uint vertex, out float3 normal, out float height)
{
    uint lobe = vertex / 12u;
    uint local = vertex % 12u;
    float phase = float((shrub.Seed >> 8u) & 255u) * (TwoPi / 256.0);
    float axis = phase + float(lobe) * 2.4;
    float2 center = lobe == 0u ? float2(0.0) : float2(cos(axis), sin(axis)) * (0.50 + 0.08 * float(lobe));
    float lobeWidth = lobe == 0u ? 0.59 : 0.47;
    float lobeHeight = lobe == 0u ? 1.10 : 0.79 + 0.09 * float(lobe);

    float3 p;
    if (local == 0u || local == 11u)
    {
        height = local == 0u ? 0.0 : 1.0;
        p = float3(center.x, lerp(-0.15, lobeHeight, height), center.y);
        normal = float3(0.0, local == 0u ? -1.0 : 1.0, 0.0);
    }
    else
    {
        bool upper = local >= 6u;
        uint side = (local - 1u) % 5u;
        float angle = axis + float(side) * (TwoPi / 5.0) + (upper ? 0.18 : -0.02);
        float2 radial = float2(cos(angle), sin(angle));
        float jitter = float(HashU32(shrub.Seed + vertex * 977u) & 255u) * (1.0 / 255.0);
        height = (upper ? 0.66 : 0.27) + (jitter - 0.5) * 0.10;
        float2 rim = center + radial * lobeWidth * (upper ? 0.88 : 1.0) * (0.87 + jitter * 0.22);
        p = float3(rim.x, height * lobeHeight, rim.y);
        normal = normalize(float3(radial.x, upper ? 0.45 : -0.24, radial.y));
    }
    return shrub.Position + p * scale;
}

public uint3 shrubTriangle(uint triangle)
{
    uint first = (triangle / 20u) * 12u;
    uint local = triangle % 20u;
    if (local < 5u) return first + uint3(0u, 1u + local, 1u + (local + 1u) % 5u);
    if (local >= 15u) return first + uint3(11u, 6u + (local - 14u) % 5u, 6u + local - 15u);
    uint side = (local - 5u) / 2u;
    uint a = 1u + side;
    uint b = 1u + (side + 1u) % 5u;
    return ((local - 5u) & 1u) == 0u ? first + uint3(a, a + 5u, b) : first + uint3(b, a + 5u, b + 5u);
}
