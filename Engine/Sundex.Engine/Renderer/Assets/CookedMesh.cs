using OpenTK.Mathematics;

namespace Sundex.Engine.Renderer.Assets;

public sealed partial class CookedMesh
{
    public const uint Magic = 0x534D5853; // "SXMS"
    public const uint FormatVersion = 1;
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
    public byte[] MeshletTriangles { get; set; } = [];
    public SubmeshDescriptor[] Submeshes { get; set; } = [];
    public LodDescriptor[] Lods { get; set; } = [];
    public CookedMaterial[] Materials { get; set; } = [];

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
