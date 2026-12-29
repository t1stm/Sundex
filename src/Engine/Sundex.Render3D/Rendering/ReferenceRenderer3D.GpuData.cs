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
        public uint LightCount, ShadingView, LightShadowPixels, SkyReflectionTexture;
        public Vector4 AtmosphereFog;
        public Vector4 CloudShadowInfo;
        public Vector4 HorizonColor;
        public Vector4 ZenithColor;
        public Vector4 ValleyHaze;
        public uint CustomLightingFeatures;
        public float LastCascadeFadeFraction, LastCascadePlaneBias, CloudShadowContrast;
        public ulong RtCacheKeyLoAddr;
        public ulong RtCacheKeyHiAddr;
        public ulong RtCacheCellAddr;
        public uint RtGiFlags;
        public uint RtFrameIndex;
        public uint RtIndirectGiTex;
        public uint RtNormalRoughnessTex;
        public float RtFgFadeStart;
        public float RtFgFadeEnd;
        public Vector4 MacroShadowAxes;
        public Vector2 MacroShadowOrigin;
        public uint MacroShadowTexture;
        public uint ShadowTilesTexture;
        public Matrix4 ViewProjNoJitter;
        public ShadowReceivers3D Receivers;
        public uint ContactShadowTexture, AmbientOcclusionTexture;
        public float AmbientOcclusionReach;
        public float RtLightSourceRadius;
        public ulong DecalTableAddr;
        public ulong DecalClusterCountsAddr;
        public ulong DecalClusterIndicesAddr;
        public ulong ProbeTableAddr;
        public ulong ProbeClusterCountsAddr;
        public ulong ProbeClusterIndicesAddr;
        public uint DecalCount, ProbeCount, RtReflectionTex, BentNormalTexture;
        public ulong LightShadowsAddr;
        public float LightShadowFadeStart, LightShadowFadeEnd;
        public Vector4 PrevCameraPos;
        public Vector4i SoftLights;
        public ulong SoftShadowsAddr;
        public float MipLodBiasScale;
        public uint DominantDepthTexture;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GeometryData
    {
        public ulong Positions, Attributes, Transforms, PrevTransforms, MaterialIndices, InstanceIds;
        public ulong Meshlets, MeshletVertices, MeshletTriangles, Batches, Counters, PrevPositions, MeshletMorphs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SkinPush
    {
        public uint VertexCount;
        public uint DstFirstVertex;
        public uint JointOffset;
        public uint FirstFrame;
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
        public uint UseDepthBounds;
        public uint DecalCount;
        public uint ProbeCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClusterExtras
    {
        public ulong DecalBoundsAddr;
        public ulong DecalCountsAddr;
        public ulong DecalIndicesAddr;
        public ulong ProbeBoundsAddr;
        public ulong ProbeCountsAddr;
        public ulong ProbeIndicesAddr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClusterDepthBoundsPush
    {
        public Vector2i Size;
        public float NearPlane;
        public uint Pad;
    }

    /// <summary>Matches <c>SkyUniforms</c> in <c>r3d_atmosphere.slang</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SkyUniforms
    {
        public Matrix4 ClipToWorldDirection;
        public Vector4 SunDirEnabled;
        public Vector4 SunColorInt;
        public Vector4 MoonDirCelestial;
        public Vector4 MoonRadiance;
        public Vector4 StarRow0;
        public Vector4 StarRow1;
        public Vector4 StarRow2;
        public Vector4 Screen;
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
        public uint Curve;
        public float HdrHeadroom;
        public Vector2 NightVision;
        public Vector2 Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RtDebugPush
    {
        public Matrix4 InvViewProj;
        public Vector4 CameraPosNear;
        public uint Width;
        public uint Height;
        public uint Mode;
        public uint RecordCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RtPathPush
    {
        public Matrix4 InvViewProj;
        public uint Width;
        public uint Height;
        public uint FrameCount;
        public uint RecordCount;
        public uint AtmosphereEnabled;
        public uint MaxBounces;
        public uint Pad0;
        public uint Pad1;
    }

    private readonly record struct PassState(ReferenceRenderer3D Renderer, int Index);
}
