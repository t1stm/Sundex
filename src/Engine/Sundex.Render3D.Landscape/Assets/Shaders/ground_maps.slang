// Bare soil and rock from the textures that GroundMaps bakes, for the passes that draw the terrain for the camera.
module ground_maps;

[[vk::binding(24, 0)]] Sampler2D SoilSurface; // normal xy, height and occlusion
[[vk::binding(25, 0)]] Sampler2D SoilColor;   // square root of a quarter of the tint, and roughness
[[vk::binding(26, 0)]] Sampler2D RockSurface;
[[vk::binding(27, 0)]] Sampler2D RockColor;

static const float GroundTile = 3.0; // metres, as in GroundMaps.cs
static const float SoilDepth = 0.055;
static const float RockDepth = 0.16;
static const float BroadScale = 7.3; // how much larger the same piece is laid again for what shows from further away
static const float ReliefEnd = 14.0; // metres to the camera

public struct BareGround
{
    public float3 Normal;    // added to the ground's
    public float3 Tint;      // of the material's colour
    public float Height;     // 0 to 1
    public float Occlusion;
    public float Roughness;  // added to the material's
    public float SunVisible; // past the ground's own bumps
};

public BareGround FlatGround()
{
    BareGround ground;
    ground.Normal = 0.0;
    ground.Tint = 1.0;
    ground.Height = 0.5;
    ground.Occlusion = 1.0;
    ground.Roughness = 0.0;
    ground.SunVisible = 1.0;
    return ground;
}

struct Plane
{
    float2 Uv, Dx, Dy;
};

float bandHash(float n) { return frac(sin(n * 12.9898) * 43758.5453); }

// The piece is laid with a different shift in each band of a slow noise, so that it never lines up with itself. Where two
// bands meet, whichever of them stands higher shows.
struct Shifts
{
    float2 A, B;
    float Blend;
};

float slowNoise(float2 p)
{
    float2 i = floor(p), f = frac(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = bandHash(dot(i, float2(1.0, 57.0))), b = bandHash(dot(i + float2(1.0, 0.0), float2(1.0, 57.0)));
    float c = bandHash(dot(i + float2(0.0, 1.0), float2(1.0, 57.0))), d = bandHash(dot(i + 1.0, float2(1.0, 57.0)));
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

Shifts shiftsAt(float2 uv)
{
    float band = slowNoise(uv * 0.71) * 9.0;
    float i = floor(band);
    Shifts s;
    s.A = float2(bandHash(i + 3.0), bandHash(i + 71.0));
    s.B = float2(bandHash(i + 4.0), bandHash(i + 72.0));
    s.Blend = smoothstep(0.25, 0.75, band - i);
    return s;
}

struct Texels
{
    float4 Surface;
    float4 Color;
};

float heightBlend(float blend, float a, float b)
{
    return saturate((blend * 1.4 - 0.2 + 1.3 * (b - a) * (1.0 - abs(2.0 * blend - 1.0))) );
}

Texels fetch(Sampler2D surface, Sampler2D color, Plane plane, Shifts s)
{
    Texels t;
    if (s.Blend < 0.004)
    {
        t.Surface = surface.SampleGrad(plane.Uv + s.A, plane.Dx, plane.Dy);
        t.Color = color.SampleGrad(plane.Uv + s.A, plane.Dx, plane.Dy);
        return t;
    }
    float4 a = surface.SampleGrad(plane.Uv + s.A, plane.Dx, plane.Dy);
    float4 b = surface.SampleGrad(plane.Uv + s.B, plane.Dx, plane.Dy);
    float blend = heightBlend(s.Blend, a.z, b.z);
    t.Surface = lerp(a, b, blend);
    t.Color = lerp(color.SampleGrad(plane.Uv + s.A, plane.Dx, plane.Dy), color.SampleGrad(plane.Uv + s.B, plane.Dx, plane.Dy), blend);
    return t;
}

float heightAt(Sampler2D surface, float2 uv, Shifts s, float mip)
{
    float a = surface.SampleLevel(uv + s.A, mip).z;
    if (s.Blend < 0.004) return a;
    float b = surface.SampleLevel(uv + s.B, mip).z;
    return lerp(a, b, heightBlend(s.Blend, a, b));
}

// The same ground laid again, larger and turned.
Plane enlarged(Plane plane)
{
    Plane broad;
    broad.Uv = plane.Uv.yx / BroadScale + 0.37;
    broad.Dx = plane.Dx.yx / BroadScale;
    broad.Dy = plane.Dy.yx / BroadScale;
    return broad;
}

float2 slopeOf(float2 encoded)
{
    float2 xy = encoded * 2.0 - 1.0;
    return xy / sqrt(max(1.0 - dot(xy, xy), 0.12));
}

// One projection of the ground. `view` and `sun` point away from it: along the plane in xy, out of it in z.
BareGround project(Sampler2D surface, Sampler2D color, float2 metres, float2 dx, float2 dy, float depth, float3 view, float3 sun, float distance)
{
    Plane plane;
    plane.Uv = metres / GroundTile;
    plane.Dx = dx / GroundTile;
    plane.Dy = dy / GroundTile;
    Shifts shifts = shiftsAt(plane.Uv);
    float near = 1.0 - smoothstep(0.4 * ReliefEnd, ReliefEnd, distance);
    BareGround ground;
    ground.SunVisible = 1.0;
    if (near > 0.0)
    {
        uint w, h;
        surface.GetDimensions(w, h);
        float mip = max(0.5 * log2(max(dot(plane.Dx, plane.Dx), dot(plane.Dy, plane.Dy))) + log2(float(w)), 0.0);
        float relief = depth / GroundTile * near;
        // Follow the view down to where it meets the relief.
        float2 across = view.xy / max(view.z, 0.28) * relief;
        const float stride = 1.0 / 12.0;
        float2 top = plane.Uv + across * 0.5;
        float below = 0.0;
        while (below < 1.0 && heightAt(surface, top - across * below, shifts, mip) < 1.0 - below) below += stride;
        float above = max(below - stride, 0.0);
        for (int i = 0; i < 4; i++)
        {
            float middle = 0.5 * (above + below);
            if (heightAt(surface, top - across * middle, shifts, mip) < 1.0 - middle) above = middle;
            else below = middle;
        }
        float2 uv = top - across * below;
        plane.Uv = uv;
        if (sun.z > 0.02)
        {
            float start = heightAt(surface, uv, shifts, mip);
            float2 toSun = sun.xy / GroundTile;
            float rise = sun.z / depth;
            float shade = 0.0;
            for (int i = 1; i <= 6; i++)
            {
                float reach = 0.0035 * exp2(float(i) * 0.75);
                float blocked = heightAt(surface, uv + toSun * reach, shifts, mip) - start - rise * reach;
                shade = max(shade, saturate(blocked * depth / (0.16 * reach + 0.0016)));
            }
            ground.SunVisible = 1.0 - 0.85 * shade * near;
        }
    }

    Texels fine = fetch(surface, color, plane, shifts);
    Plane broad = enlarged(plane);
    // Magnified up close, it would only blur what lies there.
    float far = lerp(0.20, 1.0, smoothstep(3.0, 22.0, distance));
    Texels wide = fetch(surface, color, broad, shiftsAt(broad.Uv));

    float2 slope = slopeOf(fine.Surface.xy) + 0.7 * far * slopeOf(wide.Surface.yx);
    ground.Height = fine.Surface.z;
    ground.Occlusion = fine.Surface.w * lerp(1.0, wide.Surface.w, 0.6 * far);
    float3 tint = fine.Color.rgb * fine.Color.rgb * 4.0;
    float3 wideTint = wide.Color.rgb * wide.Color.rgb * 4.0;
    ground.Tint = tint * lerp(1.0, wideTint, 0.55 * far);
    float farther = smoothstep(35.0, 140.0, distance);
    if (farther > 0.0)
    {
        broad = enlarged(broad);
        Texels vast = fetch(surface, color, broad, shiftsAt(broad.Uv));
        slope += farther * slopeOf(vast.Surface.xy);
        ground.Occlusion *= lerp(1.0, vast.Surface.w, 0.7 * farther);
        ground.Tint *= lerp(1.0, vast.Color.rgb * vast.Color.rgb * 4.0, 0.6 * farther);
    }
    ground.Normal = float3(slope, 0.0);
    ground.Roughness = fine.Color.a - 0.5;
    return ground;
}

// Only the colour of bare soil or rock, with the texture repeating as it is.
public float3 SimpleSoilTint(float2 metres, float2 dx, float2 dy)
{
    float3 c = SoilColor.SampleGrad(metres / GroundTile, dx / GroundTile, dy / GroundTile).rgb;
    return c * c * 4.0;
}

public float3 SimpleRockTint(float2 metres, float2 dx, float2 dy)
{
    float3 c = RockColor.SampleGrad(metres / GroundTile, dx / GroundTile, dy / GroundTile).rgb;
    return c * c * 4.0;
}

// `dx` and `dy` are the screen derivatives of the position, `toCamera` and `toSun` unit vectors.
public BareGround SampleSoil(float3 position, float3 dx, float3 dy, float3 normal, float3 toCamera, float3 toSun, float distance)
{
    BareGround ground = project(SoilSurface, SoilColor, position.xz, dx.xz, dy.xz, SoilDepth,
        float3(toCamera.xz, dot(toCamera, normal)), float3(toSun.xz, dot(toSun, normal)), distance);
    ground.Normal = float3(ground.Normal.x, 0.0, ground.Normal.y);
    return ground;
}

public BareGround SampleRock(float3 position, float3 dx, float3 dy, float3 normal, float3 toCamera, float3 toSun, float distance)
{
    // When abs(normal.y) >= 0.91, X and Z triplanar weights are always below the 0.02 cutoff.
    if (abs(normal.y) >= 0.91)
    {
        BareGround ground = project(RockSurface, RockColor, position.xz + 1.37, dx.xz, dy.xz, RockDepth,
            float3(toCamera.xz, dot(toCamera, normal)), float3(toSun.xz, dot(toSun, normal)), distance);
        ground.Normal = float3(ground.Normal.x, 0.0, ground.Normal.y);
        return ground;
    }

    float3 w0 = max(abs(normal) - 0.25, 0.0);
    float3 weights = w0 * w0 * w0;
    weights /= weights.x + weights.y + weights.z;
    BareGround sum = (BareGround)0;
    float3 bump = 0.0;
    [unroll]
    for (int axis = 0; axis < 3; axis++)
    {
        float weight = weights[axis];
        if (weight < 0.02) continue;
        // Beds run level, so that the walls are laid along y.
        float2 metres = axis == 0 ? position.zy : axis == 1 ? position.xz : position.xy;
        float2 mx = axis == 0 ? dx.zy : axis == 1 ? dx.xz : dx.xy;
        float2 my = axis == 0 ? dy.zy : axis == 1 ? dy.xz : dy.xy;
        float2 view = axis == 0 ? toCamera.zy : axis == 1 ? toCamera.xz : toCamera.xy;
        float2 sun = axis == 0 ? toSun.zy : axis == 1 ? toSun.xz : toSun.xy;
        BareGround g = project(RockSurface, RockColor, metres + float(axis) * 1.37, mx, my, RockDepth,
            float3(view, dot(toCamera, normal)), float3(sun, dot(toSun, normal)), distance);
        bump += weight * (axis == 0 ? float3(0.0, g.Normal.y, g.Normal.x) : axis == 1 ? float3(g.Normal.x, 0.0, g.Normal.y) : float3(g.Normal.xy, 0.0));
        sum.Tint += g.Tint * weight;
        sum.Height += g.Height * weight;
        sum.Occlusion += g.Occlusion * weight;
        sum.Roughness += g.Roughness * weight;
        sum.SunVisible += g.SunVisible * weight;
    }
    float kept = 0.0;
    [unroll]
    for (int axis = 0; axis < 3; axis++) if (weights[axis] >= 0.02) kept += weights[axis];
    sum.Tint /= kept;
    sum.Height /= kept;
    sum.Occlusion /= kept;
    sum.Roughness /= kept;
    sum.SunVisible /= kept;
    sum.Normal = bump / kept;
    return sum;
}
