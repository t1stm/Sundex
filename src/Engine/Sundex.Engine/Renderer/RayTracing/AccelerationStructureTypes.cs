using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Engine.Renderer.RayTracing;

[Flags]
public enum AccelerationStructureFlags : uint
{
    None = 0,
    PreferFastTrace = 1,
    PreferFastBuild = 2,
    AllowUpdate = 4,
    AllowCompaction = 8
}

[Flags]
public enum GeometryInstanceFlags : byte
{
    None = 0,
    TriangleFacingCullDisable = 1,
    TriangleFlipFacing = 2,
    ForceOpaque = 4,
    ForceNoOpaque = 8
}

public enum BlasVertexFormat : byte
{
    Float3 = 0,
    Snorm16x4 = 1
}

public readonly record struct OpacityMicromapUsage(
    int Count,
    int SubdivisionLevel,
    int Format);

public readonly record struct BlasTriangleGeometry(
    GpuBuffer VertexBuffer,
    ulong VertexByteOffset,
    int VertexStride,
    int MaxVertexIndex,
    GpuBuffer? IndexBuffer,
    ulong IndexByteOffset,
    int PrimitiveCount,
    bool Index16 = false,
    bool Opaque = true,
    GpuOpacityMicromap? OpacityMicromap = null,
    GpuBuffer? MicromapIndexBuffer = null,
    ulong MicromapIndexOffset = 0,
    bool MicromapIndex16 = true,
    GpuBuffer? TransformBuffer = null,
    ulong TransformByteOffset = 0,
    BlasVertexFormat VertexFormat = BlasVertexFormat.Float3);

/// <summary>Binary-identical to VkAccelerationStructureInstanceKHR (64 bytes).</summary>
[StructLayout(LayoutKind.Sequential, Size = 64)]
public struct TlasInstanceData
{
    public Vector4 Row0; // 3x4 row-major world transform
    public Vector4 Row1;
    public Vector4 Row2;
    public uint CustomIndexAndMask;      // low 24 = customIndex, high 8 = mask
    public uint SbtOffsetAndFlags;       // low 24 = sbtOffset (0 for RayQuery), high 8 = VkGeometryInstanceFlagsKHR
    public ulong BlasDeviceAddress;

    public static uint PackCustomIndexAndMask(uint customIndex, byte mask = 0xFF) =>
        (customIndex & 0x00FF_FFFFu) | ((uint)mask << 24);

    public static uint PackSbtOffsetAndFlags(uint sbtOffset, GeometryInstanceFlags flags = GeometryInstanceFlags.None) =>
        (sbtOffset & 0x00FF_FFFFu) | ((uint)flags << 24);

    public static TlasInstanceData Identity(
        ulong blasDeviceAddress,
        uint customIndex = 0,
        byte mask = 0xFF,
        GeometryInstanceFlags flags = GeometryInstanceFlags.None) => new()
    {
        Row0 = new Vector4(1f, 0f, 0f, 0f),
        Row1 = new Vector4(0f, 1f, 0f, 0f),
        Row2 = new Vector4(0f, 0f, 1f, 0f),
        CustomIndexAndMask = PackCustomIndexAndMask(customIndex, mask),
        SbtOffsetAndFlags = PackSbtOffsetAndFlags(0u, flags),
        BlasDeviceAddress = blasDeviceAddress
    };
}
