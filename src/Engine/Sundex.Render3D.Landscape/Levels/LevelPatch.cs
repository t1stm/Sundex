using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     How some things of a level are at one moment, to make them the same in a copy of the level elsewhere. A thing is
///     named as the editor's edits name it: a chunk by its coordinates, anything with an ID by that, the rest by a word.
///     What a patch names but doesn't hold is gone.
/// </summary>
public sealed class LevelPatch
{
    public const string EnvironmentKey = "environment";
    public const string ExclusionsKey = "cleared vegetation";
    public const string HeightsKey = "heights";
    public const string TreeBarkKey = "tree bark";
    public const string ImportsKey = "libraries";
    private const string MaterialPrefix = "material ";

    /// <summary>The most that a patch may unpack to.</summary>
    private const int MaxBytes = 512 << 20;

    private const int MaskBytes = LevelChunk.SampleCount / 8;

    // The ground under the splines and what was edited on top of them. A mask has a bit for each sample to take over.
    private readonly record struct ChunkPart(byte[]? Under, byte[]? OnTop, byte[]? Masks);

    private readonly object[] _keys;
    private readonly LevelFile.LevelDto _dto;
    private readonly Dictionary<Vector2i, ChunkPart> _chunks;
    private readonly Dictionary<string, string> _graphs;

    private LevelPatch(object[] keys, LevelFile.LevelDto dto, Dictionary<Vector2i, ChunkPart> chunks, Dictionary<string, string> graphs)
    {
        _keys = keys;
        _dto = dto;
        _chunks = chunks;
        _graphs = graphs;
    }

    public IReadOnlyList<object> Keys => _keys;

    public static string MaterialKey(int id) => $"{MaterialPrefix}{id}";

    private static bool IsMaterialKey(object key, out byte id)
    {
        id = 0;
        return key is string text && text.StartsWith(MaterialPrefix, StringComparison.Ordinal) && byte.TryParse(text.AsSpan(MaterialPrefix.Length), out id);
    }

    /// <summary>Reads how the things in <paramref name="keys" /> are in <paramref name="level" />.</summary>
    /// <param name="since">
    ///     The ground of a chunk, under and on top of its splines, as the other side has it. Only samples that differ from it
    ///     are taken over there, which leaves what others do in the same chunk. Without it all of a chunk is.
    /// </param>
    public static LevelPatch Read(Level level, IEnumerable<object> keys, Func<Vector2i, ChunkGround>? since = null)
    {
        var part = new Level();
        part.Spawns.Clear();
        var ids = new HashSet<Guid>();
        var words = new HashSet<string>(StringComparer.Ordinal);
        var chunks = new Dictionary<Vector2i, ChunkPart>();
        foreach (var key in keys)
            switch (key)
            {
                case Guid id:
                    ids.Add(id);
                    break;
                case string word:
                    words.Add(word);
                    if (IsMaterialKey(word, out var material) && material >= SurfaceMaterialTable.FirstCustomId && level.Materials[material] is { } mat)
                        part.Materials.Set(mat);
                    break;
                case Vector2i coord when !chunks.ContainsKey(coord):
                    var now = ChunkGround.Of(level, coord);
                    chunks[coord] = new ChunkPart(BytesOf(now.Under), BytesOf(now.OnTop), since is null ? null : MasksOf(since(coord), now));
                    break;
            }

        if (ids.Count > 0)
        {
            Take(level.Objects, part.Objects, o => o.Id);
            Take(level.Lights, part.Lights, l => l.Id);
            Take(level.Volumes, part.Volumes, v => v.Id);
            Take(level.AudioEmitters, part.AudioEmitters, e => e.Id);
            Take(level.WaterBodies, part.WaterBodies, w => w.Id);
            Take(level.Splines, part.Splines, s => s.Id);
            Take(level.Decals, part.Decals, d => d.Id);
            Take(level.Probes, part.Probes, p => p.Id);
            Take(level.OffMeshLinks, part.OffMeshLinks, l => l.Id);
            Take(level.Bookmarks, part.Bookmarks, b => b.Id);
            Take(level.Junctions, part.Junctions, j => j.Id);
            Take(level.PrefabInstances, part.PrefabInstances, p => p.Id);
        }
        var graphs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var word in words)
            if (level.Graphs.TryGetValue(word, out var json)) graphs[word] = json;
        foreach (var spawn in level.Spawns)
            if (words.Contains(spawn.Id)) part.Spawns.Add(spawn);
        if (words.Contains(ExclusionsKey)) part.VegetationExclusions.AddRange(level.VegetationExclusions);

        var dto = LevelFile.ToDto(part);
        var all = LevelFile.ToDto(new Level
        {
            Environment = level.Environment, HeightRange = level.HeightRange, TreeLine = level.TreeLine, SnowLine = level.SnowLine
        });
        dto.Metadata = null;
        dto.Environment = words.Contains(EnvironmentKey) ? all.Environment : null;
        dto.HeightRange = words.Contains(HeightsKey) ? all.HeightRange : null;
        dto.Base = words.Contains(HeightsKey) ? all.Base : null;
        dto.TreeBark = words.Contains(TreeBarkKey) ? [level.TreeBark[0], level.TreeBark[1], level.TreeBark[2]] : null;
        dto.Imports = words.Contains(ImportsKey)
            ? level.Imports.ConvertAll(i => new LevelFile.ImportDto { Path = i.Path.Replace('\\', '/'), Alias = i.Alias })
            : null;
        if (dto.Spawns is { Count: 0 }) dto.Spawns = null;
        return new LevelPatch([.. chunks.Keys, .. ids, .. words], dto, chunks, graphs);

        void Take<T>(List<T> from, List<T> to, Func<T, Guid> idOf)
        {
            foreach (var item in from)
                if (ids.Contains(idOf(item))) to.Add(item);
        }
    }

    /// <summary>Changes the paths of the libraries it holds, which mean something else on another computer.</summary>
    public void ChangeImportPaths(Func<LevelImport, string> pathOf)
    {
        if (_dto.Imports is null) return;
        foreach (var import in _dto.Imports) import.Path = pathOf(new LevelImport(import.Path ?? "", import.Alias));
    }

    /// <summary>
    ///     Makes the things it names the same in <paramref name="level" />, and leaves alone those that already are. Throws
    ///     <see cref="InvalidDataException" /> before changing anything when it holds what no level file may.
    /// </summary>
    /// <param name="runtime">What draws the level, or null.</param>
    /// <param name="decides">
    ///     Whether this copy is the one that the others follow. Then what would break the level isn't done, such as taking away a
    ///     material that's in use.
    /// </param>
    /// <param name="skip">Things to leave as they are.</param>
    /// <returns>The things that the other copies have to hear about, which can be more than it names.</returns>
    public HashSet<object> Apply(Level level, LevelRuntime? runtime, bool decides, Func<object, bool>? skip = null)
    {
        var keys = new HashSet<object>(_keys.Length);
        foreach (var key in _keys)
            if (skip?.Invoke(key) != true) keys.Add(key);

        Level part;
        try
        {
            // A copy that follows can hear of what uses a material before it hears of the material.
            var within = level;
            if (!decides)
            {
                within = new Level();
                within.Imports.AddRange(level.Imports);
                var stand = level.Materials[SurfaceMaterialTable.BuiltInDirt]!;
                for (int id = SurfaceMaterialTable.FirstCustomId; id < SurfaceMaterialTable.Capacity; id++)
                    within.Materials.Set(level.Materials[(byte)id] ?? stand with { Id = (byte)id });
            }
            part = LevelFile.FromDto(_dto, out _, within);
            foreach (var decal in part.Decals)
                foreach (var texture in (ReadOnlySpan<string>)[decal.AlbedoTexture, decal.NormalTexture, decal.OrmTexture])
                    if (texture.Length > 0) LevelAssetResolver.ValidateReference(texture, part.Imports);
            foreach (var probe in part.Probes)
                if (probe.CubemapPath.Length > 0) LevelAssetResolver.ValidateReference(probe.CubemapPath, part.Imports);
        }
        catch (Exception ex) when (ex is NullReferenceException or ArgumentException or FormatException or JsonException or OverflowException)
        {
            throw new InvalidDataException($"A change to the level is damaged: {ex.Message}", ex);
        }

        var ground = new List<(Vector2i Coord, ChunkGround Ground)>(_chunks.Count);
        foreach (var (coord, chunk) in _chunks)
        {
            if (!keys.Contains(coord)) continue;
            if (!level.CanEditChunk(coord)) throw new InvalidDataException($"Chunk ({coord.X}, {coord.Y}) is outside level bounds.");
            var now = ChunkGround.Of(level, coord);
            ground.Add((coord, new ChunkGround(
                Merge(now.Under, chunk.Under, chunk.Masks.AsSpan(0, chunk.Masks is null ? 0 : MaskBytes * 2), coord, part),
                Merge(now.OnTop, chunk.OnTop, chunk.Masks.AsSpan(chunk.Masks is null ? 0 : MaskBytes * 2), coord, part))));
        }

        var mine = Read(level, _keys.Where(k => k is not Vector2i && keys.Contains(k)))._dto;

        if (_dto.HeightRange is not null && keys.Contains(HeightsKey))
        {
            level.HeightRange = part.HeightRange;
            if (level.TreeLine != part.TreeLine || level.SnowLine != part.SnowLine)
            {
                (level.TreeLine, level.SnowLine) = (part.TreeLine, part.SnowLine);
                level.NotifyStructureChanged();
            }
        }
        if (_dto.Imports is not null && keys.Contains(ImportsKey) && !level.Imports.SequenceEqual(part.Imports))
        {
            level.Imports.Clear();
            level.Imports.AddRange(part.Imports);
            runtime?.InvalidateAssetResolver();
        }
        foreach (var dto in _dto.Materials ?? [])
            if (dto.Id >= SurfaceMaterialTable.FirstCustomId && keys.Contains(MaterialKey(dto.Id))) SetMaterial(level, (byte)dto.Id, part.Materials[(byte)dto.Id]);

        foreach (var (coord, (under, onTop)) in ground)
        {
            var now = ChunkGround.Of(level, coord);
            var (height, surface) = (!SameHeights(now.Under, under) || !SameHeights(now.OnTop, onTop), !SameSurface(now.Under, under) || !SameSurface(now.OnTop, onTop));
            if (height || surface) level.TrySetSources(coord, under, onTop, height, surface);
        }

        var ids = new HashSet<Guid>();
        foreach (var key in keys)
            if (key is Guid id) ids.Add(id);
        if (ids.Count > 0)
        {
            // The ground comes before what stands on it.
            var splines = Sync(level.Splines, part.Splines, s => s.Id, Same(mine.Splines, _dto.Splines, s => s.Id), null, null, null);
            splines |= Sync(level.Junctions, part.Junctions, j => j.Id, Same(mine.Junctions, _dto.Junctions, j => j.Id), null, null, null);
            if (splines)
            {
                level.SyncSplines();
                if (level.WaterBodies.Exists(w => w.SplineId is { } spline && ids.Contains(spline))) level.NotifyWaterBodiesChanged();
            }
            Sync(level.PrefabInstances, part.PrefabInstances, p => p.Id, Same(mine.PrefabInstances, _dto.PrefabInstances, p => p.Id), null, null, null);
            // Elsewhere a parent can seem to be missing until the host has answered.
            if (decides) FixParents(level, part.Objects);
            Sync(level.Objects, part.Objects, o => o.Id, Same(mine.Objects, _dto.Objects, o => o.Id),
                runtime is null ? null : o => runtime.AddObject(o), runtime is null ? null : runtime.UpdateObject, runtime is null ? null : id => runtime.RemoveObject(id, out _));
            Sync(level.Lights, part.Lights, l => l.Id, Same(mine.Lights, _dto.Lights, l => l.Id),
                runtime is null ? null : l => runtime.AddLight(l), runtime is null ? null : runtime.UpdateLight, runtime is null ? null : id => runtime.RemoveLight(id, out _));
            Sync(level.Volumes, part.Volumes, v => v.Id, Same(mine.Volumes, _dto.Volumes, v => v.Id),
                runtime is null ? null : v => runtime.AddVolume(v), runtime is null ? null : runtime.UpdateVolume, runtime is null ? null : id => runtime.RemoveVolume(id, out _));
            Sync(level.AudioEmitters, part.AudioEmitters, e => e.Id, Same(mine.AudioEmitters, _dto.AudioEmitters, e => e.Id),
                runtime is null ? null : e => runtime.AddAudioEmitter(e), runtime is null ? null : runtime.UpdateAudioEmitter, runtime is null ? null : id => runtime.RemoveAudioEmitter(id, out _));
            if (Sync(level.WaterBodies, part.WaterBodies, w => w.Id, Same(mine.WaterBodies, _dto.WaterBodies, w => w.Id), null, null, null)) level.NotifyWaterBodiesChanged();
            if (Sync(level.Decals, part.Decals, d => d.Id, Same(mine.Decals, _dto.Decals, d => d.Id), null, null, null)) runtime?.SyncDecals();
            if (Sync(level.Probes, part.Probes, p => p.Id, Same(mine.Probes, _dto.Probes, p => p.Id), null, null, null)) runtime?.SyncProbes();
            Sync(level.OffMeshLinks, part.OffMeshLinks, l => l.Id, Same(mine.OffMeshLinks, _dto.OffMeshLinks, l => l.Id), null, null, null);
            Sync(level.Bookmarks, part.Bookmarks, b => b.Id, Same(mine.Bookmarks, _dto.Bookmarks, b => b.Id), null, null, null);
            if (decides) FreeOrphans(level, runtime, ids, keys);
        }

        foreach (var key in keys)
        {
            if (key is not string word) continue;
            if (_graphs.TryGetValue(word, out var json)) level.Graphs[word] = json;
            else if (word.EndsWith(LevelFile.GraphExtension, StringComparison.OrdinalIgnoreCase)) level.Graphs.Remove(word);
            var at = level.Spawns.FindIndex(s => s.Id == word);
            var spawn = _dto.Spawns is null ? -1 : part.Spawns.FindIndex(s => s.Id == word);
            if (spawn >= 0 && at >= 0) level.Spawns[at] = part.Spawns[spawn];
            else if (spawn >= 0) level.Spawns.Add(part.Spawns[spawn]);
            // A level needs one.
            else if (at >= 0 && level.Spawns.Count > 1) level.Spawns.RemoveAt(at);
        }
        if (keys.Contains(ExclusionsKey) && !SameText(mine.VegetationExclusions, _dto.VegetationExclusions))
        {
            level.VegetationExclusions.Clear();
            level.VegetationExclusions.AddRange(part.VegetationExclusions);
            level.NotifyExclusionsChanged();
        }
        if (_dto.Environment is not null && keys.Contains(EnvironmentKey) && level.Environment != part.Environment)
        {
            level.Environment = part.Environment;
            runtime?.ApplyEnvironment();
        }
        if (_dto.TreeBark is not null && keys.Contains(TreeBarkKey))
            for (var i = 0; i < 3; i++)
                if (level.Materials.Contains(part.TreeBark[i])) level.SetTreeBark(i, part.TreeBark[i]);

        foreach (var key in keys)
            if (IsMaterialKey(key, out var id) && id >= SurfaceMaterialTable.FirstCustomId && _dto.Materials?.Exists(m => m.Id == id) != true &&
                !(decides && IsInUse(level, id)))
                SetMaterial(level, id, null);
        return keys;
    }

    // Brings what the patch names in a list up to date. Returns whether that changed anything.
    private bool Sync<T>(List<T> list, List<T> now, Func<T, Guid> idOf, HashSet<Guid> same, Action<T>? add, Action<T>? update, Action<Guid>? remove)
    {
        var named = new HashSet<Guid>();
        foreach (var key in _keys)
            if (key is Guid id) named.Add(id);
        var changed = false;
        var there = new Dictionary<Guid, T>(now.Count);
        foreach (var item in now)
            if (named.Contains(idOf(item)) && !same.Contains(idOf(item))) there[idOf(item)] = item;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var id = idOf(list[i]);
            if (!named.Contains(id) || same.Contains(id)) continue;
            changed = true;
            if (there.Remove(id, out var item))
            {
                if (update is null) list[i] = item;
                else update(item);
            }
            else if (remove is null) list.RemoveAt(i);
            else remove(id);
        }
        foreach (var item in now)
        {
            if (!there.ContainsKey(idOf(item))) continue;
            changed = true;
            if (add is null) list.Add(item);
            else add(item);
        }
        return changed;
    }

    private static bool SameText<T>(T mine, T theirs) =>
        JsonSerializer.SerializeToUtf8Bytes(mine, LevelFile.JsonOptions).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(theirs, LevelFile.JsonOptions));

    // The things that are the same on both sides already.
    private static HashSet<Guid> Same<T>(List<T>? mine, List<T>? theirs, Func<T, Guid?> idOf)
    {
        var same = new HashSet<Guid>();
        if (mine is null || theirs is null) return same;
        var texts = new Dictionary<Guid, byte[]>(mine.Count);
        foreach (var item in mine)
            if (idOf(item) is { } id) texts[id] = JsonSerializer.SerializeToUtf8Bytes(item, LevelFile.JsonOptions);
        foreach (var item in theirs)
            if (idOf(item) is { } id && texts.TryGetValue(id, out var text) && JsonSerializer.SerializeToUtf8Bytes(item, LevelFile.JsonOptions).AsSpan().SequenceEqual(text))
                same.Add(id);
        return same;
    }

    // An object whose parent somebody else deleted, or put under the object itself, stands on its own.
    private static void FixParents(Level level, List<LevelObject> objects)
    {
        if (!objects.Exists(o => o.ParentId is not null)) return;
        var parents = new Dictionary<Guid, Guid?>(level.Objects.Count);
        foreach (var obj in level.Objects) parents[obj.Id] = obj.ParentId;
        foreach (var obj in objects) parents[obj.Id] = obj.ParentId;
        for (var i = 0; i < objects.Count; i++)
        {
            var steps = 0;
            for (var at = objects[i].ParentId; at is { } id; at = parents[id])
            {
                if (parents.ContainsKey(id) && id != objects[i].Id && ++steps <= parents.Count) continue;
                objects[i] = objects[i] with { ParentId = null };
                parents[objects[i].Id] = null;
                break;
            }
        }
    }

    private static void FreeOrphans(Level level, LevelRuntime? runtime, HashSet<Guid> ids, HashSet<object> changed)
    {
        for (var i = 0; i < level.Objects.Count; i++)
        {
            if (level.Objects[i].ParentId is not { } parent || !ids.Contains(parent) || level.FindObject(parent) is not null) continue;
            var freed = level.Objects[i] with { ParentId = null };
            changed.Add(freed.Id);
            if (runtime is null) level.Objects[i] = freed;
            else runtime.UpdateObject(freed);
        }
    }

    private static void SetMaterial(Level level, byte id, SurfaceMaterial? to)
    {
        var from = level.Materials[id];
        if (from == to) return;
        if (to is null) level.Materials.RemoveCustom(id);
        else level.Materials.Set(to);
        var vegetation = from is null || to is null || from.Variant != to.Variant ||
                         from.Grass != to.Grass || from.Trees != to.Trees || from.GrassHeight != to.GrassHeight;
        level.NotifyMaterialChanged(vegetation, affectsBark: from?.IsBark == true || to?.IsBark == true);
    }

    private static bool IsInUse(Level level, byte id)
    {
        if (level.Materials[id] is not { } material) return false;
        if (Array.IndexOf(level.TreeBark, id) >= 0 || level.CountMaterialUsage(id) > 0) return true;
        // Whether the splines could be opened without it.
        var without = new Level();
        without.Imports.AddRange(level.Imports);
        foreach (var other in level.Materials.CustomMaterials)
            if (other.Id != material.Id) without.Materials.Set(other);
        var splines = new Level();
        splines.Splines.AddRange(level.Splines);
        var dto = LevelFile.ToDto(splines);
        try
        {
            LevelFile.FromDto(new LevelFile.LevelDto { Version = dto.Version, Splines = dto.Splines }, out _, without);
            return false;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    // ---- The ground ----

    private static byte[]? BytesOf(LevelChunk? chunk)
    {
        if (chunk is null) return null;
        var bytes = new byte[LevelChunk.ByteSize];
        for (var i = 0; i < LevelChunk.SampleCount; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4), chunk.HeightDelta[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan((LevelChunk.SampleCount + i) * 4), chunk.Surface[i]);
        }
        return bytes;
    }

    private static byte[] MasksOf(in ChunkGround before, in ChunkGround now)
    {
        var masks = new byte[MaskBytes * 4];
        Mark(before.Under, now.Under, masks.AsSpan(0, MaskBytes * 2));
        Mark(before.OnTop, now.OnTop, masks.AsSpan(MaskBytes * 2));
        return masks;

        static void Mark(LevelChunk? from, LevelChunk? to, Span<byte> marks)
        {
            if (ReferenceEquals(from, to)) return;
            for (var i = 0; i < LevelChunk.SampleCount; i++)
            {
                if ((from is null ? 0f : from.HeightDelta[i]) != (to is null ? 0f : to.HeightDelta[i])) marks[i >> 3] |= (byte)(1 << (i & 7));
                if ((from is null ? 0u : from.Surface[i]) != (to is null ? 0u : to.Surface[i])) marks[MaskBytes + (i >> 3)] |= (byte)(1 << (i & 7));
            }
        }
    }

    private static LevelChunk? Merge(LevelChunk? now, byte[]? then, ReadOnlySpan<byte> marks, Vector2i coord, Level part)
    {
        var to = then is null ? null : LevelChunkStore.DecodeChunk(coord, then, part);
        if (marks.IsEmpty) return to;
        var (heights, surfaces) = now?.CloneBuffers() ?? LevelChunk.CreateEmptyBuffers();
        for (var i = 0; i < LevelChunk.SampleCount; i++)
        {
            if ((marks[i >> 3] & 1 << (i & 7)) != 0) heights[i] = to is null ? 0f : to.HeightDelta[i];
            if ((marks[MaskBytes + (i >> 3)] & 1 << (i & 7)) != 0) surfaces[i] = to is null ? 0u : to.Surface[i];
        }
        return new LevelChunk(coord, heights, surfaces, 0);
    }

    private static bool SameHeights(LevelChunk? a, LevelChunk? b) =>
        ReferenceEquals(a, b) || (a?.HasHeightEdits != true && b?.HasHeightEdits != true) || a is not null && b is not null && a.HeightDelta.SequenceEqual(b.HeightDelta);

    private static bool SameSurface(LevelChunk? a, LevelChunk? b) =>
        ReferenceEquals(a, b) || (a?.HasSurfaceEdits != true && b?.HasSurfaceEdits != true) || a is not null && b is not null && a.Surface.SequenceEqual(b.Surface);

    // ---- On the wire ----

    public byte[] ToBytes()
    {
        using var packed = new MemoryStream();
        using (var brotli = new BrotliStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new BinaryWriter(brotli, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(_keys.Length);
            foreach (var key in _keys)
                switch (key)
                {
                    case Vector2i coord:
                        writer.Write((byte)0);
                        writer.Write(coord.X);
                        writer.Write(coord.Y);
                        var chunk = _chunks[coord];
                        writer.Write((byte)((chunk.Under is null ? 0 : 1) | (chunk.OnTop is null ? 0 : 2) | (chunk.Masks is null ? 0 : 4)));
                        if (chunk.Under is not null) writer.Write(chunk.Under);
                        if (chunk.OnTop is not null) writer.Write(chunk.OnTop);
                        if (chunk.Masks is not null) writer.Write(chunk.Masks);
                        break;
                    case Guid id:
                        writer.Write((byte)1);
                        writer.Write(id.ToByteArray());
                        break;
                    case string word:
                        writer.Write((byte)2);
                        WriteBlob(writer, Encoding.UTF8.GetBytes(word));
                        break;
                }
            WriteBlob(writer, JsonSerializer.SerializeToUtf8Bytes(_dto, LevelFile.JsonOptions));
            WriteBlob(writer, JsonSerializer.SerializeToUtf8Bytes(_graphs, LevelFile.JsonOptions));
        }
        return packed.ToArray();

        static void WriteBlob(BinaryWriter writer, byte[] bytes)
        {
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
    }

    /// <summary>Reads what <see cref="ToBytes" /> gave, or throws <see cref="InvalidDataException" />.</summary>
    public static LevelPatch FromBytes(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var packed = MemoryMarshal.TryGetArray(bytes, out var array)
                ? new MemoryStream(array.Array!, array.Offset, array.Count, writable: false)
                : new MemoryStream(bytes.ToArray(), writable: false);
            using var brotli = new BrotliStream(packed, CompressionMode.Decompress);
            using var reader = new BinaryReader(brotli, Encoding.UTF8);
            var left = (long)MaxBytes;
            var count = reader.ReadInt32();
            if (count is < 0 or > 4_000_000) throw new InvalidDataException("A change to the level names too many things.");
            var keys = new List<object>();
            var chunks = new Dictionary<Vector2i, ChunkPart>();
            for (var i = 0; i < count; i++)
                switch (reader.ReadByte())
                {
                    case 0:
                        var coord = new Vector2i(reader.ReadInt32(), reader.ReadInt32());
                        var has = reader.ReadByte();
                        chunks.Add(coord, new ChunkPart(
                            (has & 1) != 0 ? ReadBlob(LevelChunk.ByteSize) : null,
                            (has & 2) != 0 ? ReadBlob(LevelChunk.ByteSize) : null,
                            (has & 4) != 0 ? ReadBlob(MaskBytes * 4) : null));
                        keys.Add(coord);
                        break;
                    case 1:
                        keys.Add(new Guid(ReadBlob(16)));
                        break;
                    case 2:
                        keys.Add(Encoding.UTF8.GetString(ReadBlob(reader.ReadInt32())));
                        break;
                    default:
                        throw new InvalidDataException("A change to the level names an unknown kind of thing.");
                }
            var dto = JsonSerializer.Deserialize<LevelFile.LevelDto>(ReadBlob(reader.ReadInt32()), LevelFile.JsonOptions);
            var graphs = JsonSerializer.Deserialize<Dictionary<string, string>>(ReadBlob(reader.ReadInt32()), LevelFile.JsonOptions);
            if (dto is null || graphs is null) throw new InvalidDataException("A change to the level is empty.");
            foreach (var (path, json) in graphs)
            {
                if (!path.StartsWith(LevelFile.GraphsDirName + "/", StringComparison.Ordinal) || !path.EndsWith(LevelFile.GraphExtension, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"'{path}' isn't a graph.");
                LevelFile.ResolveAssetPath(Path.GetTempPath(), path);
                using var _ = JsonDocument.Parse(json);
            }
            return new LevelPatch([.. keys], dto, chunks, graphs);

            byte[] ReadBlob(int length)
            {
                if (length < 0 || (left -= length) < 0) throw new InvalidDataException("A change to the level is too big.");
                var blob = reader.ReadBytes(length);
                return blob.Length == length ? blob : throw new EndOfStreamException();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            throw new InvalidDataException($"A change to the level is damaged: {ex.Message}", ex);
        }
    }
}

/// <summary>The edited ground of a chunk: under its splines and on top of them.</summary>
public readonly record struct ChunkGround(LevelChunk? Under, LevelChunk? OnTop)
{
    public static ChunkGround Of(Level level, Vector2i coord) => new(level.TryGetChunkUnder(coord), level.TryGetChunkOnTop(coord));
}
