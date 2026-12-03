using System.Runtime.InteropServices;

namespace Sundex.Engine.Renderer.Buffers;

public sealed unsafe partial class VertexStream<T>
{
    public ref struct Writer : IDisposable
    {
        private VertexStream<T>? _stream;

        internal Writer(VertexStream<T> stream) => _stream = stream;

        private VertexStream<T> Stream => _stream ?? throw new ObjectDisposedException(nameof(Writer));

        /// <summary>AoS: a range of records. Marks the range dirty.</summary>
        public Span<T> Records(int start, int count)
        {
            var s = Stream;
            if (s.Layout.Arrangement != VertexArrangement.AoS)
                throw new InvalidOperationException("Records() is only valid on AoS streams.");
            ValidateRange(start, count, s.Capacity);
            if (count <= 0) return MemoryMarshal.Cast<byte, T>(s._bytes.AsSpan(start * sizeof(T), count * sizeof(T)));
            
            s._dirtyFrom = Math.Min(s._dirtyFrom, start);
            s._dirtyTo = Math.Max(s._dirtyTo, start + count);
            return MemoryMarshal.Cast<byte, T>(s._bytes.AsSpan(start * sizeof(T), count * sizeof(T)));
        }

        /// <summary>SoA: a range of one attribute's column. Marks the range dirty.</summary>
        public Span<TField> Column<TField>(int attribute, int start, int count) where TField : unmanaged
        {
            var s = Stream;
            if (s.Layout.Arrangement != VertexArrangement.SoA)
                throw new InvalidOperationException("Column() is only valid on SoA streams.");
            ValidateAttribute<TField>(s.Layout, attribute);
            ValidateRange(start, count, s.Capacity);
            if (count > 0)
            {
                ref var dirty = ref s._columnDirty![attribute];
                dirty.From = Math.Min(dirty.From, start);
                dirty.To = Math.Max(dirty.To, start + count);
            }
            var byteOffset = s.Layout.AddressOf(attribute, start, s._elementCapacity);
            return MemoryMarshal.Cast<byte, TField>(s._bytes.AsSpan(byteOffset, count * sizeof(TField)));
        }

        /// <summary>AoSoA: one attribute's B lanes in one block. Marks the block dirty.</summary>
        public Span<TField> Block<TField>(int attribute, int block) where TField : unmanaged
        {
            var s = Stream;
            if (s.Layout.Arrangement != VertexArrangement.AoSoA)
                throw new InvalidOperationException("Block() is only valid on AoSoA streams.");
            ValidateAttribute<TField>(s.Layout, attribute);
            var blockSize = s.Layout.BlockSize;
            var blockCount = s._elementCapacity / blockSize;
            if ((uint)block >= (uint)blockCount)
                throw new ArgumentOutOfRangeException(nameof(block));
            s._dirtyBlockFrom = Math.Min(s._dirtyBlockFrom, block);
            s._dirtyBlockTo = Math.Max(s._dirtyBlockTo, block + 1);
            var byteOffset = s.Layout.AddressOf(attribute, block * blockSize, s._elementCapacity);
            return MemoryMarshal.Cast<byte, TField>(s._bytes.AsSpan(byteOffset, blockSize * sizeof(TField)));
        }

        public void Dispose()
        {
            var s = Interlocked.Exchange(ref _stream, null);
            if (s is not null) Monitor.Exit(s.Backing);
        }

        private static void ValidateRange(int start, int count, int capacity)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(start);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(start + count, capacity, nameof(count));
        }

        private static void ValidateAttribute<TField>(VertexBufferLayout layout, int attribute) where TField : unmanaged
        {
            if ((uint)attribute >= (uint)layout.GetElements().Count)
                throw new ArgumentOutOfRangeException(nameof(attribute));
            var expected = layout.AttributeSize(attribute);
            if (sizeof(TField) != expected)
                throw new ArgumentException(
                    $"Field type {typeof(TField).Name} ({sizeof(TField)} bytes) does not match attribute {attribute} ({expected} bytes).");
        }
    }
}
