// What's painted on roads other than the lines along their lanes. As RoadPaint.cs.
module road_paint;

public struct RoadPaintGpu
{
    public float2 A;
    public float2 B;
    public float2 C;
    public float Width;
    public float Length;
    public uint Kind;
    public uint Flags;
    public float2 Pad;
};

static const uint PaintGuide = 0u;
static const uint PaintBar = 1u;
static const uint PaintTeeth = 2u;
static const uint PaintArrow = 3u;
static const uint PaintBus = 4u;

static const uint TurnLeft = 1u;
static const uint TurnThrough = 2u;
static const uint TurnRight = 4u;
static const uint TurnBack = 8u;

// How much of a pixel a line covers that's this far from its edge (positive inside) and this wide.
public float coverage(float inside, float width, float footprint)
{
    float f = max(footprint, 1e-4);
    return min(saturate(inside / f + 0.5), saturate(width / f));
}

float toSegment(float2 p, float2 a, float2 b)
{
    float2 along = b - a;
    return length(p - a - along * saturate(dot(p - a, along) / max(dot(along, along), 1e-8)));
}

// How far a point is from a quadratic curve, and how far along that is, from 0 to 1.
float2 toCurve(float2 p, float2 a, float2 b, float2 c)
{
    float2 u = b - a;
    float2 v = a - 2.0 * b + c;
    float straight = dot(v, v);
    if (straight < 1e-3)
    {
        float t = saturate(dot(p - a, c - a) / max(dot(c - a, c - a), 1e-8));
        return float2(length(p - lerp(a, c, t)), t);
    }
    // The nearest point solves a cubic equation.
    float2 d = a - p;
    float k = 1.0 / straight;
    float kx = k * dot(u, v);
    float ky = k * (2.0 * dot(u, u) + dot(d, v)) / 3.0;
    float kz = k * dot(d, u);
    float m = ky - kx * kx;
    float q = kx * (2.0 * kx * kx - 3.0 * ky) + kz;
    float h = q * q + 4.0 * m * m * m;
    float2 t;
    if (h >= 0.0)
    {
        h = sqrt(h);
        float2 x = (float2(h, -h) - q) * 0.5;
        float2 r = sign(x) * pow(abs(x), float2(1.0 / 3.0));
        t = float2(saturate(r.x + r.y - kx));
    }
    else
    {
        float z = sqrt(-m);
        float w = acos(clamp(q / (m * z * 2.0), -1.0, 1.0)) / 3.0;
        t = saturate(float2(cos(w) * 2.0, -cos(w) - sin(w) * 1.732050808) * z - kx);
    }
    float2 one = d + (2.0 * u + v * t.x) * t.x;
    float2 other = d + (2.0 * u + v * t.y) * t.y;
    return dot(one, one) < dot(other, other) ? float2(length(one), t.x) : float2(length(other), t.y);
}

// How far inside a triangle a point is that points along +y from its base, or below 0 outside.
float insideHead(float2 p, float base, float tip, float halfWidth)
{
    float2 edge = normalize(float2(tip - base, halfWidth));
    return min(p.y - base, (halfWidth - abs(p.x)) * edge.x - (p.y - base) * edge.y);
}

// How far inside an arrow of 5 by 2 metres that points along +y.
float insideArrow(float2 p, uint turns)
{
    const float shaft = 0.08;
    bool through = (turns & TurnThrough) != 0u;
    float inside = -1e3;
    // The branches leave lower down when there's an arrow ahead too.
    float at = through ? -0.35 : 0.9;
    if (through)
    {
        inside = shaft - toSegment(p, float2(0.0, -2.42), float2(0.0, 1.1));
        inside = max(inside, insideHead(p, 0.9, 2.5, 0.32));
    }
    for (int side = -1; side <= 1; side += 2)
    {
        if ((turns & (side < 0 ? TurnLeft : TurnRight)) == 0u) continue;
        float2 q = float2(p.x * float(side), p.y);
        inside = max(inside, shaft - toSegment(q, float2(0.0, -2.42), float2(0.0, at - 0.9)));
        inside = max(inside, shaft - toSegment(q, float2(0.0, at - 0.9), float2(0.32, at)));
        // Squeezed along the road less than across it, as drivers see it from low above.
        inside = max(inside, insideHead(float2((q.y - at) * 0.55, q.x), 0.28, 0.95, 0.42));
    }
    if ((turns & TurnBack) != 0u)
    {
        inside = max(inside, shaft - toSegment(p, float2(0.0, -2.42), float2(0.0, 0.9)));
        inside = max(inside, shaft - toSegment(p, float2(0.0, 0.9), float2(-0.62, 0.9)));
        inside = max(inside, shaft - toSegment(p, float2(-0.62, 0.9), float2(-0.62, 0.3)));
        inside = max(inside, insideHead(float2(p.x + 0.62, -p.y), -0.4, 0.9, 0.3));
    }
    return inside;
}

float insideBar(float2 p, float2 from, float2 to)
{
    return min(min(p.x - from.x, to.x - p.x), min(p.y - from.y, to.y - p.y));
}

// BUS in letters of 0.75 by 3 metres.
float insideBus(float2 p)
{
    const float w = 0.07;
    float inside = -1e3;
    float2 b = p + float2(0.95, 0.0);
    inside = max(inside, insideBar(b, float2(-0.32, -1.5), float2(-0.32 + 2.0 * w, 1.5)));
    inside = max(inside, insideBar(b, float2(0.32 - 2.0 * w, -1.38), float2(0.32, -0.12)));
    inside = max(inside, insideBar(b, float2(0.26 - 2.0 * w, 0.12), float2(0.26, 1.38)));
    float2 u = p;
    inside = max(inside, insideBar(float2(abs(u.x), u.y), float2(0.32 - 2.0 * w, -1.38), float2(0.32, 1.5)));
    float2 s = p - float2(0.95, 0.0);
    inside = max(inside, insideBar(s, float2(-0.32, 0.12), float2(-0.32 + 2.0 * w, 1.38)));
    inside = max(inside, insideBar(s, float2(0.32 - 2.0 * w, -1.38), float2(0.32, -0.12)));
    for (int row = -1; row <= 1; row++)
    {
        float y = 1.37 * float(row);
        inside = max(inside, insideBar(b, float2(-0.32, y - 0.13), float2(0.24, y + 0.13)));
        inside = max(inside, insideBar(s, float2(-0.28, y - 0.13), float2(0.28, y + 0.13)));
    }
    return max(inside, insideBar(u, float2(-0.28, -1.5), float2(0.28, -1.24)));
}

// A bicycle of 2 by 2.2 metres.
float insideBike(float2 p)
{
    const float w = 0.06;
    p.y *= 0.62;
    float inside = w - abs(length(float2(abs(p.x) - 0.58, p.y + 0.3)) - 0.36);
    inside = max(inside, w - toSegment(p, float2(-0.58, -0.3), float2(-0.22, 0.3)));
    inside = max(inside, w - toSegment(p, float2(-0.22, 0.3), float2(0.36, 0.3)));
    inside = max(inside, w - toSegment(p, float2(0.36, 0.3), float2(-0.02, -0.3)));
    inside = max(inside, w - toSegment(p, float2(-0.02, -0.3), float2(-0.58, -0.3)));
    inside = max(inside, w - toSegment(p, float2(-0.02, -0.3), float2(-0.26, 0.48)));
    inside = max(inside, w - toSegment(p, float2(0.58, -0.3), float2(0.3, 0.6)));
    return max(inside, w - toSegment(p, float2(0.3, 0.6), float2(0.56, 0.62)));
}

// How much of a pixel at a place in the level is painted.
public float paintAt(RoadPaintGpu paint, float2 at, float footprint)
{
    float2 p = at - paint.A;
    if (paint.Kind >= PaintArrow)
    {
        // The middle of a mark, seen along it.
        if (dot(p, p) > paint.Length * paint.Length) return 0.0;
        float scale = 1.0 / max(paint.Width, 0.05);
        float2 local = float2(dot(p, float2(-paint.B.y, paint.B.x)), dot(p, paint.B)) * scale;
        float inside = paint.Kind == PaintArrow ? insideArrow(local, paint.Flags) : paint.Kind == PaintBus ? insideBus(local) : insideBike(local);
        return coverage(inside, 0.16, footprint * scale);
    }
    float2 low = min(min(paint.A, paint.B), paint.C) - paint.Width - footprint;
    float2 high = max(max(paint.A, paint.B), paint.C) + paint.Width + footprint;
    if (any(at < low) || any(at > high)) return 0.0;
    if (paint.Kind == PaintGuide)
    {
        float2 near = toCurve(p, float2(0.0), paint.B - paint.A, paint.C - paint.A);
        if (near.y <= 0.0 || near.y >= 1.0) return 0.0;
        float dash = abs(frac(near.y * paint.Length / 2.0) - 0.5) * 2.0;
        return coverage(paint.Width * 0.5 - near.x, paint.Width, footprint) * lerp(coverage(0.5 - dash, 1.0, footprint), 0.5, saturate(footprint / 2.0 - 0.5));
    }
    float2 along = (paint.C - paint.A) / max(paint.Length, 1e-3);
    float2 local = float2(dot(p, along), dot(p, float2(-along.y, along.x)));
    float inside = min(min(local.x, paint.Length - local.x), 0.5 * paint.Width - abs(local.y));
    if (paint.Kind == PaintBar) return coverage(inside, paint.Width, footprint);
    // As many teeth as fit, each pointing at whoever has to wait.
    float count = max(1.0, round(paint.Length / 0.8));
    float tooth = abs(frac(local.x / paint.Length * count) - 0.5) * paint.Length / count;
    float open = 0.3 * (0.5 - local.y / paint.Width);
    return coverage(min(inside, (open - tooth) * 0.9), 0.3, footprint);
}
