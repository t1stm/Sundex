using System.Runtime.InteropServices;
using System.Text;
using OpenTK.Mathematics;

namespace Sundex.Engine.Renderer.Assets;

public sealed partial class CookedMesh
{
    public void Write(Stream stream)
    {
        using var bw = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        bw.Write(Magic);
        bw.Write(FormatVersion);
        bw.Write((byte)PositionMode);
        bw.Write((byte)0);
        bw.Write((ushort)0);

        WriteVec3(bw, DequantScale);
        WriteVec3(bw, DequantOffset);
        WriteVec3(bw, BoundsMin);
        WriteVec3(bw, BoundsMax);
        WriteVec3(bw, BoundsCenter);
        bw.Write(BoundsRadius);

        bw.Write(VertexCount);
        bw.Write(Indices.Length);
        bw.Write(Meshlets.Length);
        bw.Write(MeshletVertices.Length);
        bw.Write(MeshletTriangles.Length);
        bw.Write(Submeshes.Length);
        bw.Write(Lods.Length);
        bw.Write(Materials.Length);

        if (PositionMode == MeshPositionMode.Float3)
            WriteStructArray(bw, FloatPositions);
        else
            WriteStructArray(bw, QuantizedPositions);

        WriteStructArray(bw, Normals);
        WriteStructArray(bw, Tangents);
        bw.Write(MemoryMarshal.AsBytes(TangentSigns.AsSpan()));
        WriteStructArray(bw, UVs);

        WriteStructArray(bw, Indices);
        WriteStructArray(bw, Meshlets);
        WriteStructArray(bw, MeshletVertices);
        bw.Write(MeshletTriangles);
        WriteStructArray(bw, Submeshes);
        WriteStructArray(bw, Lods);

        foreach (var mat in Materials)
        {
            bw.Write(mat.Name);
            bw.Write(mat.BaseColorFactor.X);
            bw.Write(mat.BaseColorFactor.Y);
            bw.Write(mat.BaseColorFactor.Z);
            bw.Write(mat.BaseColorFactor.W);
            bw.Write(mat.MetallicFactor);
            bw.Write(mat.RoughnessFactor);
            WriteVec3(bw, mat.EmissiveFactor);
            bw.Write((byte)mat.AlphaMode);
            bw.Write(mat.AlphaCutoff);
            WriteOptString(bw, mat.BaseColorTexture);
            WriteOptString(bw, mat.NormalTexture);
            WriteOptString(bw, mat.MetallicRoughnessTexture);
            WriteOptString(bw, mat.EmissiveTexture);
        }

        // Format v2 embedded pre-cooked static collider section.
        bw.Write(ColliderHullVertices.Length);
        bw.Write(ColliderVertices.Length);
        bw.Write(ColliderIndices.Length);
        if (ColliderHullVertices.Length > 0) WriteStructArray(bw, ColliderHullVertices);
        if (ColliderVertices.Length > 0) WriteStructArray(bw, ColliderVertices);
        if (ColliderIndices.Length > 0) WriteStructArray(bw, ColliderIndices);
    }

    public static CookedMesh Read(Stream stream)
    {
        using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var magic = br.ReadUInt32();
        if (magic != Magic) throw new InvalidDataException($"Invalid SXMS magic: 0x{magic:X8}");
        var ver = br.ReadUInt32();
        if (ver is not (LegacyFormatVersion or FormatVersion))
            throw new InvalidDataException($"Unsupported SXMS version: {ver}");

        var mode = (MeshPositionMode)br.ReadByte();
        br.ReadByte();
        br.ReadUInt16();

        var mesh = new CookedMesh
        {
            PositionMode = mode,
            DequantScale = ReadVec3(br),
            DequantOffset = ReadVec3(br),
            BoundsMin = ReadVec3(br),
            BoundsMax = ReadVec3(br),
            BoundsCenter = ReadVec3(br),
            BoundsRadius = br.ReadSingle()
        };

        var vertCount = br.ReadInt32();
        var idxCount = br.ReadInt32();
        var meshletCount = br.ReadInt32();
        var meshletVertCount = br.ReadInt32();
        var meshletTriBytes = br.ReadInt32();
        var submeshCount = br.ReadInt32();
        var lodCount = br.ReadInt32();
        var matCount = br.ReadInt32();

        if (mode == MeshPositionMode.Float3)
            mesh.FloatPositions = ReadStructArray<Vector3>(br, vertCount);
        else
            mesh.QuantizedPositions = ReadStructArray<CookedSnorm16x4>(br, vertCount);

        mesh.Normals = ReadStructArray<CookedOctahedral16x2>(br, vertCount);
        mesh.Tangents = ReadStructArray<CookedOctahedral16x2>(br, vertCount);
        mesh.TangentSigns = new sbyte[vertCount];
        br.BaseStream.ReadExactly(MemoryMarshal.AsBytes(mesh.TangentSigns.AsSpan()));
        mesh.UVs = ReadStructArray<CookedHalf2>(br, vertCount);

        mesh.Indices = ReadStructArray<uint>(br, idxCount);
        mesh.Meshlets = ReadStructArray<MeshletDescriptor>(br, meshletCount);
        mesh.MeshletVertices = ReadStructArray<uint>(br, meshletVertCount);
        mesh.MeshletTriangles = br.ReadBytes(meshletTriBytes);
        mesh.Submeshes = ReadStructArray<SubmeshDescriptor>(br, submeshCount);
        mesh.Lods = ReadStructArray<LodDescriptor>(br, lodCount);

        mesh.Materials = new CookedMaterial[matCount];
        for (var i = 0; i < matCount; i++)
        {
            mesh.Materials[i] = new CookedMaterial
            {
                Name = br.ReadString(),
                BaseColorFactor = new Vector4(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle()),
                MetallicFactor = br.ReadSingle(),
                RoughnessFactor = br.ReadSingle(),
                EmissiveFactor = ReadVec3(br),
                AlphaMode = (CookedAlphaMode)br.ReadByte(),
                AlphaCutoff = br.ReadSingle(),
                BaseColorTexture = ReadOptString(br),
                NormalTexture = ReadOptString(br),
                MetallicRoughnessTexture = ReadOptString(br),
                EmissiveTexture = ReadOptString(br)
            };
        }

        if (ver >= FormatVersion)
        {
            var hullCount = br.ReadInt32();
            var colVertCount = br.ReadInt32();
            var colIdxCount = br.ReadInt32();
            if (hullCount < 0 || colVertCount < 0 || colIdxCount < 0)
                throw new InvalidDataException("Invalid cooked collider counts.");
            if (hullCount > 0) mesh.ColliderHullVertices = ReadStructArray<Vector3>(br, hullCount);
            if (colVertCount > 0) mesh.ColliderVertices = ReadStructArray<Vector3>(br, colVertCount);
            if (colIdxCount > 0) mesh.ColliderIndices = ReadStructArray<uint>(br, colIdxCount);
        }
        return mesh;
    }

    private static void WriteVec3(BinaryWriter bw, Vector3 v)
    {
        bw.Write(v.X); bw.Write(v.Y); bw.Write(v.Z);
    }

    private static Vector3 ReadVec3(BinaryReader br) =>
        new(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

    private static void WriteOptString(BinaryWriter bw, string? s)
    {
        bw.Write(s is not null);
        if (s is not null) bw.Write(s);
    }

    private static string? ReadOptString(BinaryReader br) =>
        br.ReadBoolean() ? br.ReadString() : null;

    private static void WriteStructArray<T>(BinaryWriter bw, T[] data) where T : unmanaged =>
        bw.Write(MemoryMarshal.AsBytes(data.AsSpan()));

    private static T[] ReadStructArray<T>(BinaryReader br, int count) where T : unmanaged
    {
        var arr = new T[count];
        br.BaseStream.ReadExactly(MemoryMarshal.AsBytes(arr.AsSpan()));
        return arr;
    }
}
