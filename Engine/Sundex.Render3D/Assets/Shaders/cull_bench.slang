// The arrangement benchmark: reads each instance's bounds from an 80-byte record (bounds, transform) in the
// arrangement the push constant names, as a culling pass would.
import sundex;

struct BenchPush
{
    uint64_t BufferAddr;
    uint Count;
    uint Arrangement; // 0 = AoS, 1 = SoA, 2 = AoSoA(64)
};
[[vk::push_constant]] ConstantBuffer<BenchPush> Push;
[[vk::binding(2, 0)]] RWStructuredBuffer<uint> OutCount;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint i = tid.x;
    if (i >= Push.Count) return;
    uint b = sxComputeAddress(Push.Arrangement, 80u, 64u, 16u, 0u, Push.Count, i);
    uint* p = (uint*)Push.BufferAddr;
    uint w = b >> 2u;
    float z = asfloat(p[w + 2u]);
    float r = asfloat(p[w + 3u]);
    if (z + r >= 0.0)
        InterlockedAdd(OutCount[0], 1u);
}
