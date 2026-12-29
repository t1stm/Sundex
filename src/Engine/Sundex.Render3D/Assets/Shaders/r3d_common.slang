// Shared by the reference renderer's geometry shaders: frame data, the mesh pool and GPU scene addresses,
// materials, vertex fetch and meshlet culling.
module r3d_common;

import sundex;
import sundex_bindless;
__exported import r3d_shadow_receivers;

// Material texture fields hold a bindless index plus one; zero means no texture.
public static const uint NoTexture = 0u;
// True in the pipelines for ReferenceRenderer3D.SimpleShading (LitPipeline.cs).
[SpecializationConstant] public const bool SimpleShading = false;
// False in the pipelines for simple shading without an upscaler, which leave out what only motion vectors need.
[SpecializationConstant] public const bool MotionVectors = true;
public static const float4 OutsideClip = float4(-2.0, -2.0, 0.0, 1.0); // for vertices of what isn't drawn
public static const uint NoCascade = 0xFFFFFFFFu;
public static const uint ClusterX = 16u;
public static const uint ClusterY = 9u;
public static const uint ClusterZ = 24u;
public static const uint MaxLightsPerCluster = 64u;
public static const uint MaxDecalsPerCluster = 16u;
public static const uint MaxProbesPerCluster = 4u;
// sxSamplers follows the Sampler enum: 4 is AnisotropicRepeat.
public static const uint RepeatSampler = 4u;

public struct FrameData
{
    public float4x4 PrevViewProj;
    public float4x4 ViewMatrix;
    public float4x4 CascadeVP[4];
    public float4 CascadeBias;
    public float4 CameraPosNear;      // xyz, near plane
    public float4 SunDirIntensity;    // direction light travels, intensity
    public float4 SunColor;           // rgb, w = scale on the haze glow around the key light
    public float4 AmbientSky;         // rgb, intensity
    public float4 AmbientGround;      // rgb
    public float4 ScreenProj;         // width, height, P00, P11
    public float4 Cluster;            // far, 1 / log(far / near), tangent of the sun's angular radius for its shadows' penumbras or 0, bindless index plus one of the fog volume (volumetric_fog) or 0
    public uint4 Counts;              // light count, ShadingView, one in this many pixels has light shadows (1 or 2), bindless index plus one of the filtered sky (sky_env) or 0
    public float4 AtmosphereFog;      // x = hazeDensity, y = heightFalloff, z = baseHeight, w = mieStrength
    public float4 CloudShadowInfo;    // xy = windOffsetXZ, z = cloudCoverage, w = cloudShadowStrength
    public float4 HorizonColor;       // rgb = physical horizon in-scatter color, w = cloudAltitude
    public float4 ZenithColor;        // rgb = physical zenith color, w = time
    public float4 ValleyHaze;        // density, inverse height scale, base altitude, cool tint
    public uint CustomLightingFeatures;
    public float LastCascadeFadeFraction;
    public float LastCascadePlaneBias; // maximum correction in shadow depth units
    public float CloudShadowContrast;
    public uint64_t RtCacheKeyLoAddr;
    public uint64_t RtCacheKeyHiAddr;
    public uint64_t RtCacheCellAddr;
    public uint RtGiFlags;            // bit 0: world-space radiance cache active, bit 1: per-pixel final gather active, bit 2: and it comes from the screen (ssgi), bit 3: traced reflections come from the screen (ssr)
    public uint RtFrameIndex;
    public uint RtIndirectGiTex;      // bindless index into sxTextures[] for denoised final-gather GI
    public uint RtNormalRoughnessTex; // bindless index into sxTextures[] for resolved world normal + roughness
    public float RtFgFadeStart;       // distance (m) where final gather begins cross-fading into world-space cache
    public float RtFgFadeEnd;         // distance (m) where final gather finishes cross-fading into world-space cache
    public float4 MacroShadowAxes; // right / width, forward / length
    public float2 MacroShadowOrigin;
    public uint MacroShadowTexture; // bindless index plus one
    public uint ShadowTilesTexture; // bindless index plus one: each cascade tile's caster depth range (shadow_tiles)
    // This frame's view-projection without the sub-pixel jitter. Motion vectors use it, so they hold
    // only the scene's motion and an upscaler can remove the jitter itself.
    public float4x4 ViewProjNoJitter;
    // Where the culled shadow cascades hold every caster (r3d_shadow_receivers).
    public ShadowReceivers Receivers;
    public uint ContactShadowTexture; // bindless index plus one: the sun's screen-space contact shadows (contact_shadows)
    public uint AmbientOcclusionTexture; // bindless index plus one: screen-space ambient occlusion (gtao_denoise)
    public float AmbientOcclusionReach;  // meters of view depth a fragment may be from where the AO was computed
    public float RtLightSourceRadius;    // meters around a point or spot light where geometry does not block its rays
    public uint64_t DecalTableAddr;
    public uint64_t DecalClusterCountsAddr;
    public uint64_t DecalClusterIndicesAddr;
    public uint64_t ProbeTableAddr;
    public uint64_t ProbeClusterCountsAddr;
    public uint64_t ProbeClusterIndicesAddr;
    public uint4 DecalProbeCounts; // x = DecalCount, y = ProbeCount, z = traced reflections' bindless index plus one, w = the same for the bent normals (gtao_denoise)
    public uint64_t LightShadowsAddr; // the point and spot lights' shadow bits per pixel (r3d_rt_light_shadows or light_shadows), or 0
    public float LightShadowFadeStart; // meters from the camera where those shadows start to fade, and where they end
    public float LightShadowFadeEnd;
    public float4 PrevCameraPos; // xyz, last frame's CameraPosNear
    public uint4 SoftLights; // indices of the lights whose traced shadows are softened (r3d_rt_soft_light_shadows), or ~0
    public uint64_t SoftShadowsAddr; // those shadows per pixel, or 0
    public float MipLodBiasScale; // two to the power of the material sampler's level-of-detail bias, which an upscaler lowers
    public uint DominantDepthTexture; // bindless index plus one of the depth of the surface that covers most of each pixel, or 0
};
[[vk::binding(8, 0)]] public ConstantBuffer<FrameData> Frame;

// The buffers one draw list reads, all by device address.
public struct GeometryData
{
    public uint64_t Positions;
    public uint64_t Attributes;
    public uint64_t Transforms;
    public uint64_t PrevTransforms;
    public uint64_t MaterialIndices;
    public uint64_t InstanceIds;
    public uint64_t Meshlets;
    public uint64_t MeshletVertices;
    public uint64_t MeshletTriangles;
    public uint64_t Batches;
    public uint64_t Counters;
    public uint64_t PrevPositions;
    public uint64_t MeshletMorphs;
};
[[vk::binding(9, 0)]] public ConstantBuffer<GeometryData> Geo;

public struct MaterialRecord
{
    public float4 BaseColorFactor;
    public float4 EmissiveAndRoughness;
    public uint BaseColorTex;
    public uint NormalTex;
    public uint MrTex;
    public uint EmissiveTex;
    public float MetallicFactor;
    public float AlphaCutoff;
    public uint AlphaMode;
    public float DitherFade;
    public uint HeightTex;
    public float HeightDepth;
    public uint Pad0;
    public uint Pad1;
};
[[vk::binding(2, 0)]] public StructuredBuffer<MaterialRecord> Materials;

public struct DrawPush
{
    public uint FirstBatch; // on mesh shaders, where Counters holds the batch of the first draw (cull_finalize)
    public uint Cascade;
};
[[vk::push_constant]] public ConstantBuffer<DrawPush> Push;

// A world position in clip space, seen from the camera. Taking the camera's position off first keeps what's near it
// steady far from the world's origin, where the matrix's own translation would round to millimetres. Passes that test
// against each other's depth must all use this.
public float4 ViewClip(float3 world)
{
    return mul(float4(world - Frame.CameraPosNear.xyz, 0.0), View.ViewProjection) + float4(0.0, 0.0, Frame.CameraPosNear.w, 0.0);
}

public float4 ViewClipNoJitter(float3 world)
{
    if (!MotionVectors) return float4(0.0);
    return mul(float4(world - Frame.CameraPosNear.xyz, 0.0), Frame.ViewProjNoJitter) + float4(0.0, 0.0, Frame.CameraPosNear.w, 0.0);
}

public float4 PrevViewClip(float3 world)
{
    if (!MotionVectors) return float4(0.0);
    return mul(float4(world - Frame.PrevCameraPos.xyz, 0.0), Frame.PrevViewProj) + float4(0.0, 0.0, Frame.CameraPosNear.w, 0.0);
}

// The same for what the pass draws, the camera's view or a shadow cascade.
public float4 CurrentClip(float3 world)
{
    return Push.Cascade == NoCascade ? ViewClip(world) : mul(float4(world, 1.0), Frame.CascadeVP[Push.Cascade]);
}

public float4x4 CurrentViewProj()
{
    return Push.Cascade == NoCascade ? View.ViewProjection : Frame.CascadeVP[Push.Cascade];
}

public float3 LoadPosition(uint vertex)
{
    float* p = (float*)Geo.Positions;
    return float3(p[vertex * 3u], p[vertex * 3u + 1u], p[vertex * 3u + 2u]);
}

public float3 LoadPrevPosition(uint vertex)
{
    uint64_t addr = Geo.PrevPositions != 0ull ? Geo.PrevPositions : Geo.Positions;
    float* p = (float*)addr;
    return float3(p[vertex * 3u], p[vertex * 3u + 1u], p[vertex * 3u + 2u]);
}

public float3 DecodeOctahedral(uint packed)
{
    float2 e = max(float2(float(int(packed << 16) >> 16), float(int(packed) >> 16)) / 32767.0, -1.0);
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    if (n.z < 0.0)
        n.xy = (1.0 - abs(n.yx)) * select(n.xy >= 0.0, float2(1.0), float2(-1.0));
    return normalize(n);
}

// Decodes an IEEE half by hand, so the shader needs no 16-bit capability.
public uint EncodeOctahedral(float3 n)
{
    float2 e = n.xy / max(abs(n.x) + abs(n.y) + abs(n.z), 1e-7);
    if (n.z < 0.0) e = (1.0 - abs(e.yx)) * select(e >= 0.0, float2(1.0), float2(-1.0));
    int2 q = int2(round(clamp(e, -1.0, 1.0) * 32767.0));
    return (uint(q.x) & 0xFFFFu) | (uint(q.y) << 16u);
}

public float HalfToFloat(uint h)
{
    uint sign = (h & 0x8000u) << 16;
    uint exponent = (h >> 10) & 0x1Fu;
    uint mantissa = h & 0x3FFu;
    if (exponent == 0u) return asfloat(sign) + (sign != 0u ? -1.0 : 1.0) * float(mantissa) * 5.9604645e-8;
    if (exponent == 31u) return asfloat(sign | 0x7F800000u | (mantissa << 13));
    return asfloat(sign | ((exponent + 112u) << 23) | (mantissa << 13));
}

public struct VertexAttributes
{
    public float3 Normal;
    public float4 Tangent;
    public float2 Uv;
};

public VertexAttributes LoadAttributes(uint vertex)
{
    uint* a = (uint*)Geo.Attributes + vertex * 4u;
    VertexAttributes v;
    v.Normal = DecodeOctahedral(a[0]);
    v.Tangent = float4(DecodeOctahedral(a[1]), asfloat(a[3]));
    v.Uv = float2(HalfToFloat(a[2] & 0xFFFFu), HalfToFloat(a[2] >> 16));
    return v;
}

public float4x4 LoadTransform(uint instance) { return ((float4x4*)Geo.Transforms)[instance]; }
public float4x4 LoadPrevTransform(uint instance) { return ((float4x4*)Geo.PrevTransforms)[instance]; }
public uint LoadMaterialIndex(uint instance) { return ((uint*)Geo.MaterialIndices)[instance]; }

// The material of a vertex whose mesh may be several submeshes in one (CookedMesh.MergeSubmeshes).
public uint LoadMaterialIndex(uint instance, uint vertex)
{
    return LoadMaterialIndex(instance) + (((uint*)Geo.Attributes)[vertex * 4u + 3u] & 0xFFFFu);
}
public uint LoadInstanceId(uint slot) { return ((uint*)Geo.InstanceIds)[slot] & 0xFFFFFFu; }

// The culling's list holds an instance's index with how far it has changed into its next level of detail (cull).
public uint DrawnInstance(uint drawn) { return drawn & 0xFFFFFFu; }
public float DrawnMorph(uint drawn) { return float(drawn >> 24u) / 255.0; }

// Normals transform by the cofactor matrix, which stays right under non-uniform scale.
public float3 TransformNormal(float3 n, float4x4 m)
{
    float3 r0 = m[0].xyz, r1 = m[1].xyz, r2 = m[2].xyz;
    return normalize(mul(n, float3x3(cross(r1, r2), cross(r2, r0), cross(r0, r1))));
}

public float3 TransformDirection(float3 d, float4x4 m)
{
    return normalize(mul(d, (float3x3)m));
}

public float4 SampleBindless(uint texture, float2 uv)
{
    return sxTextures[NonUniformResourceIndex(texture - 1u)].Sample(sxSamplers[RepeatSampler], uv);
}

// Where a material's textures are read, and how wide: UvPixel takes the width from the pixels next to a fragment, and
// UvGradient has it given, as compute shaders have no such neighbours.
public interface IMaterialUv
{
    public float4 Sample(uint texture);
};

public struct UvPixel : IMaterialUv
{
    public float2 Uv;

    public __init(float2 uv) { Uv = uv; }
    public float4 Sample(uint texture) { return SampleBindless(texture, Uv); }
};

public struct UvGradient : IMaterialUv
{
    public float2 Uv;
    public float2 Dx; // change to the pixel on the right
    public float2 Dy; // and to the one below

    public __init(float2 uv, float2 dx, float2 dy) { Uv = uv; Dx = dx; Dy = dy; }

    // The sampler adds an upscaler's level-of-detail bias to gradients too, so Frame.MipLodBiasScale has no place here.
    public float4 Sample(uint texture)
    {
        return sxTextures[NonUniformResourceIndex(texture - 1u)].SampleGrad(sxSamplers[RepeatSampler], Uv, Dx, Dy);
    }
};

// The surface's normal with the material's normal map.
public float3 MappedNormal(MaterialRecord mat, float2 uv, float3 normal, float4 tangent)
{
    return MappedNormal(mat, UvPixel(uv), normal, tangent);
}

public float3 MappedNormal<U : IMaterialUv>(MaterialRecord mat, U uv, float3 normal, float4 tangent)
{
    float3 n = normalize(normal);
    if (mat.NormalTex == NoTexture) return n;
    float2 xy = uv.Sample(mat.NormalTex).xy * 2.0 - 1.0;
    float3 t = tangent.xyz - n * dot(n, tangent.xyz);
    float lengthSq = dot(t, t);
    if (lengthSq <= 1e-8) return n;
    t *= rsqrt(lengthSq);
    float3 b = cross(n, t) * tangent.w;
    float3 tn = float3(xy, sqrt(saturate(1.0 - dot(xy, xy))));
    return normalize(tn.x * t + tn.y * b + tn.z * n);
}

public float MaterialAlpha(MaterialRecord mat, float2 uv)
{
    float alpha = mat.BaseColorFactor.a;
    if (mat.BaseColorTex != NoTexture) alpha *= SampleBindless(mat.BaseColorTex, uv).a;
    return alpha;
}

public bool ShouldDitherDiscard(float ditherFade, float2 fragPos)
{
    if (ditherFade <= 0.001) return false;
    if (ditherFade >= 0.999) return true;
    float ign = frac(52.9829189 * frac(dot(floor(fragPos), float2(0.06711056, 0.00583715))));
    return ign < ditherFade;
}

// ---- Meshlets ----

public struct Meshlet
{
    public uint VertexOffset;
    public uint VertexCount;
    public uint TriangleOffset;
    public uint TriangleCount;
    public float3 Center;
    public float Radius;
    public float3 ConeAxis;
    public float ConeCutoff;
};

public Meshlet LoadMeshlet(uint index)
{
    // MeshletDescriptor is 15 words: offsets and counts, bounds, cone apex, axis and cutoff.
    uint* w = (uint*)Geo.Meshlets + index * 15u;
    Meshlet m;
    m.VertexOffset = w[0];
    m.VertexCount = w[1];
    m.TriangleOffset = w[2];
    m.TriangleCount = w[3];
    m.Center = float3(asfloat(w[4]), asfloat(w[5]), asfloat(w[6]));
    m.Radius = asfloat(w[7]);
    m.ConeAxis = float3(asfloat(w[11]), asfloat(w[12]), asfloat(w[13]));
    m.ConeCutoff = asfloat(w[14]);
    return m;
}

public uint LoadMeshletVertex(uint index) { return ((uint*)Geo.MeshletVertices)[index]; }

// A meshlet's vertex on its way to the one it becomes in the next level of detail.
public struct MorphVertex
{
    public uint From;
    public uint To;
    public float Morph;

    public float3 Position()
    {
        float3 p = LoadPosition(From);
        return Morph > 0.0 && To != From ? lerp(p, LoadPosition(To), Morph) : p;
    }

    public float3 PrevPosition()
    {
        float3 p = LoadPrevPosition(From);
        return Morph > 0.0 && To != From ? lerp(p, LoadPrevPosition(To), Morph) : p;
    }

    public VertexAttributes Attributes()
    {
        VertexAttributes a = LoadAttributes(From);
        if (Morph <= 0.0 || To == From) return a;
        VertexAttributes b = LoadAttributes(To);
        // Opposite normals meet at zero.
        float3 n = lerp(a.Normal, b.Normal, Morph);
        a.Normal = dot(n, n) > 1e-4 ? normalize(n) : a.Normal;
        float3 t = lerp(a.Tangent.xyz, b.Tangent.xyz, Morph);
        a.Tangent.xyz = dot(t, t) > 1e-4 ? normalize(t) : a.Tangent.xyz;
        a.Uv = lerp(a.Uv, b.Uv, Morph);
        return a;
    }
};

public MorphVertex WholeVertex(uint vertex)
{
    MorphVertex v;
    v.From = vertex;
    v.To = vertex;
    v.Morph = 0.0;
    return v;
}

public MorphVertex LoadMorphVertex(uint index, float morph)
{
    MorphVertex v;
    v.From = LoadMeshletVertex(index);
    v.To = morph > 0.0 ? ((uint*)Geo.MeshletMorphs)[index] : v.From;
    v.Morph = morph;
    return v;
}

public uint3 LoadMeshletTriangle(Meshlet m, uint triangle)
{
    uint* words = (uint*)Geo.MeshletTriangles;
    uint b = m.TriangleOffset + triangle * 3u;
    return uint3(
        (words[b >> 2u] >> ((b & 3u) * 8u)) & 0xFFu,
        (words[(b + 1u) >> 2u] >> (((b + 1u) & 3u) * 8u)) & 0xFFu,
        (words[(b + 2u) >> 2u] >> (((b + 2u) & 3u) * 8u)) & 0xFFu);
}

// Per batch: first slot in the instance list, unused, first meshlet, meshlet count.
public uint4 LoadBatch(uint batch) { return ((uint4*)Geo.Batches)[batch]; }
public uint LoadBatchInstanceCount(uint batch) { return ((uint*)Geo.Counters)[batch]; }

public static const uint TaskGroupSize = 32u;

// The meshlets a task group keeps, each with its instance.
public struct TaskPayload
{
    public uint Instances[32];
    public uint Meshlets[32];
};

// Frustum test of a world-space sphere against the current view-projection's side and far planes, plus the
// near plane unless this draws a shadow cascade, which keeps casters behind the light's near plane.
public bool SphereInView(float3 center, float radius)
{
    float4x4 vp = CurrentViewProj();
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
    if (Push.Cascade == NoCascade)
    {
        float4 pl = c3 - c2;
        if (dot(pl.xyz, center) + pl.w < -radius * length(pl.xyz)) return false;
    }
    return true;
}

// Task shader body for one lane. A batch's visible instances times its meshlets make a list of (instance,
// meshlet) pairs, and each task group takes 32 of them, so small meshes don't leave lanes idle. Culls the
// lane's meshlet by frustum, and by normal cone for the camera. `instance` is for DrawnInstance and DrawnMorph.
public bool CullMeshlet(uint3 groupId, uint lane, uint drawIndex, out uint meshlet, out uint instance)
{
    // Groups wrap into rows of 65535 (cull_finalize); the last row's tail is past the end.
    return CullMeshletPair((groupId.x + groupId.y * 65535u) * TaskGroupSize + lane, drawIndex, meshlet, instance);
}

// The same test for mesh groups without a task stage, which take one (instance, meshlet) pair each.
public bool CullMeshletGroup(uint3 groupId, uint drawIndex, out uint meshlet, out uint instance)
{
    return CullMeshletPair(groupId.x + groupId.y * 65535u, drawIndex, meshlet, instance);
}

bool CullMeshletPair(uint pair, uint drawIndex, out uint meshlet, out uint instance)
{
    uint batch = ((uint*)Geo.Counters)[Push.FirstBatch + drawIndex];
    uint4 b = LoadBatch(batch);
    meshlet = 0u;
    instance = 0u;
    if (b.w == 0u || pair >= LoadBatchInstanceCount(batch) * b.w) return false;
    instance = ((uint*)Geo.InstanceIds)[b.x + pair / b.w];
    meshlet = b.z + pair % b.w;

    Meshlet m = LoadMeshlet(meshlet);
    float4x4 world = LoadTransform(DrawnInstance(instance));
    float scale = sqrt(max(dot(world[0].xyz, world[0].xyz), max(dot(world[1].xyz, world[1].xyz), dot(world[2].xyz, world[2].xyz))));
    float3 center = mul(float4(m.Center, 1.0), world).xyz;
    float radius = m.Radius * scale;
    if (!SphereInView(center, radius)) return false;
    if (m.ConeCutoff >= 1.0 || Push.Cascade != NoCascade || DrawnMorph(instance) > 0.0) return true;

    // Bounding-sphere form of the cone test, so the apex isn't needed.
    float3 axis = TransformDirection(m.ConeAxis, world);
    float3 toCenter = center - Frame.CameraPosNear.xyz;
    return dot(toCenter, axis) < m.ConeCutoff * length(toCenter) + radius;
}
