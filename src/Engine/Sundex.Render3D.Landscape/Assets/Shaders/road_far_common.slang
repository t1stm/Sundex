// What the depth and forward passes of FarRoads share.
module road_far_common;

import sundex;
import r3d_common;

public struct FarRoadVertexIn
{
    [[vk::location(0)]] public float4 PositionTexture : POSITION; // w = bindless index plus one, or 0
    [[vk::location(1)]] public float4 TintRoughness : COLOR0;
};

public float4 farRoadClipPosition(float3 position)
{
    // As roadClipPosition, but behind what that draws.
    float4 clip = ViewClip(position);
    clip.z *= 1.010;
    return clip;
}

struct FarRoadPush
{
    float From; // closer than this the road's own mesh is there, or the painted ground
};

[[vk::push_constant]] ConstantBuffer<FarRoadPush> FarRoads;

public void hideNear(float3 position)
{
    if (length(position.xz - Frame.CameraPosNear.xz) < FarRoads.From) discard;
}
