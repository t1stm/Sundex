using System.Text.Json;
using System.Text.Json.Serialization;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     Optional world-partition settings stored in <c>level.snx.json</c> (<c>worldPartition</c>).
///     Small levels leave this null and store entities inline in <c>level.snx.json</c>.
/// </summary>
public sealed record WorldPartitionConfig
{
    public float CellSize { get; init; } = 128f;
    public float LoadRadius { get; init; } = 384f;
    public float HlodRadius { get; init; } = 1500f;
    public float CrossFadeWidth { get; init; } = 20f;

    public Vector2i WorldToCell(Vector2 posXZ)
    {
        var s = MathF.Max(16f, CellSize);
        return new Vector2i((int)MathF.Floor(posXZ.X / s), (int)MathF.Floor(posXZ.Y / s));
    }

    public Vector2 CellCenterXZ(Vector2i coord) =>
        new((coord.X + 0.5f) * CellSize, (coord.Y + 0.5f) * CellSize);
}

/// <summary>
///     One spatial partition cell stored in <c>Cells/&lt;cx&gt;_&lt;cz&gt;.snx.cell</c> (folder or <c>.snx.lvl</c> archive).
///     Holds cell-local objects, lights, volumes, decals, audio emitters, and an optional merged HLOD proxy mesh path.
/// </summary>
public sealed class LevelCell
{
    public Vector2i Coord { get; init; }
    public List<LevelObject> Objects { get; } = [];
    public List<LevelLight> Lights { get; } = [];
    public List<LevelVolume> Volumes { get; } = [];
    public List<LevelDecal> Decals { get; } = [];
    public List<LevelAudioEmitter> AudioEmitters { get; } = [];

    /// <summary>Relative path to the baked single-draw-call HLOD mesh (e.g. <c>Assets/HLOD/cell_0_0.snx.mesh</c>).</summary>
    public string? HlodMesh { get; set; }

    public bool IsEmpty =>
        Objects.Count == 0 && Lights.Count == 0 && Volumes.Count == 0 &&
        Decals.Count == 0 && AudioEmitters.Count == 0 && string.IsNullOrWhiteSpace(HlodMesh);
}

/// <summary>Reads, writes, and partitions <c>Cells/&lt;cx&gt;_&lt;cz&gt;.snx.cell</c> files.</summary>
public static class LevelCellFile
{
    public const string CellsDirName = "Cells";
    public const string CellExtension = ".snx.cell";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string CellRelativePath(Vector2i coord) => $"{CellsDirName}/{coord.X}_{coord.Y}{CellExtension}";

    public static bool TryParseCellPath(string path, out Vector2i coord)
    {
        coord = default;
        var file = Path.GetFileName(path);
        if (!file.EndsWith(CellExtension, StringComparison.OrdinalIgnoreCase)) return false;
        var stem = file[..^CellExtension.Length];
        var sep = stem.IndexOf('_');
        if (sep <= 0 || sep >= stem.Length - 1) return false;
        if (int.TryParse(stem[..sep], out var cx) && int.TryParse(stem[(sep + 1)..], out var cz))
        {
            coord = new Vector2i(cx, cz);
            return true;
        }
        return false;
    }

    public static byte[] SerializeBytes(LevelCell cell)
    {
        var dto = ToDto(cell);
        return JsonSerializer.SerializeToUtf8Bytes(dto, JsonOptions);
    }

    public static void Save(LevelCell cell, string levelFolder)
    {
        var path = Path.Combine(levelFolder, CellRelativePath(cell.Coord));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, SerializeBytes(cell));
    }

    public static LevelCell Load(string filePath) => Deserialize(File.ReadAllBytes(filePath));

    public static LevelCell Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        var dto = JsonSerializer.Deserialize<CellDto>(utf8Json, JsonOptions)
                  ?? throw new InvalidDataException("Empty or invalid .snx.cell JSON.");
        return FromDto(dto);
    }

    /// <summary>
    ///     Partitions non-<see cref="LevelObject.AlwaysLoaded" /> entities from <paramref name="level" /> into
    ///     <c>Cells/&lt;cx&gt;_&lt;cz&gt;.snx.cell</c> files under <paramref name="levelFolder" /> and removes
    ///     the partitioned entities from <paramref name="level" />'s inline lists.
    /// </summary>
    public static Dictionary<Vector2i, LevelCell> PartitionLevel(
        Level level,
        string levelFolder,
        WorldPartitionConfig? config = null)
    {
        config ??= level.WorldPartition ?? new WorldPartitionConfig();
        level.WorldPartition = config;

        var cells = new Dictionary<Vector2i, LevelCell>();
        LevelCell GetCell(Vector2 posXZ)
        {
            var coord = config.WorldToCell(posXZ);
            if (!cells.TryGetValue(coord, out var cell))
            {
                cell = new LevelCell { Coord = coord };
                cells[coord] = cell;
            }
            return cell;
        }

        // Keep AlwaysLoaded objects inline in level.snx.json; move spatial objects into cells.
        for (var i = level.Objects.Count - 1; i >= 0; i--)
        {
            var obj = level.Objects[i];
            if (obj.AlwaysLoaded) continue;
            GetCell(obj.Position.Xz).Objects.Add(obj);
            level.Objects.RemoveAt(i);
        }

        foreach (var light in level.Lights)
            GetCell(light.Position.Xz).Lights.Add(light);
        level.Lights.Clear();

        foreach (var vol in level.Volumes)
            GetCell(vol.Position.Xz).Volumes.Add(vol);
        level.Volumes.Clear();

        foreach (var decal in level.Decals)
            GetCell(decal.Position.Xz).Decals.Add(decal);
        level.Decals.Clear();

        foreach (var emitter in level.AudioEmitters)
            GetCell(emitter.Position.Xz).AudioEmitters.Add(emitter);
        level.AudioEmitters.Clear();

        foreach (var cell in cells.Values)
            Save(cell, levelFolder);

        return cells;
    }

    private static CellDto ToDto(LevelCell cell) => new()
    {
        Coord = [cell.Coord.X, cell.Coord.Y],
        HlodMesh = string.IsNullOrWhiteSpace(cell.HlodMesh) ? null : cell.HlodMesh,
        Objects = cell.Objects.Count > 0 ? cell.Objects.Select(o => new CellObjectDto
        {
            Id = o.Id,
            Name = o.Name,
            Mesh = o.Mesh,
            Position = [o.Position.X, o.Position.Y, o.Position.Z],
            Rotation = [o.Rotation.X, o.Rotation.Y, o.Rotation.Z],
            Scale = [o.Scale.X, o.Scale.Y, o.Scale.Z],
            Layer = string.IsNullOrEmpty(o.Layer) ? null : o.Layer,
            Tags = o.Tags.Count > 0 ? [.. o.Tags] : null,
            Static = o.Static ? null : false,
            CastShadows = o.CastShadows ? null : false,
            Collider = o.Collider == ColliderMode.None ? null : o.Collider.ToString().ToLowerInvariant(),
            ClearVegetationPadding = o.ClearVegetationPadding > 0f ? o.ClearVegetationPadding : null,
            Graphs = LevelGraphRef.ToDtos(o.Graphs)
        }).ToList() : null,
        Lights = cell.Lights.Count > 0 ? cell.Lights.Select(l => new CellLightDto
        {
            Id = l.Id,
            Name = l.Name,
            Type = l.Type == LevelLightType.Spot ? "spot" : "point",
            Position = [l.Position.X, l.Position.Y, l.Position.Z],
            Rotation = [l.Rotation.X, l.Rotation.Y, l.Rotation.Z],
            Color = [l.Color.X, l.Color.Y, l.Color.Z],
            Intensity = l.Intensity,
            Radius = l.Radius,
            InnerConeDegrees = l.Type == LevelLightType.Spot ? l.InnerConeDegrees : null,
            OuterConeDegrees = l.Type == LevelLightType.Spot ? l.OuterConeDegrees : null,
            NightOnly = l.NightOnly ? true : null,
            Enabled = l.Enabled ? null : false
        }).ToList() : null,
        Volumes = cell.Volumes.Count > 0 ? cell.Volumes.Select(v => new CellVolumeDto
        {
            Id = v.Id,
            Name = v.Name,
            Kind = v.Kind.ToString().ToLowerInvariant(),
            Shape = v.Shape.ToString().ToLowerInvariant(),
            Position = [v.Position.X, v.Position.Y, v.Position.Z],
            Rotation = [v.Rotation.X, v.Rotation.Y, v.Rotation.Z],
            Extents = [v.Extents.X, v.Extents.Y, v.Extents.Z],
            Tags = v.Tags.Count > 0 ? [.. v.Tags] : null
        }).ToList() : null,
        Decals = cell.Decals.Count > 0 ? cell.Decals.Select(d => new CellDecalDto
        {
            Id = d.Id,
            Name = d.Name,
            Position = [d.Position.X, d.Position.Y, d.Position.Z],
            Rotation = [d.Rotation.X, d.Rotation.Y, d.Rotation.Z],
            Scale = [d.Scale.X, d.Scale.Y, d.Scale.Z],
            AlbedoTexture = string.IsNullOrEmpty(d.AlbedoTexture) ? null : d.AlbedoTexture,
            NormalTexture = string.IsNullOrEmpty(d.NormalTexture) ? null : d.NormalTexture,
            OrmTexture = string.IsNullOrEmpty(d.OrmTexture) ? null : d.OrmTexture,
            TintAndOpacity = [d.TintAndOpacity.X, d.TintAndOpacity.Y, d.TintAndOpacity.Z, d.TintAndOpacity.W],
            Priority = d.Priority,
            FadeAngleCos = d.FadeAngleCos,
            Channels = (uint)d.Channels,
            Enabled = d.Enabled ? null : false
        }).ToList() : null,
        AudioEmitters = cell.AudioEmitters.Count > 0 ? cell.AudioEmitters.Select(e => new CellAudioEmitterDto
        {
            Id = e.Id,
            Name = e.Name,
            Clip = string.IsNullOrEmpty(e.Clip) ? null : e.Clip,
            Position = [e.Position.X, e.Position.Y, e.Position.Z],
            Volume = e.Volume,
            Pitch = e.Pitch,
            MinDistance = e.MinDistance,
            MaxDistance = e.MaxDistance,
            Rolloff = e.Rolloff,
            Looping = e.Looping,
            Occlude = e.Occlude,
            NightOnly = e.NightOnly ? true : null,
            Enabled = e.Enabled ? null : false
        }).ToList() : null
    };

    private static LevelCell FromDto(CellDto dto)
    {
        var coord = dto.Coord is { Length: 2 } ? new Vector2i(dto.Coord[0], dto.Coord[1]) : Vector2i.Zero;
        var cell = new LevelCell { Coord = coord, HlodMesh = dto.HlodMesh };

        if (dto.Objects is not null)
        {
            foreach (var o in dto.Objects)
            {
                var col = Enum.TryParse<ColliderMode>(o.Collider, ignoreCase: true, out var parsed)
                    ? parsed
                    : ColliderMode.None;
                cell.Objects.Add(new LevelObject
                {
                    Id = o.Id ?? Guid.NewGuid(),
                    Name = string.IsNullOrWhiteSpace(o.Name) ? "Object" : o.Name,
                    Mesh = o.Mesh ?? "",
                    Position = ToVec3(o.Position, Vector3.Zero),
                    Rotation = ToVec3(o.Rotation, Vector3.Zero),
                    Scale = ToVec3(o.Scale, Vector3.One),
                    Layer = o.Layer ?? "",
                    Tags = o.Tags ?? [],
                    Static = o.Static ?? true,
                    CastShadows = o.CastShadows ?? true,
                    Collider = col,
                    ClearVegetationPadding = o.ClearVegetationPadding ?? 0f,
                    Graphs = LevelGraphRef.FromDtos(o.Graphs)
                });
            }
        }

        if (dto.Lights is not null)
        {
            foreach (var l in dto.Lights)
            {
                cell.Lights.Add(new LevelLight
                {
                    Id = l.Id ?? Guid.NewGuid(),
                    Name = string.IsNullOrWhiteSpace(l.Name) ? "Light" : l.Name,
                    Type = string.Equals(l.Type, "spot", StringComparison.OrdinalIgnoreCase) ? LevelLightType.Spot : LevelLightType.Point,
                    Position = ToVec3(l.Position, Vector3.Zero),
                    Rotation = ToVec3(l.Rotation, Vector3.Zero),
                    Color = ToVec3(l.Color, Vector3.One),
                    Intensity = l.Intensity ?? LevelLight.DefaultIntensityCandela,
                    Radius = l.Radius ?? 12f,
                    InnerConeDegrees = l.InnerConeDegrees ?? 25f,
                    OuterConeDegrees = l.OuterConeDegrees ?? 40f,
                    NightOnly = l.NightOnly ?? false,
                    Enabled = l.Enabled ?? true
                });
            }
        }

        if (dto.Volumes is not null)
        {
            foreach (var v in dto.Volumes)
            {
                var kind = Enum.TryParse<LevelVolumeKind>(v.Kind, ignoreCase: true, out var pk) ? pk : LevelVolumeKind.Trigger;
                var shape = Enum.TryParse<LevelVolumeShape>(v.Shape, ignoreCase: true, out var ps) ? ps : LevelVolumeShape.Box;
                cell.Volumes.Add(new LevelVolume
                {
                    Id = v.Id ?? Guid.NewGuid(),
                    Name = string.IsNullOrWhiteSpace(v.Name) ? "Volume" : v.Name,
                    Kind = kind,
                    Shape = shape,
                    Position = ToVec3(v.Position, Vector3.Zero),
                    Rotation = ToVec3(v.Rotation, Vector3.Zero),
                    Extents = ToVec3(v.Extents, new Vector3(4f, 3f, 4f)),
                    Tags = v.Tags ?? []
                });
            }
        }

        if (dto.Decals is not null)
        {
            foreach (var d in dto.Decals)
            {
                cell.Decals.Add(new LevelDecal
                {
                    Id = d.Id ?? Guid.NewGuid(),
                    Name = string.IsNullOrWhiteSpace(d.Name) ? "Decal" : d.Name,
                    Position = ToVec3(d.Position, Vector3.Zero),
                    Rotation = ToVec3(d.Rotation, Vector3.Zero),
                    Scale = ToVec3(d.Scale, new Vector3(2f, 1f, 2f)),
                    AlbedoTexture = d.AlbedoTexture ?? "",
                    NormalTexture = d.NormalTexture ?? "",
                    OrmTexture = d.OrmTexture ?? "",
                    TintAndOpacity = d.TintAndOpacity is { Length: 4 }
                        ? new Vector4(d.TintAndOpacity[0], d.TintAndOpacity[1], d.TintAndOpacity[2], d.TintAndOpacity[3])
                        : Vector4.One,
                    Priority = (byte)Math.Clamp(d.Priority ?? 0, 0, 255),
                    FadeAngleCos = d.FadeAngleCos ?? 0.25f,
                    Channels = d.Channels.HasValue ? (DecalChannelMask)d.Channels.Value : DecalChannelMask.All,
                    Enabled = d.Enabled ?? true
                });
            }
        }

        if (dto.AudioEmitters is not null)
        {
            foreach (var e in dto.AudioEmitters)
            {
                cell.AudioEmitters.Add(new LevelAudioEmitter
                {
                    Id = e.Id ?? Guid.NewGuid(),
                    Name = string.IsNullOrWhiteSpace(e.Name) ? "Audio Emitter" : e.Name,
                    Clip = e.Clip ?? "",
                    Position = ToVec3(e.Position, Vector3.Zero),
                    Volume = e.Volume ?? 0.85f,
                    Pitch = e.Pitch ?? 1f,
                    MinDistance = e.MinDistance ?? 2f,
                    MaxDistance = e.MaxDistance ?? 28f,
                    Rolloff = e.Rolloff ?? 1.2f,
                    Looping = e.Looping ?? true,
                    Occlude = e.Occlude ?? true,
                    NightOnly = e.NightOnly ?? false,
                    Enabled = e.Enabled ?? true
                });
            }
        }

        return cell;
    }

    private static Vector3 ToVec3(float[]? arr, Vector3 fallback) =>
        arr is { Length: 3 } ? new Vector3(arr[0], arr[1], arr[2]) : fallback;

    private sealed class CellDto
    {
        public int[]? Coord { get; set; }
        public string? HlodMesh { get; set; }
        public List<CellObjectDto>? Objects { get; set; }
        public List<CellLightDto>? Lights { get; set; }
        public List<CellVolumeDto>? Volumes { get; set; }
        public List<CellDecalDto>? Decals { get; set; }
        public List<CellAudioEmitterDto>? AudioEmitters { get; set; }
    }

    private sealed class CellObjectDto
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? Mesh { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Scale { get; set; }
        public string? Layer { get; set; }
        public string[]? Tags { get; set; }
        public bool? Static { get; set; }
        public bool? CastShadows { get; set; }
        public string? Collider { get; set; }
        public float? ClearVegetationPadding { get; set; }
        public List<LevelGraphRef.Dto>? Graphs { get; set; }
    }

    private sealed class CellLightDto
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? Type { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Color { get; set; }
        public float? Intensity { get; set; }
        public float? Radius { get; set; }
        public float? InnerConeDegrees { get; set; }
        public float? OuterConeDegrees { get; set; }
        public bool? NightOnly { get; set; }
        public bool? Enabled { get; set; }
    }

    private sealed class CellVolumeDto
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? Kind { get; set; }
        public string? Shape { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Extents { get; set; }
        public string[]? Tags { get; set; }
    }

    private sealed class CellDecalDto
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public float[]? Position { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Scale { get; set; }
        public string? AlbedoTexture { get; set; }
        public string? NormalTexture { get; set; }
        public string? OrmTexture { get; set; }
        public float[]? TintAndOpacity { get; set; }
        public int? Priority { get; set; }
        public float? FadeAngleCos { get; set; }
        public uint? Channels { get; set; }
        public bool? Enabled { get; set; }
    }

    private sealed class CellAudioEmitterDto
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? Clip { get; set; }
        public float[]? Position { get; set; }
        public float? Volume { get; set; }
        public float? Pitch { get; set; }
        public float? MinDistance { get; set; }
        public float? MaxDistance { get; set; }
        public float? Rolloff { get; set; }
        public bool? Looping { get; set; }
        public bool? Occlude { get; set; }
        public bool? NightOnly { get; set; }
        public bool? Enabled { get; set; }
    }
}
