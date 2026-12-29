using System.Buffers.Binary;
using System.IO.Compression;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     Indexed random-access store for <c>chunks.snx.bin</c> v2 (per-chunk Brotli blocks + coordinate directory)
///     with automatic backward-compatible reading of v1 whole-stream Brotli chunk files. Enables streaming chunks
///     around the camera for worlds exceeding <see cref="Level.MaxChunks" />.
/// </summary>
public sealed class LevelChunkStore : IDisposable
{
    public const uint Magic = 0x564C5853u; // "SXLV" little-endian
    public const uint Version1 = 1u;
    public const uint Version2 = 2u;

    private readonly record struct ChunkEntry(ulong Offset, uint CompressedLength);

    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private readonly Lock _readLock = new();
    private readonly Dictionary<Vector2i, ChunkEntry> _directory = [];

    private LevelChunkStore(Stream stream, bool ownsStream)
    {
        _stream = stream;
        _ownsStream = ownsStream;
    }

    public int TotalChunkCount => _directory.Count;
    public IEnumerable<Vector2i> Coords => _directory.Keys;

    /// <summary>Writes <paramref name="chunks" /> in v2 indexed per-chunk compressed format.</summary>
    public static void WriteV2(Stream stream, IReadOnlyList<LevelChunk> chunks)
    {
        var startPos = stream.Position;
        // 20-byte v2 header: magic (4), version (4), count (4), directoryOffset (8).
        Span<byte> header = stackalloc byte[20];
        stream.Write(header);

        var dir = new List<(Vector2i Coord, ulong Offset, uint CompLen)>(chunks.Count);
        var chunkBody = new byte[LevelChunk.ByteSize];
        using var compMs = new MemoryStream(LevelChunk.ByteSize);

        foreach (var chunk in chunks)
        {
            var hSpan = chunk.HeightDelta;
            var sSpan = chunk.Surface;
            for (var i = 0; i < LevelChunk.SampleCount; i++)
                BinaryPrimitives.WriteSingleLittleEndian(chunkBody.AsSpan(i * 4, 4), hSpan[i]);
            var surfOffset = LevelChunk.SampleCount * 4;
            for (var i = 0; i < LevelChunk.SampleCount; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(chunkBody.AsSpan(surfOffset + i * 4, 4), sSpan[i]);

            compMs.SetLength(0);
            using (var brotli = new BrotliStream(compMs, CompressionLevel.Fastest, leaveOpen: true))
                brotli.Write(chunkBody);

            var offset = (ulong)(stream.Position - startPos);
            var compLen = (uint)compMs.Length;
            stream.Write(compMs.GetBuffer(), 0, (int)compLen);
            dir.Add((chunk.Coord, offset, compLen));
        }

        var dirOffset = (ulong)(stream.Position - startPos);
        Span<byte> entryBuf = stackalloc byte[20];
        foreach (var (coord, offset, compLen) in dir)
        {
            BinaryPrimitives.WriteInt32LittleEndian(entryBuf[0..4], coord.X);
            BinaryPrimitives.WriteInt32LittleEndian(entryBuf[4..8], coord.Y);
            BinaryPrimitives.WriteUInt64LittleEndian(entryBuf[8..16], offset);
            BinaryPrimitives.WriteUInt32LittleEndian(entryBuf[16..20], compLen);
            stream.Write(entryBuf);
        }

        var endPos = stream.Position;
        stream.Position = startPos;
        BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], Version2);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..12], dir.Count);
        BinaryPrimitives.WriteUInt64LittleEndian(header[12..20], dirOffset);
        stream.Write(header);
        stream.Position = endPos;
    }

    /// <summary>Opens a v2 indexed chunk file for random-access streaming. Returns null if the file is legacy v1.</summary>
    public static LevelChunkStore? TryOpenV2(string filePath)
    {
        var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var store = TryOpenV2(fs, ownsStream: true);
        if (store is null) fs.Dispose();
        return store;
    }

    /// <summary>Opens a v2 indexed chunk stream for random-access streaming. Returns null if the stream is legacy v1.</summary>
    public static LevelChunkStore? TryOpenV2(Stream stream, bool ownsStream = false)
    {
        if (!stream.CanSeek || stream.Length < 20) return null;
        stream.Position = 0;
        Span<byte> header = stackalloc byte[20];
        stream.ReadExactly(header);
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]);
        var version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
        if (magic != Magic || version != Version2)
        {
            stream.Position = 0;
            return null;
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(header[8..12]);
        var dirOffset = BinaryPrimitives.ReadUInt64LittleEndian(header[12..20]);
        if (count < 0 || (long)dirOffset > stream.Length || (long)dirOffset + count * 20L > stream.Length)
            throw new InvalidDataException("Corrupt chunks.snx.bin v2 directory header.");

        var store = new LevelChunkStore(stream, ownsStream);
        stream.Position = (long)dirOffset;
        Span<byte> entryBuf = stackalloc byte[20];
        for (var i = 0; i < count; i++)
        {
            stream.ReadExactly(entryBuf);
            var cx = BinaryPrimitives.ReadInt32LittleEndian(entryBuf[0..4]);
            var cz = BinaryPrimitives.ReadInt32LittleEndian(entryBuf[4..8]);
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(entryBuf[8..16]);
            var compLen = BinaryPrimitives.ReadUInt32LittleEndian(entryBuf[16..20]);
            var coord = new Vector2i(cx, cz);
            if (!store._directory.TryAdd(coord, new ChunkEntry(offset, compLen)))
                throw new InvalidDataException($"Duplicate chunk coordinate ({cx}, {cz}) in chunks.snx.bin v2.");
            if ((long)(offset + compLen) > (long)dirOffset)
                throw new InvalidDataException($"Chunk ({cx}, {cz}) data extends past directory.");
        }
        return store;
    }

    public bool Contains(Vector2i coord) => _directory.ContainsKey(coord);

    /// <summary>Reads and validates a single chunk from the v2 store on demand.</summary>
    public LevelChunk? TryReadChunk(Vector2i coord, Level level)
    {
        if (!_directory.TryGetValue(coord, out var entry)) return null;
        if (!level.CanEditChunk(coord))
            throw new InvalidDataException($"Chunk ({coord.X}, {coord.Y}) is outside level bounds.");

        var comp = new byte[entry.CompressedLength];
        lock (_readLock)
        {
            _stream.Position = (long)entry.Offset;
            _stream.ReadExactly(comp);
        }

        var raw = new byte[LevelChunk.ByteSize];
        using (var ms = new MemoryStream(comp))
        using (var brotli = new BrotliStream(ms, CompressionMode.Decompress, leaveOpen: false))
            brotli.ReadExactly(raw);

        return DecodeChunk(coord, raw, level);
    }

    /// <summary>Reads every chunk in this v2 store (validated against <paramref name="level" />).</summary>
    public List<LevelChunk> ReadAll(Level level)
    {
        if (_directory.Count > Level.MaxChunks)
            throw new InvalidDataException($"Chunk count {_directory.Count} exceeds single-load limit {Level.MaxChunks}; use StreamInto.");
        var result = new List<LevelChunk>(_directory.Count);
        foreach (var coord in _directory.Keys)
            if (TryReadChunk(coord, level) is { } chunk)
                result.Add(chunk);
        return result;
    }

    /// <summary>
    ///     Streams chunks within <paramref name="loadRadiusMeters" /> of <paramref name="centerXZ" /> into
    ///     <paramref name="level" /> and unloads untouched chunks outside <paramref name="unloadRadiusMeters" />.
    /// </summary>
    public int StreamInto(Level level, Vector2 centerXZ, float loadRadiusMeters, float unloadRadiusMeters)
    {
        var minCx = LevelChunk.FloorDiv32((int)MathF.Floor(centerXZ.X - loadRadiusMeters));
        var maxCx = LevelChunk.FloorDiv32((int)MathF.Floor(centerXZ.X + loadRadiusMeters));
        var minCz = LevelChunk.FloorDiv32((int)MathF.Floor(centerXZ.Y - loadRadiusMeters));
        var maxCz = LevelChunk.FloorDiv32((int)MathF.Floor(centerXZ.Y + loadRadiusMeters));

        var loadRadiusWithChunk = loadRadiusMeters + LevelChunk.Side * 0.71f;
        var loadSq = loadRadiusWithChunk * loadRadiusWithChunk;
        var loaded = 0;
        for (var cz = minCz; cz <= maxCz; cz++)
        for (var cx = minCx; cx <= maxCx; cx++)
        {
            var coord = new Vector2i(cx, cz);
            var cCenter = new Vector2((cx + 0.5f) * LevelChunk.Side, (cz + 0.5f) * LevelChunk.Side);
            if ((cCenter - centerXZ).LengthSquared > loadSq) continue;
            if (level.TryGetChunkUnder(coord) is not null) continue;
            if (TryReadChunk(coord, level) is { } chunk && level.TrySetChunkUnder(coord, chunk))
                loaded++;
        }

        if (unloadRadiusMeters > loadRadiusMeters)
        {
            var unloadSq = unloadRadiusMeters * unloadRadiusMeters;
            var toUnload = new List<Vector2i>();
            foreach (var chunk in level.Chunks)
            {
                var cCenter = new Vector2((chunk.Coord.X + 0.5f) * LevelChunk.Side, (chunk.Coord.Y + 0.5f) * LevelChunk.Side);
                if ((cCenter - centerXZ).LengthSquared > unloadSq && _directory.ContainsKey(chunk.Coord))
                    toUnload.Add(chunk.Coord);
            }
            foreach (var coord in toUnload)
                level.TrySetChunkUnder(coord, null);
        }
        return loaded;
    }

    /// <summary>Reads all chunks from either a v2 indexed stream or a legacy v1 whole-stream Brotli chunk stream.</summary>
    public static List<LevelChunk> ReadAllFromStream(Stream stream, Level level, string sourceName)
    {
        try
        {
            if (stream.CanSeek)
            {
                using var v2 = TryOpenV2(stream, ownsStream: false);
                if (v2 is not null) return v2.ReadAll(level);
                stream.Position = 0;
            }

            // Legacy v1: entire file is one Brotli stream starting with SXLV header.
            using var brotli = new BrotliStream(stream, CompressionMode.Decompress, leaveOpen: true);
            Span<byte> header = stackalloc byte[12];
            ReadExact(brotli, header, $"{sourceName} header");

            var magic = BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]);
            if (magic != Magic)
                throw new InvalidDataException($"Invalid {sourceName} magic 0x{magic:X8}.");

            var version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            if (version != Version1)
                throw new InvalidDataException($"Unsupported {sourceName} version {version}.");

            var chunkCount = BinaryPrimitives.ReadInt32LittleEndian(header[8..12]);
            if (chunkCount < 0 || chunkCount > Level.MaxChunks)
                throw new InvalidDataException($"Invalid chunk count {chunkCount} (allowed 0..{Level.MaxChunks}).");

            var chunks = new List<LevelChunk>(chunkCount);
            var seen = new HashSet<Vector2i>(chunkCount);
            Span<byte> chunkHeader = stackalloc byte[8];
            var chunkBody = new byte[LevelChunk.ByteSize];

            for (var c = 0; c < chunkCount; c++)
            {
                ReadExact(brotli, chunkHeader, $"chunk {c} header");
                var coord = new Vector2i(
                    BinaryPrimitives.ReadInt32LittleEndian(chunkHeader[0..4]),
                    BinaryPrimitives.ReadInt32LittleEndian(chunkHeader[4..8]));
                if (!seen.Add(coord))
                    throw new InvalidDataException($"Duplicate chunk coordinate ({coord.X}, {coord.Y}) in {sourceName}.");
                if (!level.CanEditChunk(coord))
                    throw new InvalidDataException($"Chunk ({coord.X}, {coord.Y}) is outside level bounds.");

                ReadExact(brotli, chunkBody, $"chunk ({coord.X}, {coord.Y}) data");
                chunks.Add(DecodeChunk(coord, chunkBody, level));
            }

            Span<byte> extra = stackalloc byte[1];
            if (brotli.Read(extra) != 0)
                throw new InvalidDataException($"Unexpected trailing bytes in {sourceName}.");

            return chunks;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException)
        {
            throw new InvalidDataException($"Corrupt {sourceName}: {ex.Message}", ex);
        }
    }

    internal static LevelChunk DecodeChunk(Vector2i coord, ReadOnlySpan<byte> body, Level level)
    {
        var heights = new float[LevelChunk.SampleCount];
        var surfaces = new uint[LevelChunk.SampleCount];
        for (var i = 0; i < LevelChunk.SampleCount; i++)
        {
            var h = BinaryPrimitives.ReadSingleLittleEndian(body.Slice(i * 4, 4));
            if (!float.IsFinite(h))
                throw new InvalidDataException($"Non-finite height {h} in chunk ({coord.X}, {coord.Y}) sample {i}.");
            heights[i] = h;
        }

        var surfOffset = LevelChunk.SampleCount * 4;
        for (var i = 0; i < LevelChunk.SampleCount; i++)
        {
            var packed = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(surfOffset + i * 4, 4));
            if (packed != 0u)
            {
                var (matA, matB, blendB, cover) = LevelChunk.UnpackSurface(packed);
                if (cover > 0)
                {
                    if (!level.Materials.Contains(matA))
                        throw new InvalidDataException($"Unknown material ID {matA} in chunk ({coord.X}, {coord.Y}) sample {i}.");
                    if (blendB > 0 && !level.Materials.Contains(matB))
                        throw new InvalidDataException($"Unknown material ID {matB} in chunk ({coord.X}, {coord.Y}) sample {i}.");
                }
            }
            surfaces[i] = packed;
        }
        return new LevelChunk(coord, heights, surfaces, 1);
    }

    private static void ReadExact(Stream stream, Span<byte> buffer, string what)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer[offset..]);
            if (read == 0)
                throw new InvalidDataException($"Unexpected end of stream while reading {what}.");
            offset += read;
        }
    }

    public void Dispose()
    {
        if (_ownsStream) _stream.Dispose();
    }
}
