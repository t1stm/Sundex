using System.Numerics;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     GPU mirror of a <see cref="Level" />: one storage buffer (binding 21) containing the header, open-addressed
///     chunk hash table, and 8 KiB chunk records, plus the 32 KiB 256-entry <see cref="SurfaceMaterialGpu" /> table
///     (binding 22). Uploads only modified chunks via a staging copy when slots already exist.
/// </summary>
public sealed class LevelGpu : IDisposable
{
    public const int LevelBinding = 21;
    public const int MaterialTableBinding = 22;

    private const int HeaderWords = 16;
    private const int HashEntryWords = 4;
    private const int ChunkWords = LevelChunk.SampleCount * 2; // 1024 float + 1024 uint = 2048 uints = 8192 bytes
    private const int ChunkBytes = ChunkWords * sizeof(uint);
    private const int ExclusionWords = 8; // 8 floats = 32 bytes (VegetationExclusion)
    private const int ExclusionBytes = ExclusionWords * sizeof(uint);
    private const int WaterBoxWords = 8; // 8 uint/float words = 32 bytes (WaterGpuBox)
    private const int WaterBoxBytes = WaterBoxWords * sizeof(uint);
    private const uint EmptySlot = 0xFFFFFFFFu;
    private const BufferUsage LevelBufferUsage = BufferUsage.Storage;

    private GpuOnlyBuffer _levelBuffer;
    private GpuBuffer<byte>? _staging;
    private readonly GpuBuffer<SurfaceMaterialGpu> _materialBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly SurfaceMaterialGpu[] _materialScratch = new SurfaceMaterialGpu[SurfaceMaterialTable.Capacity];

    private readonly Dictionary<Vector2i, int> _coordToSlot = [];
    private readonly HashSet<Vector2i> _dirtyCoords = [];

    private Level? _boundLevel;
    private int _hashCapacity = 16;
    private int _slotCapacity = 1;
    private long _uploadedMaterialRev = -1;
    private long _uploadedStructureRev = -1;
    private long _uploadedExclusionRev = -1;
    private long _uploadedWaterBoxRev = -1;
    private int _uploadedWaterOffsetBytes;
    private int _uploadedWaterCount = -1;
    private bool _defaultUploaded;

    /// <summary>Resolves bindless texture indices (+1, 0 = none) for <see cref="SurfaceMaterialVariant.Textured" /> materials.</summary>
    public Func<SurfaceMaterial, (uint AlbedoTexIdx, uint NormalTexIdx, uint OrmTexIdx)>? MaterialTextureResolver { get; set; }

    public LevelGpu()
    {
        var initialBytes = ComputeBufferBytes(_hashCapacity, _slotCapacity);
        _levelBuffer = new GpuOnlyBuffer(LevelBufferUsage, initialBytes);

        // Pre-populate built-in materials so binding 22 is valid even before the first Sync.
        new SurfaceMaterialTable().FillGpuBuffer(_materialScratch);
        _materialBuffer.SetData(_materialScratch);
    }

    public GpuOnlyBuffer LevelBuffer => _levelBuffer;
    public GpuBuffer<SurfaceMaterialGpu> MaterialBuffer => _materialBuffer;

    /// <summary>Binds the level storage buffer (21) and material table buffer (22) on <paramref name="cmd" />.</summary>
    public void Bind(ICommandList cmd)
    {
        cmd.SetStorageBuffer(LevelBinding, _levelBuffer, writable: false);
        cmd.SetStorageBuffer(MaterialTableBinding, _materialBuffer, writable: false);
    }

    /// <summary>Syncs header, hash table, dirty chunks, and material table to the GPU before shaders sample them.</summary>
    public void Sync(ICommandList cmd, Level? level, int fallbackSeed)
    {
        if (level is null)
        {
            if (!_defaultUploaded || _boundLevel is not null)
            {
                _boundLevel = null;
                _coordToSlot.Clear();
                UploadDefaultForestHeader(cmd, fallbackSeed);
                new SurfaceMaterialTable().FillGpuBuffer(_materialScratch);
                _materialBuffer.SetData(_materialScratch);
                _defaultUploaded = true;
                _uploadedMaterialRev = -1;
                _uploadedStructureRev = -1;
                _uploadedExclusionRev = -1;
                _uploadedWaterBoxRev = -1;
                _uploadedWaterCount = -1;
                _uploadedWaterOffsetBytes = 0;
            }
            return;
        }

        _defaultUploaded = false;
        var levelSwitched = !ReferenceEquals(_boundLevel, level);
        if (levelSwitched)
        {
            _boundLevel = level;
            _coordToSlot.Clear();
            _uploadedMaterialRev = -1;
            _uploadedStructureRev = -1;
            _uploadedExclusionRev = -1;
            _uploadedWaterBoxRev = -1;
            _uploadedWaterCount = -1;
            _uploadedWaterOffsetBytes = 0;
        }

        var matRev = level.MaterialRevision;
        if (matRev != _uploadedMaterialRev)
        {
            level.Materials.FillGpuBuffer(_materialScratch, MaterialTextureResolver);
            _materialBuffer.SetData(_materialScratch);
            _uploadedMaterialRev = matRev;
        }

        var fullRebuild = level.DrainGpuDirty(_dirtyCoords)
                          || levelSwitched
                          || level.StructureRevision != _uploadedStructureRev
                          || level.ExclusionRevision != _uploadedExclusionRev;
        var waterBoxesChanged = level.WaterBoxRevision != _uploadedWaterBoxRev;
        if (!fullRebuild && waterBoxesChanged)
        {
            var waterBoxes = level.ActiveWaterBoxes;
            if (_dirtyCoords.Count == 0 && waterBoxes.Length == _uploadedWaterCount)
            {
                if (waterBoxes.Length > 0)
                {
                    var waterBytes = MemoryMarshal.AsBytes(waterBoxes);
                    _staging ??= new GpuBuffer<byte>(BufferUsage.Storage) { Placement = MemoryPlacement.Host };
                    _staging.SetData(waterBytes);
                    cmd.CopyBuffer(_staging, 0, _levelBuffer, _uploadedWaterOffsetBytes, waterBytes.Length);
                }
                _uploadedWaterBoxRev = level.WaterBoxRevision;
                return;
            }
            fullRebuild = true;
        }
        if (fullRebuild)
        {
            UploadFullLevel(cmd, level);
            _uploadedStructureRev = level.StructureRevision;
            _uploadedExclusionRev = level.ExclusionRevision;
            _uploadedWaterBoxRev = level.WaterBoxRevision;
            return;
        }

        if (_dirtyCoords.Count == 0)
            return;

        // Fast incremental path: all dirty chunks already have slots -> copy only those 8 KiB blocks!
        var anyMissing = false;
        foreach (var coord in _dirtyCoords)
        {
            if (!_coordToSlot.ContainsKey(coord))
            {
                anyMissing = true;
                break;
            }
        }
        if (anyMissing)
        {
            UploadFullLevel(cmd, level);
            return;
        }

        var stageBytes = _dirtyCoords.Count * ChunkBytes;
        var stagingData = new byte[stageBytes];
        var uploads = new (int SrcOffset, int DstOffset)[_dirtyCoords.Count];
        var dataOffsetBytes = (HeaderWords + _hashCapacity * HashEntryWords) * sizeof(uint);
        var idx = 0;

        foreach (var coord in _dirtyCoords)
        {
            var slot = _coordToSlot[coord];
            var chunk = level.TryGetChunk(coord);
            var srcOffset = idx * ChunkBytes;
            if (chunk is not null)
                PackChunkBytes(chunk, stagingData.AsSpan(srcOffset, ChunkBytes));
            uploads[idx] = (srcOffset, dataOffsetBytes + slot * ChunkBytes);
            idx++;
        }

        _staging ??= new GpuBuffer<byte>(BufferUsage.Storage) { Placement = MemoryPlacement.Host };
        _staging.SetData(stagingData);
        for (var i = 0; i < uploads.Length; i++)
            cmd.CopyBuffer(_staging, uploads[i].SrcOffset, _levelBuffer, uploads[i].DstOffset, ChunkBytes);
    }

    private void UploadDefaultForestHeader(ICommandList cmd, int seed)
    {
        var hashCap = _hashCapacity;
        var headerAndHashWords = HeaderWords + hashCap * HashEntryWords;
        var words = new uint[headerAndHashWords];
        WriteHeader(words, LevelGenerator.Forest, LevelOutside.Base, null, 0, hashCap, seed, 0, 0, 0, 0);
        ClearHashTable(words, hashCap);

        var bytes = MemoryMarshal.AsBytes(words.AsSpan());
        _staging ??= new GpuBuffer<byte>(BufferUsage.Storage) { Placement = MemoryPlacement.Host };
        _staging.SetData(bytes);
        cmd.CopyBuffer(_staging, 0, _levelBuffer, 0, bytes.Length);
    }

    private void UploadFullLevel(ICommandList cmd, Level level)
    {
        var chunks = level.Chunks.ToList();
        var count = chunks.Count;
        var exclusions = level.ActiveExclusions;
        var exclusionCount = exclusions.Length;
        var waterBoxes = level.ActiveWaterBoxes;
        var waterCount = waterBoxes.Length;
        var neededHash = Math.Max(16, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, count * 2 + 1)));
        var neededSlots = Math.Max(1, count);

        var neededBytes = ComputeBufferBytes(neededHash, neededSlots, exclusionCount, waterCount);
        if (neededBytes > _levelBuffer.Capacity || neededHash != _hashCapacity)
        {
            _hashCapacity = neededHash;
            _slotCapacity = Math.Max(_slotCapacity, neededSlots);
            var allocBytes = ComputeBufferBytes(_hashCapacity, _slotCapacity, exclusionCount, waterCount);
            _levelBuffer.Dispose();
            _levelBuffer = new GpuOnlyBuffer(LevelBufferUsage, allocBytes);
        }

        var hashMask = _hashCapacity - 1;
        var headerAndHashWords = HeaderWords + _hashCapacity * HashEntryWords;
        var exclusionOffsetWords = headerAndHashWords + count * ChunkWords;
        var waterOffsetWords = exclusionOffsetWords + exclusionCount * ExclusionWords;
        var totalBytes = waterOffsetWords * sizeof(uint) + waterCount * WaterBoxBytes;
        var data = new byte[totalBytes];
        var headerAndHashUints = MemoryMarshal.Cast<byte, uint>(data.AsSpan(0, headerAndHashWords * sizeof(uint)));

        WriteHeader(headerAndHashUints, level.Generator, level.Outside, level.Bounds, count, _hashCapacity, level.Seed,
            exclusionOffsetWords, exclusionCount, waterOffsetWords, waterCount);
        ClearHashTable(headerAndHashUints, _hashCapacity);

        _coordToSlot.Clear();
        var dataBaseBytes = headerAndHashWords * sizeof(uint);
        for (var slot = 0; slot < count; slot++)
        {
            var chunk = chunks[slot];
            var coord = chunk.Coord;
            _coordToSlot[coord] = slot;

            var bucket = (int)(HashChunkCoord(coord.X, coord.Y) & (uint)hashMask);
            while (headerAndHashUints[HeaderWords + bucket * HashEntryWords + 2] != EmptySlot)
                bucket = (bucket + 1) & hashMask;

            var baseWord = HeaderWords + bucket * HashEntryWords;
            headerAndHashUints[baseWord + 0] = unchecked((uint)coord.X);
            headerAndHashUints[baseWord + 1] = unchecked((uint)coord.Y);
            headerAndHashUints[baseWord + 2] = (uint)slot;
            headerAndHashUints[baseWord + 3] = 0u;

            PackChunkBytes(chunk, data.AsSpan(dataBaseBytes + slot * ChunkBytes, ChunkBytes));
        }

        if (exclusionCount > 0)
        {
            var exclBytes = MemoryMarshal.AsBytes(exclusions);
            exclBytes.CopyTo(data.AsSpan(exclusionOffsetWords * sizeof(uint), exclBytes.Length));
        }

        if (waterCount > 0)
        {
            var waterBytes = MemoryMarshal.AsBytes(waterBoxes);
            waterBytes.CopyTo(data.AsSpan(waterOffsetWords * sizeof(uint), waterBytes.Length));
        }

        _staging ??= new GpuBuffer<byte>(BufferUsage.Storage) { Placement = MemoryPlacement.Host };
        _staging.SetData(data);
        cmd.CopyBuffer(_staging, 0, _levelBuffer, 0, data.Length);
        _uploadedWaterOffsetBytes = waterOffsetWords * sizeof(uint);
        _uploadedWaterCount = waterCount;
    }

    private static void WriteHeader(Span<uint> words, LevelGenerator generator, LevelOutside outside,
        LevelBounds? bounds, int chunkCount, int hashCapacity, int seed, int exclusionOffsetWords, int exclusionCount,
        int waterOffsetWords, int waterCount)
    {
        words[0] = (uint)generator;
        words[1] = (uint)outside;
        words[2] = bounds.HasValue ? 1u : 0u;
        words[3] = (uint)chunkCount;
        words[4] = unchecked((uint)(bounds?.MinChunk.X ?? 0));
        words[5] = unchecked((uint)(bounds?.MinChunk.Y ?? 0));
        words[6] = unchecked((uint)(bounds?.MaxChunk.X ?? 0));
        words[7] = unchecked((uint)(bounds?.MaxChunk.Y ?? 0));
        words[8] = (uint)(hashCapacity - 1);
        words[9] = HeaderWords;
        words[10] = (uint)(HeaderWords + hashCapacity * HashEntryWords);
        words[11] = unchecked((uint)seed);
        words[12] = (uint)exclusionOffsetWords;
        words[13] = (uint)exclusionCount;
        words[14] = (uint)waterOffsetWords;
        words[15] = (uint)waterCount;
    }

    private static void ClearHashTable(Span<uint> words, int hashCapacity)
    {
        for (var i = 0; i < hashCapacity; i++)
        {
            var baseWord = HeaderWords + i * HashEntryWords;
            words[baseWord + 0] = 0u;
            words[baseWord + 1] = 0u;
            words[baseWord + 2] = EmptySlot;
            words[baseWord + 3] = 0u;
        }
    }

    private static void PackChunkBytes(LevelChunk chunk, Span<byte> dest)
    {
        var heightBytes = MemoryMarshal.AsBytes(chunk.HeightDelta);
        var surfBytes = MemoryMarshal.AsBytes(chunk.Surface);
        heightBytes.CopyTo(dest[..heightBytes.Length]);
        surfBytes.CopyTo(dest.Slice(heightBytes.Length, surfBytes.Length));
    }

    private static int ComputeBufferBytes(int hashCapacity, int slotCapacity, int exclusionCount = 0, int waterCount = 0) =>
        (HeaderWords + hashCapacity * HashEntryWords + slotCapacity * ChunkWords
         + exclusionCount * ExclusionWords + waterCount * WaterBoxWords) * sizeof(uint);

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
