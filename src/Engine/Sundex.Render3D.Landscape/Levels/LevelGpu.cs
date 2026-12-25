using System.Numerics;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     GPU mirror of a <see cref="Level" />: one storage buffer (binding 21) containing the header, the
///     <see cref="Level.Ground" /> samples, open-addressed chunk hash table, exclusion and water boxes and 9 KiB chunk
///     records, plus the 32 KiB 256-entry <see cref="SurfaceMaterialGpu" /> table (binding 22). Copies only what changed for
///     as long as it fits.
/// </summary>
public sealed class LevelGpu : IDisposable
{
    public const int LevelBinding = 21;
    public const int MaterialTableBinding = 22;

    private const int HeaderWords = 40;
    private const int HashEntryWords = 4;
    private const int ChunkWords = LevelChunk.SampleCount * 2 + LevelChunk.SampleCount / 4; // heights, surfaces and a byte of clearing each
    private const int ChunkBytes = ChunkWords * sizeof(uint);
    private const int ExclusionWords = 8; // 8 floats = 32 bytes (VegetationExclusion)
    private const int ExclusionBytes = ExclusionWords * sizeof(uint);
    private const uint EmptySlot = 0xFFFFFFFFu;
    private const BufferUsage LevelBufferUsage = BufferUsage.Storage;

    private GpuOnlyBuffer _levelBuffer;
    private GpuBuffer<byte>? _staging;
    private readonly GpuBuffer<SurfaceMaterialGpu> _materialBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly SurfaceMaterialGpu[] _materialScratch = new SurfaceMaterialGpu[SurfaceMaterialTable.Capacity];

    // The hash table as it is in the buffer. A chunk that went leaves its entry there, for no place there is, so that others
    // that were put after it are still found.
    private uint[] _hash = new uint[16 * HashEntryWords];
    private int _usedEntries;
    private bool _rehashed;
    private readonly Dictionary<Vector2i, int> _slots = [];
    private readonly Stack<int> _freeSlots = [];
    private int _nextSlot;
    private readonly HashSet<Vector2i> _dirtyCoords = [];
    private readonly List<(int From, int To, int Bytes)> _copies = [];
    private readonly List<int> _changedEntries = [];
    private readonly List<LevelChunk> _chunks = [];
    private byte[] _data = [];

    private Level? _boundLevel;
    private int _slotCapacity = 1;
    private int _exclusionCapacity;
    private int _waterCapacity;
    private RealGround? _uploadedGround;
    private long _uploadedMaterialRev = -1;
    private long _uploadedStructureRev = -1;
    private long _uploadedExclusionRev = -1;
    private long _uploadedWaterBoxRev = -1;
    private bool _defaultUploaded;

    private int HashCapacity => _hash.Length / HashEntryWords;

    /// <summary>Resolves bindless texture indices (+1, 0 = none) for <see cref="SurfaceMaterialVariant.Textured" /> materials.</summary>
    public Func<SurfaceMaterial, (uint AlbedoTexIdx, uint NormalTexIdx, uint OrmTexIdx, uint HeightTexIdx)>? MaterialTextureResolver { get; set; }

    public LevelGpu()
    {
        ClearSlots();
        var initialBytes = ComputeBufferBytes(HashCapacity, _slotCapacity);
        _levelBuffer = new GpuOnlyBuffer(LevelBufferUsage, initialBytes);

        // Pre-populate built-in materials so binding 22 is valid even before the first Sync.
        new SurfaceMaterialTable().FillGpuBuffer(_materialScratch);
        _materialBuffer.SetData(_materialScratch);
    }

    public GpuOnlyBuffer LevelBuffer => _levelBuffer;
    public GpuBuffer<SurfaceMaterialGpu> MaterialBuffer => _materialBuffer;

    /// <summary>Binds the level storage buffer (21) and material table buffer (22) on <paramref name="cmd" />.</summary>
    /// <summary>Binds the material table alone.</summary>
    internal void BindMaterials(ICommandList cmd) =>
        cmd.SetStorageBuffer(MaterialTableBinding, _materialBuffer, writable: false);

    public void Bind(ICommandList cmd)
    {
        cmd.SetStorageBuffer(LevelBinding, _levelBuffer, writable: false);
        cmd.SetStorageBuffer(MaterialTableBinding, _materialBuffer, writable: false);
    }

    /// <summary>Syncs header, hash table, dirty chunks, and material table to the GPU before shaders sample them.</summary>
    public void Sync(ICommandList cmd, Level? level, int fallbackSeed, int view = 0)
    {
        if (level is null)
        {
            if (!_defaultUploaded || _boundLevel is not null)
            {
                _boundLevel = null;
                UploadDefaultForestHeader(cmd, fallbackSeed);
                new SurfaceMaterialTable().FillGpuBuffer(_materialScratch);
                _materialBuffer.SetData(_materialScratch);
                _defaultUploaded = true;
            }
            return;
        }

        _defaultUploaded = false;
        var levelSwitched = !ReferenceEquals(_boundLevel, level);
        _boundLevel = level;

        var matRev = level.MaterialRevision;
        if (levelSwitched || matRev != _uploadedMaterialRev)
        {
            level.Materials.FillGpuBuffer(_materialScratch, MaterialTextureResolver);
            _materialBuffer.SetData(_materialScratch);
            _uploadedMaterialRev = matRev;
        }

        // Before the chunks, as taking up changed water marks them.
        var water = level.WaterForGpu(view);
        var waterRev = level.WaterBoxRevision;
        var exclusions = level.ActiveExclusions;
        var exclusionRev = level.ExclusionRevision;
        var full = level.DrainGpuDirty(_dirtyCoords, view) || levelSwitched || level.StructureRevision != _uploadedStructureRev ||
                   exclusions.Length > _exclusionCapacity || water.Words.Length > _waterCapacity;
        if (full || !TryUploadChanges(cmd, level, exclusions, water,
                exclusionRev != _uploadedExclusionRev || waterRev != _uploadedWaterBoxRev))
        {
            UploadFullLevel(cmd, level, exclusions, water);
            _uploadedStructureRev = level.StructureRevision;
        }
        (_uploadedExclusionRev, _uploadedWaterBoxRev) = (exclusionRev, waterRev);
    }

    // Copies the chunks and boxes that changed, or gives false when they don't fit.
    private bool TryUploadChanges(ICommandList cmd, Level level, ReadOnlySpan<VegetationExclusion> exclusions, WaterGpuGrid water,
        bool boxesChanged)
    {
        if (_dirtyCoords.Count == 0 && !boxesChanged) return true;

        // Free what went first, so that there's room for what came.
        var changedEntries = _changedEntries;
        changedEntries.Clear();
        _rehashed = false;
        foreach (var coord in _dirtyCoords)
            if (level.TryGetLoadedChunk(coord) is null or { IsEmpty: true, Clearing: null } && _slots.Remove(coord, out var slot))
            {
                var entry = FindEntry(coord);
                (_hash[entry], _hash[entry + 1]) = (NoPlace, NoPlace);
                _freeSlots.Push(slot);
                changedEntries.Add(entry);
            }

        var needed = HeaderBytes + _dirtyCoords.Count * ChunkBytes + _hash.Length * sizeof(uint) + exclusions.Length * ExclusionBytes +
                     water.Words.Length * sizeof(uint);
        Reserve(needed);
        _copies.Clear();
        var length = HeaderBytes;
        var chunkBase = ChunkBase(level.Ground) * sizeof(uint);
        foreach (var coord in _dirtyCoords)
        {
            if (level.TryGetLoadedChunk(coord) is not { } chunk || chunk is { IsEmpty: true, Clearing: null }) continue;
            if (!_slots.TryGetValue(coord, out var slot))
            {
                if (!TryAdd(coord, out slot, out var entry)) return false;
                changedEntries.Add(entry);
            }
            PackChunkBytes(chunk, _data.AsSpan(length, ChunkBytes));
            Copy(ChunkBytes, chunkBase + slot * ChunkBytes);
        }

        var hashBase = (HeaderWords + GroundWords(level.Ground)) * sizeof(uint);
        if (_rehashed || changedEntries.Count > 64) Append(MemoryMarshal.AsBytes(_hash.AsSpan()), hashBase);
        else
            foreach (var entry in changedEntries)
                Append(MemoryMarshal.AsBytes(_hash.AsSpan(entry, HashEntryWords)), hashBase + entry * sizeof(uint));
        if (boxesChanged)
        {
            Append(MemoryMarshal.AsBytes(exclusions), ExclusionBase(level.Ground) * sizeof(uint));
            Append(MemoryMarshal.AsBytes(water.Words.AsSpan()), WaterBase(level.Ground) * sizeof(uint));
        }
        WriteHeader(MemoryMarshal.Cast<byte, uint>(_data.AsSpan(0, HeaderBytes)), level, exclusions.Length, water);
        _copies.Add((0, 0, HeaderBytes));
        _staging ??= new GpuBuffer<byte>(BufferUsage.Storage) { Placement = MemoryPlacement.Host };
        _staging.SetData(_data.AsSpan(0, length));
        foreach (var (from, to, bytes) in _copies) cmd.CopyBuffer(_staging, from, _levelBuffer, to, bytes);
        return true;

        void Append(ReadOnlySpan<byte> bytes, int to)
        {
            if (bytes.IsEmpty) return;
            bytes.CopyTo(_data.AsSpan(length));
            Copy(bytes.Length, to);
        }

        void Copy(int bytes, int to)
        {
            _copies.Add((length, to, bytes));
            length += bytes;
        }
    }

    private void Reserve(int bytes)
    {
        if (_data.Length < bytes) _data = new byte[Math.Max(bytes, Math.Min(_data.Length * 2L, Array.MaxLength))];
    }

    // No chunk is this far out.
    private const uint NoPlace = 0x80000000u;

    private const int HeaderBytes = HeaderWords * sizeof(uint);

    private int ExclusionBase(RealGround? ground) => HeaderWords + GroundWords(ground) + _hash.Length;
    private int WaterBase(RealGround? ground) => ExclusionBase(ground) + _exclusionCapacity * ExclusionWords;
    private int ChunkBase(RealGround? ground) => WaterBase(ground) + _waterCapacity;

    // The first word of a chunk's entry in the hash table, or of the free one where it would go.
    private int FindEntry(Vector2i coord)
    {
        var mask = HashCapacity - 1;
        var bucket = (int)(HashChunkCoord(coord.X, coord.Y) & (uint)mask);
        while (_hash[bucket * HashEntryWords + 2] != EmptySlot &&
               (_hash[bucket * HashEntryWords] != unchecked((uint)coord.X) || _hash[bucket * HashEntryWords + 1] != unchecked((uint)coord.Y)))
            bucket = (bucket + 1) & mask;
        return bucket * HashEntryWords;
    }

    // Finds a slot for a chunk that has none, unless the buffer is full.
    private bool TryAdd(Vector2i coord, out int slot, out int entry)
    {
        entry = 0;
        if (!_freeSlots.TryPop(out slot))
        {
            if (_nextSlot >= _slotCapacity) return false;
            slot = _nextSlot++;
        }
        if ((_usedEntries + 1) * 2 > HashCapacity)
        {
            // Mostly of chunks that went. There's room for three times as many as there are slots.
            ClearHash();
            foreach (var (at, there) in _slots) Put(at, there);
            _rehashed = true;
        }
        entry = Put(coord, slot);
        _slots[coord] = slot;
        return true;
    }

    private int Put(Vector2i coord, int slot)
    {
        _usedEntries++;
        var entry = FindEntry(coord);
        (_hash[entry], _hash[entry + 1], _hash[entry + 2]) = (unchecked((uint)coord.X), unchecked((uint)coord.Y), (uint)slot);
        return entry;
    }

    private void ClearSlots()
    {
        _slots.Clear();
        _freeSlots.Clear();
        _nextSlot = 0;
        ClearHash();
    }

    private void ClearHash()
    {
        _usedEntries = 0;
        for (var i = 0; i < _hash.Length; i += HashEntryWords)
            (_hash[i], _hash[i + 1], _hash[i + 2], _hash[i + 3]) = (0u, 0u, EmptySlot, 0u);
    }

    private void UploadDefaultForestHeader(ICommandList cmd, int seed)
    {
        ClearSlots();
        var words = new uint[HeaderWords + _hash.Length];
        WriteHeader(words, new Level { Seed = seed }, 0, null);
        _hash.CopyTo(words, HeaderWords);
        _uploadedGround = null; // its samples were where the hash table is now

        var bytes = MemoryMarshal.AsBytes(words.AsSpan());
        _staging ??= new GpuBuffer<byte>(BufferUsage.Storage) { Placement = MemoryPlacement.Host };
        _staging.SetData(bytes);
        cmd.CopyBuffer(_staging, 0, _levelBuffer, 0, bytes.Length);
    }

    private void UploadFullLevel(ICommandList cmd, Level level, ReadOnlySpan<VegetationExclusion> exclusions, WaterGpuGrid water)
    {
        var chunks = _chunks;
        chunks.Clear();
        foreach (var chunk in level.LoadedChunks)
            if (!chunk.IsEmpty || chunk.Clearing is not null) chunks.Add(chunk);

        // Room for more chunks, as a new one often follows another, and for those that splines pass as the camera moves.
        var expected = Math.Max(chunks.Count, level.ComposedCapacity + level.ChunkCount);
        _slotCapacity = Math.Max(1, chunks.Count >= _slotCapacity ? expected + chunks.Count / 2 : Math.Max(_slotCapacity, expected));
        var hashCapacity = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, _slotCapacity * 3));
        if (hashCapacity != HashCapacity) _hash = new uint[hashCapacity * HashEntryWords];
        if (exclusions.Length > _exclusionCapacity) _exclusionCapacity = exclusions.Length * 3 / 2 + 16;
        if (water.Words.Length > _waterCapacity) _waterCapacity = water.Words.Length * 3 / 2 + 16;
        ClearSlots();

        // The ground's samples don't change with the chunks, so they stay in the buffer until it grows.
        var ground = level.Ground;
        var groundWords = GroundWords(ground);
        var chunkBase = ChunkBase(ground);
        var neededBytes = (chunkBase + _slotCapacity * ChunkWords) * sizeof(uint);
        if (neededBytes > _levelBuffer.Capacity)
        {
            _levelBuffer.Dispose();
            _levelBuffer = new GpuOnlyBuffer(LevelBufferUsage, neededBytes);
            _uploadedGround = null;
        }

        // The header, then what follows the ground in the buffer.
        var restWords = chunkBase - HeaderWords - groundWords;
        var length = HeaderBytes + restWords * sizeof(uint) + chunks.Count * ChunkBytes;
        Reserve(length);
        var data = _data.AsSpan(0, length);
        data.Clear();
        var rest = data[HeaderBytes..];
        foreach (var chunk in chunks)
        {
            TryAdd(chunk.Coord, out var slot, out _);
            PackChunkBytes(chunk, rest.Slice(restWords * sizeof(uint) + slot * ChunkBytes, ChunkBytes));
        }
        chunks.Clear();
        WriteHeader(MemoryMarshal.Cast<byte, uint>(data[..HeaderBytes]), level, exclusions.Length, water);
        MemoryMarshal.AsBytes(_hash.AsSpan()).CopyTo(rest);
        MemoryMarshal.AsBytes(exclusions).CopyTo(rest[((ExclusionBase(ground) - HeaderWords - groundWords) * sizeof(uint))..]);
        MemoryMarshal.AsBytes(water.Words.AsSpan()).CopyTo(rest[((WaterBase(ground) - HeaderWords - groundWords) * sizeof(uint))..]);

        _staging ??= new GpuBuffer<byte>(BufferUsage.Storage) { Placement = MemoryPlacement.Host };
        _staging.SetData(data);
        cmd.CopyBuffer(_staging, 0, _levelBuffer, 0, HeaderBytes);
        cmd.CopyBuffer(_staging, HeaderBytes, _levelBuffer, (HeaderWords + groundWords) * sizeof(uint), rest.Length);
        if (ground is not null && !ReferenceEquals(ground, _uploadedGround))
        {
            using var samples = new GpuBuffer<uint>(BufferUsage.Storage) { Placement = MemoryPlacement.Host };
            samples.SetData(ground.Samples);
            cmd.CopyBuffer(samples, 0, _levelBuffer, HeaderBytes, groundWords * sizeof(uint));
        }
        _uploadedGround = ground;
    }

    private void WriteHeader(Span<uint> words, Level level, int exclusionCount, WaterGpuGrid? water)
    {
        var (bounds, ground) = (level.Bounds, level.Ground);
        words[0] = (uint)level.Generator;
        words[1] = (uint)level.Outside;
        words[2] = bounds.HasValue ? 1u : 0u;
        words[3] = (uint)_slots.Count;
        words[4] = unchecked((uint)(bounds?.MinChunk.X ?? 0));
        words[5] = unchecked((uint)(bounds?.MinChunk.Y ?? 0));
        words[6] = unchecked((uint)(bounds?.MaxChunk.X ?? 0));
        words[7] = unchecked((uint)(bounds?.MaxChunk.Y ?? 0));
        words[8] = (uint)(HashCapacity - 1);
        words[9] = (uint)(HeaderWords + GroundWords(ground));
        words[10] = (uint)ChunkBase(ground);
        words[11] = unchecked((uint)level.Seed);
        words[12] = (uint)ExclusionBase(ground);
        words[13] = (uint)exclusionCount;
        words[14] = (uint)WaterBase(ground);
        words[15] = water is null ? 0u : (uint)(water.OceanCount + water.Boxes.Count);
        words[16] = BitConverter.SingleToUInt32Bits(level.TreeLine);
        words[17] = BitConverter.SingleToUInt32Bits(level.SnowLine);
        words[18..HeaderWords].Clear();
        if (water is not null)
        {
            words[34] = BitConverter.SingleToUInt32Bits(water.Origin.X);
            words[35] = BitConverter.SingleToUInt32Bits(water.Origin.Y);
            words[36] = BitConverter.SingleToUInt32Bits(1f / water.CellSize);
            words[37] = (uint)water.Side;
            words[38] = (uint)water.OceanCount;
            words[39] = (uint)(WaterBase(ground) + water.BoxesAt);
        }
        words[33] = level.Stamps.Count > 0 && _slots.Count > 0 ? 1u : 0u;
        if (ground is null) return;
        words[18] = HeaderWords;
        words[19] = (uint)ground.Width;
        words[20] = (uint)ground.Depth;
        words[21] = ground.HasForest ? 1u : 0u;
        ReadOnlySpan<float> floats =
        [
            ground.Origin.X, ground.Origin.Y, ground.InnerMin.X, ground.InnerMin.Y, ground.InnerMax.X, ground.InnerMax.Y,
            ground.InvSpacing, ground.Margin, ground.MinHeight, ground.HeightStep, ground.Lift
        ];
        MemoryMarshal.Cast<float, uint>(floats).CopyTo(words[22..]);
    }

    private static int GroundWords(RealGround? ground) => ground is null ? 0 : ground.Samples.Length;

    private static void PackChunkBytes(LevelChunk chunk, Span<byte> dest)
    {
        var heightBytes = MemoryMarshal.AsBytes(chunk.HeightDelta);
        var surfBytes = MemoryMarshal.AsBytes(chunk.Surface);
        heightBytes.CopyTo(dest[..heightBytes.Length]);
        surfBytes.CopyTo(dest.Slice(heightBytes.Length, surfBytes.Length));
        var clearing = dest.Slice(heightBytes.Length + surfBytes.Length, LevelChunk.SampleCount);
        if (chunk.Clearing is { } edges) edges.CopyTo(clearing);
        else clearing.Fill(byte.MaxValue);
    }

    private static int ComputeBufferBytes(int hashCapacity, int slotCapacity) =>
        (HeaderWords + hashCapacity * HashEntryWords + slotCapacity * ChunkWords) * sizeof(uint);

    public static uint HashChunkCoord(int cx, int cz)
    {
        unchecked
        {
            var h = (uint)cx * 374761393u + (uint)cz * 668265263u;
            h = (h ^ (h >> 13)) * 1274126177u;
            return h ^ (h >> 16);
        }
    }

    public void Dispose()
    {
        _levelBuffer.Dispose();
        _staging?.Dispose();
        _materialBuffer.Dispose();
    }
}
