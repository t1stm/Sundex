using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace Sundex.Render3D;

public sealed partial class ReferenceRenderer3D
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FrameData
    {
        public Matrix4 PrevViewProj;
        public Matrix4 ViewMatrix;
        public Matrix4 CascadeVP0, CascadeVP1, CascadeVP2, CascadeVP3;
        public Vector4 CascadeBias;
        public Vector4 CameraPosNear;
        public Vector4 SunDirIntensity;
        public Vector4 SunColor;
        public Vector4 AmbientSky;
        public Vector4 AmbientGround;
        public Vector4 ScreenProj;
        public Vector4 Cluster;
        public uint LightCount, Pad0, Pad1, Pad2;
        public Vector4 AtmosphereFog;
        public Vector4 CloudShadowInfo;
        public Vector4 HorizonColor;
        public Vector4 ZenithColor;
        public Vector4 ValleyHaze;
        public uint CustomLightingFeatures;
        public float LastCascadeFadeFraction, LastCascadePlaneBias, CloudShadowContrast;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GeometryData
    {
        public ulong Positions, Attributes, Transforms, PrevTransforms, MaterialIndices, InstanceIds;
        public ulong Meshlets, MeshletVertices, MeshletTriangles, Batches, Counters, Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DrawPush
    {
        public uint FirstBatch;
        public uint Cascade;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClusterPush
    {
        public Matrix4 View;
        public Vector4 Proj;
        public uint LightCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SkyPush
    {
        public Matrix4 InvViewProj;
        public Vector4 SunDirEnabled;
        public Vector4 SunColorInt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BloomPush
    {
        public float Threshold, Knee, Clamp, Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TonemapPush
    {
        public float Exposure, BloomIntensity;
        public Tonemapper Curve;
        public float Pad;
    }

    private readonly record struct PassState(ReferenceRenderer3D Renderer, int Index);
}
