// The tube of quads around a tree's stem segment, for the passes that draw segments. The depth prepass and the forward
// pass must place its vertices alike, because the forward pass only shades pixels at the prepass's depth.
module tree_stems;

import r3d_common;
import seasons;
import tree_common;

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

    public property uint VertexCount { get { return (Sides + 1u) * (Rows + 1u); } }
    public property uint TriangleCount { get { return Sides * Rows * 2u; } }
};

public struct StemPoint
{
    public float3 Position;
    public float3 Normal;
    public float3 Along; // the stem's direction here
    public float V;      // 0 at the segment's start to 1 at its end
    public float Angle;
    public float Radius;
    public float RootSlope;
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

uint CameraRingSides(float3 pos, float radius, uint maxSides, TreeDrawUniforms draw)
{
    float circumPx = TwoPi * ProjectRadiusPx(pos, radius, Frame.CameraPosNear.xyz, Frame.ScreenProj);
    float f = circumPx / max(draw.PixelsPerTri, 1.0);
    return clamp(uint(ceil(f)), 3u, min(maxSides, 10u));
}

// The tube for the camera, as detailed as the segment is large on screen.
public StemTube CameraStemTube(StemSegmentRecord seg, TreeDrawUniforms draw)
{
    StemTube tube = SwayedTube(seg, draw);
    uint maxSides = SegmentMaxSides(seg.Meta);
    tube.Sides0 = CameraRingSides(tube.P0, seg.R0, maxSides, draw);
    tube.Sides1 = CameraRingSides(tube.P1, seg.R1, maxSides, draw);
    tube.Sides = max(tube.Sides0, tube.Sides1);
    float lenPx = ProjectRadiusPx(0.5 * (tube.P0 + tube.P1), length(tube.P1 - tube.P0),
        Frame.CameraPosNear.xyz, Frame.ScreenProj);
    tube.Rows = clamp(uint(ceil(lenPx / max(draw.PixelsPerTri * 3.0, 4.0))), 1u, 4u);
    return tube;
}

public StemTube ShadowStemTube(StemSegmentRecord seg, TreeDrawUniforms draw, uint cascade)
{
    StemTube tube = SwayedTube(seg, draw);
    tube.Sides = cascade >= 2u ? 3u : clamp(SegmentMaxSides(seg.Meta), 3u, 4u);
    tube.Sides0 = tube.Sides;
    tube.Sides1 = tube.Sides;
    tube.Rows = 1u;
    return tube;
}

// A vertex of the tube, without snow.
public StemPoint StemTubePoint(StemSegmentRecord seg, StemTube tube, uint vertex)
{
    uint cols = tube.Sides + 1u;
    uint row = vertex / cols;
    uint col = vertex % cols;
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
    uint cols = tube.Sides + 1u;
    uint a = (quad / tube.Sides) * cols + quad % tube.Sides;
    uint c = a + cols;
    return (n & 1u) == 0u ? uint3(a, a + 1u, c + 1u) : uint3(a, c + 1u, c);
}
