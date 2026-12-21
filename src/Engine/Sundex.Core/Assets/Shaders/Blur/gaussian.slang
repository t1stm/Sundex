// Separable 1D Gaussian blur pass over a premultiplied RGBA render target.
// Run once horizontally (u_Params.xy = (1, 0)) into an intermediate target, then vertically
// (u_Params.xy = (0, 1)) into the destination target. Matches CSS filter: blur(sigma).

struct DrawData
{
    float4 u_Params; // dir.x, dir.y, sigma (physical px), radius (int taps per side, max 24)
};

[[vk::binding(1)]]
ConstantBuffer<DrawData> Draw;

[[vk::binding(2)]]
Sampler2D uSource;

struct VertexIn
{
    [[vk::location(0)]] float3 aPosition : POSITION;
};

struct VertexOut
{
    float4 position : SV_Position;
    [[vk::location(0)]] float2 vUv : TEXCOORD0;
};

[shader("vertex")]
VertexOut vertexMain(VertexIn input)
{
    VertexOut o;
    o.vUv = input.aPosition.xy;
    o.position = float4(input.aPosition.x * 2.0 - 1.0, 1.0 - input.aPosition.y * 2.0, 0.0, 1.0);
    return o;
}

[shader("fragment")]
float4 fragmentMain(VertexOut input) : SV_Target0
{
    uint w, h;
    uSource.GetDimensions(w, h);
    float2 texel = 1.0 / max(float2(float(w), float(h)), float2(1.0));
    float2 step = Draw.u_Params.xy * texel;
    float sigma = max(Draw.u_Params.z, 0.001);
    int radius = clamp(int(Draw.u_Params.w), 1, 24);
    float invTwoSigmaSq = 0.5 / (sigma * sigma);

    float4 sum = uSource.Sample(input.vUv);
    float total = 1.0;

    for (int i = 1; i <= 24; i++)
    {
        if (i > radius) break;
        float fi = float(i);
        float weight = exp(-fi * fi * invTwoSigmaSq);
        sum += (uSource.Sample(input.vUv + step * fi) + uSource.Sample(input.vUv - step * fi)) * weight;
        total += 2.0 * weight;
    }

    return sum / total;
}
