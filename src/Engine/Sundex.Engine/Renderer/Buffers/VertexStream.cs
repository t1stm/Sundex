using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sundex.Engine.Renderer.Abstract;

namespace Sundex.Engine.Renderer.Buffers;

/// <summary>Elements of <typeparamref name="T" /> on the GPU in one arrangement. AoS works like WithCPUCache.</summary>
public sealed unsafe partial class VertexStream<T> : GpuBuffer where T : unmanaged, IVertexData
{
    private readonly (int From, int To)[]? _columnDirty;
    private byte[] _bytes = [];
    private int _elementCapacity;
    private int _dirtyFrom = int.MaxValue;
    private int _dirtyTo;
    private int _dirtyBlockFrom = int.MaxValue;
    private int _dirtyBlockTo;
    private bool _replace;

    public VertexStream(
        VertexStepRate stepRate = VertexStepRate.Vertex,
        VertexArrangement arrangement = VertexArrangement.AoS,
        int blockSize = 0) : base(BufferUsage.Vertex)
    {
        Layout = VertexBufferLayout.Of<T>(stepRate, arrangement, blockSize);
        if (Layout.GetStride() != sizeof(T))
            throw new InvalidOperationException(
                $"Layout stride ({Layout.GetStride()} bytes) for {typeof(T).Name} must equal sizeof({typeof(T).Name}) ({sizeof(T)} bytes).");

        if (arrangement != VertexArrangement.SoA) return;
        var count = Layout.GetElements().Count;
        _columnDirty = new (int From, int To)[count];
        ResetColumnDirty();
    }

    public VertexBufferLayout Layout { get; }
    internal override VertexBufferLayout StreamLayout => Layout;
    internal override int ElementCapacity => _elementCapacity;
    internal override ReadOnlySpan<byte> RawBytes => _bytes;

    public int Count => Capacity;

    public void Resize(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        lock (Backing)
        {
            Backing.ThrowIfDisposed();
            if (count == Capacity) return;
            Backing.CheckWrite(this);

            var oldCapacity = _elementCapacity;
            var newCapacity = Layout.EffectiveCapacity(count);
            var newByteSize = Layout.ByteSize(count);

            if (newCapacity != oldCapacity || newByteSize != _bytes.Length)
            {
                var nextBytes = newByteSize == 0 ? [] : new byte[newByteSize];
                var copyCount = Math.Min(Capacity, count);
                if (copyCount > 0 && _bytes.Length > 0)
                {
                    if (Layout.Arrangement == VertexArrangement.SoA)
                    {
                        var attrCount = Layout.GetElements().Count;
                        for (var attr = 0; attr < attrCount; attr++)
                        {
                            var attrSize = Layout.AttributeSize(attr);
                            var srcOff = Layout.AddressOf(attr, 0, oldCapacity);
                            var dstOff = Layout.AddressOf(attr, 0, newCapacity);
                            Buffer.BlockCopy(_bytes, srcOff, nextBytes, dstOff, copyCount * attrSize);
                        }
                    }
                    else
                    {
                        Buffer.BlockCopy(_bytes, 0, nextBytes, 0, Math.Min(_bytes.Length, nextBytes.Length));
                    }
                }

                _bytes = nextBytes;
                _elementCapacity = newCapacity;
            }

            Capacity = count;
            _replace = true;
        }
    }

    /// <summary>Gathers or scatters one record. Convenient; the writer is the fast path.</summary>
    public T this[int index]
    {
        get
        {
            lock (Backing)
            {
                if ((uint)index >= (uint)Capacity) throw new ArgumentOutOfRangeException(nameof(index));
                if (Layout.Arrangement == VertexArrangement.AoS)
                    return MemoryMarshal.Read<T>(_bytes.AsSpan(index * sizeof(T), sizeof(T)));

                T record = default;
                var recordSpan = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref record, 1));
                var elements = Layout.GetElements();
                for (var attr = 0; attr < elements.Count; attr++)
                {
                    var size = Layout.AttributeSize(attr);
                    var srcOff = Layout.AddressOf(attr, index, _elementCapacity);
                    _bytes.AsSpan(srcOff, size).CopyTo(recordSpan.Slice(elements[attr].Offset, size));
                }
                return record;
            }
        }
        set
        {
            lock (Backing)
            {
                Backing.ThrowIfDisposed();
                Backing.CheckWrite(this);
                if ((uint)index >= (uint)Capacity) throw new ArgumentOutOfRangeException(nameof(index));
                ScatterRecord(index, in value);
                MarkElementDirty(index, index + 1);
            }
        }
    }

    public void SetData(ReadOnlySpan<T> records)
    {
        lock (Backing)
        {
            Backing.ThrowIfDisposed();
            Backing.CheckWrite(this);
            Resize(records.Length);
            if (Layout.Arrangement == VertexArrangement.AoS)
            {
                MemoryMarshal.AsBytes(records).CopyTo(_bytes);
            }
            else
            {
                for (var i = 0; i < records.Length; i++)
                    ScatterRecord(i, in records[i]);
            }
            _replace = true;
        }
    }

    /// <summary>Holds the resource lock until disposed. Keep it short: the render thread waits on it to upload.</summary>
    public Writer Write()
    {
        Monitor.Enter(Backing);
        try
        {
            Backing.ThrowIfDisposed();
            Backing.CheckWrite(this);
            return new Writer(this);
        }
        catch
        {
            Monitor.Exit(Backing);
            throw;
        }
    }

    private void ScatterRecord(int index, in T record)
    {
        if (Layout.Arrangement == VertexArrangement.AoS)
        {
            MemoryMarshal.Write(_bytes.AsSpan(index * sizeof(T), sizeof(T)), in record);
            return;
        }

        var recordSpan = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in record), 1));
        var elements = Layout.GetElements();
        for (var attr = 0; attr < elements.Count; attr++)
        {
            var size = Layout.AttributeSize(attr);
            var dstOff = Layout.AddressOf(attr, index, _elementCapacity);
            recordSpan.Slice(elements[attr].Offset, size).CopyTo(_bytes.AsSpan(dstOff, size));
        }
    }

    private void MarkElementDirty(int from, int to)
    {
        switch (Layout.Arrangement)
        {
            case VertexArrangement.AoS:
                _dirtyFrom = Math.Min(_dirtyFrom, from);
                _dirtyTo = Math.Max(_dirtyTo, to);
                break;
            case VertexArrangement.SoA:
                for (var i = 0; i < _columnDirty!.Length; i++)
                {
                    _columnDirty[i].From = Math.Min(_columnDirty[i].From, from);
                    _columnDirty[i].To = Math.Max(_columnDirty[i].To, to);
                }
                break;
            case VertexArrangement.AoSoA:
                var shift = BitOperations.Log2((uint)Layout.BlockSize);
                _dirtyBlockFrom = Math.Min(_dirtyBlockFrom, from >> shift);
                _dirtyBlockTo = Math.Max(_dirtyBlockTo, ((to - 1) >> shift) + 1);
                break;
        }
    }

    internal override void CollectUploads<TSink>(ref TSink sink)
    {
        if (_replace)
        {
            sink.Replace(_bytes, _bytes.Length);
            return;
        }

        switch (Layout.Arrangement)
        {
            case VertexArrangement.AoS:
                if (_dirtyFrom >= _dirtyTo) return;
                sink.Update(_dirtyFrom * sizeof(T),
                    _bytes.AsSpan(_dirtyFrom * sizeof(T), (_dirtyTo - _dirtyFrom) * sizeof(T)));
                break;

            case VertexArrangement.SoA:
                for (var attr = 0; attr < _columnDirty!.Length; attr++)
                {
                    var (from, to) = _columnDirty[attr];
                    if (from >= to) continue;
                    var attrSize = Layout.AttributeSize(attr);
                    var offset = Layout.AddressOf(attr, from, _elementCapacity);
                    sink.Update(offset, _bytes.AsSpan(offset, (to - from) * attrSize));
                }
                break;

            case VertexArrangement.AoSoA:
                if (_dirtyBlockFrom >= _dirtyBlockTo) return;
                var blockBytes = Layout.BlockSize * Layout.RecordSize;
                var startOffset = _dirtyBlockFrom * blockBytes;
                sink.Update(startOffset, _bytes.AsSpan(startOffset, (_dirtyBlockTo - _dirtyBlockFrom) * blockBytes));
                break;
        }
    }

    internal override void CollectDirtyElementRange(out bool fullReplace, out int fromElement, out int toElement)
    {
        fullReplace = _replace;
        if (_replace)
        {
            fromElement = 0;
            toElement = Capacity;
            return;
        }

        switch (Layout.Arrangement)
        {
            case VertexArrangement.AoS:
                fromElement = _dirtyFrom;
                toElement = _dirtyTo;
                return;

            case VertexArrangement.SoA:
                fromElement = int.MaxValue;
                toElement = 0;
                foreach (var (from, to) in _columnDirty!)
                {
                    if (from >= to) continue;
                    fromElement = Math.Min(fromElement, from);
                    toElement = Math.Max(toElement, to);
                }
                return;

            case VertexArrangement.AoSoA:
                if (_dirtyBlockFrom >= _dirtyBlockTo)
                {
                    fromElement = int.MaxValue;
                    toElement = 0;
                    return;
                }
                fromElement = _dirtyBlockFrom * Layout.BlockSize;
                toElement = Math.Min(Capacity, _dirtyBlockTo * Layout.BlockSize);
                return;

            default:
                fromElement = int.MaxValue;
                toElement = 0;
                return;
        }
    }

    internal override void Uploaded()
    {
        _replace = false;
        _dirtyFrom = int.MaxValue;
        _dirtyTo = 0;
        _dirtyBlockFrom = int.MaxValue;
        _dirtyBlockTo = 0;
        if (_columnDirty is not null) ResetColumnDirty();
    }

    private void ResetColumnDirty()
    {
        for (var i = 0; i < _columnDirty!.Length; i++)
            _columnDirty[i] = (int.MaxValue, 0);
    }

    private protected override void ReleaseData() => _bytes = [];
}
