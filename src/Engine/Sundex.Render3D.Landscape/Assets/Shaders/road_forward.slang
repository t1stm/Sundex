// Paved roads: roadway with its paint, cracks and placed details, gravel shoulders, curbs and sidewalks.
import sundex;
import sundex_bindless;
import r3d_common;
import r3d_lighting;
import r3d_forward;
import road_common;
import surface_noise;
import seasons;
import world_terrain;
import distant_lighting;

public struct RoadTextures
{
    public uint Color;  // bindless index plus one, like the others; alpha is height, cracks for asphalt, or opacity
    public uint Normal;
    public uint Orm;    // 0 uses Roughness
    public float Tile;  // metres
    public float3 Tint;
    public float Roughness;
};

public struct RoadUniforms
{
    public float HalfWidth;
    public float Lanes;
    public uint CentreLine; // RoadCentreLine
    public uint Flags;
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
    public float RailGauge; // 0 without rails
    public float Pad0, Pad1, Pad2;
};

static const uint FlagEdgeLines = 1u;
static const uint FlagYellowCentre = 2u;
static const uint FlagCracks = 4u;      // the road's texture has cracks in its alpha
static const uint FlagTurnRoad = 8u;    // it has no direction, so a turned copy can hide its repeats
static const uint FlagTurnSidewalk = 16u;

[[vk::binding(10, 0)]] StructuredBuffer<RoadDetailGpu> Details;
[[vk::binding(11, 0)]] ConstantBuffer<RoadUniforms> Info;
[[vk::binding(16, 0)]] Sampler2DArray HeightAtlas;
[[vk::binding(19, 0)]] Sampler2DArray VistaAtlas;

struct RoadPush
{
    uint FirstDetail;
    uint DetailCount;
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
    l.Alpha = c.a;
    float2 n = t.Normal != NoTexture ? sampleGrad(t.Normal, uv, dx, dy).xy * 2.0 - 1.0 : float2(0.0);
    l.Tilt = float2(n.x, -n.y); // green points up the image, against v
    l.Roughness = t.Roughness;
    l.Occlusion = 1.0;
    if (t.Orm != NoTexture)
    {
        float4 orm = sampleGrad(t.Orm, uv, dx, dy);
        l.Roughness = orm.g;
        l.Occlusion = orm.r;
    }
    return l;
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

// How much of a pixel a line covers that's this far from its edge (positive inside) and this wide.
float coverage(float inside, float width, float footprint)
{
    float f = max(footprint, 1e-4);
    return min(saturate(inside / f + 0.5), saturate(width / f));
}

float dashes(float along, float footprint)
{
    const float period = 9.0;
    float d = abs(frac(along / period) - 0.5) * period;
    return lerp(coverage(1.5 - d, 3.0, footprint), 1.0 / 3.0, saturate(footprint / period - 0.5));
}

// All paint, and the part of it that's the centre line. No lines run over a road that this one meets.
float2 paintedLines(Place p, float2 footprint, float2 edgeLines, bool yields)
{
    float side = p.At.x;
    float along = p.At.y;
    float laneWidth = 2.0 * Info.HalfWidth / Info.Lanes;
    bool twoWay = (uint(Info.Lanes + 0.5) & 1u) == 0u;
    float dash = dashes(along, footprint.y);
    float paint = 0.0;
    float centre = 0.0;
    float place = (side + Info.HalfWidth) / laneWidth;
    float nearest = round(place);
    if (nearest > 0.5 && nearest < Info.Lanes - 0.5)
    {
        bool middle = twoWay && abs(nearest - 0.5 * Info.Lanes) < 0.25;
        float d = abs(place - nearest) * laneWidth;
        if (!middle) paint = coverage(0.06 - d, 0.12, footprint.x) * dash;
        else if (Info.CentreLine == 1u) centre = coverage(0.06 - d, 0.12, footprint.x) * dash;
        else if (Info.CentreLine == 2u) centre = coverage(0.06 - d, 0.12, footprint.x);
        else if (Info.CentreLine == 3u) centre = coverage(0.06 - abs(d - 0.11), 0.12, footprint.x);
    }
    float width = max(footprint.x, footprint.y);
    float goOn = coverage(edgeLines.y - (yields ? 1.4 : 0.6), 3.0, width);
    paint *= goOn;
    centre *= goOn;
    // Edge lines stop where the edge leaves them.
    if ((Info.Flags & FlagEdgeLines) != 0u)
        paint = max(paint, coverage(0.06 - abs(abs(side) - Info.HalfWidth + 0.22), 0.12, footprint.x) * (1.0 - smoothstep(0.35, 0.6, edgeLines.x)));
    // Cars wait before the road that goes first.
    if (yields && Info.CentreLine != 0u)
    {
        float teeth = lerp(coverage(0.25 - abs(frac(side) - 0.5), 0.5, footprint.x), 0.5, saturate(footprint.x - 0.5));
        paint = max(paint, coverage(0.15 - abs(edgeLines.y - 0.75), 0.30, width) * teeth * step(0.2, edgeLines.x));
    }
    return float2(max(paint, centre), centre);
}

float crosswalkPaint(RoadDetailGpu d, float2 at, float2 footprint)
{
    float along = at.y - d.Along;
    float2 stripe = float2(abs(frac(at.x) - 0.5), 0.25);
    float stripes = lerp(coverage(stripe.y - stripe.x, 0.5, footprint.x), 0.5, saturate(footprint.x - 0.5));
    float inside = min(d.Size - abs(along), Info.HalfWidth - 0.25 - abs(at.x));
    float paint = stripes * coverage(inside, d.Size, max(footprint.x, footprint.y));
    // Cars stop before it, each on their own side of the road.
    if (uint(Info.Lanes + 0.5) >= 2u)
    {
        float before = at.x > 0.0 ? -along : along;
        float onLane = min(abs(at.x) - 0.15, Info.HalfWidth - 0.25 - abs(at.x));
        paint = max(paint, coverage(0.2 - abs(before - d.Size - 1.2), 0.4, footprint.y) * coverage(onLane, 1.0, footprint.x));
    }
    return paint;
}

struct Roadway
{
    Layer Top;
    float2 Slope; // of the surface itself: rise per metre towards +side and +along
    float Water;
    float Metallic;
    float WheelTrack;
};

Roadway shadeRoadway(Place p, float besideCurb, float2 edgeLines, bool yields, float2 footprint, float distance)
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
    float patchCover = 0.0, patchSeam = 0.0, stain = 0.0, crossing = 0.0;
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
    float laneWidth = 2.0 * Info.HalfWidth / Info.Lanes;
    float lane = abs(frac((p.At.x + Info.HalfWidth) / laneWidth) - 0.5) * laneWidth;
    r.WheelTrack = 1.0 - smoothstep(0.16, 0.42, abs(lane - 0.78) + 0.08 * medium);
    float oil = (1.0 - smoothstep(0.05, 0.40, lane + 0.10 * medium)) * (0.6 + 0.4 * broad);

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

    // Paint chips off where tyres roll and where the asphalt under it cracks.
    float2 lines = paintedLines(p, footprint, edgeLines, yields);
    float paint = max(lines.x, crossing) * (1.0 - patchCover);
    if (paint > 0.001)
    {
        float hold = 1.15 - 1.05 * Info.Wear * (0.75 + 0.6 * r.WheelTrack) + 0.35 * medium + 0.30 * fine + 0.25 * (1.0 - grain * 3.0);
        paint *= smoothstep(0.20, 0.52, hold) * (1.0 - crack);
        float3 color = lines.y > max(lines.x - 1e-3, crossing) && (Info.Flags & FlagYellowCentre) != 0u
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

[shader("fragment")]
ForwardOutput fragmentMain(RoadForwardVertex i)
{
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
    float3 normal = geometryNormal;
    Layer layer;
    float water = 0.0, metallic = 0.0, track = 0.0, holeSlope = 0.0;
    if (isRoadway)
    {
        Roadway road = shadeRoadway(p, saturate(i.Extra), i.EdgeLines, i.Part == PartYieldingRoadway, footprint, distance);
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
    else if (i.Part == PartConcrete) layer = shadeConcrete(p, i.WorldPos, geometryNormal);
    else if (i.Part == PartSidewalk) layer = shadeSidewalk(p, max(footprint.x, footprint.y));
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

    ForwardOutput o;
    o.Color = float4(Shade(s, i.WorldPos, i.Pos, ao, 1.0, distantSun), 1.0);
    float2 curr = i.CurrClip.xy / max(i.CurrClip.w, 1e-4);
    float2 prev = i.PrevClip.xy / max(i.PrevClip.w, 1e-4);
    o.Velocity = (curr - prev) * float2(0.5, -0.5);
    return o;
}
