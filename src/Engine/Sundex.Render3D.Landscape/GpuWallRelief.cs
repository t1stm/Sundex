using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape;

/// <summary>
///     Draws the relief of walls, roofs and other objects whose material has a height texture. Close to the camera it covers them
///     with finely divided surfaces that stand out as the texture says.
/// </summary>
public sealed class GpuWallRelief : ICustomGeometry3D, IDisposable
{
    private const float Reach = 20f;
    private const float PrepareAhead = 10f;

    // How far away it's drawn for each metre that it stands out. That's 1.4 pixels then, at 1080p.
    private const float ReachPerDepth = 667f;
    private const int PieceSides = 8;

    // How long a piece's triangles are seen from a metre away, 8 pixels at 1080p, and the shortest they get, in metres.
    // wall_relief.slang has the first too.
    private const float Detail = 0.009f;
    private const float Finest = 0.016f;

    // As in wall_relief.slang.
    [StructLayout(LayoutKind.Sequential)]
    private struct PatchGpu
    {
        public Vector4 PositionA, PositionB, PositionC; // w = u
        public Vector4 NormalA, NormalB, NormalC; // w = v
        public Vector4 TangentA, TangentB, TangentC;
        public uint Material, HeightTexture;
        public float Depth, Length;
        public uint Borders;
        public float Reach, UvPerMetre, Pad;
    }

    // A part of a patch that's cut into sides of 2^Finer: its row and column there, and whether it points the other way.
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PieceGpu(uint patch, int finer, int b, int c, bool turned)
    {
        public readonly uint Patch = patch;
        public readonly uint Place = (uint)(b | c << 8 | finer << 16) | (turned ? 1u << 24 : 0u);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReliefOcclusionUniforms
    {
        public Matrix4 ViewProj;
        public Vector4 Info;
    }

    private readonly World _world;
    private readonly Pipeline _depthPipeline, _depthOnlyPipeline;
    private readonly LitPipeline _forwardPipeline;
    private readonly GpuBuffer<PatchGpu> _patchBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly GpuBuffer<PieceGpu> _pieceBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly List<PatchGpu> _patches = [];
    private readonly List<PieceGpu> _pieces = [];

    internal GpuWallRelief(World world, ShaderPool shaders)
    {
        _world = world;
        _depthPipeline = Depth("wall_relief_depth");
        _depthOnlyPipeline = Depth("wall_relief_depth_only");
        _forwardPipeline = new LitPipeline(new PipelineDescription(shaders.GetOrLoad("Assets/Shaders/wall_relief_forward"), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: false, Compare: CompareOp.Equal),
            Raster = new RasterState(CullMode.Back)
        });

        Pipeline Depth(string shader) => new(new PipelineDescription(shaders.GetOrLoad($"Assets/Shaders/{shader}"), [], BlendMode.Opaque)
        {
            Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
            Raster = new RasterState(CullMode.Back)
        });
    }

    public void WarmPipelines(in PipelineWarmer3D warmer) => warmer.Forward(_forwardPipeline);

    public void Prepare(ICommandList commands, in Render3DContext context)
    {
        _patches.Clear();
        _pieces.Clear();
        if (!_world.SurfaceRelief) return;

        Span<Vector4> planes = stackalloc Vector4[6];
        GpuDistantTrees.ExtractFrustumPlanes(context.ViewProjection, planes);
        var camera = context.Camera.Position;
        var scene = context.Scene;
        var objects = scene.OpaqueScene;
        var meshes = objects.MeshIndices;
        for (var i = 0; i < meshes.Length; i++)
        {
            if (scene.Reliefs[meshes[i]] is not { } relief) continue;
            ref readonly var world = ref objects.Transforms[i];
            var scale = MathF.Sqrt(MathF.Max(world.Row0.Xyz.LengthSquared, MathF.Max(world.Row1.Xyz.LengthSquared, world.Row2.Xyz.LengthSquared)));
            var middle = Vector3.TransformPosition(relief.Mesh.BoundsCenter, world);
            var radius = relief.Mesh.BoundsRadius * scale;
            var away = (middle - camera).Length;
            var most = MathF.Min(Reach, relief.Depth * scale * ReachPerDepth);
            // Prepares surfaces before they come into reach.
            if (away - radius > most + PrepareAhead || relief.Surface is not { } surface) continue;
            if (away - radius > most || !IsInView(middle, radius, planes)) continue;
            // Its lower levels of detail don't have the surface that this lies on.
            var reach = scene.Lods.TryGetNext(relief.Mesh.Id, out _, out var size) ? MathF.Min(most, radius * context.ScreenProj.W / size - radius) : most;
            if (reach <= 1f || away - radius > reach || world.Determinant <= 0f) continue;
            AddPatches(relief, surface, world, objects.MaterialIndices[i], scale, reach, camera, planes);
        }
        if (_pieces.Count == 0) return;
        _patchBuffer.SetData(CollectionsMarshal.AsSpan(_patches));
        _pieceBuffer.SetData(CollectionsMarshal.AsSpan(_pieces));
    }

    private void AddPatches(MeshRelief relief, ReliefSurface surface, in Matrix4 world, uint material, float scale, float reach, Vector3 camera, ReadOnlySpan<Vector4> planes)
    {
        var turn = Matrix3.Transpose(Matrix3.Invert(new Matrix3(world)));
        var depth = relief.Depth * scale;
        var ownCamera = Vector3.TransformPosition(camera, Matrix4.Invert(world));
        foreach (ref readonly var group in surface.Groups.AsSpan())
        {
            if (!IsNear(group.Middle, group.Radius, world, planes)) continue;
            foreach (ref readonly var patch in surface.Patches.AsSpan(group.First, group.Count))
                if (Vector3.Dot(patch.Facing, ownCamera - patch.Middle) >= -relief.Depth && IsNear(patch.Middle, patch.Radius, world, planes))
                    AddPatch(patch, world, planes);
        }

        bool IsNear(Vector3 middle, float radius, in Matrix4 world, ReadOnlySpan<Vector4> planes)
        {
            middle = Vector3.TransformPosition(middle, world);
            radius *= scale;
            return (middle - camera).LengthSquared < (reach + radius) * (reach + radius) && IsInView(middle, radius + depth, planes);
        }

        void AddPatch(in ReliefPatch patch, in Matrix4 world, ReadOnlySpan<Vector4> planes)
        {
            var (a, b, c) = (Vector3.TransformPosition(patch.A.Position, world), Vector3.TransformPosition(patch.B.Position, world), Vector3.TransformPosition(patch.C.Position, world));
            var length = patch.Length * scale;
            var first = _pieces.Count;
            AddPieces((uint)_patches.Count, a, b, c, length, 0, 0, 0, false, reach, camera, planes);
            if (_pieces.Count == first) return;
            _patches.Add(new PatchGpu
            {
                PositionA = new Vector4(a, patch.A.Uv.X), PositionB = new Vector4(b, patch.B.Uv.X), PositionC = new Vector4(c, patch.C.Uv.X),
                NormalA = new Vector4(Vector3.Normalize(patch.A.Normal * turn), patch.A.Uv.Y), NormalB = new Vector4(Vector3.Normalize(patch.B.Normal * turn), patch.B.Uv.Y),
                NormalC = new Vector4(Vector3.Normalize(patch.C.Normal * turn), patch.C.Uv.Y),
                TangentA = Tangent(patch.A.Tangent, world), TangentB = Tangent(patch.B.Tangent, world), TangentC = Tangent(patch.C.Tangent, world),
                Material = material, HeightTexture = relief.HeightTexture, Depth = depth, Length = length,
                Borders = patch.Borders, Reach = reach, UvPerMetre = patch.UvPerMetre / scale
            });
        }

        static Vector4 Tangent(Vector4 tangent, in Matrix4 world) => new(Vector3.Normalize(Vector3.TransformVector(tangent.Xyz, world)), tangent.W);
    }

    // Halves the sides of a part of a patch as long as it's too near for its size. The vertices of the halves have moved onto the
    // whole's before that takes over, see wall_relief.slang.
    private void AddPieces(uint patch, Vector3 a, Vector3 b, Vector3 c, float length, int finer, int atB, int atC, bool turned, float reach,
        Vector3 camera, ReadOnlySpan<Vector4> planes)
    {
        var middle = (a + b + c) / 3f;
        var radius = length * 0.67f;
        var near = (middle - camera).Length - radius;
        if (near > reach || !IsInView(middle, radius + 0.1f, planes)) return;
        if (near >= length / (PieceSides * Detail) || length <= PieceSides * Finest)
        {
            _pieces.Add(new PieceGpu(patch, finer, atB, atC, turned));
            return;
        }
        var (ab, bc, ca) = ((a + b) * 0.5f, (b + c) * 0.5f, (c + a) * 0.5f);
        var (half, turn) = (length * 0.5f, turned ? 1 : 0);
        (finer, atB, atC) = (finer + 1, atB * 2 + turn, atC * 2 + turn);
        var step = turned ? -1 : 1;
        AddPieces(patch, a, ab, ca, half, finer, atB, atC, turned, reach, camera, planes);
        AddPieces(patch, ab, b, bc, half, finer, atB + step, atC, turned, reach, camera, planes);
        AddPieces(patch, ca, bc, c, half, finer, atB, atC + step, turned, reach, camera, planes);
        // The middle one points the other way, with its corners across from the whole's.
        AddPieces(patch, bc, ca, ab, half, finer, atB, atC, !turned, reach, camera, planes);
    }

    private static bool IsInView(Vector3 middle, float radius, ReadOnlySpan<Vector4> planes) =>
        GpuDistantTrees.AabbInFrustum(middle, new Vector3(radius), planes);

    public void DrawDepth(ICommandList commands, in Render3DContext context) =>
        Draw(commands, context, context.WritesNormalRoughness ? _depthPipeline : _depthOnlyPipeline);

    public void DrawForward(ICommandList commands, in Render3DContext context)
    {
        if (_pieces.Count > 0) Draw(commands, context, _forwardPipeline.For(context), forward: true);
    }

    private void Draw(ICommandList commands, in Render3DContext context, Pipeline pipeline, bool forward = false)
    {
        if (_pieces.Count == 0) return;
        commands.SetPipeline(pipeline);
        commands.SetStorageBuffer(2, context.Scene.Materials.Buffer, writable: false);
        commands.SetStorageBuffer(10, _patchBuffer, writable: false);
        commands.SetStorageBuffer(11, _pieceBuffer, writable: false);
        if (forward)
        {
            var hiz = context.OcclusionFrozen ? context.OcclusionHistory : context.OcclusionFinalDepth;
            var occlusion = hiz is not null
                ? new ReliefOcclusionUniforms
                {
                    ViewProj = context.OcclusionFrozen ? context.OcclusionHistoryViewProjection : context.ViewProjection,
                    Info = new Vector4(hiz.Width, hiz.Height, hiz.MipLevels, 0f)
                }
                : default;
            commands.PushUniforms(13, in occlusion);
            commands.SetTexture(24, hiz ?? _world.GpuTerrain!.HeightAtlas,
                hiz is not null ? Sampler.MinReduction : Sampler.NearestClamp);
        }
        _world.GpuTerrain!.Groups.ReliefPiece.Draw(commands, Math.Min(_pieces.Count, 65535));
    }

    public void Dispose()
    {
        _patchBuffer.Dispose();
        _pieceBuffer.Dispose();
    }
}
