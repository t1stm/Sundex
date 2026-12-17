using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Renderer.Scene;

/// <summary>
///     Affine 3x4 skinning matrix (48 bytes) packed as three <see cref="Vector4" /> rows representing the
///     columns of a row-vector <see cref="Matrix4" /> (<c>Row0 = (M11, M21, M31, M41)</c>, etc.), so GPU
///     skinning computes <c>float3(dot(p4, Row0), dot(p4, Row1), dot(p4, Row2))</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SkinMatrix3x4
{
    public Vector4 Row0;
    public Vector4 Row1;
    public Vector4 Row2;

    public static SkinMatrix3x4 Identity => new()
    {
        Row0 = new Vector4(1f, 0f, 0f, 0f),
        Row1 = new Vector4(0f, 1f, 0f, 0f),
        Row2 = new Vector4(0f, 0f, 1f, 0f)
    };

    public static SkinMatrix3x4 FromMatrix4(in Matrix4 m) => new()
    {
        Row0 = new Vector4(m.M11, m.M21, m.M31, m.M41),
        Row1 = new Vector4(m.M12, m.M22, m.M32, m.M42),
        Row2 = new Vector4(m.M13, m.M23, m.M33, m.M43)
    };
}

/// <summary>
///     Immutable bind-pose GPU storage buffers uploaded once per cooked skinned mesh and shared by every
///     animated instance allocated in <see cref="MeshPool" />.
/// </summary>
public sealed class SkinnedAssetBuffers : IDisposable
{
    private bool _uploaded;

    public CookedMesh SourceMesh { get; }
    public CookedSkeleton Skeleton { get; }
    public int VertexCount { get; }
    public int JointCount { get; }

    public GpuBuffer<Vector3> BindPositions { get; } = new(BufferUsage.Storage);
    public GpuBuffer<MeshAttributes> BindAttributes { get; } = new(BufferUsage.Storage);
    public GpuBuffer<CookedJoints4> Joints { get; } = new(BufferUsage.Storage);
    public GpuBuffer<uint> Weights { get; } = new(BufferUsage.Storage);

    public SkinnedAssetBuffers(CookedMesh mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (!mesh.IsSkinned || mesh.Skeleton is null)
            throw new ArgumentException("CookedMesh must contain a valid skeleton, joints, and weights.", nameof(mesh));

        SourceMesh = mesh;
        Skeleton = mesh.Skeleton;
        VertexCount = mesh.VertexCount;
        JointCount = Skeleton.SkinJointCount > 0 ? Skeleton.SkinJointCount : Skeleton.JointCount;

        var positions = new Vector3[VertexCount];
        var attributes = new MeshAttributes[VertexCount];
        var packedWeights = new uint[VertexCount];

        for (var i = 0; i < VertexCount; i++)
        {
            positions[i] = mesh.DequantizePosition(i);
            attributes[i] = new MeshAttributes
            {
                Normal = i < mesh.Normals.Length ? mesh.Normals[i] : CookedMesh.EncodeOctahedral(Vector3.UnitY),
                Tangent = i < mesh.Tangents.Length ? mesh.Tangents[i] : CookedMesh.EncodeOctahedral(Vector3.UnitX),
                Uv = i < mesh.UVs.Length ? mesh.UVs[i] : default,
                TangentSign = i < mesh.TangentSigns.Length && mesh.TangentSigns[i] < 0 ? -1f : 1f
            };
            var w = mesh.Weights[i];
            packedWeights[i] = w.W0 | ((uint)w.W1 << 8) | ((uint)w.W2 << 16) | ((uint)w.W3 << 24);
        }

        BindPositions.SetData(positions);
        BindAttributes.SetData(attributes);
        Joints.SetData(mesh.Joints);
        Weights.SetData(packedWeights);
    }

    public void EnsureUploaded(ICommandList commands)
    {
        if (_uploaded) return;
        commands.SetStorageBuffer(6, BindPositions, writable: false);
        commands.SetStorageBuffer(7, BindAttributes, writable: false);
        commands.SetStorageBuffer(8, Joints, writable: false);
        commands.SetStorageBuffer(9, Weights, writable: false);
        _uploaded = true;
    }

    public void Dispose()
    {
        BindPositions.Dispose();
        BindAttributes.Dispose();
        Joints.Dispose();
        Weights.Dispose();
    }
}

/// <summary>Result of allocating a dynamic skinned vertex region in <see cref="MeshPool" />.</summary>
public readonly record struct SkinnedInstanceAllocation(
    uint DstFirstVertex,
    uint VertexCount,
    (MeshHandle Mesh, int Material)[] Lod0,
    (MeshHandle[] Submeshes, float ScreenError)[] ExtraLods);
