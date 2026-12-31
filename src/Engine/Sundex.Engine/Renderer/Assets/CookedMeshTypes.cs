using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace Sundex.Engine.Renderer.Assets;

public enum MeshPositionMode : byte
{
    Float3 = 0,
    Snorm16x4 = 1
}

public enum CookedAlphaMode : byte
{
    Opaque = 0,
    Mask = 1,
    Blend = 2
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct CookedSnorm16x4
{
    public short X, Y, Z, W;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct CookedOctahedral16x2
{
    public short X, Y;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct CookedHalf2
{
    public Half U, V;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct MeshletDescriptor
{
    public uint VertexOffset;
    public uint VertexCount;
    public uint TriangleOffset;
    public uint TriangleCount;
    public Vector3 BoundsCenter;
    public float BoundsRadius;
    public Vector3 ConeApex;
    public Vector3 ConeAxis;
    public float ConeCutoff;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct SubmeshDescriptor
{
    public uint IndexOffset;
    public uint IndexCount;
    public uint MeshletOffset;
    public uint MeshletCount;
    public int MaterialIndex;
    public Vector3 BoundsMin;
    public Vector3 BoundsMax;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct LodDescriptor
{
    public uint SubmeshOffset;
    public uint SubmeshCount;
    public float ScreenError;
}

public sealed class CookedMaterial
{
    public string Name { get; set; } = "Default";
    public Vector4 BaseColorFactor { get; set; } = Vector4.One;
    public float MetallicFactor { get; set; } = 1f;
    public float RoughnessFactor { get; set; } = 1f;
    public Vector3 EmissiveFactor { get; set; } = Vector3.Zero;
    public CookedAlphaMode AlphaMode { get; set; } = CookedAlphaMode.Opaque;
    public float AlphaCutoff { get; set; } = 0.5f;
    public string? BaseColorTexture { get; set; }
    public string? NormalTexture { get; set; }
    public string? MetallicRoughnessTexture { get; set; }
    public string? EmissiveTexture { get; set; }

    /// <summary>How far the surface stands out, from black to white, for surfaces that show it up close.</summary>
    public string? HeightTexture { get; set; }

    /// <summary>What white in <see cref="HeightTexture" /> stands for, in metres.</summary>
    public float HeightDepth { get; set; }

    /// <summary>Whether its triangles go into the mesh's collider. Only cooking uses it, so it isn't saved.</summary>
    public bool Collides { get; set; } = true;

    /// <summary>Its textures, null where it has none.</summary>
    public string?[] Textures => [BaseColorTexture, NormalTexture, MetallicRoughnessTexture, EmissiveTexture, HeightTexture];
}

/// <summary>Four 16-bit joint indices per vertex (8 bytes), supporting skeletons up to 65,535 joints.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct CookedJoints4
{
    public ushort J0, J1, J2, J3;
}

/// <summary>Four normalized unorm8 bone weights per vertex summing to 255 (4 bytes).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct CookedWeights4
{
    public byte W0, W1, W2, W3;
}

public enum CookedAnimationTarget : byte
{
    Translation = 0,
    Rotation = 1,
    Scale = 2
}

public enum CookedAnimationInterpolation : byte
{
    Step = 0,
    Linear = 1,
    CubicSpline = 2
}

/// <summary>Cooked skeleton hierarchy, bind-pose local TRS, and inverse bind matrices (format v3).</summary>
public sealed class CookedSkeleton
{
    public string[] JointNames { get; set; } = [];
    public short[] ParentIndices { get; set; } = [];
    public Matrix4[] InverseBindMatrices { get; set; } = [];
    public Vector3[] BindLocalTranslations { get; set; } = [];
    public Quaternion[] BindLocalRotations { get; set; } = [];
    public Vector3[] BindLocalScales { get; set; } = [];

    /// <summary>Number of joints referenced by vertex skinning indices (excluding trailing scene-root ancestors if any).</summary>
    public int SkinJointCount { get; set; }

    public int JointCount => JointNames.Length;

    /// <summary>Finds a joint index by name (case-insensitive), or -1 if absent.</summary>
    public int FindJoint(string name)
    {
        for (var i = 0; i < JointNames.Length; i++)
            if (string.Equals(JointNames[i], name, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }
}

/// <summary>Single joint TRS animation curve inside a <see cref="CookedAnimationClip" />.</summary>
public sealed class CookedAnimationChannel
{
    public int JointIndex { get; set; }
    public CookedAnimationTarget Target { get; set; }
    public CookedAnimationInterpolation Interpolation { get; set; }
    public float[] Times { get; set; } = [];

    /// <summary>
    ///     Packed float keyframes: 3 floats/key for Translation/Scale (9 for CubicSpline),
    ///     4 floats/key for Rotation (12 for CubicSpline).
    /// </summary>
    public float[] Values { get; set; } = [];
}

/// <summary>Cooked skeletal animation clip (format v3).</summary>
public sealed class CookedAnimationClip
{
    public string Name { get; set; } = "";
    public float DurationSeconds { get; set; }
    public CookedAnimationChannel[] Channels { get; set; } = [];
}
