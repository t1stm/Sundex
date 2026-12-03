// Turns each batch's visible-instance count into a task dispatch. One dimension holds at most 65535 groups,
// so the groups wrap into rows of 65535 and the task shader drops the tail of the last row.
static const uint MaxGroupsPerDimension = 65535u;

[[vk::binding(4, 0)]] StructuredBuffer<uint4> Batches;
[[vk::binding(7, 0)]] RWStructuredBuffer<uint> Commands;
[[vk::binding(10, 0)]] StructuredBuffer<uint> Counters;

struct FinalizePush { uint BatchCount; };
[[vk::push_constant]] ConstantBuffer<FinalizePush> Push;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID)
{
    uint batch = tid.x;
    if (batch >= Push.BatchCount) return;
    // Each task group takes 32 (instance, meshlet) pairs.
    uint groups = (Counters[batch] * Batches[batch].w + 31u) / 32u;
    Commands[batch * 3u] = min(groups, MaxGroupsPerDimension);
    Commands[batch * 3u + 1u] = (groups + MaxGroupsPerDimension - 1u) / MaxGroupsPerDimension;
    Commands[batch * 3u + 2u] = 1u;
}
