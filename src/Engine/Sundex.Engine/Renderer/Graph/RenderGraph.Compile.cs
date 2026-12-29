using Sundex.Engine.Renderer.Textures;

namespace Sundex.Engine.Renderer.Graph;

public sealed partial class RenderGraph
{
    // Reusable scratch for Compile() to avoid steady-state allocations
    private readonly List<int> _firstUse = [];
    private readonly List<int> _lastUse = [];
    private readonly List<GraphAccessKind> _lastAccessKind = [];
    private readonly List<PassQueue> _lastQueue = [];
    private readonly List<int> _liveRankOfResource = [];
    private readonly List<(long Start, long End, int LastPass)> _freeBlocks = [];

    public CompiledGraph Compile()
    {
        var hash = ComputeStructuralHash();
        if (_hasCompiled && hash == _lastScheduleHash)
        {
            CacheHits++;
            return CurrentCompiled;
        }

        _lastScheduleHash = hash;
        _hasCompiled = true;
        CurrentCompiled.LivePassIndices.Clear();
        CurrentCompiled.BarriersList.Clear();
        CurrentCompiled.AliasesList.Clear();
        CurrentCompiled.TransientHeapBytes = 0;
        CurrentCompiled.CulledCount = 0;

        MarkLivePasses();
        AssignTransientAliases();
        DeriveBarriers();
        return CurrentCompiled;
    }

    private void MarkLivePasses()
    {
        // 1. Backward liveness propagation from imported resources & side-effect passes
        var resCount = _resources.Count;
        EnsureListSize(_liveRankOfResource, resCount, 0);
        for (var r = 0; r < resCount; r++)
            _liveRankOfResource[r] = _resources[r].IsImported ? 1 : 0;

        var changed = true;
        while (changed)
        {
            changed = false;
            for (var p = _passes.Count - 1; p >= 0; p--)
            {
                var pass = _passes[p];
                var live = pass.HasSideEffects;
                if (!live)
                {
                    for (var a = 0; a < pass.AccessCount; a++)
                    {
                        var acc = _accesses[pass.AccessStart + a];
                        if (acc.Access == GraphAccessKind.Read || _liveRankOfResource[acc.ResourceIndex] == 0) continue;
                        live = true;
                        break;
                    }
                }

                if (!live || pass.IsLive) continue;
                pass.IsLive = true;
                changed = true;
                for (var a = 0; a < pass.AccessCount; a++)
                {
                    var acc = _accesses[pass.AccessStart + a];
                    if (acc.Access != GraphAccessKind.Write && _liveRankOfResource[acc.ResourceIndex] == 0)
                        _liveRankOfResource[acc.ResourceIndex] = 1;
                }
            }
        }

        for (var p = 0; p < _passes.Count; p++)
        {
            if (_passes[p].IsLive) CurrentCompiled.LivePassIndices.Add(p);
            else CurrentCompiled.CulledCount++;
        }
    }

    private void AssignTransientAliases()
    {
        // 2. Lifetime & transient aliasing (only over live passes)
        // An estimate: each transient has its own texture or buffer. Sharing memory for real would need lifetimes that last
        // until the graphics queue waits for the compute passes (GraphSchedule).
        var resCount = _resources.Count;
        EnsureListSize(_firstUse, resCount, int.MaxValue);
        EnsureListSize(_lastUse, resCount, -1);
        for (var r = 0; r < resCount; r++)
        {
            _firstUse[r] = int.MaxValue;
            _lastUse[r] = -1;
        }

        for (var execIdx = 0; execIdx < CurrentCompiled.LivePassIndices.Count; execIdx++)
        {
            var pass = _passes[CurrentCompiled.LivePassIndices[execIdx]];
            for (var a = 0; a < pass.AccessCount; a++)
            {
                var acc = _accesses[pass.AccessStart + a];
                var r = acc.ResourceIndex;
                if (execIdx < _firstUse[r]) _firstUse[r] = execIdx;
                if (execIdx > _lastUse[r]) _lastUse[r] = execIdx;
            }
        }

        _freeBlocks.Clear();
        long heapEnd = 0;
        for (var r = 0; r < resCount; r++)
        {
            var desc = _resources[r];
            if (desc.IsImported || _lastUse[r] < 0) continue;

            var (byteSize, align) = EstimateTransientSizeAndAlign(desc);
            var first = _firstUse[r];
            var last = _lastUse[r];
            long assignedOffset = -1;
            var group = 0;

            for (var b = 0; b < _freeBlocks.Count; b++)
            {
                var blk = _freeBlocks[b];
                if (blk.LastPass >= first) continue;
                var alignedStart = AlignUp(blk.Start, align);
                if (alignedStart + byteSize > blk.End) continue;
                assignedOffset = alignedStart;
                group = b;
                _freeBlocks[b] = (blk.Start, blk.End, last);
                break;
            }

            if (assignedOffset < 0)
            {
                assignedOffset = AlignUp(heapEnd, align);
                heapEnd = assignedOffset + byteSize;
                group = _freeBlocks.Count;
                _freeBlocks.Add((assignedOffset, heapEnd, last));
            }

            CurrentCompiled.AliasesList.Add(new GraphAliasAssignment(r, group, assignedOffset, byteSize));
        }
        CurrentCompiled.TransientHeapBytes = heapEnd;
    }

    private void DeriveBarriers()
    {
        // 3. Barrier derivation across Texture, Buffer, AccelerationStructure
        var resCount = _resources.Count;
        EnsureListSize(_lastAccessKind, resCount, GraphAccessKind.None);
        EnsureListSize(_lastQueue, resCount, PassQueue.Graphics);
        for (var r = 0; r < resCount; r++)
        {
            _lastAccessKind[r] = GraphAccessKind.None;
            _lastQueue[r] = PassQueue.Graphics;
        }

        foreach (var passIdx in CurrentCompiled.LivePassIndices)
        {
            var pass = _passes[passIdx];
            for (var a = 0; a < pass.AccessCount; a++)
            {
                var acc = _accesses[pass.AccessStart + a];
                var r = acc.ResourceIndex;
                var prev = _lastAccessKind[r];
                var prevQ = _lastQueue[r];
                if (prev != GraphAccessKind.None &&
                    (prev != GraphAccessKind.Read || acc.Access != GraphAccessKind.Read || prevQ != pass.Queue))
                {
                    CurrentCompiled.BarriersList.Add(new GraphBarrier(passIdx, r, acc.Kind, prev, acc.Access, prevQ, pass.Queue));
                }
                _lastAccessKind[r] = acc.Access;
                _lastQueue[r] = pass.Queue;
            }
        }
    }

    private ulong ComputeStructuralHash()
    {
        var h = 14695981039346656037UL;

        Mix((ulong)_resources.Count);
        foreach (var r in _resources)
        {
            Mix((ulong)r.Kind);
            Mix(r.IsImported ? 1UL : 0UL);
            if (r.IsImported) continue;
            Mix((ulong)r.TextureDesc.GetHashCode());
            Mix((ulong)r.BufferDesc.GetHashCode());
        }

        Mix((ulong)_passes.Count);
        foreach (var p in _passes)
        {
            Mix((ulong)p.Queue);
            Mix(p.IsParallel ? 1UL : 0UL);
            Mix(p.HasSideEffects ? 1UL : 0UL);
            Mix((ulong)p.AccessCount);
            for (var a = 0; a < p.AccessCount; a++)
            {
                var acc = _accesses[p.AccessStart + a];
                Mix((ulong)acc.ResourceIndex);
                Mix((ulong)acc.Access);
            }
        }
        return h;

        void Mix(ulong v) { h ^= v; h *= 1099511628211UL; }
    }

    private static (long Size, long Align) EstimateTransientSizeAndAlign(in GraphResourceDesc desc)
    {
        switch (desc.Kind)
        {
            case GraphResourceKind.Buffer:
                return (Math.Max(256L, desc.BufferDesc.ByteSize), 256L);
            case GraphResourceKind.AccelerationStructure:
                return (65536L, 256L);
        }

        var td = desc.TextureDesc;
        var bpp = td.Format switch
        {
            TextureFormat.Rgba32Float => 16L,
            TextureFormat.Rgba16Float or TextureFormat.Rg32Uint => 8L,
            TextureFormat.R8Unorm => 1L,
            TextureFormat.Rg8Unorm or TextureFormat.R16Float => 2L,
            _ => 4L
        };
        var bytes = Math.Max(65536L, (long)td.Width * td.Height * Math.Max(1, td.Samples) * bpp);
        return (bytes, 65536L);
    }

    private static long AlignUp(long value, long align) => (value + align - 1) & ~(align - 1);

    private static void EnsureListSize<T>(List<T> list, int size, T fill)
    {
        if (list.Count < size)
        {
            while (list.Count < size) list.Add(fill);
        }
        for (var i = 0; i < size; i++) list[i] = fill;
    }
}
