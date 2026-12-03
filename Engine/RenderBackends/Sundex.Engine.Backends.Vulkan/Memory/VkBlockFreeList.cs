namespace Sundex.Engine.Backends.Vulkan;

// ponytail: first-fit free list; TLSF if fragmentation or allocation time shows up
internal sealed class VkBlockFreeList(ulong totalSize)
{
    private readonly List<(ulong Offset, ulong Size)> _free = totalSize > 0 ? [(0, totalSize)] : [];

    public int FreeRegionCount => _free.Count;

    public bool TryAllocate(ulong size, ulong alignment, out ulong offset)
    {
        if (size == 0) size = 1;
        if (alignment == 0) alignment = 1;

        for (var i = 0; i < _free.Count; i++)
        {
            var (regionOffset, regionSize) = _free[i];
            var aligned = (regionOffset + alignment - 1) / alignment * alignment;
            var padding = aligned - regionOffset;
            if (regionSize < padding + size) continue;

            offset = aligned;
            var remainingAfter = regionSize - padding - size;
            _free.RemoveAt(i);

            if (remainingAfter > 0)
                _free.Insert(i, (aligned + size, remainingAfter));
            if (padding > 0)
                _free.Insert(i, (regionOffset, padding));

            return true;
        }

        offset = 0;
        return false;
    }

    public void Free(ulong offset, ulong size)
    {
        if (size == 0) return;

        var insertAt = 0;
        while (insertAt < _free.Count && _free[insertAt].Offset < offset)
            insertAt++;

        _free.Insert(insertAt, (offset, size));

        // Coalesce with right neighbor
        if (insertAt + 1 < _free.Count && _free[insertAt].Offset + _free[insertAt].Size == _free[insertAt + 1].Offset)
        {
            _free[insertAt] = (_free[insertAt].Offset, _free[insertAt].Size + _free[insertAt + 1].Size);
            _free.RemoveAt(insertAt + 1);
        }

        // Coalesce with left neighbor
        if (insertAt == 0 || _free[insertAt - 1].Offset + _free[insertAt - 1].Size != _free[insertAt].Offset) return;
        _free[insertAt - 1] = (_free[insertAt - 1].Offset, _free[insertAt - 1].Size + _free[insertAt].Size);
        _free.RemoveAt(insertAt);
    }
}
