// Converts atomic element counts into indirect compute dispatch and 2D-wrapped indirect mesh task args.
import tree_common;

[[vk::binding(1, 0)]] ConstantBuffer<TreeGenUniforms> Gen;
[[vk::binding(7, 0)]] RWStructuredBuffer<uint> Counters;

struct FinalizePush
{
    uint Mode; // 1 = Level1 compute args, 2 = Level2 compute args, 3 = Stem & Leaf mesh task args
};
[[vk::push_constant]] ConstantBuffer<FinalizePush> Push;

[shader("compute")]
[numthreads(1, 1, 1)]
void computeMain()
{
    if (Push.Mode == 1u)
    {
        uint count = min(Counters[CntLevel1], Gen.Caps.y);
        Counters[CntL1Indirect + 0u] = (count + 63u) / 64u;
        Counters[CntL1Indirect + 1u] = 1u;
        Counters[CntL1Indirect + 2u] = 1u;
    }
    else if (Push.Mode == 2u)
    {
        uint count = min(Counters[CntLevel2], Gen.Caps.z);
        Counters[CntL2Indirect + 0u] = (count + 63u) / 64u;
        Counters[CntL2Indirect + 1u] = 1u;
        Counters[CntL2Indirect + 2u] = 1u;
    }
    else
    {
        uint segCount = min(Counters[CntSegments], Gen.Caps.w);
        uint stemGroups = (segCount + StemTaskGroupSize - 1u) / StemTaskGroupSize;
        Counters[CntStemIndirect + 0u] = min(stemGroups, MaxGroupsPerDimension);
        Counters[CntStemIndirect + 1u] = stemGroups > 0u ? (stemGroups + MaxGroupsPerDimension - 1u) / MaxGroupsPerDimension : 0u;
        Counters[CntStemIndirect + 2u] = 1u;

        uint leafCount = min(Counters[CntLeaves], Gen.Caps2.x);
        uint leafGroups = (leafCount + LeafTaskGroupSize - 1u) / LeafTaskGroupSize;
        Counters[CntLeafIndirect + 0u] = min(leafGroups, MaxGroupsPerDimension);
        Counters[CntLeafIndirect + 1u] = leafGroups > 0u ? (leafGroups + MaxGroupsPerDimension - 1u) / MaxGroupsPerDimension : 0u;
        Counters[CntLeafIndirect + 2u] = 1u;
    }
}
