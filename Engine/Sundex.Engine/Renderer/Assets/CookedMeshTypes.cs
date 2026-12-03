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
}
