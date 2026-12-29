using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Renderer.Scene;

public sealed class GpuScene : IDisposable
{
    public const int MaxInstanceId = 0x007F_FFFF;

    /// <summary>Flag bit (bit 23) set when an instance does not cast shadows in cascade or RT shadow passes.</summary>
    public const uint NoShadowFlag = 0x0080_0000u;

    private int _capacity;
    private bool _dirty;
    // Transforms changed in the last sync, so the next one has to move the previous transforms up.
    private bool _prevStale;

    private Matrix4[] _transforms;
    private Matrix4[] _syncedTransforms;
    private Matrix4[] _prevTransforms;
    private uint[] _meshIndices;
    private uint[] _materialIndices;
    private Vector4[] _localBounds;
    private Vector4[] _bounds;
    private uint[] _flags; // low 23 bits: instanceId, bit 23: noShadow, high 8 bits: rayMask

    public GpuBuffer<Matrix4> TransformBuffer { get; }
    public GpuBuffer<Matrix4> PrevTransformBuffer { get; }
    public GpuBuffer<uint> MeshIndexBuffer { get; }
    public GpuBuffer<uint> MaterialIndexBuffer { get; }
    public GpuBuffer<Vector4> BoundsBuffer { get; }
    public GpuBuffer<uint> FlagBuffer { get; }

    public int InstanceCount { get; private set; }

    /// <summary>Bumped on <see cref="AddInstance" /> and <see cref="RemoveInstance" /> (batch structure changes).</summary>
    public long StructureVersion { get; private set; }

    /// <summary>Bumped on add, remove, and <see cref="UpdateTransform" /> (shadow/RT caches).</summary>
    public long ChangeVersion { get; private set; }

    /// <summary>The world transform of each instance, by instance index.</summary>
    public ReadOnlySpan<Matrix4> Transforms => _transforms.AsSpan(0, InstanceCount);

    /// <summary>The mesh pool ID of each instance, by instance index.</summary>
    public ReadOnlySpan<uint> MeshIndices => _meshIndices.AsSpan(0, InstanceCount);

    /// <summary>The material table index of each instance, by instance index.</summary>
    public ReadOnlySpan<uint> MaterialIndices => _materialIndices.AsSpan(0, InstanceCount);

    /// <summary>The world-space bounding sphere (xyz = center, w = radius) of each instance, by instance index.</summary>
    public ReadOnlySpan<Vector4> Bounds => _bounds.AsSpan(0, InstanceCount);

    /// <summary>The packed instance flags (low 23 bits: instanceId, bit 23: noShadow, high 8 bits: rayMask), by instance index.</summary>
    public ReadOnlySpan<uint> Flags => _flags.AsSpan(0, InstanceCount);

    public GpuScene(int initialCapacity = 1024)
    {
        _capacity = Math.Max(64, initialCapacity);
        _transforms = new Matrix4[_capacity];
        _syncedTransforms = new Matrix4[_capacity];
        _prevTransforms = new Matrix4[_capacity];
        _meshIndices = new uint[_capacity];
        _materialIndices = new uint[_capacity];
        _localBounds = new Vector4[_capacity];
        _bounds = new Vector4[_capacity];
        _flags = new uint[_capacity];

        TransformBuffer = CreateStorage<Matrix4>();
        PrevTransformBuffer = CreateStorage<Matrix4>();
        MeshIndexBuffer = CreateStorage<uint>();
        MaterialIndexBuffer = CreateStorage<uint>();
        BoundsBuffer = CreateStorage<Vector4>();
        FlagBuffer = CreateStorage<uint>();
    }

    public static uint PackFlags(int instanceId, byte rayMask = 0xFF, bool castShadows = true)
    {
        if ((uint)instanceId > MaxInstanceId)
            throw new ArgumentOutOfRangeException(nameof(instanceId), "Instance ID must fit in 23 bits.");
        return ((uint)rayMask << 24) | (castShadows ? 0u : NoShadowFlag) | ((uint)instanceId & MaxInstanceId);
    }

    public static int UnpackInstanceId(uint flags) => (int)(flags & MaxInstanceId);
    public static byte UnpackRayMask(uint flags) => (byte)(flags >> 24);
    public static bool UnpackCastShadows(uint flags) => (flags & NoShadowFlag) == 0u;

    public int AddInstance(
        in Matrix4 transform,
        in MeshHandle mesh,
        uint materialIndex,
        byte rayMask = 0xFF,
        bool castShadows = true)
    {
        var idx = InstanceCount;
        if (idx >= _capacity)
            Grow(_capacity * 2);
        InstanceCount++;

        _transforms[idx] = transform;
        _syncedTransforms[idx] = transform;
        _prevTransforms[idx] = transform;
        _meshIndices[idx] = (uint)mesh.Id;
        _materialIndices[idx] = materialIndex;
        _localBounds[idx] = new Vector4(mesh.BoundsCenter, mesh.BoundsRadius);
        _bounds[idx] = WorldBounds(_localBounds[idx], transform);
        _flags[idx] = PackFlags(idx, rayMask, castShadows);
        _dirty = true;
        StructureVersion++;
        ChangeVersion++;
        return idx;
    }

    /// <summary>
    ///     Swap-removes the instance at <paramref name="instanceIndex" />. Returns the former index of the instance
    ///     that was moved into <paramref name="instanceIndex" />, or <c>-1</c> if the removed slot was the last one.
    /// </summary>
    public int RemoveInstance(int instanceIndex)
    {
        if ((uint)instanceIndex >= (uint)InstanceCount)
            throw new ArgumentOutOfRangeException(nameof(instanceIndex));

        var last = --InstanceCount;
        var movedFrom = -1;
        if (instanceIndex != last)
        {
            _transforms[instanceIndex] = _transforms[last];
            _syncedTransforms[instanceIndex] = _syncedTransforms[last];
            _prevTransforms[instanceIndex] = _prevTransforms[last];
            _meshIndices[instanceIndex] = _meshIndices[last];
            _materialIndices[instanceIndex] = _materialIndices[last];
            _localBounds[instanceIndex] = _localBounds[last];
            _bounds[instanceIndex] = _bounds[last];
            _flags[instanceIndex] = PackFlags(instanceIndex, UnpackRayMask(_flags[last]), UnpackCastShadows(_flags[last]));
            movedFrom = last;
        }

        _dirty = true;
        StructureVersion++;
        ChangeVersion++;
        return movedFrom;
    }

    public void UpdateTransform(int instanceIndex, in Matrix4 transform)
    {
        _transforms[instanceIndex] = transform;
        _bounds[instanceIndex] = WorldBounds(_localBounds[instanceIndex], transform);
        _dirty = true;
        ChangeVersion++;
    }

    /// <summary>Updates the local bounding sphere for <paramref name="instanceIndex" /> (e.g. skinned pose refit).</summary>
    public void UpdateBounds(int instanceIndex, Vector3 localCenter, float localRadius)
    {
        _localBounds[instanceIndex] = new Vector4(localCenter, MathF.Max(localRadius, 0.01f));
        _bounds[instanceIndex] = WorldBounds(_localBounds[instanceIndex], _transforms[instanceIndex]);
        _dirty = true;
        ChangeVersion++;
    }

    /// <summary>Gives the instance at <paramref name="instanceIndex" /> another material.</summary>
    public void UpdateMaterial(int instanceIndex, uint materialIndex)
    {
        if (_materialIndices[instanceIndex] == materialIndex) return;
        _materialIndices[instanceIndex] = materialIndex;
        _dirty = true;
        ChangeVersion++;
        StructureVersion++;
    }

    /// <summary>Updates whether the instance at <paramref name="instanceIndex" /> casts shadows.</summary>
    public void UpdateCastShadows(int instanceIndex, bool castShadows)
    {
        var current = _flags[instanceIndex];
        var updated = PackFlags(instanceIndex, UnpackRayMask(current), castShadows);
        if (updated == current) return;
        _flags[instanceIndex] = updated;
        _dirty = true;
        ChangeVersion++;
    }

    /// <summary>
    ///     Uploads the instances if they changed. The previous transforms are the ones the last sync uploaded, so
    ///     an instance that stops moving has no velocity from the next frame on.
    /// </summary>
    public void SyncToGpu(ICommandList commands)
    {
        if (InstanceCount == 0)
        {
            _dirty = false;
            _prevStale = false;
            return;
        }
        if (!_dirty && !_prevStale) return;

        // ponytail: whole-array copies and uploads; upload only the moved ranges if large animated scenes need it.
        Array.Copy(_syncedTransforms, _prevTransforms, InstanceCount);
        Array.Copy(_transforms, _syncedTransforms, InstanceCount);
        _prevStale = _dirty;
        _dirty = false;

        TransformBuffer.SetData(_transforms.AsSpan(0, InstanceCount));
        PrevTransformBuffer.SetData(_prevTransforms.AsSpan(0, InstanceCount));
        MeshIndexBuffer.SetData(_meshIndices.AsSpan(0, InstanceCount));
        MaterialIndexBuffer.SetData(_materialIndices.AsSpan(0, InstanceCount));
        BoundsBuffer.SetData(_bounds.AsSpan(0, InstanceCount));
        FlagBuffer.SetData(_flags.AsSpan(0, InstanceCount));

        // Ensure buffers are realized so DeviceAddress is populated even before first shader bind
        commands.SetStorageBuffer(2, TransformBuffer, writable: false);
        commands.SetStorageBuffer(3, PrevTransformBuffer, writable: false);
        commands.SetStorageBuffer(4, MeshIndexBuffer, writable: false);
        commands.SetStorageBuffer(5, MaterialIndexBuffer, writable: false);
        commands.SetStorageBuffer(6, BoundsBuffer, writable: false);
        commands.SetStorageBuffer(7, FlagBuffer, writable: false);
    }

    private static Vector4 WorldBounds(Vector4 local, in Matrix4 transform)
    {
        var center = Vector3.TransformPosition(local.Xyz, transform);
        var scale = MathF.Sqrt(MathF.Max(transform.Row0.Xyz.LengthSquared,
            MathF.Max(transform.Row1.Xyz.LengthSquared, transform.Row2.Xyz.LengthSquared)));
        return new Vector4(center, local.W * scale);
    }

    private void Grow(int newCapacity)
    {
        Array.Resize(ref _transforms, newCapacity);
        Array.Resize(ref _syncedTransforms, newCapacity);
        Array.Resize(ref _prevTransforms, newCapacity);
        Array.Resize(ref _meshIndices, newCapacity);
        Array.Resize(ref _materialIndices, newCapacity);
        Array.Resize(ref _localBounds, newCapacity);
        Array.Resize(ref _bounds, newCapacity);
        Array.Resize(ref _flags, newCapacity);
        _capacity = newCapacity;
    }

    private static GpuBuffer<T> CreateStorage<T>() where T : unmanaged =>
        new(BufferUsage.Storage | BufferUsage.Vertex) { Placement = MemoryPlacement.DeviceMapped };

    public void Dispose()
    {
        TransformBuffer.Dispose();
        PrevTransformBuffer.Dispose();
        MeshIndexBuffer.Dispose();
        MaterialIndexBuffer.Dispose();
        BoundsBuffer.Dispose();
        FlagBuffer.Dispose();
    }
}
