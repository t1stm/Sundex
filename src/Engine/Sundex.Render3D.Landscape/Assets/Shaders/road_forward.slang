// Paved roads: roadway with its paint, cracks and placed details, gravel shoulders, curbs and sidewalks.
import sundex;
import sundex_bindless;
import r3d_common;
import r3d_lighting;
import r3d_forward;
import road_common;
import road_paint;
import surface_noise;
import seasons;
import world_terrain;
import distant_lighting;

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

static const uint FlagEdgeLines = 1u;
static const uint FlagYellowCentre = 2u;
static const uint FlagCracks = 4u;      // the road's texture has cracks in its alpha
static const uint FlagTurnRoad = 8u;    // it has no direction, so a turned copy can hide its repeats
static const uint FlagTurnSidewalk = 16u;
static const uint FlagLaneLines = 32u;
static const uint FlagEmergencyLeft = 64u; // the outermost lane there is only for emergencies
static const uint FlagEmergencyRight = 128u;

static const uint LineDashed = 2u; // RoadLine
static const uint LineSolid = 3u;
static const uint LineDouble = 4u;

static const uint LaneBus = 1u; // RoadLaneKind
static const uint LaneBike = 2u;
static const uint LaneParking = 3u;
static const uint LaneMedian = 4u;

[[vk::binding(10, 0)]] StructuredBuffer<RoadDetailGpu> Details;
[[vk::binding(11, 0)]] ConstantBuffer<RoadUniforms> Info;
[[vk::binding(12, 0)]] StructuredBuffer<RoadPaintGpu> Paint;
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;

struct RoadPush
{
    uint FirstDetail;
    uint DetailCount;
    uint FirstPaint;
    uint PaintCount;
};
[[vk::push_constant]] ConstantBuffer<RoadPush> Draw;

struct RoadForwardVertex
{
    float4 Pos : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    float2 At : TEXCOORD2; // side, along
    float2 Direction : TEXCOORD3;
    float Extra : TEXCOORD4;
    nointerpolation uint Part : TEXCOORD5;
    float4 CurrClip : TEXCOORD6;
    float4 PrevClip : TEXCOORD7;
    float2 EdgeLines : TEXCOORD8; // how far the roadway's edge is, and the road that interrupts the lines
};

[shader("vertex")]
RoadForwardVertex vertexMain(RoadVertexIn v)
{
    RoadForwardVertex o;
    float3 world = v.PositionAlong.xyz;
    o.Pos = roadClipPosition(world);
    o.WorldPos = world;
    o.Normal = v.NormalSide.xyz;
    o.At = float2(v.NormalSide.w, v.PositionAlong.w);
    o.Direction = v.DirectionPartExtra.xy;
    o.Extra = v.DirectionPartExtra.w;
    o.Part = uint(v.DirectionPartExtra.z + 0.5);
    o.EdgeLines = v.EdgeLines;
    o.CurrClip = ViewClipNoJitter(world);
    o.PrevClip = PrevViewClip(world);
    return o;
}

// Perlin noise around 0.
float noise(float2 p) { return surfacePerlinSlope(p).x * 2.0 - 1.0; }

// A point on the road with how far it moves per pixel.
struct Place
{
    float2 At;
    float2 Dx;
    float2 Dy;
};

struct Layer
{
    float3 Color;
    float Alpha;
    float2 Tilt; // of the normal, towards +side and +along
    float Roughness;
    float Occlusion;
};

float4 sampleGrad(uint texture, float2 uv, float2 dx, float2 dy)
{
    return sxTextures[NonUniformResourceIndex(texture - 1u)].SampleGrad(sxSamplers[RepeatSampler], uv, dx, dy);
}

Layer sampleCopy(RoadTextures t, float2 uv, float2 dx, float2 dy)
{
    Layer l;
    float4 c = t.Color != NoTexture ? sampleGrad(t.Color, uv, dx, dy) : float4(0.35, 0.35, 0.35, 0.5);
    l.Color = c.rgb * t.Tint;
    l.Alpha = t.Height != NoTexture ? sampleGrad(t.Height, uv, dx, dy).r : c.a;
    float2 n = t.Normal != NoTexture ? (sampleGrad(t.Normal, uv, dx, dy).xy * 2.0 - 1.0) * max(t.NormalScale, 0.01) : float2(0.0);
    l.Tilt = float2(n.x, -n.y); // green points up the image, against v
    l.Roughness = t.Roughness;
    l.Occlusion = 1.0;
    if (t.Orm != NoTexture)
    {
        float4 orm = sampleGrad(t.Orm, uv, dx, dy);
        l.Roughness = clamp(t.Roughness * orm.g, 0.05, 1.0);
        l.Occlusion = orm.r;
    }
    return l;
}

float sampleRoadHeightLevel(RoadTextures t, float2 uv, float mip)
{
    if (t.Height != NoTexture)
        return sxTextures[NonUniformResourceIndex(t.Height - 1u)].SampleLevel(sxSamplers[RepeatSampler], uv, mip).r;
    if (t.Color != NoTexture)
        return sxTextures[NonUniformResourceIndex(t.Color - 1u)].SampleLevel(sxSamplers[RepeatSampler], uv, mip).a;
    return 0.5;
}

// Parallax occlusion mapping and heightfield sun self-shadowing for cobbled/paved roads and sidewalks.
float roadHeightRelief(RoadTextures t, inout Place p, float3 toCamera, float3 sunL, float3 side, float3 along, float3 normal, float distance)
{
    if (t.HeightDepth <= 0.001 || (t.Height == NoTexture && t.Color == NoTexture) || distance >= 24.0)
        return 1.0;

    float fade = 1.0 - smoothstep(14.0, 24.0, distance);
    float scale = 1.0 / max(t.Tile, 0.05);
    float2 uv = p.At * scale;
    float2 dx = p.Dx * scale;
    float2 dy = p.Dy * scale;
    uint heightTex = t.Height != NoTexture ? t.Height : t.Color;
    uint w, h;
    sxTextures[NonUniformResourceIndex(heightTex - 1u)].GetDimensions(w, h);
    float mip = max(0.5 * log2(max(max(dot(dx, dx), dot(dy, dy)), 1e-12) * float(w) * float(h)), 0.0);

    float3 v = toCamera / max(distance, 1e-4);
    float vz = dot(v, normal);
    float depthMetres = t.HeightDepth * fade;
    if (vz > 0.10)
    {
        float2 viewMetres = float2(dot(v, side), dot(v, along)) / max(vz, 0.25) * depthMetres;
        float2 across = viewMetres * scale;
        const float stride = 1.0 / 8.0;
        float2 top = uv + across * 0.5;
        float below = 0.0;
        while (below < 1.0 && sampleRoadHeightLevel(t, top - across * below, mip) < 1.0 - below)
            below += stride;
        float above = max(below - stride, 0.0);
        for (int s = 0; s < 3; s++)
        {
            float mid = 0.5 * (above + below);
            if (sampleRoadHeightLevel(t, top - across * mid, mip) < 1.0 - mid) above = mid;
            else below = mid;
        }
        float2 shifted = top - across * below;
        p.At += (shifted - uv) * t.Tile;
        uv = shifted;
    }

    float sunZ = dot(sunL, normal);
    if (sunZ <= 0.03) return 1.0;
    float startH = sampleRoadHeightLevel(t, uv, mip);
    float2 toSunUv = float2(dot(sunL, side), dot(sunL, along)) * scale;
    float rise = sunZ / max(depthMetres, 1e-4);
    float shade = 0.0;
    for (int k = 1; k <= 4; k++)
    {
        float reach = 0.004 * exp2(float(k) * 0.85);
        float blocked = sampleRoadHeightLevel(t, uv + toSunUv * reach, mip) - startH - rise * reach;
        shade = max(shade, saturate(blocked * depthMetres / (0.14 * reach + 0.0018)));
    }
    return 1.0 - 0.72 * shade * fade;
}

float roadCrownRoughness(float baseRough, float heightVal, float broad, float medium)
{
    float sheenEligible = smoothstep(0.92, 0.65, baseRough);
    if (sheenEligible <= 0.001) return clamp(baseRough, 0.05, 1.0);
    float damp = smoothstep(0.10, 0.72, broad * 0.62 + medium * 0.38);
    float crown = smoothstep(0.38, 0.78, heightVal);
    float polished = max(baseRough * lerp(0.70, 0.48, damp), 0.26);
    float rough = lerp(baseRough, polished, crown * sheenEligible);
    rough = lerp(rough, min(rough + 0.12, 0.98), (1.0 - crown) * sheenEligible * 0.7);
    return clamp(rough, 0.05, 1.0);
}

Layer mixLayers(Layer a, Layer b, float t)
{
    a.Color = lerp(a.Color, b.Color, t);
    a.Alpha = lerp(a.Alpha, b.Alpha, t);
    a.Tilt = lerp(a.Tilt, b.Tilt, t);
    a.Roughness = lerp(a.Roughness, b.Roughness, t);
    a.Occlusion = lerp(a.Occlusion, b.Occlusion, t);
    return a;
}

float2 quarterTurn(float2 v) { return float2(-v.y, v.x); }

Layer sampleLayer(RoadTextures t, Place p, bool turn)
{
    float scale = 1.0 / max(t.Tile, 0.05);
    Layer l = sampleCopy(t, p.At * scale, p.Dx * scale, p.Dy * scale);
    if (!turn) return l;
    float mask = smoothstep(-0.12, 0.12, noise(p.At * 0.31 + 7.3));
    if (mask <= 0.001) return l;
    float s = scale * 0.83;
    Layer other = sampleCopy(t, quarterTurn(p.At * s) + 0.37, quarterTurn(p.Dx * s), quarterTurn(p.Dy * s));
    other.Tilt = float2(other.Tilt.y, -other.Tilt.x);
    return mixLayers(l, other, mask);
}

float dashes(float along, float footprint)
{
    const float period = 9.0;
    float d = abs(frac(along / period) - 0.5) * period;
    return lerp(coverage(1.5 - d, 3.0, footprint), 1.0 / 3.0, saturate(footprint / period - 0.5));
}

// How far the lanes are led to where they are at the road's start and at its end.
float2 laneLead(float along)
{
    return float2(Info.StartTaper > 0.0 ? 1.0 - smoothstep(0.0, Info.StartTaper, along) : 0.0,
        Info.FinishTaper > 0.0 ? 1.0 - smoothstep(0.0, Info.FinishTaper, Info.Length - along) : 0.0);
}

float laneEdge(float4 edge, float2 lead) { return lerp(lerp(edge.x, edge.y, lead.x), edge.z, lead.y); }

struct LaneSpot
{
    float Left, Right; // edges
    uint Kind;
};

// The lane at a place. Beside the road it's the outermost one.
LaneSpot laneAt(float side, float2 lead)
{
    LaneSpot spot;
    spot.Left = laneEdge(Info.LeftEdge, lead);
    for (uint n = 0u; ; n++)
    {
        spot.Right = laneEdge(Info.Lanes[n], lead);
        spot.Kind = (uint(Info.Lanes[n].w + 0.5) >> 3) & 7u;
        if (side < spot.Right || n + 1u >= Info.LaneCount) return spot;
        spot.Left = spot.Right;
    }
    return spot;
}

struct LinePaint
{
    float All;
    float Centre; // the part of it between the two directions
    float Tint;   // of a bike lane
};

// The paint along the road. No lines run over a road that this one meets, or between lanes where it's to be bare.
LinePaint paintedLines(Place p, LaneSpot lane, float2 lead, float2 footprint, float2 edgeLines, bool yields, float bare)
{
    float side = p.At.x;
    float along = p.At.y;
    LinePaint paint = (LinePaint)0;
    float width = max(footprint.x, footprint.y);
    float left = laneEdge(Info.LeftEdge, lead);
    float right = laneEdge(Info.Lanes[Info.LaneCount - 1u], lead);
    if ((Info.Flags & FlagLaneLines) != 0u)
    {
        float dash = dashes(along, footprint.y);
        for (uint n = 0u; n + 1u < Info.LaneCount; n++)
        {
            uint bits = uint(Info.Lanes[n].w + 0.5);
            uint line = bits & 7u;
            float d = abs(side - laneEdge(Info.Lanes[n], lead));
            if (line < LineDashed || d > 0.3 + footprint.x) continue;
            float here = line == LineDouble ? coverage(0.06 - abs(d - 0.11), 0.12, footprint.x) : coverage(0.06 - d, 0.12, footprint.x);
            if (line == LineDashed) here *= dash;
            // Beside a lane for emergencies runs the edge line of those for driving.
            bool besideLeft = n == 0u && (Info.Flags & FlagEmergencyLeft) != 0u;
            bool besideRight = n + 2u == Info.LaneCount && (Info.Flags & FlagEmergencyRight) != 0u;
            if (besideLeft || besideRight)
            {
                float toEdge = besideRight ? right - laneEdge(Info.Lanes[n], lead) : laneEdge(Info.Lanes[n], lead) - left;
                here *= 1.0 - smoothstep(0.35, 0.6, edgeLines.x - toEdge);
            }
            paint.All = max(paint.All, here);
            if ((bits & 64u) != 0u) paint.Centre = max(paint.Centre, here);
        }
        // What fills a lane that isn't for cars.
        float inside = min(side - lane.Left, lane.Right - side);
        if (lane.Kind == LaneMedian)
        {
            float stripe = abs(frac((along + side) / 2.4) - 0.5) * 2.4;
            paint.All = max(paint.All, coverage(inside - 0.1, 1.0, footprint.x) * lerp(coverage(0.25 - stripe * 0.7071, 0.5, width), 0.3, saturate(width / 2.4 - 0.5)));
        }
        else if (lane.Kind == LaneParking)
        {
            float tick = abs(frac(along / 6.0) - 0.5) * 6.0;
            paint.All = max(paint.All, coverage(inside, 1.0, footprint.x) * coverage(0.06 - tick, 0.12, footprint.y));
        }
        else if (lane.Kind == LaneBike) paint.Tint = coverage(inside - 0.08, 1.0, footprint.x);
        float goOn = coverage(edgeLines.y - (yields ? 1.4 : 0.6), 3.0, width);
        paint.Tint *= goOn;
        goOn *= 1.0 - bare;
        paint.All *= goOn;
        paint.Centre *= goOn;
    }
    // Edge lines stop where the edge leaves them.
    if ((Info.Flags & FlagEdgeLines) != 0u)
    {
        float toLeft = (Info.Flags & FlagEmergencyLeft) != 0u ? 1e3 : side - left;
        float toRight = (Info.Flags & FlagEmergencyRight) != 0u ? 1e3 : right - side;
        paint.All = max(paint.All, coverage(0.06 - abs(min(toLeft, toRight) - 0.22), 0.12, footprint.x) * (1.0 - smoothstep(0.35, 0.6, edgeLines.x)));
    }
    return paint;
}

float crosswalkPaint(RoadDetailGpu d, float2 at, float2 footprint)
{
    float2 lead = laneLead(d.Along);
    float across = min(at.x - laneEdge(Info.LeftEdge, lead), laneEdge(Info.Lanes[Info.LaneCount - 1u], lead) - at.x) - 0.25;
    float2 stripe = float2(abs(frac(at.x) - 0.5), 0.25);
    float stripes = lerp(coverage(stripe.y - stripe.x, 0.5, footprint.x), 0.5, saturate(footprint.x - 0.5));
    return stripes * coverage(min(d.Size - abs(at.y - d.Along), across), d.Size, max(footprint.x, footprint.y));
}

struct Roadway
{
    Layer Top;
    float2 Slope; // of the surface itself: rise per metre towards +side and +along
    float Water;
    float Metallic;
    float WheelTrack;
};

Roadway shadeRoadway(Place p, float2 world, float besideCurb, float2 edgeLines, bool yields, float2 footprint, float distance)
{
    Roadway r;
    r.Slope = float2(0.0);
    r.Water = 0.0;
    r.Metallic = 0.0;
    float detailed = 1.0 - smoothstep(0.02, 0.08, max(footprint.x, footprint.y));
    float broad = noise(p.At * 0.17 + 3.1);
    float medium = noise(p.At * 0.9 - 11.7);
    float fine = noise(p.At * 7.0) * detailed;

    // What's placed here.
    float wear = saturate(Info.Wear * (0.9 + 0.9 * broad + 0.4 * medium));
    float patchCover = 0.0, patchSeam = 0.0, stain = 0.0, crossing = 0.0, bare = 0.0;
    float hole = -1.0, holeDepth = 0.0, holeAt = 0.0;
    float coverAlpha = 0.0;
    Layer cover = (Layer)0;
    for (uint n = 0u; n < Draw.DetailCount; n++)
    {
        RoadDetailGpu d = Details[Draw.FirstDetail + n];
        if (d.Kind == DetailPothole)
        {
            float inside = potholeInside(d, p.At);
            if (inside <= -0.9) continue;
            // Its edge breaks along the stones of the asphalt.
            hole = max(hole, inside + (0.14 * fine + 0.20 * noise(p.At * 19.0) * detailed) * smoothstep(0.03, 0.10, d.Depth + 0.05) + 0.08 * medium);
            wear = max(wear, 0.95 * smoothstep(-0.9, -0.05, inside)); // the asphalt around it is about to go too
            float depth = d.Depth * smoothstep(0.0, 1.0, inside);
            if (depth <= holeAt) continue;
            holeAt = depth;
            holeDepth = d.Depth;
            const float e = 0.02;
            r.Slope = float2(
                smoothstep(0.0, 1.0, potholeInside(d, p.At - float2(e, 0.0))) - smoothstep(0.0, 1.0, potholeInside(d, p.At + float2(e, 0.0))),
                smoothstep(0.0, 1.0, potholeInside(d, p.At - float2(0.0, e))) - smoothstep(0.0, 1.0, potholeInside(d, p.At + float2(0.0, e))))
                * (d.Depth / (2.0 * e));
        }
        else if (d.Kind == DetailPatch)
        {
            float2 q = abs(detailLocal(d, p.At)) - 0.92;
            float outside = (length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - 0.08) * d.Size + 0.012 * fine + 0.02 * medium;
            float inside = coverage(-outside, d.Size, max(footprint.x, footprint.y));
            patchSeam = max(patchSeam * (1.0 - inside), coverage(0.018 - abs(outside), 0.036, max(footprint.x, footprint.y)));
            patchCover = max(patchCover, inside);
        }
        else if (d.Kind == DetailCracks)
        {
            wear = max(wear, 1.15 * (1.0 - smoothstep(0.45, 1.05, length(detailLocal(d, p.At)) + 0.25 * medium)));
        }
        else if (d.Kind == DetailStain)
        {
            float2 local = detailLocal(d, p.At);
            float blob = length(local) + 0.35 * noise(local * 2.3 + d.Seed * 91.0) + 0.12 * fine;
            stain = max(stain, 1.0 - smoothstep(0.35, 0.95, blob));
        }
        else if (d.Kind == DetailManhole || d.Kind == DetailDrain)
        {
            float2 local = detailLocal(d, p.At);
            if (max(abs(local.x), abs(local.y)) > 1.0) continue;
            RoadTextures t = d.Kind == DetailManhole ? Info.Manhole : Info.Drain;
            float2 dx = detailLocal(d, p.At + p.Dx) - local;
            float2 dy = detailLocal(d, p.At + p.Dy) - local;
            cover = sampleCopy(t, local * 0.5 + 0.5, dx * 0.5, dy * 0.5);
            cover.Tilt = float2(cover.Tilt.x * d.Cos - cover.Tilt.y * d.Sin, cover.Tilt.x * d.Sin + cover.Tilt.y * d.Cos);
            coverAlpha = cover.Alpha;
            if (d.Kind == DetailManhole) coverAlpha *= 1.0 - smoothstep(0.90, 0.93, length(local));
        }
        else if (d.Kind == DetailCrosswalk)
        {
            crossing = max(crossing, crosswalkPaint(d, p.At, footprint));
            bare = max(bare, coverage(d.Size + 1.5 - abs(p.At.y - d.Along), d.Size, footprint.y));
        }
    }

    Layer top = sampleLayer(Info.Road, p, (Info.Flags & FlagTurnRoad) != 0u);
    float grain = dot(top.Color, float3(0.333)) / max(dot(Info.Road.Tint, float3(0.333)), 1e-3);

    // The sleepers of a track, with some of the ballast on them.
    if (Info.RailGauge > 0.0 && (Info.Flags & FlagCracks) == 0u)
    {
        float2 from = float2(Info.RailGauge * 0.5 + 0.42 - abs(p.At.x), 0.12 - abs(frac(p.At.y / 0.65) - 0.5) * 0.65);
        float sleeper = coverage(from.x, 2.0, footprint.x) * lerp(coverage(from.y, 0.24, footprint.y), 0.37, saturate(footprint.y / 0.65 - 0.5));
        sleeper *= smoothstep(-0.55, -0.35, medium + 0.4 * fine);
        Layer concrete = sampleLayer(Info.Curb, p, true);
        concrete.Color *= 0.75 + 0.15 * broad;
        top = mixLayers(top, concrete, sleeper);
        top.Occlusion *= 1.0 - 0.35 * (1.0 - sleeper) * step(0.0, from.x);
    }

    // Tyres polish two tracks in every lane, and oil drips between them.
    float2 lead = laneLead(p.At.y);
    LaneSpot spot = laneAt(p.At.x, lead);
    float lane = abs(p.At.x - 0.5 * (spot.Left + spot.Right));
    float driven = spot.Kind <= LaneBus ? 1.0 : 0.0;
    r.WheelTrack = driven * (1.0 - smoothstep(0.16, 0.42, abs(lane - 0.78) + 0.08 * medium));
    float oil = max(driven, spot.Kind == LaneParking ? 0.7 : 0.0) * (1.0 - smoothstep(0.05, 0.40, lane + 0.10 * medium)) * (0.6 + 0.4 * broad);

    float crack = 0.0;
    if ((Info.Flags & FlagCracks) != 0u)
    {
        float threshold = lerp(1.02, 0.40, min(wear, 1.0));
        crack = smoothstep(threshold, threshold + 0.30, top.Alpha) * (1.0 - patchCover);
        // Old asphalt bleaches as its tar wears off the stones.
        top.Color *= lerp(float3(0.92), float3(1.75, 1.72, 1.66), wear * 0.75) * (1.0 + 0.16 * broad + 0.07 * medium);
        top.Color *= lerp(1.0, 0.86, r.WheelTrack * 0.6) * lerp(1.0, 0.74, oil * 0.55);
        top.Roughness -= 0.10 * r.WheelTrack + 0.06 * oil;

        // New tar over old asphalt.
        Layer patch = top;
        patch.Color = Info.Road.Tint * grain * float3(0.50, 0.50, 0.53);
        patch.Tilt *= 0.8;
        patch.Roughness = 0.80;
        top = mixLayers(top, patch, patchCover);
        top.Color *= lerp(1.0, 0.30, patchSeam);
        top.Roughness = lerp(top.Roughness, 0.50, patchSeam);

        float3 dust = float3(0.23, 0.195, 0.145) * (0.7 + 0.6 * grain);
        top.Color = lerp(top.Color, lerp(float3(0.012), dust, smoothstep(-0.7, 0.9, medium + 0.5 * broad)), crack * 0.80);
        top.Occlusion *= 1.0 - 0.45 * crack;
        top.Roughness = lerp(top.Roughness, 0.97, crack);
    }
    else
    {
        // Cobbled/paved stone roadways: subtle macro variation and worn stone-crown polish matching terrain paving.
        float damp = smoothstep(0.10, 0.72, broad * 0.62 + medium * 0.38);
        float sheenEligible = smoothstep(0.92, 0.65, top.Roughness);
        top.Color *= (0.94 + 0.10 * broad + 0.06 * medium) * lerp(1.0, 0.86, damp * sheenEligible);
        top.Roughness = roadCrownRoughness(top.Roughness, top.Alpha, broad, medium);
    }

    // Paint chips off where tyres roll and where the asphalt under it cracks.
    LinePaint lines = paintedLines(p, spot, lead, footprint, edgeLines, yields, bare);
    float marks = crossing;
    for (uint k = 0u; k < Draw.PaintCount; k++)
        marks = max(marks, paintAt(Paint[Draw.FirstPaint + k], world, max(footprint.x, footprint.y)));
    float tint = lines.Tint * (1.0 - patchCover) * (1.0 - crack) * smoothstep(0.15, 0.5, 1.2 - 0.8 * Info.Wear + 0.3 * medium + 0.2 * fine);
    if (tint > 0.001)
    {
        top.Color = lerp(top.Color, float3(0.035, 0.145, 0.075) * (0.75 + 0.5 * grain), tint * 0.8);
        top.Roughness = lerp(top.Roughness, 0.7, tint * 0.6);
    }
    float paint = max(lines.All, marks) * (1.0 - patchCover);
    if (paint > 0.001)
    {
        float hold = 1.15 - 1.05 * Info.Wear * (0.75 + 0.6 * r.WheelTrack) + 0.35 * medium + 0.30 * fine + 0.25 * (1.0 - grain * 3.0);
        paint *= smoothstep(0.20, 0.52, hold) * (1.0 - crack);
        float3 color = lines.Centre > max(lines.All - 1e-3, marks) && (Info.Flags & FlagYellowCentre) != 0u
            ? float3(0.62, 0.36, 0.045) : float3(0.60, 0.60, 0.57);
        color *= lerp(1.0, 0.72, Info.Wear) * (0.94 + 0.12 * broad) * lerp(1.0, saturate(0.55 + grain * 5.0), 0.35);
        top.Color = lerp(top.Color, color, paint * 0.94);
        top.Tilt *= 1.0 - 0.45 * paint;
        top.Roughness = lerp(top.Roughness, 0.55, paint);
    }

    top.Color *= lerp(1.0, 0.36, stain * 0.8);
    top.Roughness = lerp(top.Roughness, 0.42, stain * 0.7);

    // Dirt gathers along a curb. Without one the edge crumbles into the gravel beside it.
    float toEdge = edgeLines.x;
    float gutter = besideCurb * (1.0 - smoothstep(0.02, 0.42, toEdge + 0.12 * medium + 0.05 * fine));
    top.Color = lerp(top.Color, float3(0.105, 0.088, 0.066) * (0.6 + 1.6 * grain), gutter * 0.55);
    top.Roughness = lerp(top.Roughness, 0.95, gutter * 0.6);

    float gravelEdge = -toEdge + (0.05 + 0.16 * Info.Wear) * medium + 0.05 * fine;
    float shoulder = (1.0 - besideCurb) * smoothstep(-0.03, 0.05, gravelEdge);
    float broken = max(shoulder, smoothstep(0.02, 0.16, hole));
    if (broken > 0.001)
    {
        Layer gravel = sampleLayer(Info.Gravel, p, true);
        float3 soil = float3(0.115, 0.088, 0.060);
        float soiled = saturate(0.45 + 0.9 * medium + 0.7 * (0.5 - gravel.Alpha));
        gravel.Color = lerp(gravel.Color, soil * (0.6 + 0.8 * gravel.Alpha), soiled * lerp(0.75, 0.55, shoulder));
        gravel.Color *= lerp(0.62, 1.0, shoulder);
        gravel.Tilt *= 1.4;
        top = mixLayers(top, gravel, broken);
        // The broken edge of the asphalt.
        float lip = smoothstep(-0.10, 0.03, hole) * (1.0 - smoothstep(0.10, 0.34, hole));
        top.Color *= lerp(1.0, 0.45, lip);
        top.Occlusion *= 1.0 - 0.40 * smoothstep(0.1, 0.9, hole);
    }

    if (coverAlpha > 0.001)
    {
        top = mixLayers(top, cover, coverAlpha);
        r.Metallic = 0.35 * coverAlpha;
    }

    if (Info.Wet > 0.001)
    {
        float floorDepth = holeAt - 0.45 * holeDepth + 0.012 * (0.5 - top.Alpha);
        float puddle = holeDepth > 0.0 ? smoothstep(0.0, 0.012, floorDepth) : 0.0;
        float low = 0.62 * noise(p.At * float2(0.55, 0.22) + 23.0) + 0.30 * r.WheelTrack + 0.35 * gutter;
        puddle = max(puddle, smoothstep(0.34, 0.46, low + 0.05 * fine) * (1.0 - shoulder) * 0.95);
        r.Water = saturate(puddle * Info.Wet * 1.3);
    }
    r.Top = top;
    return r;
}

Layer shadeSidewalk(Place p, float footprint)
{
    Layer l = sampleLayer(Info.Sidewalk, p, (Info.Flags & FlagTurnSidewalk) != 0u);
    float broad = noise(p.At * 0.23 + 5.0);
    float medium = noise(p.At * 1.3 + 17.0);
    l.Color *= 1.0 + 0.14 * broad + 0.10 * medium;
    // Moss and dirt settle in the joints, which lie lower than the stones.
    float joint = (1.0 - smoothstep(0.25, 0.55, l.Alpha)) * (0.4 + 0.6 * Info.Wear);
    l.Color = lerp(l.Color, lerp(float3(0.050, 0.046, 0.036), float3(0.036, 0.052, 0.020), smoothstep(0.0, 0.4, medium + broad)), joint * 0.6);
    l.Occlusion *= lerp(1.0, 0.72 + 0.28 * l.Alpha, 0.8);
    return l;
}

// Cast concrete: seams of the formwork, and rain that runs down from the edges.
Layer shadeConcrete(Place p, float3 world, float3 normal)
{
    Layer l = sampleLayer(Info.Curb, p, true);
    float upright = 1.0 - abs(normal.y);
    float broad = noise(p.At * 0.23 + 31.0);
    float2 around = float2(dot(world.xz, float2(0.8, 0.6)), world.y);
    float streaks = smoothstep(0.05, 0.75, noise(float2(around.x * 2.7, around.y * 0.16)) + 0.35 * noise(float2(around.x * 9.0, around.y * 0.4)));
    l.Color *= 0.92 + 0.16 * broad;
    l.Color *= 1.0 - 0.38 * upright * streaks;
    float seam = min(abs(frac(p.At.x / 1.25 + 0.5) - 0.5) * 1.25, abs(frac(p.At.y / 2.5 + 0.5) - 0.5) * 2.5);
    l.Color *= 1.0 - 0.25 * coverage(0.008 - seam, 0.016, max(abs(p.Dx.x) + abs(p.Dy.x), abs(p.Dx.y) + abs(p.Dy.y)));
    return l;
}

float blockHash(float2 cell) { return frac(sin(dot(cell, float2(12.9898, 78.233))) * 43758.5453); }

// Cut stone in courses, or the wedges around an arch. up is 1 where the side direction points up, and -1 where it points down.
Layer shadeStone(Place p, float3 world, float3 normal, float up)
{
    bool ring = p.At.x > ArchRing - 1.0;
    bool lying = abs(normal.y) > 0.6;
    float2 q = ring ? float2(p.At.y, p.At.x - ArchRing) : lying ? p.At.yx : float2(p.At.y, world.y);
    float2 size = ring ? float2(0.30, 0.6) : float2(0.50, 0.25);
    float2 dx = ddx(q), dy = ddy(q);
    float2 wobbly = q + 0.014 * float2(noise(q * 3.1 + 4.0), noise(q * 3.7 + 19.0));
    float course = floor(wobbly.y / size.y);
    float2 at = float2(wobbly.x / size.x + 0.5 * course + 0.3 * blockHash(float2(course, 3.0)), wobbly.y / size.y);
    float2 cell = floor(at);
    float2 f = (at - cell - 0.5) * size;
    float2 away = size * 0.5 - abs(f);
    float edge = min(away.x, away.y);
    float width = max(length(dx) + length(dy), 1e-4);
    float seen = saturate(1.4 - width / 0.05);
    float joint = (1.0 - smoothstep(0.003, 0.013 + width, edge)) * seen;

    Place stone;
    stone.At = q + blockHash(cell) * 3.0;
    stone.Dx = dx;
    stone.Dy = dy;
    Layer l = sampleLayer(Info.Curb, stone, false);
    float tone = blockHash(cell + 7.0), warm = blockHash(cell + 31.0);
    float broad = noise(q * 0.31 + 3.0);
    l.Color *= lerp(0.92, lerp(0.62, 1.12, tone), max(seen, 0.35)) * lerp(float3(0.86, 0.88, 0.88), float3(1.05, 0.94, 0.78), warm);
    l.Color *= 1.0 + 0.16 * broad + 0.14 * noise(q * 5.3);
    l.Color = lerp(l.Color, float3(0.115, 0.104, 0.086), joint * 0.85);
    // Rain runs down from the parapet, and moss likes the joints and whatever lies flat.
    float streaks = smoothstep(0.1, 0.8, noise(float2(q.x * 2.3, q.y * 0.21)) + 0.3 * noise(float2(q.x * 8.0, q.y * 0.5)));
    if (!lying) l.Color *= 1.0 - 0.34 * streaks;
    float moss = smoothstep(0.15, 0.6, noise(q * 1.7 + 41.0) + 0.45 * broad + 0.35 * joint + (normal.y > 0.6 ? 0.25 : 0.0));
    l.Color = lerp(l.Color, float3(0.052, 0.066, 0.022), moss * 0.55);

    float2 bevel = away.x < away.y ? float2(sign(f.x), 0.0) : float2(0.0, sign(f.y));
    float2 lean = bevel * (1.0 - smoothstep(0.004, 0.045, edge)) * 0.5 * seen + (float2(blockHash(cell + 53.0), blockHash(cell + 71.0)) - 0.5) * 0.10 * seen;
    float2 grain = l.Tilt * 1.6;
    l.Tilt = lying && !ring ? float2(lean.y + grain.x, lean.x + grain.y) : float2(up * (lean.y + grain.y), lean.x + grain.x);
    l.Roughness = lerp(0.86, 0.96, moss);
    l.Occlusion = 1.0 - 0.55 * joint;
    return l;
}

// Boards that have been outside for years, with their grain along the road.
Layer shadeWood(Place p, float3 world)
{
    Layer l = (Layer)0;
    float2 q = float2(p.At.x + world.y * 0.13, p.At.y);
    float width = max(length(p.Dx) + length(p.Dy), 1e-4);
    float seen = saturate(1.3 - width / 0.03);
    float board = floor(q.x / 0.18);
    float gap = abs(frac(q.x / 0.18) - 0.5) * 0.18;
    float grain = noise(float2(q.x * 46.0, q.y * 1.3 + board * 5.1)) * seen;
    float broad = noise(float2(board * 3.7, q.y * 0.4));
    l.Color = lerp(float3(0.098, 0.078, 0.058), float3(0.255, 0.228, 0.190), saturate(0.5 + 0.5 * grain + 0.35 * broad));
    l.Color *= 1.0 - 0.6 * smoothstep(0.082, 0.088, gap) * seen;
    l.Tilt = float2(grain * 0.16, 0.0);
    l.Roughness = 0.88;
    l.Occlusion = 1.0;
    return l;
}

Layer shadeCurb(Place p, float2 footprint)
{
    Layer l = sampleLayer(Info.Curb, p, true);
    float medium = noise(p.At * 2.1 + 9.0);
    l.Color *= 1.0 + 0.16 * noise(float2(floor(p.At.y) * 7.7, 0.5)) + 0.12 * medium;
    float joint = coverage(0.005 - abs(frac(p.At.y + 0.5) - 0.5), 0.010, footprint.y);
    l.Color *= 1.0 - 0.75 * joint;
    l.Occlusion *= 1.0 - 0.5 * joint;
    // Splashed dirt low on the face.
    float low = 1.0 - smoothstep(0.0, 0.07, p.At.x + 0.03 * medium);
    l.Color = lerp(l.Color, float3(0.16, 0.135, 0.10), low * 0.45);
    return l;
}

ForwardOutput roadOutput(RoadForwardVertex i, float3 color)
{
    ForwardOutput o;
    o.Color = float4(color, 1.0);
    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    return o;
}

// The road's paint for SimpleShading, unworn: its lines, crosswalks and marks.
float simplePaint(float2 at, float2 world, float2 edgeLines, float2 footprint)
{
    float width = max(footprint.x, footprint.y);
    float paint = 0.0;
    if ((Info.Flags & (FlagLaneLines | FlagEdgeLines)) != 0u)
    {
        float2 lead = laneLead(at.y);
        float dash = dashes(at.y, footprint.y);
        float last = laneEdge(Info.LeftEdge, lead);
        float edges = abs(min(at.x - last, laneEdge(Info.Lanes[Info.LaneCount - 1u], lead) - at.x) - 0.22);
        if ((Info.Flags & FlagEdgeLines) != 0u) paint = coverage(0.06 - edges, 0.12, footprint.x) * step(edgeLines.x, 0.5);
        for (uint n = 0u; n + 1u < ((Info.Flags & FlagLaneLines) != 0u ? Info.LaneCount : 0u); n++)
        {
            uint line = uint(Info.Lanes[n].w + 0.5) & 7u;
            float d = abs(at.x - laneEdge(Info.Lanes[n], lead));
            if (line < LineDashed) continue;
            float here = coverage(0.06 - (line == LineDouble ? abs(d - 0.11) : d), 0.12, footprint.x);
            paint = max(paint, here * (line == LineDashed ? dash : 1.0) * coverage(edgeLines.y - 0.6, 3.0, width));
        }
    }
    for (uint n = 0u; n < Draw.DetailCount; n++)
    {
        RoadDetailGpu d = Details[Draw.FirstDetail + n];
        if (d.Kind == DetailCrosswalk) paint = max(paint, crosswalkPaint(d, at, footprint));
    }
    for (uint k = 0u; k < Draw.PaintCount; k++) paint = max(paint, paintAt(Paint[Draw.FirstPaint + k], world, width));
    return paint;
}

// The road for SimpleShading: its textures and its paint, without what wears them.
ForwardOutput simpleRoad(RoadForwardVertex i)
{
    bool isRoadway = i.Part == PartRoadway || i.Part == PartYieldingRoadway;
    float2 at = isRoadway ? i.At : float2(i.Extra, i.At.y);
    float2 dx = ddx(at), dy = ddy(at);
    float2 footprint = abs(dx) + abs(dy);

    uint texture = Info.Curb.Color;
    float tile = Info.Curb.Tile;
    float3 tint = Info.Curb.Tint;
    if (isRoadway && (i.Extra > 0.5 || i.EdgeLines.x > 0.0))
    {
        texture = Info.Road.Color;
        tile = Info.Road.Tile;
        tint = Info.Road.Tint * ((Info.Flags & FlagCracks) != 0u ? lerp(0.92, 1.72, saturate(Info.Wear * 0.9) * 0.75) : 1.0);
    }
    else if (isRoadway)
    {
        texture = Info.Gravel.Color;
        tile = Info.Gravel.Tile;
        tint = Info.Gravel.Tint;
    }
    else if (i.Part == PartSidewalk)
    {
        texture = Info.Sidewalk.Color;
        tile = Info.Sidewalk.Tile;
        tint = Info.Sidewalk.Tint;
    }
    else if (i.Part == PartRail || i.Part == PartSteel || i.Part == PartWood)
    {
        texture = NoTexture;
        tint = i.Part == PartRail ? lerp(0.25, 0.03, saturate(i.Extra)) : i.Part == PartSteel ? 0.30 : float3(0.18, 0.155, 0.125);
    }

    float scale = 1.0 / max(tile, 0.05);
    float4 color = texture != NoTexture ? sampleGrad(texture, at * scale, dx * scale, dy * scale) : 1.0;
    color.rgb *= tint;
    if (i.Part == PartSidewalk)
        color.rgb = lerp(color.rgb, float3(0.043, 0.049, 0.028), (1.0 - smoothstep(0.25, 0.55, color.a)) * (0.24 + 0.36 * Info.Wear));
    if (isRoadway)
    {
        if (Info.RailGauge > 0.0 && (Info.Flags & FlagCracks) == 0u)
        {
            float2 from = float2(Info.RailGauge * 0.5 + 0.42 - abs(at.x), 0.12 - abs(frac(at.y / 0.65) - 0.5) * 0.65);
            color.rgb = lerp(color.rgb, Info.Curb.Tint * 0.3, coverage(from.x, 2.0, footprint.x) * coverage(from.y, 0.24, footprint.y));
        }
        color.rgb = lerp(color.rgb, float3(0.60, 0.60, 0.57) * lerp(1.0, 0.72, Info.Wear), simplePaint(at, i.WorldPos.xz, i.EdgeLines, footprint) * (1.0 - 0.6 * Info.Wear));
    }

    Surface s;
    s.Alpha = 1.0;
    s.Emissive = float3(0.0);
    s.Metallic = 0.0;
    s.Normal = normalize(i.Normal);
    s.BaseColor = max(color.rgb, float3(0.004)) * lerp(1.0, 0.55, Info.Wet * saturate(s.Normal.y));
    s.BaseColor = lerp(s.BaseColor, SnowAlbedo * 0.85, 0.8 * seasonGroundSnowCover(Info.Season, i.WorldPos.y, s.Normal.y, 0.0, 0.5, Info.SnowLine));
    s.Roughness = 0.9;
    return roadOutput(i, Shade(s, i.WorldPos, i.Pos));
}

[shader("fragment")]
ForwardOutput fragmentMain(RoadForwardVertex i)
{
    if (SimpleShading) return simpleRoad(i);

    float3 dpdxW = ddx(i.WorldPos);
    float3 dpdyW = ddy(i.WorldPos);
    Place p;
    bool isRoadway = i.Part == PartRoadway || i.Part == PartYieldingRoadway;
    p.At = isRoadway ? i.At : float2(i.Extra, i.At.y);
    p.Dx = ddx(p.At);
    p.Dy = ddy(p.At);
    float2 footprint = abs(p.Dx) + abs(p.Dy);

    float3 geometryNormal = normalize(i.Normal);
    float3 along = normalize(float3(i.Direction.x, 0.0, i.Direction.y));
    along = normalize(along - geometryNormal * dot(along, geometryNormal));
    float3 side = cross(along, geometryNormal);
    if (i.Part == PartCurb && dot(side, float3(-i.Direction.y, 0.0, i.Direction.x)) < 0.0) side = -side;

    float3 toCamera = Frame.CameraPosNear.xyz - i.WorldPos;
    float distance = length(toCamera);
    float3 sunL = -normalize(Frame.SunDirIntensity.xyz);
    float3 normal = geometryNormal;
    Layer layer;
    float water = 0.0, metallic = 0.0, track = 0.0, holeSlope = 0.0;
    float microSunVis = 1.0;
    if (isRoadway)
    {
        if ((Info.Flags & FlagCracks) == 0u && (i.Extra > 0.5 || i.EdgeLines.x > 0.0))
            microSunVis = roadHeightRelief(Info.Road, p, toCamera, sunL, side, along, geometryNormal, distance);
        Roadway road = shadeRoadway(p, i.WorldPos.xz, saturate(i.Extra), i.EdgeLines, i.Part == PartYieldingRoadway, footprint, distance);
        layer = road.Top;
        water = road.Water;
        metallic = road.Metallic;
        track = road.WheelTrack;
        normal = normalize(normal - side * road.Slope.x - along * road.Slope.y);
    }
    else if (i.Part == PartRail)
    {
        // Wheels keep the top bright, while the sides rust and dirt fills the groove.
        layer = (Layer)0;
        float top = 1.0 - saturate(i.Extra);
        float groove = saturate(i.Extra - 1.0);
        float stain = 0.5 + 0.5 * noise(i.At * float2(9.0, 1.7));
        layer.Color = lerp(lerp(float3(0.085, 0.046, 0.028), float3(0.045, 0.030, 0.022), stain), float3(0.48, 0.47, 0.45), top);
        layer.Color = lerp(layer.Color, float3(0.014, 0.013, 0.012), groove);
        layer.Roughness = lerp(0.9, 0.28 + 0.12 * stain, top);
        layer.Occlusion = 1.0;
        metallic = 0.9 * top;
    }
    else if (i.Part == PartSteel)
    {
        // Galvanized, with rust where the zinc is gone.
        layer = (Layer)0;
        float rust = smoothstep(0.35, 0.7, noise(i.WorldPos.xz * 1.9 + i.WorldPos.y * 3.1) + 0.5 * Info.Wear - 0.1);
        layer.Color = lerp(float3(0.36, 0.37, 0.38), float3(0.11, 0.052, 0.028), rust);
        layer.Roughness = lerp(0.48, 0.92, rust);
        layer.Occlusion = 1.0;
        metallic = lerp(0.75, 0.0, rust);
    }
    else if (i.Part == PartStone) layer = shadeStone(p, i.WorldPos, geometryNormal, side.y < 0.0 ? -1.0 : 1.0);
    else if (i.Part == PartWood) layer = shadeWood(p, i.WorldPos);
    else if (i.Part == PartConcrete) layer = shadeConcrete(p, i.WorldPos, geometryNormal);
    else if (i.Part == PartSidewalk)
    {
        microSunVis = roadHeightRelief(Info.Sidewalk, p, toCamera, sunL, side, along, geometryNormal, distance);
        layer = shadeSidewalk(p, max(footprint.x, footprint.y));
    }
    else layer = shadeCurb(p, footprint);

    Surface s;
    s.Alpha = 1.0;
    s.Emissive = float3(0.0);
    s.Metallic = metallic;
    s.BaseColor = max(layer.Color, float3(0.004));
    s.Roughness = layer.Roughness;
    float2 tilt = layer.Tilt;
    float up = sqrt(saturate(1.0 - dot(tilt, tilt)));
    s.Normal = normalize(side * tilt.x + along * tilt.y + normal * max(up, 0.2));

    if (Info.Wet > 0.001)
    {
        float wet = Info.Wet * smoothstep(0.3, 0.9, geometryNormal.y);
        s.BaseColor *= lerp(1.0, 0.55, wet);
        s.Roughness = lerp(s.Roughness, max(0.28, s.Roughness - 0.45), wet);
        s.BaseColor = lerp(s.BaseColor, s.BaseColor * 0.55, water);
        s.Roughness = lerp(s.Roughness, 0.05, water);
        s.Normal = normalize(lerp(s.Normal, geometryNormal, water));
    }

    float snow = seasonGroundSnowCover(Info.Season, i.WorldPos.y, geometryNormal.y, 0.0, 0.5 + 0.5 * noise(i.WorldPos.xz * 0.6), Info.SnowLine);
    if (snow > 0.001)
    {
        // Traffic keeps its tracks clear.
        snow *= isRoadway ? lerp(0.9, 0.12, track) : 0.92;
        s.BaseColor = lerp(s.BaseColor, SnowAlbedo * (isRoadway ? 0.80 : 0.95), snow);
        s.Roughness = lerp(s.Roughness, 0.65, snow);
        s.Normal = normalize(lerp(s.Normal, normal, snow * 0.8));
    }

    s.Roughness = clamp(s.Roughness, 0.05, 1.0);
    float ao = layer.Occlusion;
    ao *= terrainSkyVisibility(HeightAtlas, i.WorldPos, geometryNormal, Info.Seed, Info.LevelFlags, Info.LevelBounds);
    float distantSun = distantGroundSun(HeightAtlas, VistaAtlas, i.WorldPos, Info.Seed, Info.Features,
        Info.LevelFlags, Info.LevelBounds, Info.MaxTerrainHeight);
    ApplyClusteredDecals(s, i.WorldPos, i.Pos, dpdxW, dpdyW);

    return roadOutput(i, Shade(s, i.WorldPos, i.Pos, ao, microSunVis, distantSun));
}
