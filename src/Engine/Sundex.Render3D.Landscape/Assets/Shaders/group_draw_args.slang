// Turns the arguments of an indirect mesh dispatch into those of an indexed draw with an instance per mesh group, for GPUs
// without mesh shaders.
struct ArgsPush
{
    uint Source; // where the group counts are, in words
    uint Target;
    uint Indices;
};
[[vk::push_constant]] ConstantBuffer<ArgsPush> Push;
[[vk::binding(0, 0)]] StructuredBuffer<uint> Groups;
[[vk::binding(1, 0)]] RWStructuredBuffer<uint> Args;

[shader("compute")]
[numthreads(1, 1, 1)]
void computeMain()
{
    Args[Push.Target] = Push.Indices;
    Args[Push.Target + 1u] = Groups[Push.Source] * Groups[Push.Source + 1u] * Groups[Push.Source + 2u];
    Args[Push.Target + 2u] = 0u;
    Args[Push.Target + 3u] = 0u;
    Args[Push.Target + 4u] = 0u;
}
