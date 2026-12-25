using OpenTK.Mathematics;

namespace Sundex.Engine.Renderer.Assets;

public sealed partial class CookedMesh
{
    public const uint Magic = 0x534D5853; // "SXMS"

    /// <summary>The cooked mesh file extension.</summary>
    public const string FileExtension = ".snx.mesh";

    /// <summary>The extension v1 levels saved cooked meshes with, still read.</summary>
    public const string LegacyFileExtension = ".sxms";
    public const uint FormatVersion = 4;
    public const uint V3FormatVersion = 3;
    public const uint V2FormatVersion = 2;
    public const uint LegacyFormatVersion = 1;
    public const int MaxMeshletVertices = 64;
    public const int MaxMeshletTriangles = 124;

    public MeshPositionMode PositionMode { get; set; } = MeshPositionMode.Float3;
    public Vector3 DequantScale { get; set; } = Vector3.One;
    public Vector3 DequantOffset { get; set; } = Vector3.Zero;
    public Vector3 BoundsMin { get; set; }
    public Vector3 BoundsMax { get; set; }
    public Vector3 BoundsCenter { get; set; }
    public float BoundsRadius { get; set; }

    public Vector3[] FloatPositions { get; set; } = [];
    public CookedSnorm16x4[] QuantizedPositions { get; set; } = [];
    public CookedOctahedral16x2[] Normals { get; set; } = [];
    public CookedOctahedral16x2[] Tangents { get; set; } = [];
    public sbyte[] TangentSigns { get; set; } = [];
    public CookedHalf2[] UVs { get; set; } = [];

    public uint[] Indices { get; set; } = [];
    public MeshletDescriptor[] Meshlets { get; set; } = [];
    public uint[] MeshletVertices { get; set; } = [];

    /// <summary>
    ///     For each of <see cref="MeshletVertices" />, the vertex it has become in the next level of detail, or itself. Empty
    ///     when levels don't change into each other.
    /// </summary>
    public uint[] MeshletMorphs { get; set; } = [];
    public byte[] MeshletTriangles { get; set; } = [];
    public SubmeshDescriptor[] Submeshes { get; set; } = [];
    public LodDescriptor[] Lods { get; set; } = [];
    public CookedMaterial[] Materials { get; set; } = [];

    /// <summary>Pre-cooked convex hull vertices embedded in format v2 for zero-cost Box3D hull creation.</summary>
    public Vector3[] ColliderHullVertices { get; set; } = [];

    /// <summary>Pre-cooked simplified static collision mesh vertices embedded in format v2.</summary>
    public Vector3[] ColliderVertices { get; set; } = [];

    /// <summary>Pre-cooked simplified static collision triangle indices embedded in format v2.</summary>
    public uint[] ColliderIndices { get; set; } = [];

    public bool HasCookedCollider => ColliderHullVertices.Length > 0 || ColliderIndices.Length >= 3;

    /// <summary>Per-vertex bone indices embedded in format v3 (empty for unskinned meshes).</summary>
    public CookedJoints4[] Joints { get; set; } = [];

    /// <summary>Per-vertex normalized bone weights embedded in format v3 (empty for unskinned meshes).</summary>
    public CookedWeights4[] Weights { get; set; } = [];

    /// <summary>Skeleton hierarchy and bind pose embedded in format v3 (null for unskinned meshes).</summary>
    public CookedSkeleton? Skeleton { get; set; }

    /// <summary>Skeletal animation clips embedded in format v3.</summary>
    public CookedAnimationClip[] AnimationClips { get; set; } = [];

    public bool IsSkinned => Skeleton is { JointCount: > 0 } && Joints.Length == VertexCount && Weights.Length == VertexCount && VertexCount > 0;

    public int VertexCount => PositionMode == MeshPositionMode.Float3
        ? FloatPositions.Length
        : QuantizedPositions.Length;

    public Vector3 DequantizePosition(int index)
    {
        if (PositionMode == MeshPositionMode.Float3)
            return FloatPositions[index];

        var q = QuantizedPositions[index];
        return new Vector3(
            q.X / 32767f * DequantScale.X + DequantOffset.X,
            q.Y / 32767f * DequantScale.Y + DequantOffset.Y,
            q.Z / 32767f * DequantScale.Z + DequantOffset.Z);
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var fs = File.Create(path);
        Write(fs);
    }

    public static CookedMesh Load(string path)
    {
        using var fs = File.OpenRead(path);
        return Read(fs);
    }
}
