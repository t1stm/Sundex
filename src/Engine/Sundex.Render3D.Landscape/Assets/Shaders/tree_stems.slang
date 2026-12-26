// The tube of quads around a tree's stem segment, for the passes that draw segments. The depth prepass and the forward
// pass must place its vertices alike, because the forward pass only shades pixels at the prepass's depth.
module tree_stems;

import r3d_common;
import seasons;
import tree_common;
import tree_bark;

// A segment swayed by the wind, and how many sides and rows its tube has.
public struct StemTube
{
    public float3 P0;
    public float3 P1;
    public float3 T0;
    public float3 T1;
    public float3 Right0;
    public float3 Right1;
    public float3 Sway0;
    public float3 Sway1;
    public uint Sides0;
    public uint Sides1;
    public uint Sides;
    public uint Rows;
    // The patch of it that one mesh group draws, in quads. A tube of few triangles is one patch.
    public uint FirstSide;
    public uint FirstRow;
    public uint PatchSides;
    public uint PatchRows;

    public property uint VertexCount { get { return (PatchSides + 1u) * (PatchRows + 1u); } }
    public property uint TriangleCount { get { return PatchSides * PatchRows * 2u; } }
    public property uint Patches { get { return Rows > 4u || Sides > 10u ? divideUp(Sides) * divideUp(Rows) : 1u; } }

    // The place in the tube of a vertex of an instance's grid, which is as large as the most detailed tube without relief.
    public uint GridVertex(uint vertex, uint sides)
    {
        return min(vertex / (sides + 1u), PatchRows) * (PatchSides + 1u) + min(vertex % (sides + 1u), PatchSides);
    }

    // Lowers its detail to what an instance's grid holds.
    [mutating]
    public void FitGrid()
    {
        Sides0 = min(Sides0, GridSides);
        Sides1 = min(Sides1, GridSides);
        Sides = min(Sides, GridSides);
        Rows = min(Rows, GridRows);
        SelectPatch(0u);
    }

    static uint divideUp(uint quads) { return (quads + PatchQuads - 1u) / PatchQuads; }

    [mutating]
    public void SelectPatch(uint patch)
    {
        FirstSide = 0u;
        FirstRow = 0u;
        PatchSides = Sides;
        PatchRows = Rows;
        if (Patches == 1u) return;
        uint across = divideUp(Sides);
        FirstSide = (patch % across) * PatchQuads;
        FirstRow = (patch / across) * PatchQuads;
        PatchSides = min(Sides - FirstSide, PatchQuads);
        PatchRows = min(Rows - FirstRow, PatchQuads);
    }
};

static const uint PatchQuads = 7u; // 8 x 8 vertices
public static const uint GridSides = 8u; // of GpuTrees' stem shapes
public static const uint GridRows = 2u;
public static const uint ShadowGridSides = 4u;

public struct StemPoint
{
    public float3 Position;
    public float3 Normal;
    public float3 Along; // the stem's direction here
    public float V;      // 0 at the segment's start to 1 at its end
    public float Angle;
    public float Radius;
    public float RootSlope;
    public uint Sides; // of its ring
};

StemTube SwayedTube(StemSegmentRecord seg, TreeDrawUniforms draw)
{
    float3 bend0, bend1;
    StemTube tube = (StemTube)0;
    tube.Sway0 = TreeWindSway(seg.P0, seg.V0, draw.WindAxisAmp, draw.WindPhaseTime, bend0);
    tube.Sway1 = TreeWindSway(seg.P1, seg.V1, draw.WindAxisAmp, draw.WindPhaseTime, bend1);
    tube.P0 = seg.P0 + tube.Sway0;
    tube.P1 = seg.P1 + tube.Sway1;
    tube.T0 = normalize(UnpackOct(seg.PackedT0) + bend0);
    tube.T1 = normalize(UnpackOct(seg.PackedT1) + bend1);
    tube.Right0 = UnpackOct(seg.PackedRight0);
    tube.Right1 = UnpackOct(seg.PackedRight1);
    return tube;
}

public static const float ReliefEnd = 9.0; // metres from the camera to where trunks have no relief left
static const float RoundEnd = 18.0; // metres to where trunks that have relief nearby keep more sides than the others

// The half metre covers the trunk's own radius and what a segment's middle is nearer than its ends.
bool InRelief(float3 pos)
{
    return length(pos - Frame.CameraPosNear.xyz) < ReliefEnd + 0.5;
}

// Depends on nothing but the ring itself, so the segments on both of its sides agree. Where the bark has relief, the count
// goes up in doubling steps from 14 to 224, all of them whole patches. Past the relief it stays at 14 for a while, or large
// trunks would visibly lose their round outline at once.
uint CameraRingSides(float3 pos, float radius, uint maxSides, bool relief, TreeDrawUniforms draw)
{
    float circumPx = TwoPi * ProjectRadiusPx(pos, radius, Frame.CameraPosNear.xyz, Frame.ScreenProj);
    float f = circumPx / max(draw.PixelsPerTri, 1.0);
    if (relief && f >= 14.0)
    {
        if (InRelief(pos)) return 14u << min(uint(log2(f / 14.0) + 0.5), 4u);
        if (length(pos - Frame.CameraPosNear.xyz) < RoundEnd) return 14u;
    }
    return clamp(uint(ceil(f)), 3u, min(maxSides, 10u));
}

// The tube for the camera, as detailed as the segment is large on screen.
public StemTube CameraStemTube(StemSegmentRecord seg, bool relief, TreeDrawUniforms draw)
{
    StemTube tube = SwayedTube(seg, draw);
    uint maxSides = SegmentMaxSides(seg.Meta);
    tube.Sides0 = CameraRingSides(tube.P0, seg.R0, maxSides, relief, draw);
    tube.Sides1 = CameraRingSides(tube.P1, seg.R1, maxSides, relief, draw);
    tube.Sides = max(tube.Sides0, tube.Sides1);
    float lenPx = ProjectRadiusPx(0.5 * (tube.P0 + tube.P1), length(tube.P1 - tube.P0),
        Frame.CameraPosNear.xyz, Frame.ScreenProj);
    tube.Rows = clamp(uint(ceil(lenPx / max(draw.PixelsPerTri * 3.0, 4.0))), 1u, 4u);
    if (relief && tube.Sides > 10u && (InRelief(tube.P0) || InRelief(tube.P1)))
        tube.Rows = clamp(uint(ceil(lenPx / max(draw.PixelsPerTri * 1.5, 4.0))), 4u, 112u);
    tube.SelectPatch(0u);
    return tube;
}

// Whether the camera passes give a segment's bark real relief.
public bool StemHasRelief(StemSegmentRecord seg, TreeSpeciesGpu species)
{
    return UnpackLevel(seg.Meta) == 0u && HasBakedBark(species.BarkVariant);
}

// How many mesh groups draw a segment.
public uint CameraStemPatches(StemSegmentRecord seg, TreeSpeciesGpu species, TreeDrawUniforms draw)
{
    return StemHasRelief(seg, species) ? CameraStemTube(seg, true, draw).Patches : 1u;
}

// Whether the current patch of a tube faces away from the camera, with room for its relief.
public bool StemPatchHidden(StemSegmentRecord seg, StemTube tube)
{
    if (tube.Patches == 1u) return false;
    uint last = tube.VertexCount - 1u;
    uint corners[5] = { 0u, tube.PatchSides, last - tube.PatchSides, last, last / 2u };
    for (uint i = 0u; i < 5u; i++)
    {
        StemPoint p = StemTubePoint(seg, tube, corners[i]);
        if (dot(p.Normal, normalize(Frame.CameraPosNear.xyz - p.Position)) > -0.3) return false;
    }
    return true;
}

public StemTube ShadowStemTube(StemSegmentRecord seg, TreeDrawUniforms draw, uint cascade)
{
    StemTube tube = SwayedTube(seg, draw);
    tube.Sides = cascade >= 2u ? 3u : clamp(SegmentMaxSides(seg.Meta), 3u, 4u);
    tube.Sides0 = tube.Sides;
    tube.Sides1 = tube.Sides;
    tube.Rows = 1u;
    tube.SelectPatch(0u);
    return tube;
}

// A vertex of the tube, without snow.
public StemPoint StemTubePoint(StemSegmentRecord seg, StemTube tube, uint vertex)
{
    uint cols = tube.PatchSides + 1u;
    uint row = tube.FirstRow + vertex / cols;
    uint col = tube.FirstSide + vertex % cols;
    StemPoint p;
    p.V = float(row) / float(tube.Rows);

    float3 center;
    EvalHermite(tube.P0, tube.T0, tube.P1, tube.T1, p.V, center, p.Along);

    float3 right = row == 0u ? tube.Right0
        : (row == tube.Rows ? tube.Right1 : normalize(lerp(tube.Right0, tube.Right1, p.V)));
    right = normalize(right - p.Along * dot(right, p.Along));
    float3 up = cross(p.Along, right);

    // Snap start/end rings to each ring's own deterministic side count so adjacent segments join without cracks.
    uint sides = row == 0u ? tube.Sides0 : (row == tube.Rows ? tube.Sides1 : tube.Sides);
    p.Sides = sides;
    p.Angle = col == tube.Sides ? TwoPi : (float((col * sides) / tube.Sides) / float(sides)) * TwoPi;
    p.Normal = right * cos(p.Angle) + up * sin(p.Angle);
    p.Radius = StemRadius(seg, p.V, p.Angle, p.RootSlope);
    p.Position = center + p.Normal * p.Radius;
    return p;
}

// How far snow lying on the stem raises a vertex.
public float3 StemSnowOffset(StemPoint p, float season)
{
    float snow = seasonStemSnowMask(p.Position, p.Normal, season);
    return normalize(p.Normal + float3(0.0, 0.85, 0.0)) * (snow * min(p.Radius * 0.35, 0.045));
}

public uint3 StemTubeTriangle(StemTube tube, uint n)
{
    uint quad = n >> 1u;
    uint cols = tube.PatchSides + 1u;
    uint a = (quad / tube.PatchSides) * cols + quad % tube.PatchSides;
    uint c = a + cols;
    return (n & 1u) == 0u ? uint3(a, a + 1u, c + 1u) : uint3(a, c + 1u, c);
}
