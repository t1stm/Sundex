// Normals and occlusion of the bark that tree_bark_height laid out.
import tree_bark;

[[vk::binding(2, 0)]] [[vk::image_format("r32f")]] RWTexture2D<float> HeightIn;
[[vk::binding(3, 0)]] [[vk::image_format("rgba8")]] RWTexture2D<float4> SurfaceOut; // normal xy, height, occlusion

struct BarkBakePush
{
    uint Species;
};
[[vk::push_constant]] ConstantBuffer<BarkBakePush> Push;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint w, h;
    HeightIn.GetDimensions(w, h);
    int2 size = int2(w, h);
    int2 at = int2(tid.xy) + size;
    float texel = BarkTile.x / float(w); // metres
    float depth = BarkDepth(Push.Species);
    float height = HeightIn[tid.xy];

    float2 slope = float2(
        HeightIn[(at + int2(1, 0)) % size] - HeightIn[(at - int2(1, 0)) % size],
        HeightIn[(at + int2(0, 1)) % size] - HeightIn[(at - int2(0, 1)) % size]) * (depth / (2.0 * texel));
    float3 normal = normalize(float3(-slope, 1.0));

    // How much of the sky the bark around hides.
    const uint directions = 16u;
    const uint steps = 10u;
    float open = 0.0;
    for (uint d = 0u; d < directions; d++)
    {
        float angle = (float(d) + 0.5) * (6.2831853 / float(directions));
        float2 dir = float2(cos(angle), sin(angle));
        float horizon = 0.0;
        for (uint s = 1u; s <= steps; s++)
        {
            float reach = 0.0012 * pow(1.42, float(s)); // up to 4 cm
            int2 there = (at + int2(round(dir * (reach / texel)))) % size;
            horizon = max(horizon, (HeightIn[there] - height) * depth / reach);
        }
        float sine = horizon / sqrt(1.0 + horizon * horizon);
        open += 1.0 - sine * sine;
    }
    SurfaceOut[tid.xy] = float4(normal.xy * 0.5 + 0.5, height, open / float(directions));
}
