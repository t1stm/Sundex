using Arch.Core;
using Sundex.ECS.Components;
using Sundex.Engine.Renderer.Scene;

namespace Sundex.ECS;

/// <summary>One GPU scene instance slot owned by an ECS entity.</summary>
public struct RenderInstanceSlot
{
    public int InstanceIndex;
    public bool Transparent;
    public Entity Owner;
    public bool Active;
}

/// <summary>
///     Tracks contiguous slices of <see cref="GpuScene" /> instance indices owned by ECS entities and keeps
///     reverse tables in sync when <see cref="GpuScene.RemoveInstance" /> swap-removes slots.
/// </summary>
public sealed class RenderMeshHandleTable
{
    private RenderInstanceSlot[] _slots = new RenderInstanceSlot[256];
    private int _slotCount;
    private int[] _opaqueToSlot = new int[256];
    private int[] _transparentToSlot = new int[256];

    public RenderMeshHandleTable()
    {
        Array.Fill(_opaqueToSlot, -1);
        Array.Fill(_transparentToSlot, -1);
    }

    public int SlotCount => _slotCount;

    public ReadOnlySpan<RenderInstanceSlot> GetSlice(int offset, int count)
    {
        if (offset < 0 || count <= 0 || offset + count > _slotCount)
            return ReadOnlySpan<RenderInstanceSlot>.Empty;
        return _slots.AsSpan(offset, count);
    }

    /// <summary>Registers a set of GPU handles for <paramref name="owner" /> and returns the resulting <see cref="RenderMesh" />.</summary>
    public RenderMesh Register(
        Entity owner,
        IReadOnlyList<(bool Transparent, int InstanceIndex)> handles,
        bool castShadows = true,
        bool visible = true)
    {
        if (handles.Count == 0)
            return new RenderMesh(-1, 0, transparent: false, castShadows: castShadows, visible: visible);

        var offset = _slotCount;
        EnsureSlotCapacity(_slotCount + handles.Count);
        var anyTransparent = false;

        for (var i = 0; i < handles.Count; i++)
        {
            var (transparent, idx) = handles[i];
            if (transparent) anyTransparent = true;
            var slotIndex = offset + i;
            _slots[slotIndex] = new RenderInstanceSlot
            {
                InstanceIndex = idx,
                Transparent = transparent,
                Owner = owner,
                Active = true
            };
            SetReverse(transparent, idx, slotIndex);
        }

        _slotCount += handles.Count;
        return new RenderMesh(offset, handles.Count, anyTransparent, castShadows, visible);
    }

    /// <summary>Registers a single <see cref="GpuScene" /> instance for <paramref name="owner" />.</summary>
    public RenderMesh RegisterSingle(
        Entity owner,
        int instanceIndex,
        bool transparent,
        bool castShadows = true,
        bool visible = true)
    {
        var offset = _slotCount;
        EnsureSlotCapacity(_slotCount + 1);
        _slots[offset] = new RenderInstanceSlot
        {
            InstanceIndex = instanceIndex,
            Transparent = transparent,
            Owner = owner,
            Active = true
        };
        SetReverse(transparent, instanceIndex, offset);
        _slotCount++;
        return new RenderMesh(offset, 1, transparent, castShadows, visible);
    }

    /// <summary>
    ///     Swap-removes all GPU instances owned by <paramref name="mesh" /> from <paramref name="opaque" /> and
    ///     <paramref name="transparent" />, fixing up the reverse table and moved entity slot cleanly.
    /// </summary>
    public void RemoveHandles(in RenderMesh mesh, GpuScene opaque, GpuScene? transparent = null)
    {
        if (mesh.HandleOffset < 0 || mesh.HandleCount <= 0) return;

        // Collect active indices so we remove highest instance index first per scene (prevents self-swap corruption).
        Span<(int SlotIndex, bool Transparent, int InstanceIndex)> toRemove =
            mesh.HandleCount <= 16
                ? stackalloc (int, bool, int)[mesh.HandleCount]
                : new (int, bool, int)[mesh.HandleCount];

        var count = 0;
        for (var i = 0; i < mesh.HandleCount; i++)
        {
            var slotIdx = mesh.HandleOffset + i;
            if ((uint)slotIdx >= (uint)_slotCount) continue;
            ref var slot = ref _slots[slotIdx];
            if (!slot.Active || slot.InstanceIndex < 0) continue;
            toRemove[count++] = (slotIdx, slot.Transparent, slot.InstanceIndex);
        }

        // Insertion sort descending by InstanceIndex.
        for (var i = 1; i < count; i++)
        {
            var key = toRemove[i];
            var j = i - 1;
            while (j >= 0 && toRemove[j].InstanceIndex < key.InstanceIndex)
            {
                toRemove[j + 1] = toRemove[j];
                j--;
            }
            toRemove[j + 1] = key;
        }

        for (var i = 0; i < count; i++)
        {
            var (slotIdx, isTransparent, instIdx) = toRemove[i];
            var scene = isTransparent ? transparent : opaque;
            ClearReverse(isTransparent, instIdx);
            _slots[slotIdx].Active = false;
            _slots[slotIdx].InstanceIndex = -1;

            if (scene is null || (uint)instIdx >= (uint)scene.InstanceCount) continue;
            var movedFrom = scene.RemoveInstance(instIdx);
            NotifySwapRemove(isTransparent, removedIndex: instIdx, movedFromIndex: movedFrom);
        }
    }

    /// <summary>Updates reverse mappings after an external <see cref="GpuScene.RemoveInstance" /> call.</summary>
    public void NotifySwapRemove(bool transparent, int removedIndex, int movedFromIndex)
    {
        if (movedFromIndex < 0) return;
        var table = transparent ? _transparentToSlot : _opaqueToSlot;
        if ((uint)movedFromIndex >= (uint)table.Length) return;
        var movedSlot = table[movedFromIndex];
        table[movedFromIndex] = -1;
        if (movedSlot < 0 || movedSlot >= _slotCount) return;

        _slots[movedSlot].InstanceIndex = removedIndex;
        SetReverse(transparent, removedIndex, movedSlot);
    }

    /// <summary>Clears all tracked slots and reverse indices (e.g., before rebuilding from a reloaded level).</summary>
    public void Clear()
    {
        _slotCount = 0;
        Array.Fill(_opaqueToSlot, -1);
        Array.Fill(_transparentToSlot, -1);
    }

    private void SetReverse(bool transparent, int instanceIndex, int slotIndex)
    {
        if (instanceIndex < 0) return;
        ref var table = ref (transparent ? ref _transparentToSlot : ref _opaqueToSlot);
        if (instanceIndex >= table.Length)
        {
            var oldLen = table.Length;
            var newLen = Math.Max(oldLen * 2, instanceIndex + 64);
            Array.Resize(ref table, newLen);
            Array.Fill(table, -1, oldLen, newLen - oldLen);
        }
        table[instanceIndex] = slotIndex;
    }

    private void ClearReverse(bool transparent, int instanceIndex)
    {
        if (instanceIndex < 0) return;
        var table = transparent ? _transparentToSlot : _opaqueToSlot;
        if ((uint)instanceIndex < (uint)table.Length)
            table[instanceIndex] = -1;
    }

    private void EnsureSlotCapacity(int needed)
    {
        if (needed <= _slots.Length) return;
        var next = Math.Max(_slots.Length * 2, needed);
        Array.Resize(ref _slots, next);
    }
}
