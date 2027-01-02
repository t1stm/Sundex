// GPU instance culling. Each mode tests every instance and appends the survivors to a draw list: per batch
// (one mesh in one bucket) an instance counter and a run of instance IDs.
//   0: previously visible, instances visible last frame that are in the frustum.
//   1: newly visible, every instance against the frustum and the Hi-Z built from what mode 0 drew; records
//      visibility and appends the visible ones mode 0 didn't draw.
//   2: frustum only, for a shadow cascade.
//   3: frustum and Hi-Z, for transparent instances.
import r3d_shadow_receivers;

struct CullData
{
    float4x4 View;
    float4 Planes[6];
    float4 Proj;   // P00, P11, near plane, smallest instance to draw (SmallEnoughToSkip)
    float4 HiZ;    // width, height, mip count, how far off in metres a level of detail may be whatever its size on screen
    float4 LodCamera; // the main camera's position and P11, in every view
    ShadowReceivers Receivers;
};
[[vk::binding(8, 0)]] ConstantBuffer<CullData> Cull;

[[vk::binding(2, 0)]] StructuredBuffer<float4> Bounds;
[[vk::binding(3, 0)]] StructuredBuffer<uint> InstanceBatch;
[[vk::binding(4, 0)]] StructuredBuffer<uint4> Batches;   // first ID slot, next level's batch + 1, first meshlet, meshlets
[[vk::binding(5, 0)]] StructuredBuffer<uint> PrevVisible;
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> CurrVisible;
[[vk::binding(9, 0)]] RWStructuredBuffer<uint> InstanceIds;
[[vk::binding(10, 0)]] RWStructuredBuffer<uint> Counters;
[[vk::binding(11, 0)]] Sampler2D HiZ;
[[vk::binding(12, 0)]] RWStructuredBuffer<uint> Stats;  // tested, frustum culled, occlusion culled, previously visible drawn, newly visible drawn
[[vk::binding(13, 0)]] StructuredBuffer<float> LodSizes; // per batch, the smallest screen size it draws at; 0 for its last level
[[vk::binding(14, 0)]] StructuredBuffer<uint> Flags;     // low 23 bits: instanceId, bit 23: noShadow, high 8 bits: rayMask

[[vk::binding(15, 0)]] RWStructuredBuffer<uint> InstanceFrameMeta; // CullingPipeline3D.InstanceFrameMeta

// Whether to write InstanceFrameMeta: true only in the main view's opaque modes, 0 and 1, and only for the visibility buffer.
[SpecializationConstant] const bool WriteFrameMeta = false;

struct CullPush
{
    uint Mode;
    uint InstanceCount;
    uint Cascade;
};
[[vk::push_constant]] ConstantBuffer<CullPush> Push;

// Whether an instance is too small to show: in metres for a shadow cascade, whose texels all have the same size, and in
// halves of the screen's height for the camera.
bool SmallEnoughToSkip(float4 sphere)
{
    float size = Push.Mode == 2u ? sphere.w : sphere.w * Cull.Proj.y / max(length(sphere.xyz - Cull.LodCamera.xyz), 1e-3);
    return size < Cull.Proj.w;
}

bool InFrustum(float4 sphere)
{
    if (SmallEnoughToSkip(sphere)) return false;
    // The near plane is last; shadow cascades skip it so casters behind the light's near plane still cast.
    uint planes = Push.Mode == 2u ? 5u : 6u;
    for (uint p = 0u; p < planes; p++)
        if (dot(Cull.Planes[p].xyz, sphere.xyz) + Cull.Planes[p].w < -sphere.w) return false;
    return true;
}

// True when the sphere's nearest point lies behind the farthest depth under its screen footprint.
bool Occluded(float4 sphere)
{
    float3 v = mul(float4(sphere.xyz, 1.0), Cull.View).xyz;
    float r = sphere.w;
    float zNear = -v.z - r;
    float zFar = -v.z + r;
    float near = Cull.Proj.z;
    if (zNear <= near) return false;

    // Projected bounds of the sphere's view-space box, which contains the sphere.
    float xMin = min((v.x - r) / zNear, (v.x - r) / zFar) * Cull.Proj.x;
    float xMax = max((v.x + r) / zNear, (v.x + r) / zFar) * Cull.Proj.x;
    float yMin = min((v.y - r) / zNear, (v.y - r) / zFar) * Cull.Proj.y;
    float yMax = max((v.y + r) / zNear, (v.y + r) / zFar) * Cull.Proj.y;
    // Texel row 0 holds NDC y = +1.
    float2 uvMin = saturate(float2(xMin * 0.5 + 0.5, 0.5 - yMax * 0.5));
    float2 uvMax = saturate(float2(xMax * 0.5 + 0.5, 0.5 - yMin * 0.5));
    float2 size = (uvMax - uvMin) * Cull.HiZ.xy;
    // At this level the box spans at most one texel, so the min-reduction sampler's 2x2 footprint covers it.
    float level = min(ceil(log2(max(max(size.x, size.y), 1.0))), Cull.HiZ.z - 1.0);
    float farthest = HiZ.SampleLevel((uvMin + uvMax) * 0.5, level).r;
    return near / zNear < farthest;
}

// Follows the instance's level-of-detail links while it looks smaller than its batch draws. Size is the bounding
// sphere's diameter over the screen height, from the main camera even for a shadow cascade, so a shadow
// matches what casts it. Over MorphMetres a level takes the shape of the next one, which then draws in its place;
// `morph` is how far along that is, 0 to 1.
static const float MorphMetres = 5.0;

uint ChooseLod(uint batch, float4 sphere, out float morph)
{
    float distance = max(length(sphere.xyz - Cull.LodCamera.xyz), 1e-3);
    float reached = 0.0;
    morph = 0.0;
    for (uint level = 0u; level < 8u && LodSizes[batch] > 0.0; level++)
    {
        // MeshLods.ScreenSize is 0.0025 over a level's error, of which the cooker leaves 0.4 times the size.
        if (sphere.w * 0.002 < LodSizes[batch] * Cull.HiZ.w)
        {
            batch = Batches[batch].y - 1u;
            continue;
        }
        float start = max(sphere.w * Cull.LodCamera.w / LodSizes[batch], reached);
        if (distance < start + MorphMetres)
        {
            morph = saturate((distance - start) / MorphMetres);
            break;
        }
        batch = Batches[batch].y - 1u;
        reached = start + MorphMetres;
    }
    return batch;
}

void Append(uint instance, uint batch, float morph)
{
    // One atomic per lane. Lanes of the same batch could share one, but that takes a loop over the wave's batches, and
    // how lanes regroup in it is up to the driver: on Adreno whole batches went missing.
    uint slot;
    // cull_finalize makes the draws from the counters.
    InterlockedAdd(Counters[batch], 1u, slot);
    uint quantizedMorph = uint(morph * 255.0 + 0.5);
    InstanceIds[Batches[batch].x + slot] = instance | (quantizedMorph << 24u);
    if (WriteFrameMeta) InstanceFrameMeta[instance] = (batch << 8u) | quantizedMorph;
}

void AddStat(uint index, bool counted)
{
    uint count = WaveActiveCountBits(counted);
    if (WaveIsFirstLane() && count > 0u) InterlockedAdd(Stats[index], count);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint i = tid.x;
    bool active = i < Push.InstanceCount;
    bool append = false;
    bool frustumCulled = false;
    bool occluded = false;

    if (active)
    {
        float4 sphere = Bounds[i];
        if (Push.Mode == 0u)
        {
            append = PrevVisible[i] != 0u && InFrustum(sphere);
        }
        else if (Push.Mode == 1u)
        {
            frustumCulled = !InFrustum(sphere);
            occluded = !frustumCulled && Occluded(sphere);
            bool visible = !frustumCulled && !occluded;
            CurrVisible[i] = visible ? 1u : 0u;
            append = visible && PrevVisible[i] == 0u;
        }
        else if (Push.Mode == 2u)
        {
            append = (Flags[i] & 0x00800000u) == 0u
                && InFrustum(sphere)
                && ShadowReceiverReachable(Cull.Receivers, Push.Cascade, sphere.xyz, sphere.w);
        }
        else
        {
            append = InFrustum(sphere) && !Occluded(sphere);
        }
    }

    if (append)
    {
        if (Push.Mode == 3u)
        {
            // Back-to-front sort key: descending positive view depth maps to ascending uint order.
            float viewDepth = -mul(float4(Bounds[i].xyz, 1.0), Cull.View).z;
            uint bits = asuint(viewDepth);
            uint ordered = (bits & 0x80000000u) != 0u ? ~bits : (bits | 0x80000000u);
            uint sortKey = ~ordered;
            uint slot;
            InterlockedAdd(Counters[0], 1u, slot);
            InstanceIds[slot * 2u + 0u] = sortKey;
            InstanceIds[slot * 2u + 1u] = i;
        }
        else
        {
            float morph;
            uint batch = ChooseLod(InstanceBatch[i], Bounds[i], morph);
            Append(i, batch, morph);
        }
    }

    if (Push.Mode == 0u) AddStat(3u, append);
    if (Push.Mode == 1u)
    {
        AddStat(0u, active);
        AddStat(1u, frustumCulled);
        AddStat(2u, occluded);
        AddStat(4u, append);
    }
}
