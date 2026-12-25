using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Procedural shader variant used to shade a <see cref="SurfaceMaterial" />.</summary>
public enum SurfaceMaterialVariant : uint
{
    Meadow = 0,
    Soil = 1,
    Rock = 2,
    ForestFloor = 3,
    FurrowedBark = 4,
    PaperyBark = 5,
    PlatedBark = 6,
    Textured = 7
}

/// <summary>
///     128-byte GPU record for one material in the 256-entry table (32 KiB total).
///     Strictly <c>float4</c>-aligned with no bare <c>float3</c> fields so C# and Slang std430 layouts match identically.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SurfaceMaterialGpu
{
    public const uint FlagPresent = 1u << 0;
    public const uint FlagPaintable = 1u << 1;

    /// <summary>xyz = low linear RGB colour, w = base roughness.</summary>
    public Vector4 LowColorRoughness;

    /// <summary>xyz = high linear RGB colour, w = grass growth response [0..1].</summary>
    public Vector4 HighColorGrass;

    /// <summary>xyz = accent linear RGB colour, w = tree growth response [0..1].</summary>
    public Vector4 AccentColorTrees;

    /// <summary>Snow accumulation multiplier [0..2].</summary>
    public float SnowResponse;

    /// <summary><see cref="SurfaceMaterialVariant" /> value (0..7).</summary>
    public uint Variant;

    /// <summary>Bit flags (<see cref="FlagPresent" />, <see cref="FlagPaintable" />).</summary>
    public uint Flags;

    /// <summary>Variant-specific scalar (e.g. strata strength or moisture darkening).</summary>
    public float Extra0;

    /// <summary>Procedural surface noise scale (<see cref="SurfaceMaterialSettings.Scale" />).</summary>
    public float Scale;

    /// <summary>Procedural domain warp strength. 0 tiles a texture as it is instead of shuffling its copies.</summary>
    public float WarpStrength;

    /// <summary>Procedural displacement height.</summary>
    public float DisplacementHeight;

    /// <summary>Procedural normal intensity.</summary>
    public float NormalIntensity;

    /// <summary>Procedural FBM octave count.</summary>
    public uint NoiseOctaves;

    /// <summary>Near procedural ground detail weight [0..1].</summary>
    public float UnderstoryWeight;

    /// <summary>Bindless height texture index + 1 for <see cref="SurfaceMaterialVariant.Textured" /> (0 = none).</summary>
    public uint HeightTexIdx;

    /// <summary>Variant-specific extra parameter 2.</summary>
    public float Extra2;

    /// <summary>xyz = secondary/far colour tint, w = high roughness.</summary>
    public Vector4 SecondaryColorRoughnessHigh;

    /// <summary>Bindless albedo texture index + 1 for <see cref="SurfaceMaterialVariant.Textured" /> (0 = none).</summary>
    public uint AlbedoTexIdx;

    /// <summary>Bindless normal texture index + 1 for <see cref="SurfaceMaterialVariant.Textured" /> (0 = none).</summary>
    public uint NormalTexIdx;

    /// <summary>Bindless ORM (AO/Roughness/Metallic) texture index + 1 (0 = none).</summary>
    public uint OrmTexIdx;

    /// <summary>World-space tile size in metres for textured projection.</summary>
    public float TileMeters;
}

/// <summary>One material definition in a level's 256-entry material table.</summary>
public sealed record SurfaceMaterial
{
    public byte Id { get; init; }
    public string Name { get; init; } = "";
    public SurfaceMaterialVariant Variant { get; init; }
    public Vector3 Low { get; init; }
    public Vector3 High { get; init; }
    public Vector3 Accent { get; init; }
    public Vector3 Secondary { get; init; }
    public float Roughness { get; init; } = 0.92f;
    public float RoughnessHigh { get; init; } = 0.96f;
    public float Grass { get; init; }
    public float Trees { get; init; }

    /// <summary>How tall its grass grows, from <see cref="MinGrassHeight" /> for a mown lawn to <see cref="MaxGrassHeight" />; a meadow has 1.</summary>
    public float GrassHeight { get; init; } = 1f;

    public const float MinGrassHeight = 0.08f;
    public const float MaxGrassHeight = 2f;

    public float Snow { get; init; } = 1f;
    public float Extra0 { get; init; } = 1f;
    public float UnderstoryWeight { get; init; } = 1f;
    public SurfaceMaterialSettings Settings { get; init; } = new(4.6f, 4, 0.43f, 0.045f, 0.043f);

    /// <summary>What a game plays and simulates for feet on this material; empty means <see cref="DefaultFootstepTag" />.</summary>
    public string FootstepTag { get; init; } = "";

    /// <summary>Relative or imported asset path to albedo KTX2/PNG texture when <see cref="Variant" /> is <see cref="SurfaceMaterialVariant.Textured" />.</summary>
    public string AlbedoTexture { get; init; } = "";

    /// <summary>Relative or imported asset path to tangent-space normal KTX2/PNG texture.</summary>
    public string NormalTexture { get; init; } = "";

    /// <summary>Relative or imported asset path to ORM (R=AO, G=Roughness, B=Metallic) KTX2/PNG texture.</summary>
    public string OrmTexture { get; init; } = "";

    /// <summary>
    ///     Relative or imported asset path to a texture of the ground's relief. Close to the camera its black parts lie
    ///     <see cref="SurfaceMaterialSettings.DisplacementHeight" /> metres below its white ones.
    /// </summary>
    public string HeightTexture { get; init; } = "";

    /// <summary>World-space metres per texture tile repeat for <see cref="SurfaceMaterialVariant.Textured" />.</summary>
    public float TileMeters { get; init; } = 2.5f;

    /// <summary><see cref="FootstepTag" />, or the variant's default when it is empty.</summary>
    public string EffectiveFootstepTag => FootstepTag.Length > 0 ? FootstepTag : DefaultFootstepTag(Variant);

    /// <summary>The footstep tag a variant's materials have unless they set their own.</summary>
    public static string DefaultFootstepTag(SurfaceMaterialVariant variant) => variant switch
    {
        SurfaceMaterialVariant.Meadow => "grass",
        SurfaceMaterialVariant.Soil => "dirt",
        SurfaceMaterialVariant.Rock => "stone",
        SurfaceMaterialVariant.ForestFloor => "leaves",
        SurfaceMaterialVariant.Textured => "stone",
        _ => "wood"
    };

    /// <summary>Bark variants (4..6) are assigned via <c>treeBark</c>, not painted on terrain.</summary>
    public bool IsBark => Variant is SurfaceMaterialVariant.FurrowedBark
        or SurfaceMaterialVariant.PaperyBark
        or SurfaceMaterialVariant.PlatedBark;

    public bool Paintable => !IsBark;

    public SurfaceMaterialGpu ToGpu(uint albedoTexIdx = 0u, uint normalTexIdx = 0u, uint ormTexIdx = 0u, uint heightTexIdx = 0u) => new()
    {
        LowColorRoughness = new Vector4(Low.X, Low.Y, Low.Z, Math.Clamp(Roughness, 0.04f, 1f)),
        HighColorGrass = new Vector4(High.X, High.Y, High.Z, Math.Clamp(Grass, 0f, 1f)),
        AccentColorTrees = new Vector4(Accent.X, Accent.Y, Accent.Z, Math.Clamp(Trees, 0f, 1f)),
        SnowResponse = Math.Clamp(Snow, 0f, 2f),
        Variant = (uint)Variant,
        Flags = SurfaceMaterialGpu.FlagPresent | (Paintable ? SurfaceMaterialGpu.FlagPaintable : 0u),
        Extra0 = Extra0,
        Scale = Settings.Scale,
        WarpStrength = Settings.WarpStrength,
        DisplacementHeight = Settings.DisplacementHeight,
        NormalIntensity = Settings.NormalIntensity,
        NoiseOctaves = Settings.NoiseOctaves,
        UnderstoryWeight = UnderstoryWeight,
        SecondaryColorRoughnessHigh = new Vector4(Secondary.X, Secondary.Y, Secondary.Z, Math.Clamp(RoughnessHigh, 0.04f, 1f)),
        AlbedoTexIdx = albedoTexIdx,
        NormalTexIdx = normalTexIdx,
        OrmTexIdx = ormTexIdx,
        HeightTexIdx = heightTexIdx,
        TileMeters = Math.Clamp(TileMeters, 0.1f, 256f)
    };

    public static bool IsValidVariant(SurfaceMaterialVariant variant) =>
        (uint)variant <= (uint)SurfaceMaterialVariant.Textured;

    public static string VariantToJson(SurfaceMaterialVariant variant) => variant switch
    {
        SurfaceMaterialVariant.Meadow => "meadow",
        SurfaceMaterialVariant.Soil => "soil",
        SurfaceMaterialVariant.Rock => "rock",
        SurfaceMaterialVariant.ForestFloor => "forest floor",
        SurfaceMaterialVariant.FurrowedBark => "furrowed bark",
        SurfaceMaterialVariant.PaperyBark => "papery bark",
        SurfaceMaterialVariant.PlatedBark => "plated bark",
        SurfaceMaterialVariant.Textured => "textured",
        _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "Unknown surface material variant.")
    };

    public static bool TryParseVariant(string? text, out SurfaceMaterialVariant variant)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "meadow" or "grass":
                variant = SurfaceMaterialVariant.Meadow; return true;
            case "soil" or "dirt":
                variant = SurfaceMaterialVariant.Soil; return true;
            case "rock" or "stone":
                variant = SurfaceMaterialVariant.Rock; return true;
            case "forest floor" or "forest_floor" or "forestfloor" or "tree":
                variant = SurfaceMaterialVariant.ForestFloor; return true;
            case "furrowed bark" or "furrowed_bark" or "furrowedbark" or "oak bark":
                variant = SurfaceMaterialVariant.FurrowedBark; return true;
            case "papery bark" or "papery_bark" or "paperybark" or "birch bark":
                variant = SurfaceMaterialVariant.PaperyBark; return true;
            case "plated bark" or "plated_bark" or "platedbark" or "spruce bark":
                variant = SurfaceMaterialVariant.PlatedBark; return true;
            case "textured":
                variant = SurfaceMaterialVariant.Textured; return true;
            default:
                variant = default; return false;
        }
    }
}

/// <summary>256-entry material table: IDs 0–6 are built-in Forest materials, 7–15 reserved, 16–255 level-defined.</summary>
public sealed class SurfaceMaterialTable
{
    public const int Capacity = 256;
    public const byte BuiltInGrass = 0;
    public const byte BuiltInDirt = 1;
    public const byte BuiltInStone = 2;
    public const byte BuiltInForestFloor = 3;
    public const byte BuiltInOakBark = 4;
    public const byte BuiltInBirchBark = 5;
    public const byte BuiltInSpruceBark = 6;
    public const byte FirstReservedId = 7;
    public const byte FirstCustomId = 16;

    private static readonly SurfaceMaterialSettings DefaultGroundSettings = new(
        scale: 4.6f, noiseOctaves: 4, warpStrength: 0.43f, displacementHeight: 0.045f, normalIntensity: 0.043f);

    private readonly SurfaceMaterial?[] _entries = new SurfaceMaterial?[Capacity];

    static SurfaceMaterialTable()
    {
        if (Unsafe.SizeOf<SurfaceMaterialGpu>() != 128)
            throw new InvalidOperationException($"SurfaceMaterialGpu must be 128 bytes, got {Unsafe.SizeOf<SurfaceMaterialGpu>()}.");
    }

    public SurfaceMaterialTable()
    {
        foreach (var builtIn in CreateBuiltIns())
            _entries[builtIn.Id] = builtIn;
    }

    public SurfaceMaterial? this[byte id] => _entries[id];

    public bool Contains(byte id) => _entries[id] is not null;

    public int Count
    {
        get
        {
            var count = 0;
            for (var i = 0; i < Capacity; i++)
                if (_entries[i] is not null) count++;
            return count;
        }
    }

    public IEnumerable<SurfaceMaterial> All
    {
        get
        {
            for (var i = 0; i < Capacity; i++)
                if (_entries[i] is { } mat) yield return mat;
        }
    }

    public IEnumerable<SurfaceMaterial> CustomMaterials
    {
        get
        {
            for (int i = FirstCustomId; i < Capacity; i++)
                if (_entries[i] is { } mat) yield return mat;
        }
    }

    /// <summary>Sets or replaces a material record (built-in 0–6 or custom 16–255; IDs 7–15 are reserved).</summary>
    public void Set(SurfaceMaterial material)
    {
        ArgumentNullException.ThrowIfNull(material);
        if (material.Id >= FirstReservedId && material.Id < FirstCustomId)
            throw new ArgumentOutOfRangeException(nameof(material), $"Material ID {material.Id} is in the reserved range 7..15.");
        if (!SurfaceMaterial.IsValidVariant(material.Variant))
            throw new ArgumentOutOfRangeException(nameof(material), $"Unknown material variant {material.Variant}.");
        _entries[material.Id] = material;
    }

    /// <summary>Allocates the next free custom ID (16..255) by copying a template material, or throws if the table is full.</summary>
    public SurfaceMaterial AddVariant(SurfaceMaterial template, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        for (int id = FirstCustomId; id < Capacity; id++)
        {
            if (_entries[id] is not null) continue;
            var copy = template with
            {
                Id = (byte)id,
                Name = string.IsNullOrWhiteSpace(name) ? $"{template.Name} {id - FirstCustomId + 1}" : name
            };
            _entries[id] = copy;
            return copy;
        }
        throw new InvalidOperationException("Material table is full (maximum 256 materials).");
    }

    public bool TryAllocateId(out byte id)
    {
        for (int i = FirstCustomId; i < Capacity; i++)
        {
            if (_entries[i] is null)
            {
                id = (byte)i;
                return true;
            }
        }
        id = 0;
        return false;
    }

    public bool RemoveCustom(byte id)
    {
        if (id < FirstCustomId || _entries[id] is null) return false;
        _entries[id] = null;
        return true;
    }

    public void FillGpuBuffer(
        Span<SurfaceMaterialGpu> destination,
        Func<SurfaceMaterial, (uint AlbedoTexIdx, uint NormalTexIdx, uint OrmTexIdx, uint HeightTexIdx)>? resolveTextures = null)
    {
        if (destination.Length < Capacity)
            throw new ArgumentException($"Destination must have at least {Capacity} entries.", nameof(destination));
        destination.Clear();
        for (var i = 0; i < Capacity; i++)
        {
            if (_entries[i] is not { } mat) continue;
            if (mat.Variant == SurfaceMaterialVariant.Textured && resolveTextures is not null)
            {
                var (albedo, normal, orm, height) = resolveTextures(mat);
                destination[i] = mat.ToGpu(albedo, normal, orm, height);
            }
            else
            {
                destination[i] = mat.ToGpu();
            }
        }
    }

    /// <summary>Built-in materials 0..6 holding Forest's exact colour and material constants.</summary>
    public static SurfaceMaterial[] CreateBuiltIns() =>
    [
        new SurfaceMaterial
        {
            Id = BuiltInGrass,
            Name = "Grass",
            Variant = SurfaceMaterialVariant.Meadow,
            Low = new Vector3(0.070f, 0.116f, 0.025f),
            High = new Vector3(0.104f, 0.128f, 0.032f),
            Accent = new Vector3(0.155f, 0.126f, 0.048f), // straw tone
            Secondary = new Vector3(0.070f, 0.115f, 0.028f), // near thatch
            Roughness = 0.95f,
            RoughnessHigh = 0.95f,
            Grass = 1f,
            Trees = 0f,
            Snow = 1f,
            UnderstoryWeight = 1f,
            Settings = DefaultGroundSettings
        },
        new SurfaceMaterial
        {
            Id = BuiltInDirt,
            Name = "Dirt",
            Variant = SurfaceMaterialVariant.Soil,
            Low = new Vector3(0.115f, 0.072f, 0.040f),
            High = new Vector3(0.155f, 0.102f, 0.056f),
            Accent = new Vector3(0.088f, 0.072f, 0.054f), // pebble/clay detail
            Secondary = new Vector3(0.115f, 0.072f, 0.040f),
            Roughness = 0.95f,
            RoughnessHigh = 0.98f,
            Grass = 0f,
            Trees = 0f,
            Snow = 1f,
            UnderstoryWeight = 0f,
            Settings = DefaultGroundSettings
        },
        new SurfaceMaterial
        {
            Id = BuiltInStone,
            Name = "Stone",
            Variant = SurfaceMaterialVariant.Rock,
            Low = new Vector3(0.145f, 0.140f, 0.128f),
            High = new Vector3(0.225f, 0.215f, 0.195f),
            Accent = new Vector3(0.320f, 0.310f, 0.290f), // alpine scree
            Secondary = new Vector3(0.180f, 0.175f, 0.160f),
            Roughness = 0.88f,
            RoughnessHigh = 0.96f,
            Grass = 0f,
            Trees = 0f,
            Snow = 1f,
            UnderstoryWeight = 0f,
            Settings = DefaultGroundSettings
        },
        new SurfaceMaterial
        {
            Id = BuiltInForestFloor,
            Name = "Forest floor",
            Variant = SurfaceMaterialVariant.ForestFloor,
            Low = new Vector3(0.040f, 0.031f, 0.014f),
            High = new Vector3(0.057f, 0.043f, 0.023f),
            Accent = new Vector3(0.185f, 0.095f, 0.024f), // autumn leaf litter
            Secondary = new Vector3(0.034f, 0.046f, 0.017f), // non-forestEdges base
            Roughness = 0.95f,
            RoughnessHigh = 0.95f,
            Grass = 1f,
            Trees = 1f,
            Snow = 1f,
            UnderstoryWeight = 1f,
            Settings = DefaultGroundSettings
        },
        new SurfaceMaterial
        {
            Id = BuiltInOakBark,
            Name = "Oak bark",
            Variant = SurfaceMaterialVariant.FurrowedBark,
            Low = new Vector3(0.140f, 0.112f, 0.088f),
            High = new Vector3(0.242f, 0.194f, 0.152f),
            Accent = new Vector3(0.055f, 0.115f, 0.035f), // moss tint
            Secondary = new Vector3(0.242f, 0.194f, 0.152f),
            Roughness = 0.88f,
            RoughnessHigh = 0.96f,
            Grass = 0f,
            Trees = 0f,
            Snow = 1f,
            Settings = TreeSpecies.Oak.BarkMaterial
        },
        new SurfaceMaterial
        {
            Id = BuiltInBirchBark,
            Name = "Birch bark",
            Variant = SurfaceMaterialVariant.PaperyBark,
            Low = new Vector3(0.068f, 0.060f, 0.052f), // fissured base
            High = new Vector3(0.760f, 0.720f, 0.660f), // papery white bark
            Accent = new Vector3(0.090f, 0.075f, 0.060f), // lenticels
            Secondary = new Vector3(0.760f, 0.720f, 0.660f),
            Roughness = 0.58f,
            RoughnessHigh = 0.90f,
            Grass = 0f,
            Trees = 0f,
            Snow = 1f,
            Settings = TreeSpecies.Birch.BarkMaterial
        },
        new SurfaceMaterial
        {
            Id = BuiltInSpruceBark,
            Name = "Spruce bark",
            Variant = SurfaceMaterialVariant.PlatedBark,
            Low = new Vector3(0.155f, 0.105f, 0.078f),
            High = new Vector3(0.265f, 0.180f, 0.135f),
            Accent = new Vector3(0.200f, 0.135f, 0.095f), // inner warm flake
            Secondary = new Vector3(0.265f, 0.180f, 0.135f),
            Roughness = 0.86f,
            RoughnessHigh = 0.95f,
            Grass = 0f,
            Trees = 0f,
            Snow = 1f,
            Settings = TreeSpecies.Spruce.BarkMaterial
        }
    ];
}
