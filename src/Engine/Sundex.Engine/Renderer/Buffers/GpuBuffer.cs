using System.Buffers;
using System.Runtime.InteropServices;
using Sundex.Engine.Renderer.Abstract;

namespace Sundex.Engine.Renderer.Buffers;

[Flags]
public enum BufferUsage { Vertex = 1, Index = 2, Uniform = 4, Storage = 8, Indirect = 16, AccelerationStructureBuildInput = 32 }

/// <summary>
///     Where a buffer's GPU copy lives. A hint: the backend picks the closest memory the device has
///     and logs once when it falls back. Works on both tiers.
/// </summary>
public enum MemoryPlacement
{
    /// <summary>The default. The backend decides from how the buffer is used.</summary>
    Auto,

    /// <summary>VRAM the CPU can't map. For static meshes and data the GPU reads far more than the CPU writes.</summary>
    Device,

    /// <summary>VRAM the CPU writes directly. For data the CPU rewrites every frame and the GPU reads a lot.</summary>
    DeviceMapped,

    /// <summary>System memory (GTT) the GPU reads over PCIe. For large data the GPU reads at most once a frame, or to keep VRAM free.</summary>
    Host,

    /// <summary>Cached system memory, for data the GPU writes and the CPU reads.</summary>
    HostCached
}

internal interface IUploadSink
{
    void Replace(ReadOnlySpan<byte> data, int byteCapacity);
    void Update(int byteOffset, ReadOnlySpan<byte> data);
}

public abstract class GpuBuffer : IDisposable
{
    private protected GpuBuffer(BufferUsage usage) => Usage = usage;

    internal ResourceBacking Backing { get; } = new();
    public BufferUsage Usage { get; }
    public MemoryPlacement Placement { get; init; } = MemoryPlacement.Auto;
    public int Capacity { get; protected set; }
    public ulong DeviceAddress { get; internal set; }

    internal virtual VertexBufferLayout? StreamLayout => null;
    internal virtual int ElementCapacity => Capacity;
    internal virtual ReadOnlySpan<byte> RawBytes => default;

    internal abstract void CollectUploads<TSink>(ref TSink sink) where TSink : IUploadSink, allows ref struct;

    internal virtual void CollectDirtyElementRange(out bool fullReplace, out int fromElement, out int toElement)
    {
        fullReplace = false;
        fromElement = 0;
        toElement = 0;
    }

    internal abstract void Uploaded();

    public void Dispose()
    {
        lock (Backing)
        {
            Backing.Dispose();
            ReleaseData();
        }
        GC.SuppressFinalize(this);
    }

    private protected abstract void ReleaseData();
}

public class GpuBuffer<T>(BufferUsage usage) : GpuBuffer(usage) where T : unmanaged
{
    private T[]? _pending;

    /// <summary>Copies data on the calling thread. The render thread uploads it on next use.</summary>
    public virtual void SetData(ReadOnlySpan<T> data)
    {
        lock (Backing)
        {
            Backing.ThrowIfDisposed();
            Backing.CheckWrite(this);
            // Pooled, as buffers filled every frame would otherwise leave a large array behind each time.
            if (_pending is null || _pending.Length < data.Length)
            {
                ReturnPending();
                _pending = ArrayPool<T>.Shared.Rent(data.Length);
            }
            data.CopyTo(_pending);
            Capacity = data.Length;
        }
    }

    internal override void CollectUploads<TSink>(ref TSink sink)
    {
        if (_pending is null) return;
        var bytes = MemoryMarshal.AsBytes(_pending.AsSpan(0, Capacity));
        sink.Replace(bytes, bytes.Length);
    }

    internal override void Uploaded() => ReturnPending();
    private protected override void ReleaseData() => ReturnPending();

    private void ReturnPending()
    {
        if (_pending is null) return;
        ArrayPool<T>.Shared.Return(_pending);
        _pending = null;
    }

    public class WithCPUCache(BufferUsage usage) : GpuBuffer<T>(usage), IIndexableCollection<int, T>
    {
        private T[] _data = [];
        private int _dirtyFrom = int.MaxValue;
        private int _dirtyTo;
        private bool _replace;

        public int Count => Capacity;
        public ReadOnlySpan<T> Data => _data;
        internal override ReadOnlySpan<byte> RawBytes => MemoryMarshal.AsBytes(_data.AsSpan());

        public T this[int index]
        {
            get
            {
                lock (Backing) return _data[index];
            }
            set
            {
                lock (Backing)
                {
                    Backing.ThrowIfDisposed();
                    Backing.CheckWrite(this);
                    _data[index] = value;
                    _dirtyFrom = Math.Min(_dirtyFrom, index);
                    _dirtyTo = Math.Max(_dirtyTo, index + 1);
                }
            }
        }

        public void ResizeCPUBuffer(int capacity)
        {
            lock (Backing)
            {
                Backing.ThrowIfDisposed();
                if (capacity == Capacity) return;
                Backing.CheckWrite(this);
                Array.Resize(ref _data, capacity);
                Capacity = capacity;
                _replace = true;
            }
        }

        public override void SetData(ReadOnlySpan<T> data)
        {
            lock (Backing)
            {
                Backing.ThrowIfDisposed();
                Backing.CheckWrite(this);
                ResizeCPUBuffer(data.Length);
                data.CopyTo(_data);
                _replace = true;
            }
        }

        internal override unsafe void CollectUploads<TSink>(ref TSink sink)
        {
            if (_replace)
            {
                var bytes = MemoryMarshal.AsBytes(_data.AsSpan());
                sink.Replace(bytes, _data.Length * sizeof(T));
                return;
            }

            if (_dirtyFrom >= _dirtyTo) return;
            var slice = MemoryMarshal.AsBytes(_data.AsSpan(_dirtyFrom, _dirtyTo - _dirtyFrom));
            sink.Update(_dirtyFrom * sizeof(T), slice);
        }

        internal override void Uploaded()
        {
            _replace = false;
            _dirtyFrom = int.MaxValue;
            _dirtyTo = 0;
        }

        private protected override void ReleaseData() => _data = [];
    }
}

/// <summary>A buffer only the GPU writes, such as culling output or indirect arguments.</summary>
public sealed class GpuOnlyBuffer : GpuBuffer
{
    public GpuOnlyBuffer(BufferUsage usage, int byteSize) : base(usage)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteSize);
        Placement = MemoryPlacement.Device;
        Capacity = byteSize;
    }

    internal override void CollectUploads<TSink>(ref TSink sink) { }
    internal override void Uploaded() { }
    private protected override void ReleaseData() { }
}

internal interface IReadbackBacking
{
    bool TryRead(Span<byte> destination, out long frame);
}

/// <summary>Copies GPU data back without stalling: the result is readable a few frames later.</summary>
public sealed class ReadbackBuffer : IDisposable
{
    internal ResourceBacking Backing { get; } = new();
    internal IReadbackBacking? ReadbackImpl { get; set; }
    public int ByteSize { get; }

    public ReadbackBuffer(int byteSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteSize);
        ByteSize = byteSize;
    }

    public bool TryRead(Span<byte> destination, out long frame)
    {
        if (destination.Length < ByteSize)
            throw new ArgumentException($"Destination span must be at least {ByteSize} bytes.", nameof(destination));
        lock (Backing)
        {
            Backing.ThrowIfDisposed();
            if (ReadbackImpl is not null)
                return ReadbackImpl.TryRead(destination, out frame);
        }
        frame = 0;
        return false;
    }

    public void Dispose()
    {
        lock (Backing)
        {
            ReadbackImpl = null;
            Backing.Dispose();
        }
    }
}
