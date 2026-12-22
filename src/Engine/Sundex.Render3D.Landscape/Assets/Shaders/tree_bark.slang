// The baked bark of oak and spruce trunks and branches: how it wraps around a stem, and what a point on it looks like.
module tree_bark;

import tree_common;

// What the baked piece covers on a trunk of BarkTurns pieces around, in metres.
public static const float2 BarkTile = float2(1.0, 2.0);
static const float BranchTileLength = 0.7; // along thinner stems

// From a furrow's bottom to the top of a plate, in metres.
public float BarkDepth(uint variant) { return variant == 2u ? 0.008 : 0.022; }

public bool HasBakedBark(uint variant) { return variant != 1u; }

// The built-in materials' settings. The baked pieces were made for them, and other settings scale from there.
float standardBarkScale(uint variant) { return variant == 2u ? 39.0 : 64.0; }
public float StandardBarkDisplacement(uint variant) { return variant == 2u ? 0.006 : 0.008; }
public float StandardBarkIntensity(uint variant) { return variant == 2u ? 0.016 : 0.026; }

public struct BakedBark
{
    public float3 Normal; // along the stem's tangent, its axis and its surface normal
    public float Height;  // 0 in a furrow to 1 on a plate
    public float Occlusion;
    public float Tone;    // of the plate, around 0.5
};

// How often the piece repeats around a stem and along each metre of it. Constant along a stem, so that it has no seams.
public float2 BarkRepeats(TreeSpeciesGpu species, uint meta)
{
    bool trunk = UnpackLevel(meta) == 0u;
    float turns = trunk ? float(max(SegmentBarkTurns(meta), 1u)) : 1.0;
    float scaled = max(round(turns * species.BarkMaterial.Scale / standardBarkScale(species.BarkVariant)), 1.0);
    return float2(scaled, scaled / (turns * (trunk ? BarkTile.y : BranchTileLength)));
}

// Where a point `around` turns around a stem and `along` metres up it is in the baked piece.
public float2 BarkUv(TreeSpeciesGpu species, uint meta, float seed, float around, float along)
{
    return float2(around, along) * BarkRepeats(species, meta) + frac(seed * float2(7.31, 31.7));
}
