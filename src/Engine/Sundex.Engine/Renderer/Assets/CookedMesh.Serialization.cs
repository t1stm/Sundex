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

        // Format v3 skinning streams, skeleton hierarchy, and animation clips.
        bw.Write(Joints.Length);
        bw.Write(Weights.Length);
        if (Joints.Length > 0) WriteStructArray(bw, Joints);
        if (Weights.Length > 0) WriteStructArray(bw, Weights);

        bw.Write(Skeleton is not null);
        if (Skeleton is not null)
        {
            var skel = Skeleton;
            var jointCount = skel.JointCount;
            bw.Write(jointCount);
            bw.Write(skel.SkinJointCount > 0 ? skel.SkinJointCount : jointCount);
            for (var j = 0; j < jointCount; j++) bw.Write(skel.JointNames[j] ?? "");
            WriteStructArray(bw, skel.ParentIndices);
            WriteStructArray(bw, skel.InverseBindMatrices);
            WriteStructArray(bw, skel.BindLocalTranslations);
            WriteStructArray(bw, skel.BindLocalRotations);
            WriteStructArray(bw, skel.BindLocalScales);
        }

        bw.Write(AnimationClips.Length);
        foreach (var clip in AnimationClips)
        {
            bw.Write(clip.Name ?? "");
            bw.Write(clip.DurationSeconds);
            bw.Write(clip.Channels.Length);
            foreach (var ch in clip.Channels)
            {
                bw.Write(ch.JointIndex);
                bw.Write((byte)ch.Target);
                bw.Write((byte)ch.Interpolation);
                bw.Write(ch.Times.Length);
                if (ch.Times.Length > 0) WriteStructArray(bw, ch.Times);
                bw.Write(ch.Values.Length);
                if (ch.Values.Length > 0) WriteStructArray(bw, ch.Values);
            }
        }

        // Format v4: how levels of detail change into each other, and the materials' relief.
        bw.Write(MeshletMorphs.Length);
        WriteStructArray(bw, MeshletMorphs);
        foreach (var mat in Materials)
        {
            WriteOptString(bw, mat.HeightTexture);
            bw.Write(mat.HeightDepth);
        }
    }

    public static CookedMesh Read(Stream stream)
    {
        using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var magic = br.ReadUInt32();
        if (magic != Magic) throw new InvalidDataException($"Invalid SXMS magic: 0x{magic:X8}");
        var ver = br.ReadUInt32();
        if (ver < LegacyFormatVersion || ver > FormatVersion)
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

        if (ver >= V2FormatVersion)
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

        if (ver >= V3FormatVersion)
        {
            var jointArrLen = br.ReadInt32();
            var weightArrLen = br.ReadInt32();
            if (jointArrLen < 0 || weightArrLen < 0)
                throw new InvalidDataException("Invalid cooked skinning stream counts.");
            if (jointArrLen > 0) mesh.Joints = ReadStructArray<CookedJoints4>(br, jointArrLen);
            if (weightArrLen > 0) mesh.Weights = ReadStructArray<CookedWeights4>(br, weightArrLen);

            if (br.ReadBoolean())
            {
                var jointCount = br.ReadInt32();
                var skinJointCount = br.ReadInt32();
                if (jointCount < 0 || skinJointCount < 0)
                    throw new InvalidDataException("Invalid cooked skeleton joint count.");
                var names = new string[jointCount];
                for (var j = 0; j < jointCount; j++) names[j] = br.ReadString();
                mesh.Skeleton = new CookedSkeleton
                {
                    JointNames = names,
                    SkinJointCount = skinJointCount,
                    ParentIndices = ReadStructArray<short>(br, jointCount),
                    InverseBindMatrices = ReadStructArray<Matrix4>(br, jointCount),
                    BindLocalTranslations = ReadStructArray<Vector3>(br, jointCount),
                    BindLocalRotations = ReadStructArray<Quaternion>(br, jointCount),
                    BindLocalScales = ReadStructArray<Vector3>(br, jointCount)
                };
            }

            var clipCount = br.ReadInt32();
            if (clipCount < 0) throw new InvalidDataException("Invalid cooked animation clip count.");
            var clips = new CookedAnimationClip[clipCount];
            for (var c = 0; c < clipCount; c++)
            {
                var name = br.ReadString();
                var duration = br.ReadSingle();
                var chCount = br.ReadInt32();
                if (chCount < 0) throw new InvalidDataException("Invalid animation channel count.");
                var channels = new CookedAnimationChannel[chCount];
                for (var k = 0; k < chCount; k++)
                {
                    var jointIdx = br.ReadInt32();
                    var target = (CookedAnimationTarget)br.ReadByte();
                    var interp = (CookedAnimationInterpolation)br.ReadByte();
                    var timeCount = br.ReadInt32();
                    var times = timeCount > 0 ? ReadStructArray<float>(br, timeCount) : [];
                    var valCount = br.ReadInt32();
                    var values = valCount > 0 ? ReadStructArray<float>(br, valCount) : [];
                    channels[k] = new CookedAnimationChannel
                    {
                        JointIndex = jointIdx,
                        Target = target,
                        Interpolation = interp,
                        Times = times,
                        Values = values
                    };
                }
                clips[c] = new CookedAnimationClip
                {
                    Name = name,
                    DurationSeconds = duration,
                    Channels = channels
                };
            }
            mesh.AnimationClips = clips;
        }
        if (ver >= FormatVersion)
        {
            var morphCount = br.ReadInt32();
            if (morphCount != 0 && morphCount != meshletVertCount) throw new InvalidDataException("Invalid cooked level of detail stream.");
            mesh.MeshletMorphs = ReadStructArray<uint>(br, morphCount);
            foreach (var mat in mesh.Materials)
            {
                mat.HeightTexture = ReadOptString(br);
                mat.HeightDepth = br.ReadSingle();
            }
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
