// How a tree grows: its trunk, where branches leave a stem and where twig cards sit. The drawn trees and the ones that
// rays hit both build on it, so their shapes match.
module tree_growth;

import tree_common;
import forest_crown;

public static const uint MaxTrunkSegs = 12u;
public static const float RootFlareStrength = 0.75;
public static const uint SnagBranches = 4u;

static const float RootFlareFraction = 0.10;
static const float TrunkDiameterVariation = 0.16;
static const float3 TrunkLean = float3(0.10, 0.16, 0.06); // Oak, birch, spruce.
static const float3 TrunkSweep = float3(0.13, 0.22, 0.07);
static const float SnagBranchScale = 0.32;
static const float SpruceCardStart = 0.12; // Where along a terminal stem its twig cards begin.
static const float BroadleafCardStart = 0.22;
static const float TerminalTipRadiusFraction = 0.008;
static const float BroadleafCardCount = 0.80;
static const float SpruceCardCount = 0.68;

public struct TreeBranch
{
    public float3 Start;
    public float Length;
    public float3 Dir;
    public float Radius;
    public float3 Right;
    public float T; // where on the parent it starts, from 0 to 1
    public uint Seed;
};

public float TrunkT(uint ring, uint segCount)
{
    return ring == 0u ? 0.0 : lerp(RootFlareFraction, 1.0, float(ring - 1u) / float(segCount - 1u));
}

public float TrunkSegmentCoordinate(float t, uint segCount)
{
    return t < RootFlareFraction ? t / RootFlareFraction
        : 1.0 + (t - RootFlareFraction) * float(segCount - 1u) / (1.0 - RootFlareFraction);
}

public float TrunkRadius(TreeSpeciesGpu sp, float trunkLen, inout uint formRng)
{
    return trunkLen * sp.Ratio * (1.0 + Vary(formRng, TrunkDiameterVariation));
}

public float StemRadiusAt(float baseRadius, float taper, float t, bool terminal)
{
    float fraction = max(1.0 - taper * t, 0.05);
    if (terminal)
        fraction = lerp(fraction, TerminalTipRadiusFraction, smoothstep(0.0, 1.0, t));
    return baseRadius * fraction;
}

public float Fullness(TreeSpeciesGpu sp, float trunkLen, uint level, float stemLen)
{
    float longest = trunkLen;
    for (uint l = 1u; l <= level; l++)
        longest *= (sp.Levels[l].Length + sp.Levels[l].LengthV);
    return clamp(stemLen / max(longest, 1e-4), 0.2, 1.0);
}

public void GrowTrunk(StemLevelGpu stem, uint species, float3 pos, float3 right, float trunkLen, uint segCount,
    inout uint rng, inout uint formRng,
    out float3 points[MaxTrunkSegs + 1u], out float3 dirs[MaxTrunkSegs + 1u], out float3 rights[MaxTrunkSegs + 1u])
{
    float lean = TrunkLean[species] * lerp(0.25, 1.0, NextFloat(formRng));
    float sweep = TrunkSweep[species] * Vary(formRng, 1.0);
    float3 dir = normalize(float3(0.0, 1.0, 0.0) + right * lean);
    right = normalize(right - dir * dot(right, dir));

    for (uint s = 0u; s <= segCount; s++)
    {
        points[s] = pos;
        dirs[s] = dir;
        rights[s] = right;
        if (s == segCount) break;

        float t = TrunkT(s, segCount);
        float nextT = TrunkT(s + 1u, segCount);
        float step = nextT - t;
        float3 side = RotateAroundAxis(right, dir, NextFloat(rng) * TwoPi);
        // Reverse the sweep's curvature around mid-height to form a shallow S.
        float curve = (stem.Curve + sweep * (1.0 - t - nextT) * 4.0) * step;
        float3 nextDir = RotateAroundAxis(dir, right, curve);
        nextDir = RotateAroundAxis(nextDir, side, Vary(rng, stem.CurveV) * step);
        pos += normalize(dir + nextDir) * (trunkLen * step);
        dir = normalize(nextDir);
        right = normalize(right - dir * dot(right, dir));
    }
}

public float3 CrownCenter(float3 points[MaxTrunkSegs + 1u], uint segCount, float crownBase)
{
    float f = TrunkSegmentCoordinate(0.5 + 0.5 * crownBase, segCount);
    uint idx = min(uint(f), segCount - 1u);
    return lerp(points[idx], points[idx + 1u], f - float(idx));
}

// Branch c of count on a trunk. Call it for every branch in order, as each one advances rng and turn.
public TreeBranch TrunkBranch(TreeSpeciesGpu sp, float trunkLen, float trunkRadius, uint treeSeed, bool snag,
    float crownBase, float edge, float spread, uint c, uint count, inout uint rng, inout float turn, uint segCount,
    float3 points[MaxTrunkSegs + 1u], float3 dirs[MaxTrunkSegs + 1u], float3 rights[MaxTrunkSegs + 1u])
{
    StemLevelGpu child = sp.Levels[1];
    float u = clamp((float(c) + 0.5 + Vary(rng, 0.3)) / float(count), 0.0, 1.0);
    float t = crownBase + (1.0 - crownBase) * u;
    float f = TrunkSegmentCoordinate(t, segCount);
    uint idx = min(uint(f), segCount - 1u);
    float fracSeg = f - float(idx);
    float3 at, pDir;
    EvalHermite(points[idx], dirs[idx], points[idx + 1u], dirs[idx + 1u], fracSeg, at, pDir);
    float3 pRight = normalize(lerp(rights[idx], rights[idx + 1u], fracSeg));
    pRight = normalize(pRight - pDir * dot(pRight, pDir));

    turn += child.Rotate + Vary(rng, child.RotateV);
    float3 axis = RotateAroundAxis(pRight, pDir, turn);
    float lowerCrown = 1.0 - smoothstep(0.22, 0.84, u);
    float down = child.DownAngle + Vary(rng, child.DownAngleV) + 0.24 * edge * lowerCrown;

    float shapeRatio = ShapeRatio(sp.Shape, (1.0 - t) / max(1.0 - crownBase, 1e-4));
    float childLen = trunkLen * (child.Length + Vary(rng, child.LengthV)) * shapeRatio;
    childLen *= 1.0 + spread * (0.26 + 0.74 * lowerCrown);
    if (snag) childLen *= SnagBranchScale;
    float parentR = trunkRadius * (1.0 - sp.Levels[0].Taper * t);

    TreeBranch branch;
    branch.Start = at;
    branch.Length = childLen;
    branch.Dir = normalize(RotateAroundAxis(pDir, axis, down));
    branch.Radius = min(trunkRadius * pow(max(childLen / max(trunkLen, 1e-4), 1e-4), sp.RatioPower), parentR);
    branch.Right = axis;
    branch.T = t;
    branch.Seed = HashU32(treeSeed ^ (c * 2654435761u + 0x3C6EF372u));
    return branch;
}

// A point on a stem between its grown points.
void StemFrame<let N : int>(float3 points[N], float3 dirs[N], float3 rights[N], uint segCount, float t,
    out float3 at, out float3 dir, out float3 right)
{
    float f = t * float(segCount);
    uint idx = min(uint(f), segCount - 1u);
    float fracSeg = f - float(idx);
    at = lerp(points[idx], points[idx + 1u], fracSeg);
    dir = normalize(lerp(dirs[idx], dirs[idx + 1u], fracSeg));
    right = normalize(lerp(rights[idx], rights[idx + 1u], fracSeg));
    right = normalize(right - dir * dot(right, dir));
}

// Twig c of count on a branch. Call it for every twig in order, as each one advances rng and turn.
public TreeBranch BranchTwig<let N : int>(TreeSpeciesGpu sp, uint level, float length, float radius, uint seed,
    uint c, uint count, inout uint rng, inout float turn, uint segCount,
    float3 points[N], float3 dirs[N], float3 rights[N])
{
    StemLevelGpu child = sp.Levels[level + 1u];
    float u = clamp((float(c) + 0.5 + Vary(rng, 0.3)) / float(count), 0.0, 1.0);
    float t = 0.15 + 0.85 * u;
    float3 at, pDir, pRight;
    StemFrame(points, dirs, rights, segCount, t, at, pDir, pRight);

    turn += child.Rotate + Vary(rng, child.RotateV);
    float3 axis = RotateAroundAxis(pRight, pDir, turn);
    float down = child.DownAngle + Vary(rng, child.DownAngleV);
    float childLen = (child.Length + Vary(rng, child.LengthV)) * length * (1.0 - 0.6 * t);
    float parentR = radius * (1.0 - sp.Levels[level].Taper * t);

    TreeBranch twig;
    twig.Start = at;
    twig.Length = childLen;
    twig.Dir = normalize(RotateAroundAxis(pDir, axis, down));
    twig.Radius = min(radius * pow(max(childLen / max(length, 1e-4), 1e-4), sp.RatioPower), parentR);
    twig.Right = axis;
    twig.T = t;
    twig.Seed = HashU32(seed ^ (c * 2654435761u + 0x7F4A7C15u));
    return twig;
}

public uint MinTwigCards(bool spruce) { return spruce ? 3u : 2u; }

// How grown a tree is for its species, from 0 to 1. Young trees carry fewer twigs and leaves.
public float TreeMaturity(TreeSpeciesGpu sp, float trunkLen)
{
    return saturate((trunkLen / max(sp.Height, 1.0) - 0.35) / 0.85);
}

public uint TwigCount(StemLevelGpu child, float fullness, float maturity)
{
    return max(1u, uint(round(float(child.Branches) * fullness * lerp(0.68, 1.05, maturity))));
}

public uint TwigCardCount(TreeSpeciesGpu sp, bool spruce, float fullness, float maturity)
{
    float density = fullness * lerp(0.76, 1.04, maturity);
    return max(MinTwigCards(spruce), uint(round(float(sp.Leaves) * density * (spruce ? SpruceCardCount : BroadleafCardCount))));
}

// Where twig card l of count sits on its stem. Returns how far along the stem that is, from 0 to 1.
public float PlaceTwigCard<let N : int>(bool spruce, uint l, uint count, float turn, float downAngle, float roll,
    uint segCount, float3 points[N], float3 dirs[N], float3 rights[N],
    out float3 at, out float3 cardDir, out float3 side)
{
    float t = lerp(spruce ? SpruceCardStart : BroadleafCardStart, 1.0, (float(l) + 0.5) / float(count));
    float3 pDir, pRight;
    StemFrame(points, dirs, rights, segCount, t, at, pDir, pRight);

    float3 axis = RotateAroundAxis(pRight, pDir, turn);
    cardDir = normalize(RotateAroundAxis(pDir, axis, downAngle));
    side = normalize(RotateAroundAxis(axis, cardDir, roll));
    return t;
}

// Scales an offset from the crown's center so that it points along the normal of the crown's ellipsoid.
public float3 CrownGradient(uint species)
{
    float aspect = species == 0u ? 0.80 : (species == 1u ? 1.50 : 1.75);
    return float3(1.0, rcp(aspect * aspect), 1.0);
}

public float3 InvCrownExtent(TreeSpeciesGpu sp, uint species, float trunkLen, float edge)
{
    float halfHeight = max(trunkLen * (1.0 - sp.BaseSize + edgeCrownLowering(species, edge)) * 0.5, 0.01);
    float radius = trunkLen * (species == 0u ? 0.37 : (species == 1u ? 0.28 : 0.24));
    radius *= 1.0 + edgeCrownSpread(species, edge);
    return rcp(max(float3(radius, halfHeight, radius), 0.01));
}
