// Gives each kind of pixel its place in the worklist and its dispatch, and fills in the frame's statistics.
import vis_common;

[[vk::binding(3, 0)]] RWStructuredBuffer<uint> Counts; // left at zero, for vis_compact to count again
[[vk::binding(4, 0)]] RWStructuredBuffer<VisDispatch> Dispatches;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> Stats; // VisBufferStats

[shader("compute")]
[numthreads(1, 1, 1)]
void computeMain()
{
    uint first = 0u;
    uint edgeFirst = 0u;
    for (uint kind = 0u; kind < VisKinds; kind++)
    {
        uint count = kind == 0u ? 0u : Counts[kind];
        uint groups = (count + VisGroupSize - 1u) / VisGroupSize;
        uint edgeCount = Counts[VisEdgeCounts + kind];
        uint edgeGroups = (edgeCount + VisGroupSize - 1u) / VisGroupSize;
        VisDispatch d;
        // More groups than fit along one axis wrap into rows, whose last one has some without work.
        d.GroupsX = min(groups, VisMaxGroups);
        d.GroupsY = (groups + VisMaxGroups - 1u) / VisMaxGroups;
        d.GroupsZ = 1u;
        d.EdgeGroupsX = min(edgeGroups, VisMaxGroups);
        d.EdgeGroupsY = (edgeGroups + VisMaxGroups - 1u) / VisMaxGroups;
        d.EdgeGroupsZ = 1u;
        d.First = first;
        d.Count = count;
        d.EdgeFirst = edgeFirst;
        d.EdgeCount = edgeCount;
        Dispatches[kind] = d;
        first += count;
        edgeFirst += edgeCount;
    }
    Stats[0] = first;
    Stats[1] = Counts[VisEdgePixelCount];
    Stats[2] = Counts[VisPoolCount];
    Stats[3] = Counts[VisOverflowCount];
    Stats[4] = Counts[VisForwardFallback];
    Stats[5] = Counts[0];
    Stats[6] = Counts[VisSeamCount];
    for (uint kind = 0u; kind < VisKinds; kind++) Counts[kind] = Counts[VisEdgeCounts + kind] = 0u;
}
