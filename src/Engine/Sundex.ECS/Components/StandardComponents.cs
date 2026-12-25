using System.Text.Json;
using Arch.Core;
using OpenTK.Mathematics;
using Sundex.Physics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.ECS.Components;

/// <summary>Stable 1:1 link to a <see cref="LevelObject.Id" />, <see cref="LevelLight.Id" />, or <see cref="LevelVolume.Id" />.</summary>
public struct LevelEntityId(Guid id)
{
    public Guid Id = id;
}

/// <summary>Authoritative local-space transform for an ECS entity.</summary>
public struct LocalTransform
{
    public Vector3 Position;
    public Quaternion Rotation;
    public Vector3 Scale;

    public LocalTransform(Vector3 position, Quaternion rotation, Vector3 scale)
    {
        Position = position;
        Rotation = rotation;
        Scale = scale;
    }

    public static LocalTransform Identity => new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    /// <summary>Converts a <see cref="LevelObject" /> transform (Euler degrees Rx * Ry * Rz) into a <see cref="LocalTransform" />.</summary>
    public static LocalTransform FromLevelObject(LevelObject obj) =>
        new(obj.Position, RotationFromEulerDegrees(obj.Rotation), obj.Scale);

    /// <summary>Splits <paramref name="matrix" /> into the transform whose <see cref="BuildMatrix" /> gives it back.</summary>
    // ponytail: position, rotation and scale can't hold shear, so a child turned against an unevenly scaled parent comes
    // back approximate (its position stays exact). Give ParentEntity an offset matrix if that shows.
    public static LocalTransform FromMatrix(Matrix4 matrix)
    {
        var scale = matrix.ExtractScale();
        if (matrix.Determinant < 0f)
        {
            scale.X = -scale.X;
            matrix.Row0 = -matrix.Row0;
        }
        return new LocalTransform(matrix.Row3.Xyz, matrix.ExtractRotation(), scale);
    }

    /// <summary>Builds a local-to-parent matrix matching <see cref="LevelObject.BuildWorldMatrix" />.</summary>
    public readonly Matrix4 BuildMatrix()
    {
        var scale = Scale == Vector3.Zero ? Vector3.One : Scale;
        var rot = Rotation == default ? Quaternion.Identity : Rotation;
        return Matrix4.CreateScale(scale)
               * Matrix4.CreateFromQuaternion(rot)
               * Matrix4.CreateTranslation(Position);
    }

    /// <summary>Converts Euler degrees [X, Y, Z] applied Rx * Ry * Rz into a quaternion.</summary>
    public static Quaternion RotationFromEulerDegrees(Vector3 eulerDegrees)
    {
        var m = Matrix4.CreateRotationX(MathHelper.DegreesToRadians(eulerDegrees.X))
                * Matrix4.CreateRotationY(MathHelper.DegreesToRadians(eulerDegrees.Y))
                * Matrix4.CreateRotationZ(MathHelper.DegreesToRadians(eulerDegrees.Z));
        return m.ExtractRotation();
    }
}

/// <summary>Zero-size tag component indicating <see cref="LocalTransform" /> changed and needs world/GPU sync.</summary>
public struct TransformDirty;

/// <summary>Computed hierarchical world matrix updated by <c>HierarchyTransformSystem</c>.</summary>
public struct WorldTransform(Matrix4 value)
{
    public Matrix4 Value = value;

    public static WorldTransform Identity => new(Matrix4.Identity);
}

/// <summary>Optional scene hierarchy link referencing the parent entity.</summary>
public struct ParentEntity(Entity parent)
{
    public Entity Parent = parent;
}

/// <summary>References GPU scene instance indices owned by this entity.</summary>
public struct RenderMesh
{
    public int HandleOffset;
    public int HandleCount;
    public bool Transparent;
    public bool CastShadows;
    public bool Visible;

    public RenderMesh(int handleOffset, int handleCount, bool transparent, bool castShadows = true, bool visible = true)
    {
        HandleOffset = handleOffset;
        HandleCount = handleCount;
        Transparent = transparent;
        CastShadows = castShadows;
        Visible = visible;
    }
}

/// <summary>Links a dynamic, kinematic, or static Box3D rigid body in <see cref="LevelPhysics.Physics" />.</summary>
public struct PhysicsBody
{
    public BodyId Body;
    public ColliderMode Mode;
    public bool SyncFromPhysics;

    public PhysicsBody(BodyId body, ColliderMode mode, bool syncFromPhysics)
    {
        Body = body;
        Mode = mode;
        SyncFromPhysics = syncFromPhysics;
    }
}

/// <summary>Dynamic or entity-attached light synced into <see cref="Sundex.Render3D.Scene3DData.Lights" />.</summary>
public struct LightEmitter
{
    public LevelLightType Type;
    public Vector3 Color;
    /// <summary>Luminous intensity in candela (cd).</summary>
    public float Intensity;
    public float Radius;
    public float InnerCone;
    public float OuterCone;
    public bool NightOnly;

    public static LightEmitter Default => new()
    {
        Type = LevelLightType.Point,
        Color = LevelLight.KelvinToLinearRgb(LevelLight.LanternKelvin),
        Intensity = LevelLight.DefaultIntensityCandela,
        Radius = 16f,
        InnerCone = 22f,
        OuterCone = 38f,
        NightOnly = false
    };
}

/// <summary>Marks an entity that stands where a <see cref="LevelGrownTree" /> grows.</summary>
public struct GrownTree
{
    public TreeKind Species;
    /// <summary>From 0, a sapling, to 1.</summary>
    public float Age;
    public bool Dead;
}

/// <summary>Links an entity to a level volume sensor receiving <see cref="VolumeTriggerEvent" /> dispatches.</summary>
public struct VolumeTrigger
{
    public Guid VolumeId;
    public LevelVolumeKind Kind;

    public VolumeTrigger(Guid volumeId, LevelVolumeKind kind)
    {
        VolumeId = volumeId;
        Kind = kind;
    }
}

/// <summary>Spatial audio emitter attached to an ECS entity synced into <c>Sundex.Audio</c>.</summary>
public struct AudioSource
{
    public string Clip;
    public float Volume;
    public float MinDist;
    public float MaxDist;
    public bool Looping;

    public static AudioSource Default => new()
    {
        Clip = "",
        Volume = 0.85f,
        MinDist = 2f,
        MaxDist = 28f,
        Looping = true
    };
}

/// <summary>Cold entity metadata kept separate from hot transform/physics archetype chunks.</summary>
public struct EntityMeta
{
    private static readonly Dictionary<string, JsonElement> NoProperties = [];

    public string Name;
    public string Layer;
    public string[] Tags;

    /// <summary>The object's custom properties from the level, as the editor's Properties section sets them.</summary>
    public IReadOnlyDictionary<string, JsonElement> Properties;

    public EntityMeta(string name, string layer = "", string[]? tags = null,
        IReadOnlyDictionary<string, JsonElement>? properties = null)
    {
        Name = name;
        Layer = layer;
        Tags = tags ?? [];
        Properties = properties ?? NoProperties;
    }
}
