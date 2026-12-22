// Evaluated into a six-variant atlas at startup and re-baked when Season changes.
import tree_common;
import tree_twigs;
import surface_noise;
import seasons;

[[vk::binding(2, 0)]] StructuredBuffer<TreeSpeciesGpu> Species;
[[vk::binding(3, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> ColorAtlas;
[[vk::binding(4, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> MaterialAtlas;

struct TwigBakePush
{
    float Season;
};
[[vk::push_constant]] ConstantBuffer<TwigBakePush> Push;

struct TwigSurface
{
    float3 Color;
    float Coverage;
    float2 Slope;
    float Thickness;
    float Roughness;
};

float twigCenter(float y, float bend)
{
    return bend * sin(Pi * saturate(y)) + 0.04 * bend * y;
}

// Distances are in card lengths.
float coverage(float distance)
{
    return saturate(0.5 + distance * 0.85 * float(TwigTileSize.y));
}

void layer(inout TwigSurface surface, float amount, float3 color, float2 slope, float thickness, float roughness)
{
    surface.Color = lerp(surface.Color, sqrt(color), amount);
    surface.Slope = lerp(surface.Slope, slope * 0.5 + 0.5, amount);
    surface.Thickness = lerp(surface.Thickness, thickness, amount);
    surface.Roughness = lerp(surface.Roughness, roughness, amount);
    surface.Coverage = lerp(surface.Coverage, 1.0, amount);
}

struct Shoot
{
    float2 Root;
    float2 Direction;
    float Length;
};

static const uint SideShoots = 11u;

// Shoot 0 is the twig's own axis, and the others leave it to alternating sides, shorter towards the tip.
Shoot twigShoot(uint i, uint variant, bool spruce, float bend, float halfWidth)
{
    Shoot shoot;
    if (i == 0u)
    {
        shoot.Root = float2(0.0, 0.0);
        shoot.Direction = float2(0.0, 1.0);
        shoot.Length = 0.93;
        return shoot;
    }
    float2 random = hashPair(int2(i, variant) + int2(911, 37));
    float t = (float(i) - 0.5) / float(SideShoots);
    float y = lerp(spruce ? 0.03 : 0.10, 0.86, t) + (random.x - 0.5) * 0.03;
    float side = ((i ^ variant) & 1u) == 0u ? -1.0 : 1.0;
    float angle = (spruce ? 0.92 : 0.86) + (random.y - 0.5) * 0.24 - 0.22 * t;
    shoot.Root = float2(twigCenter(y, bend), y);
    shoot.Direction = float2(side * sin(angle), cos(angle));
    float room = (halfWidth - 0.02 - side * shoot.Root.x) / sin(angle);
    shoot.Length = min(room, lerp(1.0, 0.24, t * t) * (0.99 - y)) * lerp(0.52, 1.0, random.x);
    return shoot;
}

struct TwigLook
{
    uint Variant;
    uint Species;
    float Season;
    float Frost;
    float Blossom;
    float3 Summer;
    float3 Wood;
    float3 Green;
};

// Darkens what is already drawn around a shape's edge, as if the shape lay a little above it.
void shadeBelow(inout TwigSurface surface, float edge, float reach)
{
    float shade = smoothstep(-reach, 0.0, edge);
    surface.Color *= 1.0 - 0.55 * shade * shade;
}

// A leaf with its stalk at the origin, `along` its midrib and `offset` to its side.
void drawLeaf(inout TwigSurface surface, TwigLook look, float along, float offset, float2 direction, float2 across,
    float length, uint seed, float depth)
{
    float2 random = hashPair(int2(seed, look.Variant) + int2(53, 17));
    bool oak = look.Species == 0u;
    float u = saturate(along / length);
    float halfWidth = length * (oak ? 0.29 : 0.36) * lerp(0.85, 1.12, random.y);
    // Oak leaves are widest beyond their middle and lobed; birch leaves are widest near the stalk, pointed and toothed.
    float outline = oak
        ? pow(saturate(sin(Pi * pow(u, 1.25))), 0.62) * (0.84 + 0.16 * cos(u * TwoPi * 4.0 + random.x))
        : pow(saturate(sin(Pi * pow(u, 0.68))), 0.90) * (0.92 + 0.08 * abs(frac(u * 9.0) * 2.0 - 1.0));
    halfWidth *= outline;
    float edge = min(halfWidth - abs(offset), min(along, length - along));
    shadeBelow(surface, edge, length * 0.16);
    float mask = coverage(edge);
    if (mask <= 0.0) return;

    float crossBlade = offset / max(halfWidth, 0.004);
    float rib = saturate(1.0 - abs(offset) / 0.0032);
    float vein = smoothstep(0.30, 0.48, abs(frac(u * 6.0 - abs(crossBlade) * 1.1 + random.x) - 0.5)) * (1.0 - saturate(abs(crossBlade)));
    float3 green = seasonFoliageColor(look.Summer, look.Species, look.Season, (random.x - 0.5) * 1.35);
    // Darker by the stalk and between the veins, and one half of the fold catches less light.
    float relief = lerp(0.70, 1.14, smoothstep(0.0, 0.75, u)) * (1.0 - 0.16 * vein + 0.34 * rib) * (crossBlade < 0.0 ? 0.90 : 1.08);
    float3 albedo = green * depth * relief * (0.96 + random.x * 0.46);
    if (random.y > 0.965) albedo *= float3(1.42, 0.91, 0.69);
    // Every leaf faces its own way, and folds along its midrib.
    float2 slope = (hashPair(int2(seed, 71u + look.Variant)) - 0.5) * 0.75
        + across * (-0.42 * crossBlade) + direction * (0.34 * (u - 0.44));
    float thickness = saturate(0.14 + 0.26 * (1.0 - abs(crossBlade)) + 0.45 * rib + 0.08 * vein);
    layer(surface, mask, albedo, slope, thickness, clamp(0.36 + 0.10 * random.y - 0.04 * rib, 0.30, 0.52));
}

void drawBlossom(inout TwigSurface surface, TwigLook look, float2 offset, uint seed)
{
    float radius = length(offset);
    float petals = 0.030 * look.Blossom * (0.72 + 0.28 * cos(atan2(offset.y, offset.x) * 5.0 + float(seed)));
    float mask = coverage(petals - radius) * look.Blossom;
    if (mask <= 0.0) return;
    float3 petal = look.Species == 0u ? float3(0.84, 0.66, 0.72) : float3(0.88, 0.84, 0.64);
    float stamen = smoothstep(0.008 * look.Blossom, 0.0025 * look.Blossom, radius);
    layer(surface, mask * 0.94, lerp(petal, float3(0.80, 0.58, 0.14), stamen), float2(0.0), 0.20, 0.44);
}

// The leaves along both sides of a shoot, and one at its end.
void drawLeaves(inout TwigSurface surface, TwigLook look, uint shootIndex, float2 local, Shoot shoot, float depth)
{
    bool oak = look.Species == 0u;
    float size = oak ? 0.165 : 0.135;
    float spacing = size * (oak ? 0.40 : 0.46);
    float first = shootIndex == 0u ? 0.10 : 0.035;
    int count = int((shoot.Length - first) / spacing) + 1;
    int near = int(floor((local.y - first) / spacing));
    for (int i = max(near - 4, 0); i <= min(near + 1, count - 1); i++)
    {
        uint seed = shootIndex * 64u + uint(i);
        float2 random = hashPair(int2(seed, look.Variant) + int2(7, 401));
        bool tip = i == count - 1;
        float side = (i & 1) == 0 ? -1.0 : 1.0;
        float angle = tip ? (random.x - 0.5) * 0.4 : side * lerp(0.62, 1.12, random.x);
        float2 direction = float2(sin(angle), cos(angle));
        float2 across = float2(direction.y, -direction.x);
        float2 delta = local - float2(0.0, first + float(i) * spacing);
        float along = dot(delta, direction);
        float offset = dot(delta, across);
        float stalk = size * 0.10;
        layer(surface, coverage(0.0016 - length(float2(offset, along - clamp(along, 0.0, stalk * 1.6)))),
            lerp(look.Wood, look.Green, 0.38), float2(0.0), 1.0, 0.77);
        drawLeaf(surface, look, along - stalk, offset, direction, across, size * lerp(0.72, 1.05, random.y), seed,
            depth * lerp(0.86, 1.0, random.x));
        if (look.Blossom > 0.01 && (look.Variant & 1u) == 1u && random.y > 0.62)
            drawBlossom(surface, look, delta - direction * size * 0.4, seed);
    }
}

// Needles stand along both sides of a shoot, leaning forward.
void drawNeedles(inout TwigSurface surface, TwigLook look, uint shootIndex, float2 local, Shoot shoot, float depth)
{
    float reach = 0.036 * smoothstep(-0.02, 0.03, local.y) * lerp(1.0, 0.55, smoothstep(shoot.Length - 0.07, shoot.Length + 0.02, local.y));
    float side = local.x < 0.0 ? -1.0 : 1.0;
    float out = abs(local.x);
    shadeBelow(surface, min(reach - out, min(local.y, shoot.Length - local.y)), 0.018);
    if (out > reach || local.y < 0.0 || local.y > shoot.Length + 0.03) return;

    static const float Pitch = 0.0125;
    float place = (local.y - out * 0.95) / Pitch + (side > 0.0 ? 0.5 : 0.0);
    int needle = int(floor(place));
    float2 random = hashPair(int2(needle * 2 + (side > 0.0 ? 1 : 0), int(shootIndex * 8u + look.Variant)));
    float tip = reach * lerp(0.72, 1.0, random.x);
    float width = 0.36 * (1.0 - 0.55 * saturate(out / tip));
    float mask = coverage(min((width - abs(frac(place) - 0.5 + (random.y - 0.5) * 0.12)) * Pitch * 0.72, tip - out));
    if (mask <= 0.0) return;

    float along = saturate(out / tip);
    float bladeVar = (random.x - 0.5) * 1.2;
    float3 albedo = seasonFoliageColor(look.Summer, 2u, look.Season, bladeVar) * depth * (0.74 + 0.36 * random.y + 0.60 * along);
    // Fresh growth at the end of a shoot is lighter.
    albedo *= lerp(float3(1.0), float3(1.35, 1.25, 0.95), smoothstep(shoot.Length - 0.08, shoot.Length, local.y) * 0.6);
    float roughness = 0.46;
    if (look.Frost > 0.001)
    {
        float frost = look.Frost * smoothstep(0.10, 0.85, along) * (0.6 + 0.4 * random.y);
        albedo = lerp(albedo, SnowAlbedo * (0.90 + 0.14 * random.x), frost * 0.82);
        roughness = lerp(roughness, 0.65, frost * 0.85);
    }
    float2 slope = float2(side * lerp(0.15, 0.55, along), 0.25) + (random - 0.5) * 0.35;
    layer(surface, mask, albedo, slope, 0.42, roughness);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint2 tile = tid.xy / TwigTileSize;
    uint variant = tile.x + tile.y * 4u;
    if (variant >= 6u)
    {
        ColorAtlas[tid.xy] = 0.0;
        MaterialAtlas[tid.xy] = 0.0;
        return;
    }

    TwigLook look;
    look.Variant = variant;
    look.Species = variant >> 1u;
    bool spruce = look.Species == 2u;
    TreeSpeciesGpu species = Species[look.Species];
    look.Season = seasonEffective(Push.Season, species.SeasonOffset, 0.0);
    look.Frost = spruce ? seasonFrostWeight(Push.Season) : 0.0;
    look.Blossom = spruce ? 0.0 : seasonBlossomWeight(look.Season);
    look.Summer = species.LeafColor.rgb;
    look.Green = seasonFoliageColor(look.Summer, look.Species, look.Season, 0.0);
    look.Wood = lerp(species.BarkColor.rgb, float3(0.094, 0.073, 0.035), 0.68);

    // In card lengths, so that leaves keep their shape on cards that are longer than wide.
    float2 card = TwigCardSize(species, spruce);
    float halfWidth = 0.5 * card.y / card.x;
    float2 p = (float2(tid.xy % TwigTileSize) + 0.5) / float2(TwigTileSize);
    p.x = (p.x * 2.0 - 1.0) * halfWidth;
    float bend = (variant & 1u) == 0u ? -0.045 : 0.055;

    TwigSurface surface = (TwigSurface)0;
    // The axis goes last, so that its leaves cover where the side shoots begin.
    for (uint n = 1u; n <= SideShoots + 1u; n++)
    {
        uint i = n % (SideShoots + 1u);
        Shoot shoot = twigShoot(i, variant, spruce, bend, halfWidth);
        float2 delta = p - shoot.Root;
        float2 across = float2(shoot.Direction.y, -shoot.Direction.x);
        float2 local = float2(dot(delta, across), dot(delta, shoot.Direction));
        if (i == 0u) local.x -= twigCenter(p.y, bend);
        else local.x += (((i ^ variant) & 1u) == 0u ? -1.0 : 1.0) * 0.35 * local.y * local.y; // bends towards the tip
        if (abs(local.x) > 0.2 || local.y < -0.05 || local.y > shoot.Length + 0.2) continue;

        float radius = (i == 0u ? 0.0065 : 0.0038) * lerp(1.0, 0.35, saturate(local.y / shoot.Length));
        float wood = coverage(min(radius - abs(local.x), min(local.y + 0.004, shoot.Length - local.y)));
        layer(surface, wood, look.Wood, float2(clamp(local.x / radius, -0.65, 0.65), 0.0), 1.0, 0.89);
        // What grows further back is shaded by the rest.
        float depth = lerp(0.74, 1.04, float(n) / float(SideShoots + 1u));
        if (spruce) drawNeedles(surface, look, i, local, shoot, depth);
        else drawLeaves(surface, look, i, local, shoot, depth);
    }

    ColorAtlas[tid.xy] = float4(surface.Color, surface.Coverage);
    MaterialAtlas[tid.xy] = float4(surface.Slope, surface.Thickness, surface.Roughness);
}
