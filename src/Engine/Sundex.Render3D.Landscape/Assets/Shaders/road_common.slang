// What the depth and forward passes of paved roads share: the vertices of RoadMesh and what stands on a road.
module road_common;

import sundex;
import r3d_common;

public static const uint PartRoadway = 0u;
public static const uint PartCurb = 1u;
public static const uint PartSidewalk = 2u;
public static const uint PartYieldingRoadway = 3u;
public static const uint PartRail = 4u;
public static const uint PartConcrete = 5u;
public static const uint PartSteel = 6u;
public static const uint PartStone = 7u;
public static const uint PartWood = 8u;
public static const float ArchRing = 100.0;

public struct RoadVertexIn
{
    [[vk::location(0)]] public float4 PositionAlong : POSITION;
    [[vk::location(1)]] public float4 NormalSide : NORMAL;
    [[vk::location(2)]] public float4 DirectionPartExtra : TEXCOORD0;
    [[vk::location(3)]] public float2 EdgeLines : TEXCOORD1;
};

public float4 roadClipPosition(float3 position)
{
    float4 clip = ViewClip(position);
    // Distant terrain is too coarse to dip under a road, so the road draws as if it were a little closer.
    float distance = length(position - Frame.CameraPosNear.xyz);
    clip.z *= 1.0 + 0.012 * smoothstep(60.0, 400.0, distance);
    return clip;
}

public struct RoadTextures
{
    public uint Color;  // bindless index plus one, like the others; alpha is height, cracks for asphalt, or opacity
    public uint Normal;
    public uint Orm;    // 0 uses Roughness
    public uint Height; // dedicated height map (custom ground materials); 0 reads Color.a when HeightDepth > 0
    public float Tile;  // metres
    public float HeightDepth; // metres of relief for POM & self-shadowing
    public float NormalScale;
    public float Roughness;
    public float3 Tint;
    public float Pad;
};

public struct RoadUniforms
{
    public float Length;
    public uint LaneCount;
    public uint Flags;
    public float RailGauge; // 0 without rails
    public float Wear;
    public float Season;
    public float Wet;
    public float SnowLine;
    public RoadTextures Road, Sidewalk, Curb, Gravel, Manhole, Drain;
    public float4 LevelBounds;
    public uint LevelFlags;
    public int Seed;
    public uint Features;
    public float MaxTerrainHeight;
    public float StartTaper;  // how long the lanes take to get to where they are at the road's ends; 0 for none
    public float FinishTaper;
    public float Pad0, Pad1;
    public float4 LeftEdge;   // of the first lane: along the road, at its start and at its end
    public float4 Lanes[16];  // the right edge of each as LeftEdge, and what it is
};

public struct RoadDetailGpu
{
    public float Along;
    public float Side;
    public float Size;
    public float Depth;
    public float Cos;
    public float Sin;
    public float Stretch;
    public float Seed;
    public uint Kind;
    public uint Pad0, Pad1, Pad2;
};

public static const uint DetailPothole = 0u;
public static const uint DetailPatch = 1u;
public static const uint DetailCracks = 2u;
public static const uint DetailStain = 3u;
public static const uint DetailManhole = 4u;
public static const uint DetailDrain = 5u;
public static const uint DetailCrosswalk = 6u;

// (side, along) in the detail's own directions and in units of its size.
public float2 detailLocal(RoadDetailGpu d, float2 at)
{
    float2 o = at - float2(d.Side, d.Along);
    return float2(o.x * d.Cos + o.y * d.Sin, (o.y * d.Cos - o.x * d.Sin) / max(d.Stretch, 0.1)) / d.Size;
}

// How far into a pothole a point is: 0 at its rim, 1 on its floor and below 0 outside. As RoadPath.PotholeDepth.
public float potholeInside(RoadDetailGpu d, float2 at)
{
    float2 local = detailLocal(d, at);
    float r = length(local);
    if (r > 1.6) return -1.0;
    float angle = atan2(local.y, local.x);
    float rim = 1.0 + 0.12 * sin(2.0 * angle + d.Seed * 6.283) + 0.08 * sin(3.0 * angle + d.Seed * 17.1)
              + 0.06 * sin(5.0 * angle + d.Seed * 31.7);
    return (1.0 - r / rim) / 0.45;
}
