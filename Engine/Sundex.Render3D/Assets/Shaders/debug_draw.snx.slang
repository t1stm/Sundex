// DebugDraw3D's lines and triangles, drawn over the finished frame. A line is a quad its vertices widen to a
// fixed width in pixels; a triangle vertex has no width. A depth-tested draw fades what the scene hides.

struct DebugPush
{
    float4x4 ViewProj;
    float2 Viewport;   // the target's size in pixels
    float HiddenAlpha; // alpha scale behind the scene's depth; negative draws on top of everything
    float Pad;
};
[[vk::push_constant]] ConstantBuffer<DebugPush> Push;
[[vk::binding(2, 0)]] Sampler2D SceneDepth;

struct VertexIn
{
    [[vk::location(0)]] float3 Position : POSITION;
    [[vk::location(1)]] float3 Other : TEXCOORD0;  // the line's other end
    [[vk::location(2)]] float4 Color : COLOR0;
    [[vk::location(3)]] float HalfWidth : TEXCOORD1; // pixels, signed by side; zero for a triangle
};

struct VertexOut
{
    float4 Position : SV_Position;
    [[vk::location(0)]] float4 Color : COLOR0;
};

[shader("vertex")]
VertexOut vertexMain(VertexIn i)
{
    VertexOut o;
    o.Color = i.Color;
    float4 clip = mul(float4(i.Position, 1.0), Push.ViewProj);
    if (i.HalfWidth != 0.0)
    {
        float4 other = mul(float4(i.Other, 1.0), Push.ViewProj);
        // Cut the line just in front of the eye so both ends project; both vertices of an end cut it the same way.
        const float minW = 1e-3;
        if (clip.w < minW && other.w < minW)
        {
            o.Position = float4(2.0, 2.0, 2.0, 1.0);
            return o;
        }
        if (clip.w < minW) clip = lerp(clip, other, (minW - clip.w) / (other.w - clip.w));
        else if (other.w < minW) other = lerp(other, clip, (minW - other.w) / (clip.w - other.w));

        float2 a = clip.xy / clip.w * Push.Viewport;
        float2 b = other.xy / other.w * Push.Viewport;
        float2 dir = b - a;
        float len = length(dir);
        dir = len > 1e-5 ? dir / len : float2(1.0, 0.0);
        // A pixel is 2 / viewport in NDC.
        clip.xy += float2(-dir.y, dir.x) * (2.0 * i.HalfWidth / Push.Viewport) * clip.w;
    }
    o.Position = clip;
    return o;
}

[shader("fragment")]
float4 fragmentMain(VertexOut i) : SV_Target0
{
    float4 color = i.Color;
    if (Push.HiddenAlpha >= 0.0)
    {
        float scene = SceneDepth.SampleLevel(i.Position.xy / Push.Viewport, 0.0).r;
        // Reversed Z: larger is nearer. The margin, 0.3% of the distance, keeps lines lying on a surface whole.
        if (scene > i.Position.z * 1.003) color.a *= Push.HiddenAlpha;
    }
    if (color.a <= 0.0) discard;
    return color;
}
