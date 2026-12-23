// What the passes of GpuBuildings share.
module building_common;

import sundex;
import r3d_common;

// As RtVertex.
public struct BuildingVertexIn
{
    [[vk::location(0)]] public float3 Position : POSITION;
    [[vk::location(1)]] public uint3 NormalUvTint : TEXCOORD0;
};

// As GpuBuildings.BoxGpu.
public struct BuildingBox
{
    public float X, Bottom, Z, Top;
    public float HalfX, HalfZ, Angle;
    public uint Tints;
};

public struct BuildingPoint
{
    public float3 Position;
    public float3 Normal;
    public float3 Color;
};

public float3 buildingColor(uint root)
{
    float3 tint = float3(root & 255u, (root >> 8) & 255u, (root >> 16) & 255u) / 255.0;
    return tint * tint;
}

public BuildingPoint buildingPoint(BuildingVertexIn v)
{
    BuildingPoint p;
    p.Position = v.Position;
    p.Normal = DecodeOctahedral(v.NormalUvTint.x);
    p.Color = buildingColor(v.NormalUvTint.z);
    return p;
}

// One of the 30 vertices of a box, which has no floor.
public BuildingPoint buildingBoxPoint(BuildingBox b, uint vertex)
{
    static const uint wallCorners[6] = { 0u, 2u, 1u, 1u, 2u, 3u }; // bit 0 = the wall's end, bit 1 = its top
    static const uint roofCorners[6] = { 0u, 2u, 1u, 0u, 3u, 2u };
    uint face = vertex / 6u;
    uint corner = vertex % 6u;
    float2 local, side = float2(0.0);
    float height = b.Top;
    if (face < 4u)
    {
        side = face == 0u ? float2(1.0, 0.0) : face == 1u ? float2(0.0, 1.0) : face == 2u ? float2(-1.0, 0.0) : float2(0.0, -1.0);
        uint at = wallCorners[corner];
        local = side + float2(-side.y, side.x) * ((at & 1u) != 0u ? 1.0 : -1.0);
        if ((at & 2u) == 0u) height = b.Bottom;
    }
    else
    {
        uint at = roofCorners[corner];
        local = float2(at == 1u || at == 2u ? 1.0 : -1.0, at >= 2u ? 1.0 : -1.0);
    }
    float2 along = float2(cos(b.Angle), sin(b.Angle));
    float2 across = float2(-along.y, along.x);
    float2 middle = float2(b.X, b.Z);

    // Those too small to see are left out, and those past the edge of the ground, which is a square around the camera.
    float size = max(max(b.HalfX, b.HalfZ) * 2.0, b.Top - b.Bottom);
    float3 away = float3(b.X, b.Top, b.Z) - Frame.CameraPosNear.xyz;
    if (size < 0.0014 * length(away) || max(abs(away.x), abs(away.z)) > 15900.0) local = float2(0.0);

    float2 xz = middle + along * local.x * b.HalfX + across * local.y * b.HalfZ;
    float2 facing = along * side.x + across * side.y;
    BuildingPoint p;
    p.Position = float3(xz.x, height, xz.y);
    p.Normal = face < 4u ? float3(facing.x, 0.0, facing.y) : float3(0.0, 1.0, 0.0);
    uint tint = (face < 4u ? b.Tints : b.Tints >> 8) & 255u;
    p.Color = buildingColor(tint * 0x010101u - (face < 4u ? 0x060000u : 0u));
    return p;
}
