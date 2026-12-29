// The baked bark's textures, for the passes that draw stems for the camera.
module tree_bark_maps;

import r3d_common;
import tree_common;
import tree_bark;
import tree_stems;
import surface_materials;
import seasons;

// What tree_bark_surface and tree_bark_height bake: normal xy, height and occlusion, and the plates' tones.
[[vk::binding(17, 0)]] Sampler2D OakSurface;
[[vk::binding(18, 0)]] Sampler2D OakTone;
[[vk::binding(19, 0)]] Sampler2D SpruceSurface;
[[vk::binding(20, 0)]] Sampler2D SpruceTone;

static const float ReliefFull = 6.0; // metres from the camera to where trunks have all of their relief, until ReliefEnd

// How far the bark lies below the stem's surface at a point `girth` metres around, in metres. `spacing` is the distance
// between the vertices around the stem, in turns, so that they sample no detail finer than themselves.
public float BarkRecess(TreeSpeciesGpu species, uint meta, float seed, float around, float along,
    float spacing, float girth, float distance)
{
    float near = 1.0 - smoothstep(ReliefFull, ReliefEnd, distance);
    if (near <= 0.0) return 0.0;
    float2 repeats = BarkRepeats(species, meta);
    uint w, h;
    OakSurface.GetDimensions(w, h); // both are alike
    float mip = max(log2(spacing * repeats.x * float(w)) - 0.5, 0.0);
    float2 uv = BarkUv(species, meta, seed, around, along);
    float height = species.BarkVariant == 2u ? SpruceSurface.SampleLevel(uv, mip).z : OakSurface.SampleLevel(uv, mip).z;
    // The piece is drawn narrower on a thinner stem, and its relief shrinks along.
    float shrink = min(girth / (repeats.x * BarkTile.x), 1.4);
    float depth = BarkDepth(species.BarkVariant) * shrink
        * species.BarkMaterial.DisplacementHeight / StandardBarkDisplacement(species.BarkVariant);
    return min(depth, 0.02 * girth) * (1.0 - height) * near;
}

// The floor keeps a steep texel's normal from vanishing when the strength is 0.
float3 bakedNormal(float2 xy, float strength)
{
    return normalize(float3(xy * strength, max(sqrt(saturate(1.0 - dot(xy, xy))), 1e-4)));
}

public float3 SampleBakedBarkNormal(uint variant, float2 uv, float2 dx, float2 dy, float strength)
{
    float4 s = variant == 2u ? SpruceSurface.SampleGrad(uv, dx, dy) : OakSurface.SampleGrad(uv, dx, dy);
    float2 xy = s.xy * 2.0 - 1.0;
    return bakedNormal(xy, strength);
}

public BakedBark SampleBakedBark(uint variant, float2 uv, float2 dx, float2 dy, float strength)
{
    bool spruce = variant == 2u;
    float4 s = spruce ? SpruceSurface.SampleGrad(uv, dx, dy) : OakSurface.SampleGrad(uv, dx, dy);
    BakedBark bark;
    float2 xy = s.xy * 2.0 - 1.0;
    bark.Normal = bakedNormal(xy, strength);
    bark.Height = s.z;
    bark.Occlusion = s.w;
    bark.Tone = spruce ? SpruceTone.SampleGrad(uv, dx, dy).r : OakTone.SampleGrad(uv, dx, dy).r;
    return bark;
}

// What the passes between the depth prepass and the shading get of a stem. normal, tangent and barkCoord are between the vertices',
// and barkDx and barkDy are barkCoord's change across the pixel.
public float4 StemNormalRoughness(TreeSpeciesGpu sp, uint meta, float seedHash, float3 worldPos, float3 normal, float3 tangent,
    float3 barkCoord, float2 barkDx, float2 barkDy, float season)
{
    float3 n = normalize(normal);
    float dist = length(Frame.CameraPosNear.xyz - worldPos);
    // Bark normal ridges only matter for primary RT rays/reflections up close; skip procedural FBM on distant trunks.
    float fade = 1.0 - smoothstep(12.0, 24.0, dist);
    if (fade > 0.0)
    {
        float3 t = tangent - n * dot(n, tangent);
        float tLenSq = dot(t, t);
        if (tLenSq > 1e-8)
        {
            t *= rsqrt(tLenSq);
            float3 mapped = n;
            if (HasBakedBark(sp.BarkVariant))
            {
                float2 barkUv = BarkUv(sp, meta, seedHash, barkCoord.x, barkCoord.y);
                float2 repeats = BarkRepeats(sp, meta); // BarkUv's scale
                float3 tn = SampleBakedBarkNormal(sp.BarkVariant, barkUv, barkDx * repeats, barkDy * repeats,
                    sp.BarkMaterial.NormalIntensity / StandardBarkIntensity(sp.BarkVariant));
                float3 b = cross(n, t);
                mapped = normalize(t * tn.x + b * tn.y + n * tn.z);
            }
            else
            {
                mapped = evaluateBirchBarkNormal(barkCoord, abs(barkDx) + abs(barkDy), seedHash,
                    UnpackLevel(meta) == 0u, n, t, sp.BarkMaterial);
            }
            n = normalize(lerp(n, mapped, fade));
        }
    }
    float snowAmt = seasonStemSnowMask(worldPos, n, season);
    return float4(n, lerp(0.88, 0.65, snowAmt));
}

// Moves a tube's vertex down to the bark's surface.
public float3 StemRelief(StemSegmentRecord seg, StemTube tube, StemPoint p, TreeSpeciesGpu species)
{
    float distance = length(p.Position - Frame.CameraPosNear.xyz);
    return p.Normal * -BarkRecess(species, seg.Meta, seg.SeedHash, p.Angle / TwoPi, lerp(seg.V0, seg.V1, p.V),
        1.0 / float(p.Sides), TwoPi * p.Radius, distance);
}
