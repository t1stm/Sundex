// Fills in what a temporal upscaler needs beyond the scene passes, at render size:
// - camera motion for the sky, which writes no velocity. Its depth stays at the reversed-Z clear of 0.
// - a reactive mask from the colour before and after transparents, so particles, rain and falling leaves
//   don't trail. This is FSR's auto-reactive formula: tonemap both, take the largest channel change, threshold.

struct UpscaleInputsPush
{
    float4x4 ClipToPrevClip; // this frame's unjittered clip space to last frame's
    uint Width;
    uint Height;
    float Exposure;
    float Pad;
};
[[vk::push_constant]] ConstantBuffer<UpscaleInputsPush> Push;

[[vk::binding(2, 0)]] Sampler2D DepthTex;
[[vk::binding(3, 0)]] Sampler2D OpaqueColor;
[[vk::binding(4, 0)]] Sampler2D FinalColor;
[[vk::binding(5, 0)]] [[vk::image_format("rg16f")]] RWTexture2D<float2> Velocity;
[[vk::binding(6, 0)]] [[vk::image_format("r8")]] RWTexture2D<float> Reactive;

// ponytail: FSR's sample values; tune if thin transparents still trail or the sky shimmers.
static const float ReactiveThreshold = 0.2;
static const float ReactiveValue = 0.9;

float3 Tonemap(float3 c)
{
    return c / (1.0 + max(c.r, max(c.g, c.b)));
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= Push.Width || tid.y >= Push.Height) return;
    int3 px = int3(tid.xy, 0);

    if (DepthTex.Load(px).r <= 0.0)
    {
        float2 uv = (float2(tid.xy) + 0.5) / float2(Push.Width, Push.Height);
        float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
        // Depth 0 is the point at infinity, so only the camera's rotation moves it.
        float4 prev = mul(float4(ndc, 0.0, 1.0), Push.ClipToPrevClip);
        float2 prevNdc = prev.xy / (abs(prev.w) > 1e-7 ? prev.w : 1e-7);
        Velocity[tid.xy] = (ndc - prevNdc) * float2(0.5, -0.5);
    }

    float3 before = Tonemap(OpaqueColor.Load(px).rgb * Push.Exposure);
    float3 after = Tonemap(FinalColor.Load(px).rgb * Push.Exposure);
    float3 change = abs(after - before);
    float reactive = max(change.r, max(change.g, change.b));
    Reactive[tid.xy] = reactive < ReactiveThreshold ? 0.0 : ReactiveValue;
}
