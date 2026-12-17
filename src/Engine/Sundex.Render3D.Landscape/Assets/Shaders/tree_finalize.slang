// Converts atomic element counts into indirect compute dispatch and 2D-wrapped indirect mesh task args.
import tree_common;

[[vk::binding(1, 0)]] ConstantBuffer<TreeGenUniforms> Gen;
[[vk::binding(7, 0)]] RWStructuredBuffer<uint> Counters;

struct FinalizePush
{
    uint Mode; // 1 = Level1 compute args, 2 = Level2 compute args, 3 = Stem & Leaf mesh task args
    uint NoTask; // 1 = the mesh groups take the records themselves, without a task stage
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
        uint stemsPerGroup = Push.NoTask != 0u ? 1u : StemTaskGroupSize;
        uint stemGroups = (segCount + stemsPerGroup - 1u) / stemsPerGroup;
        // At least one group: an indirect task dispatch of zero groups hangs the GPU on RADV. The task shaders
        // check each lane against the record count, so the spare group draws nothing.
        Counters[CntStemIndirect + 0u] = clamp(stemGroups, 1u, MaxGroupsPerDimension);
        Counters[CntStemIndirect + 1u] = max((stemGroups + MaxGroupsPerDimension - 1u) / MaxGroupsPerDimension, 1u);
        Counters[CntStemIndirect + 2u] = 1u;

        uint leafCount = min(Counters[CntLeaves], Gen.Caps2.x);
        uint leavesPerGroup = Push.NoTask != 0u ? LeavesPerMeshGroup : LeafTaskGroupSize;
        uint leafGroups = (leafCount + leavesPerGroup - 1u) / leavesPerGroup;
        Counters[CntLeafIndirect + 0u] = clamp(leafGroups, 1u, MaxGroupsPerDimension);
        Counters[CntLeafIndirect + 1u] = max((leafGroups + MaxGroupsPerDimension - 1u) / MaxGroupsPerDimension, 1u);
        Counters[CntLeafIndirect + 2u] = 1u;
    }
}
