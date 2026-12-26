// Shared GPU data structures, Weber-Penn helpers, continuous LOD math, Hermite spline evaluation,
// and procedural leaf functions for per-frame GPU tree generation (Kuth et al., HPG 2025).
module tree_common;

import surface_noise;
__exported import r3d_shadow_receivers;

public static const float Pi = 3.14159265359;
public static const float TwoPi = 6.28318530718;
public static const float GoldenAngleRad = 2.39996322973; // 137.5 deg
public static const uint MaxGroupsPerDimension = 65535u;
public static const uint StemTaskGroupSize = 32u;
public static const uint LeafTaskGroupSize = 128u;
public static const uint LeavesPerMeshGroup = 16u;

// Without mesh shaders, tree_draw_lists lists what each view draws: view 0 is the camera and the others are the shadow
// cascades. Each view has stems and then leaves, first in the arguments of its draws, then in their counts.
public static const uint DrawnViews = 5u;
public static const uint DrawnArgsWords = 5u;
public static const uint DrawnCounts = DrawnViews * 2u * DrawnArgsWords;

// Counter buffer indices.
public static const uint CntLevel1 = 0u;
public static const uint CntLevel2 = 1u;
public static const uint CntSegments = 2u;
public static const uint CntLeaves = 3u;
public static const uint CntL1Indirect = 4u;    // 4..6
public static const uint CntL2Indirect = 7u;    // 7..9
public static const uint CntStemIndirect = 10u; // 10..12
public static const uint CntLeafIndirect = 13u; // 13..15
public static const uint CntVisibleTrees = 16u;
public static const uint CntOverflow = 17u;
public static const uint CntFarCascadeCasters = 18u;
public static const uint CntReceiverCulled = 19u;
public static const uint FarCascadeBit = 1u << 4u;
public static const uint SnagBit = 1u << 23u;

public struct StemLevelGpu
{
    public float Length;
    public float LengthV;
    public float Taper;
    public uint Segments;

    public float Curve;      // radians
    public float CurveV;     // radians
    public uint Branches;
    public float DownAngle;  // radians

    public float DownAngleV; // radians
    public float Rotate;     // radians
    public float RotateV;    // radians
    public uint Sides;
};

public struct TreeSpeciesGpu
{
    public uint Shape;
    public float Height;
    public float HeightV;
    public float BaseSize;

    public float Ratio;
    public float RatioPower;
    public float AttractionUp;
    public uint LevelCount;

    public uint Leaves;
    public float LeafLength;
    public float LeafWidth;
    public float SeasonOffset;

    public float4 BarkColor; // rgb linear, w = roughness
    public float4 LeafColor; // rgb linear, w = roughness
    public SurfaceMaterialSettings BarkMaterial;
    public uint BarkMaterialId;
    public uint BarkVariant; // 0 = furrowed, 1 = papery, 2 = plated
    public uint BarkPad0;
    public uint BarkPad1;

    public StemLevelGpu Levels[3];
};

public struct TreeInstanceGpu
{
    public float3 Position;
    public float Scale;

    public float Yaw;
    public uint SpeciesFlags; // bits 0..7 species, 8..15 quantized age, bit 23 snag
    public uint Seed;
    public float StandCoverage;
};

public struct StemRecord
{
    public float3 Start;
    public float Length;

    public float3 CrownCenter;
    public float Radius;

    public uint PackedDir;
    public uint PackedRight;
    public float TrunkLength;
    public uint Seed;

    public uint Meta;       // species, camera coverage, visMask, level, shadow coverage, snag, stand coverage
    public float CamDist;
    public float VOffset;
    public float TreePhase; // seasonTreePhase of the tree
};

public struct StemSegmentRecord
{
    public float3 P0;
    public float R0;

    public float3 P1;
    public float R1;

    public uint PackedT0;
    public uint PackedT1;
    public uint PackedRight0;
    public uint PackedRight1;

    public float V0;
    public float V1;
    public uint Meta;       // same packing as StemRecord, with maxSides in the top byte
    public float SeedHash;
};

public struct LeafRecord
{
    public float3 Pos;
    public uint PackedSize; // low 12: length (0..8m), mid 12: width (0..8m), high 8: arc-length V (0..32m)

    public uint PackedDir;
    public uint PackedSide;
    public uint PackedCrownNormal; // low bits of each axis carry camera and shadow coverage
    public uint Meta;       // bits 0..1 species, 2..7 crown visibility, 8..15 visMask, 16..21 leaf variation, 22..31 cluster tint
};

public struct TreeHandoffUniforms
{
    public float4 ResidentCoverage; // xz center in xy, complete radius in z, fade width in w
    public int2 FirstChunk;
    public uint ActiveSide; // zero once all resident chunks are fully faded in
    public float Clock;     // one unit per crossfade
};

public struct TreeGenUniforms
{
    public float4x4 CameraVP;
    public float4x4 CascadeVP[4];
    public float4 CameraPosNear; // xyz, near
    public float4 ScreenProj;    // width, height, P00, P11
    public float4 LodParams;     // x = minBarkRadiusPx, y = leafStartDist, z = leafMinKeep, w = leafFadeBand
    public uint4 Caps;           // x = treeCount, y = maxLevel1, z = maxLevel2, w = maxSegments
    public uint4 Caps2;          // x = maxLeaves, y = vegetation features, z = asuint(Season), w = unused
    public TreeHandoffUniforms Handoff;
    public ShadowReceivers Receivers; // where the cascades are read; casters that can't reach it are left out
};

public float GenSeason(TreeGenUniforms gen) { return asfloat(gen.Caps2.z); }

public struct TreeDrawUniforms
{
    public float PixelsPerTri;
    public uint Features;
    public uint MaxSegments;
    public uint MaxLeaves;
    public int TerrainSeed;
    public uint Samples;
    public float Season;
    public uint OcclusionPhase;  // TreeOcclusionOff, Early, Late or Final
    public float4 WindAxisAmp;   // xy = windAxis, z = swayAmp, w = leafFlutterAmp
    public float4 WindPhaseTime; // x = swayPhaseTime, y = flutterPhaseTime, zw = unused
    public float4x4 OcclusionViewProj; // the view OcclusionHiZ is tested from
    public float4 OcclusionInfo;       // OcclusionHiZ's mip 0 width, height and mip count
};

// Where the drawn stems (kind 0) or leaves (kind 1) of a view start in the lists of tree_draw_lists.
public uint DrawnBase(uint view, uint kind, uint maxSegments, uint maxLeaves)
{
    return view * (maxSegments + maxLeaves) + kind * maxSegments;
}

// ---- Bit packing ----

public uint PackMeta(uint species, uint visMask, uint level, uint extra, uint coverage)
{
    return (species & 3u) | ((visMask & 0xFFu) << 8u) | ((level & 3u) << 16u) | ((extra & 0xFFu) << 24u) | coverage;
}

public uint UnpackSpecies(uint meta) { return meta & 3u; }
public float UnpackTreeAge(uint speciesFlags) { return float((speciesFlags >> 8u) & 0xFFu) * (1.0 / 255.0); }
public uint UnpackVisMask(uint meta) { return (meta >> 8u) & 0xFFu; }
public uint UnpackLevel(uint meta) { return (meta >> 16u) & 3u; }
public uint UnpackExtra(uint meta) { return (meta >> 24u) & 0xFFu; }
public uint PackSegmentExtra(uint sides, float stand)
{
    return (clamp(sides, 3u, 15u) & 0xFu) | ((uint(round(saturate(stand) * 15.0)) & 0xFu) << 4u);
}
// How often the baked bark goes around a trunk, in the three bits that no view uses.
public uint PackBarkTurns(uint turns) { return min(turns, 7u) << 13u; }
public uint SegmentBarkTurns(uint meta) { return (meta >> 13u) & 7u; }
public uint SegmentMaxSides(uint meta) { return max((meta >> 24u) & 0xFu, 3u); }
public float SegmentStandCoverage(uint meta) { return float((meta >> 28u) & 0xFu) * (1.0 / 15.0); }
public uint PackTreeCoverage(float camera, float shadow)
{
    return (uint(round(camera * 63.0)) << 2u) | (uint(round(shadow * 31.0)) << 18u);
}
public uint UnpackTreeCoverage(uint meta) { return meta & 0x007C00FCu; }
public uint TreeCameraCoverage(uint meta) { return (meta >> 2u) & 63u; }
public uint TreeShadowCoverage(uint meta) { return (meta >> 18u) & 31u; }
public uint LeafSpecies(uint meta) { return meta & 3u; }
public float LeafSkyVisibility(uint meta) { return float((meta >> 2u) & 63u) * (1.0 / 63.0); }
public uint LeafVariation(uint meta) { return (meta >> 16u) & 63u; }
public float LeafClusterTint(uint meta) { return float((meta >> 22u) & 31u) * (2.0 / 31.0) - 1.0; }
public float LeafTreePhase(uint meta) { return float((meta >> 27u) & 31u) * (2.0 / 31.0) - 1.0; }

public float NearTreeSpatialWeight(float2 treeXZ, float2 cameraXZ, float4 resident)
{
    // Keep the aerial handoff on the same horizontal distance for both tree representations.
    float distanceWeight = 1.0 - smoothstep(410.0, 465.0, length(treeXZ - cameraXZ));
    float residentWeight = smoothstep(0.0, resident.w, resident.z - length(treeXZ - resident.xy));
    return distanceWeight * residentWeight;
}

public float TreeArrivalWeight(float2 treeXZ, TreeHandoffUniforms handoff, StructuredBuffer<float> arrivals)
{
    if (handoff.ActiveSide == 0u) return 1.0;
    int2 chunk = int2(floor(treeXZ / 32.0)) - handoff.FirstChunk; // Matches World.ChunkSize.
    if (any(uint2(chunk) >= handoff.ActiveSide)) return 0.0;
    return smoothstep(0.0, 1.0, handoff.Clock - arrivals[uint(chunk.y) * handoff.ActiveSide + uint(chunk.x)]);
}

public uint OrderedTreeSamples(float alpha, float2 position, uint samples, uint phase = 0u)
{
    uint allSamples = 0xFFFFFFFFu >> (32u - samples);
    if (alpha >= 1.0) return allSamples;
    if (alpha <= 0.0) return 0u;
    uint2 pixel = uint2(position);
    uint2 x = (pixel + uint2(phase, phase >> 2u)) & 3u;
    uint rank = ((x.x ^ x.y) & 1u) * 8u + (x.y & 1u) * 4u
        + ((x.x ^ x.y) & 2u) + ((x.y >> 1u) & 1u);
    uint count = min(uint(alpha * float(samples) + (float(rank) + 0.5) / 16.0), samples);
    uint mask = count == 0u ? 0u : (0xFFFFFFFFu >> ((32u - count) & 31u));
    uint rotation = (pixel.x + 3u * pixel.y + (phase >> 4u)) & (samples - 1u);
    return ((mask << rotation) | (mask >> ((samples - rotation) & 31u))) & allSamples;
}

// For what the prepass has cut out already, so that depth decides the coverage and shading can be coarse.
public struct TreeForwardOutput
{
    public float4 Color : SV_Target0;
    public float2 Velocity : SV_Target1;
};

public struct TreeCoverageOutput
{
    public float4 Color : SV_Target0;
    public float2 Velocity : SV_Target1;
    public uint Coverage : SV_Coverage;
};

public float2 TwigCardSize(TreeSpeciesGpu species, bool spruce)
{
    return float2(species.LeafLength, species.LeafWidth)
        * (spruce ? float2(1.32, 3.40) : float2(1.46, 1.58));
}

public float StemRadius(StemSegmentRecord seg, float v, float angle, out float rootSlope)
{
    rootSlope = 0.0;
    if (seg.V0 != 0.0 || UnpackLevel(seg.Meta) != 0u)
        return lerp(seg.R0, seg.R1, v);

    float root = 1.0 - v;
    float lobes = 0.90 + 0.10 * cos(3.0 * angle + seg.SeedHash * TwoPi);
    float flare = (seg.R0 - seg.R1) * lobes;
    rootSlope = -2.0 * root * flare / max(seg.V1, 0.001);
    return seg.R1 + root * root * flare;
}

public uint PackOct(float3 n)
{
    float l1 = abs(n.x) + abs(n.y) + abs(n.z);
    float2 p = l1 > 1e-7 ? n.xy / l1 : float2(0.0, 0.0);
    if (n.z < 0.0)
        p = (1.0 - abs(p.yx)) * select(p.xy >= 0.0, float2(1.0), float2(-1.0));
    int ix = int(round(clamp(p.x, -1.0, 1.0) * 32767.0));
    int iy = int(round(clamp(p.y, -1.0, 1.0) * 32767.0));
    return (uint(ix) & 0xFFFFu) | ((uint(iy) & 0xFFFFu) << 16u);
}

public float3 UnpackOct(uint packed)
{
    float2 e = max(float2(float(int(packed << 16) >> 16), float(int(packed) >> 16)) / 32767.0, -1.0);
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    if (n.z < 0.0)
        n.xy = (1.0 - abs(n.yx)) * select(n.xy >= 0.0, float2(1.0), float2(-1.0));
    return normalize(n);
}

public uint PackLeafCrown(float3 normal, uint stemMeta)
{
    return (PackOct(normal) & 0xFFE0FFC0u) | TreeCameraCoverage(stemMeta) | (TreeShadowCoverage(stemMeta) << 16u);
}

public float3 UnpackLeafCrown(uint packed) { return UnpackOct(packed & 0xFFE0FFC0u); }
public float LeafCameraWeight(uint packed) { return float(packed & 63u) * (1.0 / 63.0); }
public float LeafShadowWeight(uint packed) { return float((packed >> 16u) & 31u) * (1.0 / 31.0); }

public uint PackSize(float leafLen, float leafWid, float vAlongTree)
{
    uint a = uint(clamp(leafLen / 8.0, 0.0, 1.0) * 4095.0 + 0.5);
    uint b = uint(clamp(leafWid / 8.0, 0.0, 1.0) * 4095.0 + 0.5);
    uint v = uint(clamp(vAlongTree / 32.0, 0.0, 1.0) * 255.0 + 0.5);
    return (a & 0xFFFu) | ((b & 0xFFFu) << 12u) | ((v & 0xFFu) << 24u);
}

public float2 UnpackSize(uint packed)
{
    return float2(float(packed & 0xFFFu), float((packed >> 12u) & 0xFFFu)) * (8.0 / 4095.0);
}

public float UnpackLeafSwayV(uint packed)
{
    return float((packed >> 24u) & 0xFFu) * (32.0 / 255.0);
}

// ---- Deterministic PCG hash PRNG ----

// Must match GpuTrees.RtLiveVariantsPerSpecies and EnsureRtInitialized so rasterized trees and RT archetypes share
// the exact same trunk curve, lean, sweep, and branch skeleton.
public static const uint TreeLiveArchetypes = 6u;

public uint HashU32(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

public uint TreeArchetypeSeed(uint species, uint treeSeed, bool isSnag)
{
    if (isSnag)
        return HashU32((species + 1u) * 0xC2B2AE35u ^ 0x27D4EB2Fu ^ 1337u);
    uint variant = HashU32(treeSeed) % TreeLiveArchetypes;
    return HashU32((species + 1u) * 0x9E3779B9u ^ (variant + 1u) * 0x85EBCA6Bu ^ 1337u);
}

public float NextFloat(inout uint rng)
{
    rng = HashU32(rng + 0x9E3779B9u);
    return float(rng & 0x00FFFFFFu) * (1.0 / 16777216.0);
}

public float Vary(inout uint rng, float spread)
{
    return (NextFloat(rng) * 2.0 - 1.0) * spread;
}

// ---- Vector / Weber-Penn math ----

public float3 RotateAroundAxis(float3 v, float3 axis, float angle)
{
    float s = sin(angle);
    float c = cos(angle);
    return v * c + cross(axis, v) * s + axis * (dot(axis, v) * (1.0 - c));
}

public float ShapeRatio(uint shape, float ratio)
{
    if (shape == 0u) return 0.2 + 0.8 * ratio;                                    // Conical
    if (shape == 1u) return 0.2 + 0.8 * sin(Pi * ratio);                          // Spherical
    if (shape == 2u) return 0.2 + 0.8 * sin(0.5 * Pi * ratio);                    // Hemispherical
    if (shape == 3u) return 1.0;                                                  // Cylindrical
    if (shape == 4u) return 0.5 + 0.5 * ratio;                                    // TaperedCylindrical
    if (shape == 5u) return ratio <= 0.7 ? ratio / 0.7 : (1.0 - ratio) / 0.3;     // Flame
    if (shape == 6u) return 1.0 - 0.8 * ratio;                                    // InverseConical
    return ratio <= 0.7 ? 0.5 + 0.5 * ratio / 0.7 : 0.5 + 0.5 * (1.0 - ratio) / 0.3; // TendFlame
}

// Conservative frustum test against a row-major view-projection matrix (reversed-Z).
public bool SphereInFrustum(float4x4 vp, float3 center, float radius, bool checkNear)
{
    float4 c0 = float4(vp[0][0], vp[1][0], vp[2][0], vp[3][0]);
    float4 c1 = float4(vp[0][1], vp[1][1], vp[2][1], vp[3][1]);
    float4 c2 = float4(vp[0][2], vp[1][2], vp[2][2], vp[3][2]);
    float4 c3 = float4(vp[0][3], vp[1][3], vp[2][3], vp[3][3]);
    float4 planes[5] = { c3 + c0, c3 - c0, c3 + c1, c3 - c1, c2 };
    for (uint p = 0u; p < 5u; p++)
    {
        float4 pl = planes[p];
        if (dot(pl.xyz, center) + pl.w < -radius * length(pl.xyz)) return false;
    }
    if (checkNear)
    {
        float4 pl = c3 - c2;
        if (dot(pl.xyz, center) + pl.w < -radius * length(pl.xyz)) return false;
    }
    return true;
}

public uint ComputeVisibilityMask(TreeGenUniforms gen, float3 center, float radius, out uint receiverCulled)
{
    uint mask = 0u;
    receiverCulled = 0u;
    if (SphereInFrustum(gen.CameraVP, center, radius, true))
        mask |= 1u;
    for (uint c = 0u; c < 4u; c++)
    {
        float padding = c == 3u ? 1.0 : 0.0;
        if (SphereInFrustum(gen.CascadeVP[c], center, radius + padding, false))
        {
            if (ShadowReceiverReachable(gen.Receivers, c, center, radius + padding))
                mask |= (1u << (c + 1u));
            else
                receiverCulled++;
        }
    }
    return mask;
}

public uint ComputeVisibilityMask(TreeGenUniforms gen, float3 center, float radius)
{
    uint unused;
    return ComputeVisibilityMask(gen, center, radius, unused);
}

// Projects a world-space radius at a world-space point into screen pixels.
public float ProjectRadiusPx(float3 worldPos, float radius, float3 camPos, float4 screenProj)
{
    float dist = max(length(worldPos - camPos), 0.5);
    return radius * (screenProj.y * screenProj.w * 0.5) / dist;
}

// Continuous leaf LOD (Section 3.3): returns the final size multiplier for leaf index `leafIdx`
// (0 means culled). Disappearing leaves smoothly shrink to 0 while remaining leaves scale up
// by 1/sqrt(effectiveKeep) to preserve total crown leaf area with zero pop-in.
public float ContinuousLeafScale(float camDist, uint leafIdx, uint stemSeed, float4 lodParams)
{
    float startDist = lodParams.y;
    float minKeep = lodParams.z;
    float fadeBand = lodParams.w; // e.g. 0.25

    float keep = camDist <= startDist ? 1.0 : clamp(pow(startDist / camDist, 1.15), minKeep, 1.0);

    // Golden-ratio quasi-random priority in (0, 1) distributes kept leaves evenly along the stem.
    float baseOff = float(HashU32(stemSeed) & 0xFFFFu) * (1.0 / 65536.0);
    float priority = frac(baseOff + float(leafIdx + 1u) * 0.61803398875);
    priority = max(priority, 0.001);

    float vanishAt = priority * (1.0 - fadeBand);
    if (keep <= vanishAt)
        return 0.0;

    float fade = saturate((keep - vanishAt) / max(priority - vanishAt, 1e-4));
    // Smoothstep makes the fade-out visually gentle without lingering tiny triangles.
    fade = fade * fade * (3.0 - 2.0 * fade);

    // Compensate total leaf area for thinned + shrinking leaves.
    float shrinkContrib = fadeBand / (3.0 * (1.0 - fadeBand));
    float effectiveKeep = min(1.0, keep * (1.0 + shrinkContrib));
    float areaComp = rsqrt(max(effectiveKeep, 0.03));
    return areaComp * fade;
}

// Continuous draw-time wind sway shared identically by stems and twig cards.
// Depends solely on (restPos, vAlongTree) so adjacent stem segments, branch joints,
// and leaf attachment points move in exact lockstep with zero cracks or detachment.
public float3 TreeWindSway(
    float3 restPos,
    float vAlongTree,
    float4 windAxisAmp,
    float4 windPhaseTime,
    out float3 dDispDV)
{
    dDispDV = float3(0.0);
    float swayAmp = windAxisAmp.z;
    if (swayAmp <= 1e-5 || vAlongTree <= 1e-4)
        return float3(0.0);

    float2 windAxis = windAxisAmp.xy;
    float2 perpAxis = float2(-windAxis.y, windAxis.x);

    float along = dot(restPos.xz, windAxis);
    float across = dot(restPos.xz, perpAxis);
    float s, c;
    sincos(along * 0.22 - windPhaseTime.x + across * 0.11, s, c);

    float osc = 0.35 + 0.65 * s;
    float crossOsc = c * 0.22;

    float h = min(vAlongTree, 28.0);
    float bend = (h * h) * (1.0 / (18.0 * 18.0));
    float dBendDV = vAlongTree < 28.0 ? (2.0 * h) * (1.0 / (18.0 * 18.0)) : 0.0;

    float2 waveXZ = (windAxis * osc + perpAxis * crossOsc) * swayAmp;
    float2 dispXZ = waveXZ * bend;
    float dispY = -0.15 * dot(dispXZ, dispXZ) / max(vAlongTree, 2.0);
    dDispDV = float3(waveXZ.x * dBendDV, 0.0, waveXZ.y * dBendDV);
    return float3(dispXZ.x, dispY, dispXZ.y);
}

// ---- Hermite spline evaluation (Section 3.2) ----

public void EvalHermite(float3 p0, float3 t0, float3 p1, float3 t1, float u, out float3 pos, out float3 tangent)
{
    float len = max(length(p1 - p0), 1e-4);
    float3 m0 = t0 * len;
    float3 m1 = t1 * len;
    float u2 = u * u;
    float u3 = u2 * u;

    float h00 = 2.0 * u3 - 3.0 * u2 + 1.0;
    float h10 = u3 - 2.0 * u2 + u;
    float h01 = -2.0 * u3 + 3.0 * u2;
    float h11 = u3 - u2;
    pos = h00 * p0 + h10 * m0 + h01 * p1 + h11 * m1;

    float dh00 = 6.0 * u2 - 6.0 * u;
    float dh10 = 3.0 * u2 - 4.0 * u + 1.0;
    float dh01 = -6.0 * u2 + 6.0 * u;
    float dh11 = 3.0 * u2 - 2.0 * u;
    float3 d = dh00 * p0 + dh10 * m0 + dh01 * p1 + dh11 * m1;
    tangent = length(d) > 1e-5 ? normalize(d) : normalize(p1 - p0);
}

// The cards overlap so much that half of them block the sun as well, for much less overdraw.
static const float ShadowLeafKeep = 0.5;

// Area-preserving leaf thinning for far shadow cascades (C2: 5.37 cm/texel, C3: 12.7 cm/texel).
// Matches the camera-pass ContinuousLeafScale curve (startDist=18m, exp=1.15, minKeep=0.05) so
// near trees inside C0/C1 do not flood C2/C3 with excessive overlapping cards, while trees at
// >= 42m (C2) or >= 85m (C3) keep 100% of their leaves untouched.
public float CascadeLeafKeepRatio(float3 worldPos, uint cascade, float3 camera)
{
    if (cascade < 2u) return 1.0;
    float targetDist = cascade == 2u ? 42.0 : 85.0;
    float camDist = length(worldPos - camera);
    if (camDist >= targetDist) return 1.0;
    float keepCam = camDist <= 18.0 ? 1.0 : clamp(pow(18.0 / camDist, 1.15), 0.08, 1.0);
    float keepTarget = cascade == 2u ? 0.3776 : 0.1675; // pow(18/42, 1.15), pow(18/85, 1.15)
    return saturate(keepTarget / max(keepCam, 0.08));
}

// Whether a sun shadow cascade draws a leaf card.
public bool ShadowDrawsLeaf(LeafRecord leaf, uint cascade, float3 camera)
{
    if ((UnpackVisMask(leaf.Meta) & (1u << (cascade + 1u))) == 0u) return false;
    float ratio = ShadowLeafKeep * CascadeLeafKeepRatio(leaf.Pos, cascade, camera);
    uint h = HashU32(asuint(leaf.Pos.x) ^ (asuint(leaf.Pos.z) * 0x85EBCA6Bu)
        ^ leaf.PackedDir ^ (leaf.PackedSide * 0x9E3779B1u));
    return float(h & 0xFFFFu) * (1.0 / 65536.0) < ratio;
}

// Whether a sun shadow cascade draws a stem segment.
public bool ShadowDrawsStem(StemSegmentRecord seg, uint cascade)
{
    if ((UnpackVisMask(seg.Meta) & (1u << (cascade + 1u))) == 0u) return false;
    // Cull sub-texel twigs in far shadow cascades (C2: 5.37 cm/texel, C3: 12.7 cm/texel).
    return cascade < 2u || max(seg.R0, seg.R1) >= (cascade == 2u ? 0.022 : 0.055);
}
