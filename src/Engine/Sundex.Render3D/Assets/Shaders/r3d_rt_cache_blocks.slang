// Finds where light changed without anything announcing it, such as a door that opened. A cell traces too few rays to tell a
// change from noise, so the cells of a block vote: runs after r3d_rt_cache_update, which adds up how far its rays disagree
// with what the cells hold.
import r3d_rt_cache_common;

[[vk::binding(0, 0)]] RWStructuredBuffer<RtCacheBlock> Blocks;

struct BlocksPush
{
    float Alpha;      // how much of the averages a frame replaces
    float NoiseAlpha; // the same for how much a block varies
};
[[vk::push_constant]] ConstantBuffer<BlocksPush> Push;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    RtCacheBlock b = Blocks[tid.x];
    if (b.Cells == 0u) return;

    float scale = RtCacheBlockScale(b.Light) / (16.0 * float(b.Cells));
    float change = float(b.ChangeSum) * scale;
    float light = float(b.LightSum) * scale;
    if (b.Light <= 0.0)
    {
        // A new block can't know its noise yet, so it starts with a lot of it.
        b.Light = light;
        b.Noise = light * light;
    }
    b.Noise += (change * change - b.Noise) * Push.NoiseAlpha;
    b.Change += (change - b.Change) * Push.Alpha;
    b.Light += (light - b.Light) * Push.Alpha;

    // It has to be a large part of the light, and more than the noise that is left in the average.
    float part = abs(b.Change) / max(b.Light, 1e-9);
    float noise = sqrt(max(b.Noise, 0.0) * Push.Alpha / (2.0 - Push.Alpha));
    b.Refresh = saturate((part - 0.2) / 0.3) * saturate(abs(b.Change) / max(1.5 * noise, 1e-9) - 1.0);
    b.ChangeSum = 0;
    b.LightSum = 0u;
    b.Cells = 0u;
    Blocks[tid.x] = b;
}
