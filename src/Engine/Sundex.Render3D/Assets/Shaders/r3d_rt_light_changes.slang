// Where lamps moved, switched or changed colour a moment ago. Light remembered from before is wrong there, so the radiance
// cache and the denoiser take in new light faster. Filled by LightChanges.cs.
module r3d_rt_light_changes;

public static const uint RT_MAX_LIGHT_CHANGES = 16u;

public struct RtLightChange
{
    public float4 PosRadius;
    public float4 DirCosOuter; // unit direction and the cosine of the half angle, or -2 for a point light
    public float4 Trusted;     // x = how many seconds of light from since the change there is, below 0 just after a jump
};

public struct RtLightChanges
{
    public uint4 Count; // x
    public RtLightChange Items[RT_MAX_LIGHT_CHANGES];
};

// Distance to the space that the light can reach, 0 or less inside.
float RtLightChangeDistance(RtLightChange c, float3 p)
{
    float3 d = p - c.PosRadius.xyz;
    float lenSq = dot(d, d);
    float len = sqrt(lenSq);
    float outside = len - c.PosRadius.w;
    float cosO = c.DirCosOuter.w;
    if (cosO > -1.0)
    {
        float sinO = sqrt(max(1.0 - cosO * cosO, 0.0));
        float along = dot(d, c.DirCosOuter.xyz);
        float across = sqrt(max(lenSq - along * along, 0.0));
        float cone = along * cosO + across * sinO > 0.0 ? across * cosO - along * sinO : len;
        outside = max(outside, cone);
    }
    return outside;
}

// Whether p is within margin meters of the light of a lamp that just changed.
public bool RtLightChangeNear(ConstantBuffer<RtLightChanges> changes, float3 p, float margin)
{
    for (uint i = 0u; i < changes.Count.x; i++)
        if (RtLightChangeDistance(changes.Items[i], p) < margin) return true;
    return false;
}

// How many frames of remembered light still hold at p. Light bounces, so this reaches margin meters further than a lamp
// does, fully up to half of that.
public float RtLightChangeFrames(ConstantBuffer<RtLightChanges> changes, float3 p, float margin, float frameSeconds)
{
    float frames = 1e6;
    for (uint i = 0u; i < changes.Count.x; i++)
    {
        float near = saturate(2.0 - 2.0 * RtLightChangeDistance(changes.Items[i], p) / margin);
        frames = min(frames, max(1.0 + changes.Items[i].Trusted.x / frameSeconds, 1.0) / max(near, 1e-6));
    }
    return frames;
}
