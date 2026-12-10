// 64x16x64 ping-ponged toroidal 3D airflow & turbulence volume simulation.
// Couples WindField horizontal flow with terrain slope updrafts/downdrafts (HeightAtlas),
// canopy height drag & crown shear (VistaAtlas.a + seasons), static obstacle convergence updrafts
// (ObstacleMask), coherent 3D curl eddies, 3D semi-Lagrangian advection, and dynamic interactor wakes.
import wind_field;
import turbulence_field;
import world_terrain;
import seasons;

[[vk::binding(1, 0)]] ConstantBuffer<Turbulence3DParams> Turb;
[[vk::binding(2, 0)]] ConstantBuffer<WindFieldParams> Wind;
[[vk::binding(3, 0)]] Sampler3D PrevTurb;
[[vk::binding(4, 0)]] Sampler2D WindTex0;
[[vk::binding(5, 0)]] Sampler2D WindTex1;
[[vk::binding(6, 0)]] Sampler2D ObstacleMask;
[[vk::binding(7, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(8, 0)]] Sampler2DArray VistaAtlas;
[[vk::binding(9, 0)]] StructuredBuffer<WindInteractor> Interactors;
[[vk::binding(10, 0)]] RWTexture3D<float4> OutTurb;

struct TurbSimPush
{
    int4 OriginVoxel;     // xyz = current snapped voxel origin, w = reset flag (0/1)
    int4 PrevOriginVoxel; // xyz = previous frame snapped voxel origin, w = unused
};
[[vk::push_constant]] ConstantBuffer<TurbSimPush> Push;

static const uint GridXZ = 64u;
static const uint GridY  = 16u;
static const float3 VoxelSize = float3(0.5, 1.0, 0.5);

[shader("compute")]
[numthreads(8, 4, 8)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= GridXZ || tid.y >= GridY || tid.z >= GridXZ) return;

    // 1. 3D Toroidal mapping: find unique integer world voxel in [OriginVoxel, OriginVoxel + Size).
    int relX = int((tid.x - uint(Push.OriginVoxel.x)) & 63u);
    int relY = int((tid.y - uint(Push.OriginVoxel.y)) & 15u);
    int relZ = int((tid.z - uint(Push.OriginVoxel.z)) & 63u);
    int tx = Push.OriginVoxel.x + relX;
    int ty = Push.OriginVoxel.y + relY;
    int tz = Push.OriginVoxel.z + relZ;
    float3 worldPos = (float3(float(tx), float(ty), float(tz)) + 0.5) * VoxelSize;

    // 2. Base horizontal airflow from cascaded 2D WindField.
    WindSample ws = sampleWindCascaded(WindTex0, WindTex1, Wind, worldPos.xz);
    float2 baseVelXZ = ws.velocity;
    float baseSpeed = length(baseVelXZ);
    float baseGust = ws.gust;

    // 3. Terrain slope updrafts & downdrafts from Level 0 HeightAtlas.
    float groundY = sampleClipmapHeight(HeightAtlas, worldPos.xz, 0u);
    float3 terrainN = sampleClipmapNormal(HeightAtlas, worldPos.xz, 0u);
    float aboveGround = worldPos.y - groundY;
    float aboveMask = smoothstep(-1.2, 0.4, aboveGround);

    // -terrainN.xz / terrainN.y points uphill (+dh/dx, +dh/dz), so wind hitting a hill lifts upward.
    float2 uphillGrad = -terrainN.xz / max(terrainN.y, 0.25);
    float slopeDecay = exp(-max(aboveGround, 0.0) * 0.14);
    float slopeVy = clamp(dot(baseVelXZ, uphillGrad), -5.0, 5.0) * slopeDecay;
    float groundBoundaryDrag = lerp(0.58, 1.0, smoothstep(0.0, 2.2, aboveGround));

    // 4. Canopy height drag, crown-top shear, and forest-edge deflection (VistaAtlas.a + seasons).
    float stand = sampleVistaSurface(VistaAtlas, worldPos.xz, 0u).a;
    float deciduousLeaf = seasonLeafScale(Turb.sizeAndSeason.w, 0u, 0.0);
    // Even bare winter deciduous trees + evergreen spruces keep partial aerodynamic drag.
    float canopyDensity = stand * lerp(0.34, 1.0, deciduousLeaf);

    float inCrown = smoothstep(-0.5, 2.0, aboveGround) * (1.0 - smoothstep(10.0, 14.5, aboveGround));
    float crownDrag = lerp(1.0, 0.42, canopyDensity * inCrown);

    float crownTop = smoothstep(10.5, 13.8, aboveGround) * (1.0 - smoothstep(16.0, 20.0, aboveGround));
    float shearBoost = 1.0 + canopyDensity * crownTop * 0.28;

    float edgeVy = 0.0;
    float edgeTurb = 0.0;
    if (aboveGround > -0.5 && aboveGround < 18.0)
    {
        float sL = sampleVistaSurface(VistaAtlas, worldPos.xz - float2(2.0, 0.0), 0u).a;
        float sR = sampleVistaSurface(VistaAtlas, worldPos.xz + float2(2.0, 0.0), 0u).a;
        float sD = sampleVistaSurface(VistaAtlas, worldPos.xz - float2(0.0, 2.0), 0u).a;
        float sU = sampleVistaSurface(VistaAtlas, worldPos.xz + float2(0.0, 2.0), 0u).a;
        float2 standGrad = float2(sR - sL, sU - sD) * 0.25;
        float edgeMask = smoothstep(0.0, 3.0, aboveGround) * (1.0 - smoothstep(12.0, 18.0, aboveGround));
        float entering = max(dot(baseVelXZ, standGrad), 0.0);
        edgeVy = entering * 1.45 * edgeMask * lerp(0.45, 1.0, deciduousLeaf);
        edgeTurb = length(standGrad) * baseSpeed * 0.40 * edgeMask;
    }

    // 5. Static obstacle convergence updraft (ObstacleMask: 0 = blocked trunk/cliff, 1 = open air).
    float obsVy = 0.0;
    float obsTurb = 0.0;
    float obsHorizDrag = 1.0;
    float2 obsUv = (worldPos.xz - Wind.obstacleOriginXZ) * Wind.invObstacleSize;
    if (aboveGround < 11.0 && all(obsUv >= 0.004) && all(obsUv <= 0.996))
    {
        float obs = ObstacleMask.SampleLevel(obsUv, 0.0).r;
        const float du = 1.5 / 256.0;
        float obsL = ObstacleMask.SampleLevel(obsUv - float2(du, 0.0), 0.0).r;
        float obsR = ObstacleMask.SampleLevel(obsUv + float2(du, 0.0), 0.0).r;
        float obsD = ObstacleMask.SampleLevel(obsUv - float2(0.0, du), 0.0).r;
        float obsU = ObstacleMask.SampleLevel(obsUv + float2(0.0, du), 0.0).r;
        float2 obsGrad = float2(obsR - obsL, obsU - obsD);

        // -obsGrad points into the obstacle; wind colliding with it curls upward and generates eddies.
        float lowLayer = smoothstep(-0.5, 0.8, aboveGround) * (1.0 - smoothstep(6.0, 10.5, aboveGround));
        float conv = max(dot(baseVelXZ, -obsGrad), 0.0);
        obsVy = conv * 1.75 * lowLayer;
        obsTurb = ((1.0 - obs) * baseSpeed * 0.22 + conv * 0.55) * lowLayer;
        obsHorizDrag = lerp(1.0, lerp(0.35, 1.0, obs), lowLayer);
    }

    // 6. Coherent 3D divergence-free curl eddies scaled by gust strength.
    float3 curl = evalTurbulenceCurl3D(worldPos, Wind, Turb.originAndTime.w, baseGust);
    curl.y *= smoothstep(0.0, 1.5, aboveGround);

    float2 targetXZ = baseVelXZ * (groundBoundaryDrag * crownDrag * shearBoost * obsHorizDrag) + curl.xz;
    float targetY = slopeVy + edgeVy + obsVy + curl.y * 0.95;
    float3 targetVel = float3(targetXZ.x, targetY, targetXZ.y) * aboveMask;
    float targetTurb = clamp((baseGust * 0.65 + length(curl) * 0.35 + edgeTurb + obsTurb) * aboveMask, 0.0, 2.5);

    // 7. 3D Semi-Lagrangian advection + exponential relaxation.
    bool newlyExposed = Push.OriginVoxel.w != 0
        || tx < Push.PrevOriginVoxel.x || tx >= Push.PrevOriginVoxel.x + int(GridXZ)
        || ty < Push.PrevOriginVoxel.y || ty >= Push.PrevOriginVoxel.y + int(GridY)
        || tz < Push.PrevOriginVoxel.z || tz >= Push.PrevOriginVoxel.z + int(GridXZ);

    float dt = clamp(Turb.invSizeAndDt.w, 0.0005, 0.05);
    float4 state = float4(targetVel, targetTurb);

    if (!newlyExposed)
    {
        float3 uvwNow = worldPos * Turb.invSizeAndDt.xyz;
        float4 prevHere = PrevTurb.SampleLevel(uvwNow, 0.0);

        float3 advectWorld = worldPos - prevHere.rgb * (dt * 0.45);
        int3 advVoxel = int3(floor(advectWorld / VoxelSize));
        bool advValid = advVoxel.x >= Push.PrevOriginVoxel.x && advVoxel.x < Push.PrevOriginVoxel.x + int(GridXZ)
                     && advVoxel.y >= Push.PrevOriginVoxel.y && advVoxel.y < Push.PrevOriginVoxel.y + int(GridY)
                     && advVoxel.z >= Push.PrevOriginVoxel.z && advVoxel.z < Push.PrevOriginVoxel.z + int(GridXZ);
        float4 prev = advValid ? PrevTurb.SampleLevel(advectWorld * Turb.invSizeAndDt.xyz, 0.0) : prevHere;

        float velAlpha = 1.0 - exp(-dt * 2.6);
        float turbAlpha = 1.0 - exp(-dt * 3.0);
        state.rgb = lerp(prev.rgb, targetVel, velAlpha);
        state.a   = lerp(prev.a, targetTurb, turbAlpha);
    }

    // 8. 3D dynamic interactor wakes (player movement kicks up localized upward snow/air swirls).
    uint count = Wind.interactorCount;
    for (uint i = 0u; i < count; i++)
    {
        WindInteractor inter = Interactors[i];
        float radius = inter.posAndRadius.w;
        if (radius <= 1e-4) continue;

        float3 delta = worldPos - inter.posAndRadius.xyz;
        float3 scaled = float3(delta.x, delta.y * 0.72, delta.z);
        float distSq = dot(scaled, scaled);
        float effR = radius * 1.45;
        if (distSq >= effR * effR) continue;

        float dist = sqrt(max(distSq, 1e-6));
        float falloff = 1.0 - dist / effR;
        float smoothFalloff = falloff * falloff * (3.0 - 2.0 * falloff);

        float2 horiz = delta.xz;
        float hLen = length(horiz);
        float2 radialXZ = hLen > 1e-3 ? (horiz / hLen) : float2(1.0, 0.0);
        float2 swirlXZ = float2(-radialXZ.y, radialXZ.x);

        float strength = abs(inter.velAndFlags.w);
        float3 moveVel = inter.velAndFlags.xyz;
        float moveSpeed = length(moveVel);

        float3 wake = float3(
            radialXZ.x * (1.8 * strength) + moveVel.x * 0.75 + swirlXZ.x * (0.45 * moveSpeed),
            (0.85 * strength + 0.35 * moveSpeed),
            radialXZ.y * (1.8 * strength) + moveVel.z * 0.75 + swirlXZ.y * (0.45 * moveSpeed)
        ) * smoothFalloff;

        state.rgb = lerp(state.rgb, state.rgb + wake, saturate(smoothFalloff * 0.85));
        state.a = max(state.a, smoothFalloff * saturate(0.45 + moveSpeed * 0.16));
    }

    // Clamp 3D airflow velocity and eddy energy for numerical stability.
    float vLen = length(state.rgb);
    if (vLen > 16.0) state.rgb *= (16.0 / vLen);
    state.a = clamp(state.a, 0.0, 2.5);

    OutTurb[tid.xyz] = state;
}
