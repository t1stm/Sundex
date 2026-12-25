// Transparent mesh-shader renderer for stateful GPU snow & rain precipitation.
// Runs inside SkyTransparentParticles (ColorCount = 1 HDR target, reversed-Z depth test, depth write off,
// premultiplied alpha). One thread per particle, 64 particles = up to 256 verts, 128 tris per workgroup.
import sundex;
import r3d_common;
import r3d_atmosphere;
import world_terrain;
import seasons;

struct PrecipParticle
{
    float3 Pos;
    float  Seed;
    float3 PrevPos;
    float  Age;
};

struct PrecipDrawUniforms
{
    float4 boxCenterAndDt;      // xyz = camera-centered box center, w = dt (s)
    float4 boxHalfAndIntensity; // xyz = (16, 8, 16), w = intensity [0..1]
    float4 camRightAndSeason;   // xyz = camera right, w = season [0, 4)
    float4 camUpAndTime;        // xyz = camera up, w = time (s)
    uint4  countsAndFlags;      // x = activeCount, y = isRain (0/1), z = unused, w = unused
};

[[vk::binding(7, 0)]] Sampler2DArrayShadow ShadowMap;
[[vk::binding(10, 0)]] StructuredBuffer<PrecipParticle> Particles;
[[vk::binding(11, 0)]] ConstantBuffer<PrecipDrawUniforms> Precip;
[[vk::binding(12, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(13, 0)]] Sampler2DArray VistaAtlas;

struct PrecipVertex
{
    float4 Pos      : SV_Position;
    float2 LocalUv  : TEXCOORD0; // [-1, 1] x [-1, 1]
    float4 ColorAlp : TEXCOORD1; // rgb = lit linear HDR color, a = alpha
    float2 Meta     : TEXCOORD2; // x = seed, y = isRain (0 or 1)
};

groupshared uint sAlive;

float SampleParticleShadow(float3 worldPos)
{
    for (uint c = 0u; c < 4u; c++)
    {
        float4 sc = mul(float4(worldPos, 1.0), Frame.CascadeVP[c]);
        float2 uv = float2(sc.x * 0.5 + 0.5, 0.5 - sc.y * 0.5);
        if (all(uv > 0.01) && all(uv < 0.99) && sc.z > 0.0 && sc.z < 1.0)
        {
            float reference = sc.z + Frame.CascadeBias[c];
            return ShadowMap.SampleCmpLevelZero(float3(uv, float(c)), reference);
        }
    }
    return 1.0;
}

struct PrecipQuad
{
    bool Alive;
    float3 Center;
    float3 HalfU;
    float3 HalfV;
    float4 ColorAlpha;
    float Seed;
    bool IsRain;
};

PrecipQuad particleQuad(uint idx)
{
    bool alive = false;
    float3 center = float3(0.0);
    float3 halfU = float3(0.0);
    float3 halfV = float3(0.0);
    float4 colorAlpha = float4(0.0, 0.0, 0.0, 0.0);
    float seed = 0.0;
    bool isRain = Precip.countsAndFlags.y != 0u;

    if (idx < Precip.countsAndFlags.x)
    {
        PrecipParticle p = Particles[idx];
        seed = p.Seed;
        float3 camPos = Frame.CameraPosNear.xyz;
        float3 toPart = p.Pos - camPos;
        float camDist = length(toPart);

        // Quick distance & frustum rejection before height/shadow lookups.
        float4 centerClip = ViewClip(p.Pos);
        bool inFrustum = centerClip.w > 0.45 && camDist > 0.50;
        if (inFrustum)
        {
            float3 ndc = centerClip.xyz / centerClip.w;
            inFrustum = abs(ndc.x) <= 1.14 && abs(ndc.y) <= 1.14 && ndc.z > 0.0 && ndc.z <= 1.0;
        }

        if (inFrustum)
        {
            float3 boxCenter = Precip.boxCenterAndDt.xyz;
            float3 boxHalf   = Precip.boxHalfAndIntensity.xyz;
            float  dt        = max(Precip.boxCenterAndDt.w, 1e-4);

            // Near-lens and toroidal box-edge fades.
            float nearFade = smoothstep(0.55, 1.45, camDist);
            float3 relBox  = abs(p.Pos - boxCenter) / boxHalf;
            float boxEdge  = max(max(relBox.x, relBox.y), relBox.z);
            float edgeFade = 1.0 - smoothstep(0.70, 1.0, boxEdge);

            // Ground clearance & seasonal canopy shelter (VistaAtlas.a + HeightAtlas + seasons).
            float groundY = sampleClipmapHeight(HeightAtlas, p.Pos.xz, 0u);
            float aboveGround = p.Pos.y - groundY;
            float groundFade = smoothstep(-0.05, 0.25, aboveGround);

            float stand = sampleVistaSurface(VistaAtlas, p.Pos.xz, 0u).a;
            float leafCover = seasonLeafScale(Precip.camRightAndSeason.w, 0u, 0.0);
            float maxShelter = isRain ? 0.52 : 0.65;
            float shelter = smoothstep(0.45, 0.88, stand)
                          * (1.0 - smoothstep(6.5, 10.5, aboveGround))
                          * lerp(0.16, maxShelter, leafCover);
            float shelterVis = 1.0 - shelter;

            // Distance attenuation for organic atmospheric depth.
            float distFade = 1.0 - smoothstep(10.5, 16.0, camDist);
            float baseFade = nearFade * edgeFade * groundFade * shelterVis * distFade;

            float3 delta = p.Pos - p.PrevPos;
            float segLen = length(delta);

            // Guard against wrapped/teleported streaks on rain.
            bool validStreak = !isRain || (segLen > 1e-4 && segLen < 1.8);

            if (baseFade > 0.005 && validStreak)
            {
                // World-space pixel size at particle distance for anti-aliased subpixel clamping.
                float pixelSize = camDist / max(Frame.ScreenProj.y * 0.5 * Frame.ScreenProj.w, 1.0);
                float3 viewDir  = toPart / camDist; // camera -> particle
                float3 toCam    = -viewDir;

                float3 axisU;
                float3 axisV;
                float  halfW;
                float  halfH;
                float  coverage = 1.0;

                if (isRain)
                {
                    float3 vel = delta / dt;
                    float speed = length(vel);
                    float3 velDir = delta / segLen;

                    // Velocity-aligned streak perpendicular to view direction.
                    float3 side = cross(toCam, velDir);
                    float sideLen = length(side);
                    axisU = sideLen > 1e-3 ? (side / sideLen) : Precip.camRightAndSeason.xyz;
                    axisV = velDir;

                    // Framerate-independent streak length (18..38 cm) and fine glistening width.
                    float physHalfW = lerp(0.0026, 0.0042, frac(seed * 9.13));
                    float minHalfW  = 0.95 * pixelSize;
                    halfW    = max(physHalfW, minHalfW);
                    coverage = pow(saturate(physHalfW / halfW), 0.72) * smoothstep(0.08, 0.35, sideLen);
                    halfH    = clamp(speed * 0.0155 * lerp(0.85, 1.25, frac(seed * 5.71)), 0.10, 0.21);
                }
                else
                {
                    // Soft camera-facing snowflake quad (0.9..2.0 cm radius) gently elongated along motion.
                    float physR = lerp(0.009, 0.020, frac(seed * 13.37));
                    float minR  = 0.85 * pixelSize;
                    float r     = min(max(physR, minR), pixelSize * 5.5);
                    coverage    = saturate(physR / max(r, 1e-5));

                    float3 right = Precip.camRightAndSeason.xyz;
                    float3 up    = Precip.camUpAndTime.xyz;
                    float speed  = segLen / dt;
                    float stretch = 1.0 + min(speed * 0.045, 0.32);

                    if (segLen > 1e-4)
                    {
                        float3 projVel = delta - toCam * dot(delta, toCam);
                        float pvLen = length(projVel);
                        if (pvLen > 1e-4)
                        {
                            axisV = projVel / pvLen;
                            axisU = normalize(cross(axisV, toCam));
                        }
                        else
                        {
                            axisU = right;
                            axisV = up;
                        }
                    }
                    else
                    {
                        axisU = right;
                        axisV = up;
                    }

                    // Gentle per-flake tumble rotation for crystal variety.
                    float angle = seed * 6.2831853 + Precip.camUpAndTime.w * lerp(-1.4, 1.4, frac(seed * 3.9));
                    float ca = cos(angle);
                    float sa = sin(angle);
                    float3 rotU = axisU * ca + axisV * sa;
                    float3 rotV = -axisU * sa + axisV * ca;
                    axisU = rotU;
                    axisV = rotV;

                    halfW = r;
                    halfH = r * stretch;
                }

                // Per-particle physical lighting: Sun + ShadowMap cascades + Cloud shadows + HG forward scattering + Ambient.
                float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
                float cosTheta = dot(viewDir, sunL);
                float sunShadow = SampleParticleShadow(p.Pos);
                float cloudShadow = EvaluateCloudShadow(
                    p.Pos, sunL, Frame.CloudShadowInfo.xy, Frame.CloudShadowInfo.z,
                    Frame.CloudShadowInfo.w, Frame.HorizonColor.w, Frame.CloudShadowContrast);
                float directVis = sunShadow * cloudShadow;
                float3 sunRad = Frame.SunColor.rgb * Frame.SunDirIntensity.w;
                float3 skyAmb = lerp(Frame.AmbientGround.rgb, Frame.AmbientSky.rgb, 0.65) * Frame.AmbientSky.w;

                float3 litColor;
                float alpha;
                if (isRain)
                {
                    float hg = PhaseHG(cosTheta, 0.72) * 12.5663706;
                    float3 directLit = sunRad * (0.20 + 0.24 * min(hg, 4.5)) * directVis;
                    float3 ambLit    = Frame.HorizonColor.rgb * 0.58 + skyAmb * 1.45;
                    litColor = float3(0.86, 0.92, 0.98) * (directLit + ambLit);
                    alpha = baseFade * coverage * lerp(0.68, 0.94, frac(seed * 4.3));
                }
                else
                {
                    float hg = PhaseHG(cosTheta, 0.56) * 12.5663706;
                    float scatter = lerp(0.58, 1.48, saturate(hg * 0.36));
                    float3 directLit = sunRad * (0.28 * scatter) * directVis;
                    float3 ambLit    = skyAmb * 0.95 + Frame.HorizonColor.rgb * 0.24;
                    litColor = float3(0.93, 0.96, 1.00) * (directLit + ambLit);
                    alpha = baseFade * coverage * lerp(0.66, 0.90, frac(seed * 6.1));
                }

                litColor = ApplyAerialPerspective(
                    litColor, p.Pos, camPos, sunL,
                    Frame.SunColor.rgb * Frame.SunColor.w, Frame.HorizonColor.rgb, Frame.ZenithColor.rgb,
                    Frame.AtmosphereFog, Frame.ValleyHaze);

                center = p.Pos;
                halfU = axisU * halfW;
                halfV = axisV * halfH;
                colorAlpha = float4(litColor, saturate(alpha));
                alive = true;
            }
        }
    }

    PrecipQuad quad;
    quad.Alive = alive;
    quad.Center = center;
    quad.HalfU = halfU;
    quad.HalfV = halfV;
    quad.ColorAlpha = colorAlpha;
    quad.Seed = seed;
    quad.IsRain = isRain;
    return quad;
}

PrecipVertex quadVertex(PrecipQuad quad, uint corner)
{
    PrecipVertex v;
    v.LocalUv  = float2((corner & 1u) != 0u ? 1.0 : -1.0, (corner & 2u) != 0u ? 1.0 : -1.0);
    v.Pos      = ViewClip(quad.Center + quad.HalfU * v.LocalUv.x + quad.HalfV * v.LocalUv.y);
    v.ColorAlp = quad.ColorAlpha;
    v.Meta     = float2(quad.Seed, quad.IsRain ? 1.0 : 0.0);
    return v;
}

[shader("mesh")]
[outputtopology("triangle")]
[numthreads(64, 1, 1)]
void meshMain(
    uint3 groupId : SV_GroupID,
    uint gtid : SV_GroupIndex,
    OutputVertices<PrecipVertex, 256> verts,
    OutputIndices<uint3, 128> tris)
{
    if (gtid == 0u) sAlive = 0u;
    GroupMemoryBarrierWithGroupSync();

    uint idx = groupId.x * 64u + gtid;

    PrecipQuad quad = particleQuad(idx);
    bool alive = quad.Alive;
    uint slot = 0u;
    if (alive) InterlockedAdd(sAlive, 1u, slot);
    GroupMemoryBarrierWithGroupSync();
    SetMeshOutputCounts(sAlive * 4u, sAlive * 2u);
    if (!alive) return;

    uint vBase = slot * 4u;
    for (uint corner = 0u; corner < 4u; ++corner) verts[vBase + corner] = quadVertex(quad, corner);
    tris[slot * 2u]      = uint3(vBase, vBase + 1u, vBase + 3u);
    tris[slot * 2u + 1u] = uint3(vBase, vBase + 3u, vBase + 2u);
}

// The same group as one instance, for GPUs without mesh shaders.
[shader("vertex")]
PrecipVertex vertexMain(uint vertex : SV_VertexID, uint group : SV_InstanceID)
{
    PrecipQuad quad = particleQuad(group * 64u + (vertex >> 2u));
    if (quad.Alive) return quadVertex(quad, vertex & 3u);
    PrecipVertex o = (PrecipVertex)0;
    o.Pos = OutsideClip;
    return o;
}

[shader("fragment")]
float4 fragmentMain(PrecipVertex i) : SV_Target0
{
    if (i.ColorAlp.a <= 0.002) discard;

    float mask;
    if (i.Meta.y > 0.5)
    {
        // Rain streak: crisp glossy core across width, smooth taper at head and tail.
        float across = exp(-i.LocalUv.x * i.LocalUv.x * 4.8);
        float along  = saturate(1.0 - i.LocalUv.y * i.LocalUv.y);
        // Slightly brighter leading drop tip toward the bottom (-y along downward velocity).
        float headBoost = lerp(0.75, 1.15, saturate(0.5 - i.LocalUv.y * 0.5));
        mask = across * sqrt(along) * headBoost;
    }
    else
    {
        // Snowflake: soft airy crystalline flake with gentle radial falloff and subtle organic edge variation.
        float r2 = dot(i.LocalUv, i.LocalUv);
        if (r2 >= 1.0) discard;
        float r = sqrt(r2);
        float angle = atan2(i.LocalUv.y, i.LocalUv.x);
        float crystal = 1.0 + 0.06 * cos(angle * 6.0 + i.Meta.x * 12.566) * smoothstep(0.25, 0.85, r);
        float radial = saturate(r / crystal);
        float soft = 1.0 - smoothstep(0.08, 0.98, radial);
        mask = soft * soft;
    }

    float a = saturate(i.ColorAlp.a * mask);
    if (a <= 0.003) discard;

    // Premultiplied alpha output for SkyTransparentParticles (ColorCount = 1 HDR target).
    return float4(i.ColorAlp.rgb * a, a);
}
