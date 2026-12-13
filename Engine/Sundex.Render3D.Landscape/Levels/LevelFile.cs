using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Atomic save and strictly validated load for Sundex level folders (<c>level.json</c> + <c>chunks.bin</c>).</summary>
public static class LevelFile
{
    public const string ManifestFileName = "level.json";
    public const string ChunksFileName = "chunks.bin";
    public const string AssetsDirName = "Assets";
    private const uint ChunksMagic = 0x564C5853u; // "SXLV" little-endian
    private const uint ChunksVersion = 1u;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Atomically writes <c>level.json</c> and <c>chunks.bin</c> into <paramref name="folderPath" />.</summary>
    public static void Save(Level level, string folderPath)
    {
        ArgumentNullException.ThrowIfNull(level);
        if (string.IsNullOrWhiteSpace(folderPath))
            throw new ArgumentException("Folder path cannot be empty.", nameof(folderPath));

        var fullFolder = Path.GetFullPath(folderPath);
        Directory.CreateDirectory(fullFolder);
        Directory.CreateDirectory(Path.Combine(fullFolder, AssetsDirName));

        ValidateBeforeSave(level, fullFolder);

        var dto = ToDto(level);
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(dto, JsonOptions);
        WriteAtomic(Path.Combine(fullFolder, ManifestFileName), jsonBytes);

        var chunksPath = Path.Combine(fullFolder, ChunksFileName);
        var chunksTmp = chunksPath + ".tmp";
        try
        {
            using (var fs = new FileStream(chunksTmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var brotli = new BrotliStream(fs, CompressionLevel.Optimal, leaveOpen: false))
            {
                WriteChunksStream(brotli, level);
            }
            File.Move(chunksTmp, chunksPath, overwrite: true);
        }
        catch
        {
            TryDelete(chunksTmp);
            throw;
        }

        level.FolderPath = fullFolder;
    }

    /// <summary>Loads and validates a level folder, rejecting corrupt or out-of-bounds files with <see cref="InvalidDataException" />.</summary>
    public static Level Load(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            throw new ArgumentException("Folder path cannot be empty.", nameof(folderPath));

        var fullFolder = Path.GetFullPath(folderPath);
        var manifestPath = Path.Combine(fullFolder, ManifestFileName);
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"Level manifest not found: {manifestPath}", manifestPath);

        LevelDto? dto;
        try
        {
            var json = File.ReadAllBytes(manifestPath);
            dto = JsonSerializer.Deserialize<LevelDto>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid level.json: {ex.Message}", ex);
        }
        if (dto is null)
            throw new InvalidDataException("level.json deserialized to null.");

        var level = FromDto(dto, fullFolder);
        level.FolderPath = fullFolder;

        var chunksPath = Path.Combine(fullFolder, ChunksFileName);
        if (File.Exists(chunksPath))
        {
            var chunks = ReadChunksFile(chunksPath, level);
            level.LoadChunks(chunks);
        }

        return level;
    }

    /// <summary>Validates that a relative asset path stays strictly inside the level folder.</summary>
    public static string ResolveAssetPath(string levelFolder, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new InvalidDataException("Asset path cannot be empty.");
        if (Path.IsPathRooted(relativePath))
            throw new InvalidDataException($"Asset path must be relative to the level folder: '{relativePath}'.");

        var normalized = relativePath.Replace('\\', '/');
        if (normalized.Contains('\0'))
            throw new InvalidDataException("Asset path contains null character.");

        var rootFull = Path.GetFullPath(levelFolder);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
            rootFull += Path.DirectorySeparatorChar;

        var combined = Path.GetFullPath(Path.Combine(rootFull, normalized));
        if (!combined.StartsWith(rootFull, StringComparison.Ordinal))
            throw new InvalidDataException($"Asset path escapes level folder: '{relativePath}'.");

        return combined;
    }

    private static void ValidateBeforeSave(Level level, string fullFolder)
    {
        if (level.ChunkCount > Level.MaxChunks)
            throw new InvalidOperationException($"Level has {level.ChunkCount} chunks, exceeding limit {Level.MaxChunks}.");

        foreach (var obj in level.Objects)
        {
            if (!string.IsNullOrEmpty(obj.Mesh))
                ResolveAssetPath(fullFolder, obj.Mesh);
            if (!IsFinite(obj.Position) || !IsFinite(obj.Rotation) || !float.IsFinite(obj.Scale))
                throw new InvalidDataException($"Object '{obj.Name}' has non-finite transform values.");
        }
    }

    private static void WriteAtomic(string destinationPath, byte[] bytes)
    {
        var tmpPath = destinationPath + ".tmp";
        try
        {
            File.WriteAllBytes(tmpPath, bytes);
            File.Move(tmpPath, destinationPath, overwrite: true);
        }
        catch
        {
            TryDelete(tmpPath);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* ignore cleanup failure */ }
    }

    private static void WriteChunksStream(Stream stream, Level level)
    {
        var chunks = level.Chunks.OrderBy(c => c.Coord.Y).ThenBy(c => c.Coord.X).ToList();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], ChunksMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], ChunksVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..12], chunks.Count);
        stream.Write(header);

        Span<byte> chunkHeader = stackalloc byte[8];
        var chunkBody = new byte[LevelChunk.ByteSize];
        foreach (var chunk in chunks)
        {
            BinaryPrimitives.WriteInt32LittleEndian(chunkHeader[0..4], chunk.Coord.X);
            BinaryPrimitives.WriteInt32LittleEndian(chunkHeader[4..8], chunk.Coord.Y);
            stream.Write(chunkHeader);

            var hSpan = chunk.HeightDelta;
            var sSpan = chunk.Surface;
            for (var i = 0; i < LevelChunk.SampleCount; i++)
                BinaryPrimitives.WriteSingleLittleEndian(chunkBody.AsSpan(i * 4, 4), hSpan[i]);
            var surfOffset = LevelChunk.SampleCount * 4;
            for (var i = 0; i < LevelChunk.SampleCount; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(chunkBody.AsSpan(surfOffset + i * 4, 4), sSpan[i]);
            stream.Write(chunkBody);
        }
    }

    private static List<LevelChunk> ReadChunksFile(string path, Level level)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var brotli = new BrotliStream(fs, CompressionMode.Decompress, leaveOpen: false);

            Span<byte> header = stackalloc byte[12];
            ReadExact(brotli, header, "chunks.bin header");

            var magic = BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]);
            if (magic != ChunksMagic)
                throw new InvalidDataException($"Invalid chunks.bin magic 0x{magic:X8}.");

            var version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            if (version != ChunksVersion)
                throw new InvalidDataException($"Unsupported chunks.bin version {version}.");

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
                var cx = BinaryPrimitives.ReadInt32LittleEndian(chunkHeader[0..4]);
                var cz = BinaryPrimitives.ReadInt32LittleEndian(chunkHeader[4..8]);
                var coord = new Vector2i(cx, cz);

                if (!seen.Add(coord))
                    throw new InvalidDataException($"Duplicate chunk coordinate ({cx}, {cz}) in chunks.bin.");
                if (!level.CanEditChunk(coord))
                    throw new InvalidDataException($"Chunk ({cx}, {cz}) is outside level bounds.");

                ReadExact(brotli, chunkBody, $"chunk ({cx}, {cz}) data");

                var heights = new float[LevelChunk.SampleCount];
                var surfaces = new uint[LevelChunk.SampleCount];
                for (var i = 0; i < LevelChunk.SampleCount; i++)
                {
                    var h = BinaryPrimitives.ReadSingleLittleEndian(chunkBody.AsSpan(i * 4, 4));
                    if (!float.IsFinite(h))
                        throw new InvalidDataException($"Non-finite height {h} in chunk ({cx}, {cz}) sample {i}.");
                    heights[i] = h;
                }

                var surfOffset = LevelChunk.SampleCount * 4;
                for (var i = 0; i < LevelChunk.SampleCount; i++)
                {
                    var packed = BinaryPrimitives.ReadUInt32LittleEndian(chunkBody.AsSpan(surfOffset + i * 4, 4));
                    if (packed != 0u)
                    {
                        var (matA, matB, blendB, cover) = LevelChunk.UnpackSurface(packed);
                        if (cover > 0)
                        {
                            if (!level.Materials.Contains(matA))
                                throw new InvalidDataException($"Unknown material ID {matA} in chunk ({cx}, {cz}) sample {i}.");
                            if (blendB > 0 && !level.Materials.Contains(matB))
                                throw new InvalidDataException($"Unknown material ID {matB} in chunk ({cx}, {cz}) sample {i}.");
                        }
                    }
                    surfaces[i] = packed;
                }

                chunks.Add(new LevelChunk(coord, heights, surfaces, 1));
            }

            // Reject unexpected trailing data in the stream.
            Span<byte> extra = stackalloc byte[1];
            if (brotli.Read(extra) != 0)
                throw new InvalidDataException("Unexpected trailing bytes in chunks.bin.");

            return chunks;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException)
        {
            throw new InvalidDataException($"Corrupt chunks.bin: {ex.Message}", ex);
        }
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

    private static LevelDto ToDto(Level level)
    {
        var materials = new List<MaterialDto>();
        foreach (var mat in level.Materials.CustomMaterials)
        {
            materials.Add(new MaterialDto
            {
                Id = mat.Id,
                Name = mat.Name,
                Variant = SurfaceMaterial.VariantToJson(mat.Variant),
                Low = [mat.Low.X, mat.Low.Y, mat.Low.Z],
                High = [mat.High.X, mat.High.Y, mat.High.Z],
                Accent = [mat.Accent.X, mat.Accent.Y, mat.Accent.Z],
                Secondary = [mat.Secondary.X, mat.Secondary.Y, mat.Secondary.Z],
                Roughness = mat.Roughness,
                RoughnessHigh = mat.RoughnessHigh,
                Grass = mat.Grass,
                Trees = mat.Trees,
                Snow = mat.Snow,
                Scale = mat.Settings.Scale,
                WarpStrength = mat.Settings.WarpStrength,
                DisplacementHeight = mat.Settings.DisplacementHeight,
                NormalIntensity = mat.Settings.NormalIntensity,
                NoiseOctaves = (int)mat.Settings.NoiseOctaves
            });
        }

        return new LevelDto
        {
            Version = Level.FormatVersion,
            Name = level.Name,
            Size = level.Bounds is { } b
                ? new SizeDto { Min = [b.MinChunk.X, b.MinChunk.Y], Max = [b.MaxChunk.X, b.MaxChunk.Y] }
                : null,
            Outside = level.Outside == LevelOutside.Void ? "void" : "base",
            Base = new BaseDto
            {
                Generator = level.Generator == LevelGenerator.Flat ? "flat" : "forest",
                Seed = level.Seed
            },
            Spawn = new SpawnDto
            {
                Position = [level.Spawn.Position.X, level.Spawn.Position.Y],
                Yaw = level.Spawn.Yaw,
                Pitch = level.Spawn.Pitch
            },
            Environment = new EnvironmentDto
            {
                Season = level.Environment.Season,
                Time = level.Environment.Time,
                Year = level.Environment.Year,
                Weather = WeatherToJson(level.Environment.Weather)
            },
            TreeBark = [level.TreeBark[0], level.TreeBark[1], level.TreeBark[2]],
            Materials = materials,
            Objects = level.Objects.Select(o => new ObjectDto
            {
                Name = o.Name,
                Mesh = o.Mesh,
                Position = [o.Position.X, o.Position.Y, o.Position.Z],
                Rotation = [o.Rotation.X, o.Rotation.Y, o.Rotation.Z],
                Scale = o.Scale
            }).ToList()
        };
    }

    private static Level FromDto(LevelDto dto, string fullFolder)
    {
        if (dto.Version != Level.FormatVersion)
            throw new InvalidDataException($"Unsupported level.json version {dto.Version} (expected {Level.FormatVersion}).");

        LevelBounds? bounds = null;
        if (dto.Size is { } sz)
        {
            if (sz.Min is not { Length: 2 } || sz.Max is not { Length: 2 })
                throw new InvalidDataException("size.min and size.max must each have 2 integers.");
            if (sz.Min[0] >= sz.Max[0] || sz.Min[1] >= sz.Max[1])
                throw new InvalidDataException($"Invalid level bounds: min [{sz.Min[0]}, {sz.Min[1]}] must be < max [{sz.Max[0]}, {sz.Max[1]}].");
            bounds = new LevelBounds(new Vector2i(sz.Min[0], sz.Min[1]), new Vector2i(sz.Max[0], sz.Max[1]));
        }

        var outside = (dto.Outside ?? "base").Trim().ToLowerInvariant() switch
        {
            "base" => LevelOutside.Base,
            "void" => LevelOutside.Void,
            var other => throw new InvalidDataException($"Unknown outside mode '{other}'.")
        };

        var genStr = (dto.Base?.Generator ?? "forest").Trim().ToLowerInvariant();
        var generator = genStr switch
        {
            "forest" => LevelGenerator.Forest,
            "flat" => LevelGenerator.Flat,
            _ => throw new InvalidDataException($"Unknown base generator '{genStr}'.")
        };

        var level = new Level
        {
            Name = string.IsNullOrWhiteSpace(dto.Name) ? "Untitled" : dto.Name,
            Bounds = bounds,
            Outside = outside,
            Generator = generator,
            Seed = dto.Base?.Seed ?? 1337
        };

        if (dto.Spawn is { } sp)
        {
            if (sp.Position is not { Length: 2 } || !float.IsFinite(sp.Position[0]) || !float.IsFinite(sp.Position[1])
                || !float.IsFinite(sp.Yaw) || !float.IsFinite(sp.Pitch))
                throw new InvalidDataException("Invalid spawn pose in level.json.");
            level.Spawn = new LevelSpawn(new Vector2(sp.Position[0], sp.Position[1]), sp.Yaw, sp.Pitch);
        }

        if (dto.Environment is { } env)
        {
            if (!float.IsFinite(env.Season) || !float.IsFinite(env.Time))
                throw new InvalidDataException("Invalid environment values in level.json.");
            level.Environment = new LevelEnvironment(
                Seasons.Wrap(env.Season),
                Math.Clamp(env.Time, 0f, 23.999f),
                env.Year == 0 ? 2027 : env.Year,
                ParseWeather(env.Weather));
        }

        if (dto.Materials is not null)
        {
            if (dto.Materials.Count > SurfaceMaterialTable.Capacity)
                throw new InvalidDataException($"Too many materials ({dto.Materials.Count}); maximum is {SurfaceMaterialTable.Capacity}.");

            var seenIds = new HashSet<int>();
            foreach (var m in dto.Materials)
            {
                if (m.Id < 0 || m.Id >= SurfaceMaterialTable.Capacity)
                    throw new InvalidDataException($"Material ID {m.Id} out of range 0..255.");
                if (m.Id >= SurfaceMaterialTable.FirstReservedId && m.Id < SurfaceMaterialTable.FirstCustomId)
                    throw new InvalidDataException($"Material ID {m.Id} is in reserved range 7..15.");
                if (!seenIds.Add(m.Id))
                    throw new InvalidDataException($"Duplicate material ID {m.Id} in level.json.");
                if (!SurfaceMaterial.TryParseVariant(m.Variant, out var variant))
                    throw new InvalidDataException($"Unknown material variant '{m.Variant}' for material ID {m.Id}.");

                var low = ReadColor(m.Low, "low", new Vector3(0.1f, 0.1f, 0.1f));
                var high = ReadColor(m.High, "high", low * 1.4f);
                var accent = ReadColor(m.Accent, "accent", high);
                var secondary = ReadColor(m.Secondary, "secondary", low);

                var template = level.Materials[(byte)variant] ?? level.Materials[SurfaceMaterialTable.BuiltInDirt]!;
                var settings = new SurfaceMaterialSettings(
                    scale: m.Scale ?? template.Settings.Scale,
                    noiseOctaves: (uint)Math.Clamp(m.NoiseOctaves ?? (int)template.Settings.NoiseOctaves, 1, 8),
                    warpStrength: m.WarpStrength ?? template.Settings.WarpStrength,
                    displacementHeight: m.DisplacementHeight ?? template.Settings.DisplacementHeight,
                    normalIntensity: m.NormalIntensity ?? template.Settings.NormalIntensity);

                level.Materials.Set(new SurfaceMaterial
                {
                    Id = (byte)m.Id,
                    Name = string.IsNullOrWhiteSpace(m.Name) ? $"Material {m.Id}" : m.Name,
                    Variant = variant,
                    Low = low,
                    High = high,
                    Accent = accent,
                    Secondary = secondary,
                    Roughness = m.Roughness ?? template.Roughness,
                    RoughnessHigh = m.RoughnessHigh ?? template.RoughnessHigh,
                    Grass = Math.Clamp(m.Grass ?? template.Grass, 0f, 1f),
                    Trees = Math.Clamp(m.Trees ?? template.Trees, 0f, 1f),
                    Snow = Math.Clamp(m.Snow ?? template.Snow, 0f, 2f),
                    UnderstoryWeight = template.UnderstoryWeight,
                    Settings = settings
                });
            }
        }

        if (dto.TreeBark is not null)
        {
            if (dto.TreeBark.Length != 3)
                throw new InvalidDataException("treeBark must have exactly 3 material IDs.");
            for (var i = 0; i < 3; i++)
            {
                if (dto.TreeBark[i] < 0 || dto.TreeBark[i] >= SurfaceMaterialTable.Capacity
                    || !level.Materials.Contains((byte)dto.TreeBark[i]))
                    throw new InvalidDataException($"Unknown treeBark material ID {dto.TreeBark[i]} at index {i}.");
                level.TreeBark[i] = (byte)dto.TreeBark[i];
            }
        }

        if (dto.Objects is not null)
        {
            foreach (var o in dto.Objects)
            {
                if (string.IsNullOrWhiteSpace(o.Mesh))
                    throw new InvalidDataException($"Object '{o.Name}' has empty mesh path.");
                ResolveAssetPath(fullFolder, o.Mesh);
                if (o.Position is not { Length: 3 } || o.Rotation is not { Length: 3 })
                    throw new InvalidDataException($"Object '{o.Name}' position and rotation must each have 3 floats.");
                var pos = new Vector3(o.Position[0], o.Position[1], o.Position[2]);
                var rot = new Vector3(o.Rotation[0], o.Rotation[1], o.Rotation[2]);
                var scale = o.Scale ?? 1f;
                if (!IsFinite(pos) || !IsFinite(rot) || !float.IsFinite(scale) || scale <= 0f)
                    throw new InvalidDataException($"Object '{o.Name}' has invalid transform.");

                level.Objects.Add(new LevelObject
                {
                    Name = string.IsNullOrWhiteSpace(o.Name) ? Path.GetFileNameWithoutExtension(o.Mesh) : o.Name,
                    Mesh = o.Mesh.Replace('\\', '/'),
                    Position = pos,
                    Rotation = rot,
                    Scale = scale
                });
            }
        }

        return level;
    }

    private static Vector3 ReadColor(float[]? arr, string field, Vector3 fallback)
    {
        if (arr is null) return fallback;
        if (arr.Length != 3 || !float.IsFinite(arr[0]) || !float.IsFinite(arr[1]) || !float.IsFinite(arr[2]))
            throw new InvalidDataException($"Material color '{field}' must have 3 finite floats.");
        return new Vector3(Math.Clamp(arr[0], 0f, 4f), Math.Clamp(arr[1], 0f, 4f), Math.Clamp(arr[2], 0f, 4f));
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static string WeatherToJson(WeatherMode mode) => mode switch
    {
        WeatherMode.Clear => "clear",
        WeatherMode.LightSnow => "light-snow",
        WeatherMode.HeavySnow => "heavy-snow",
        WeatherMode.LightRain => "light-rain",
        WeatherMode.HeavyRain => "heavy-rain",
        _ => "auto"
    };

    private static WeatherMode ParseWeather(string? value) => (value ?? "auto").Trim().ToLowerInvariant() switch
    {
        "auto" => WeatherMode.Auto,
        "clear" or "none" or "off" => WeatherMode.Clear,
        "snow" or "light-snow" or "lightsnow" => WeatherMode.LightSnow,
        "heavy-snow" or "heavysnow" => WeatherMode.HeavySnow,
        "rain" or "light-rain" or "lightrain" => WeatherMode.LightRain,
        "heavy-rain" or "heavyrain" => WeatherMode.HeavyRain,
        var other => throw new InvalidDataException($"Unknown weather mode '{other}'.")
    };

    private sealed class LevelDto
    {
        public int Version { get; set; }
        public string? Name { get; set; }
        public SizeDto? Size { get; set; }
        public string? Outside { get; set; }
        public BaseDto? Base { get; set; }
        public SpawnDto? Spawn { get; set; }
        public EnvironmentDto? Environment { get; set; }
        public int[]? TreeBark { get; set; }
        public List<MaterialDto>? Materials { get; set; }
        public List<ObjectDto>? Objects { get; set; }
    }

    private sealed class SizeDto
    {
        public int[]? Min { get; set; }
        public int[]? Max { get; set; }
    }

    private sealed class BaseDto
    {
        public string? Generator { get; set; }
        public int Seed { get; set; }
    }

    private sealed class SpawnDto
    {
        public float[]? Position { get; set; }
        public float Yaw { get; set; } = -90f;
        public float Pitch { get; set; }
    }

    private sealed class EnvironmentDto
    {
        public float Season { get; set; } = Seasons.Summer;
        public float Time { get; set; } = 16.83f;
        public int Year { get; set; } = 2027;
        public string? Weather { get; set; } = "auto";
    }

    private sealed class MaterialDto
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? Variant { get; set; }
        public float[]? Low { get; set; }
        public float[]? High { get; set; }
        public float[]? Accent { get; set; }
        public float[]? Secondary { get; set; }
        public float? Roughness { get; set; }
        public float? RoughnessHigh { get; set; }
        public float? Grass { get; set; }
        public float? Trees { get; set; }
        public float? Snow { get; set; }
        public float? Scale { get; set; }
        public float? WarpStrength { get; set; }
        public float? DisplacementHeight { get; set; }
        public float? NormalIntensity { get; set; }
        public int? NoiseOctaves { get; set; }
    }

    private sealed class ObjectDto
    {
        public string? Name { get; set; }
        public string? Mesh { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float? Scale { get; set; }
    }
}
