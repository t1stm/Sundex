using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Shaders;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

/// <summary>
///     Triangles that cast a shadow from a point or spot light. The rows are its transform: a vertex p is at
///     (dot(Row0, p), dot(Row1, p), dot(Row2, p)) in the world.
/// </summary>
public readonly record struct LightShadowCaster
{
    public required Vector4 Row0 { get; init; }
    public required Vector4 Row1 { get; init; }
    public required Vector4 Row2 { get; init; }

    /// <summary>A sphere around it in the world, with the radius in W.</summary>
    public required Vector4 Bounds { get; init; }

    /// <summary>The device address of vertex 0. A vertex starts with its position, as three floats.</summary>
    public required ulong Positions { get; init; }

    /// <summary>Bytes from one vertex to the next.</summary>
    public required int VertexStride { get; init; }

    public required GpuBuffer Indices { get; init; }
    public bool Index16 { get; init; }
    public int FirstIndex { get; init; }
    public required int IndexCount { get; init; }

    /// <summary>The bindless slot of a texture whose alpha cuts out the triangles, or -1. Vertices must then be RtVertex.</summary>
    public int AlphaTexture { get; init; } = -1;

    public LightShadowCaster() { }
}

/// <summary>Collects what casts shadows from one light, for <see cref="ICustomGeometry3D.CollectLightShadowCasters" />.</summary>
public sealed class LightShadowCasters
{
    private readonly List<LightShadowCaster> _casters = [];

    internal ReadOnlySpan<LightShadowCaster> Casters => CollectionsMarshal.AsSpan(_casters);
    internal Vector4 Light { get; private set; }

    /// <summary>Stays the same as long as the same casters are added, in any order.</summary>
    internal long Signature { get; private set; }

    internal void Reset(Vector4 light)
    {
        _casters.Clear();
        Light = light;
        Signature = 0;
    }

    /// <summary>Adds a caster, unless it is out of the light's reach.</summary>
    public void Add(in LightShadowCaster caster)
    {
        var reach = Light.W + caster.Bounds.W;
        if ((caster.Bounds.Xyz - Light.Xyz).LengthSquared >= reach * reach) return;
        _casters.Add(caster);
        Signature += HashCode.Combine(caster.Row0, caster.Row1, caster.Row2, caster.Positions, caster.FirstIndex, caster.IndexCount)
                     * 0x1_0000_0001L;
    }
}

/// <summary>
///     Shadow maps for the point and spot lights near the camera, each a cube of six faces. A map is drawn once and kept until
///     something around its light changes, a few lights per frame.
/// </summary>
/// ponytail: meshes are solid, so alpha-tested ones shadow as a whole, and skinned ones keep the pose their map was last
/// drawn with. Give meshes an AlphaTexture, or add the pose to the signature, once a level needs it.
internal sealed class LightShadowCubes(Shader shader) : IDisposable
{
    /// <summary>The side of a face, in texels. 64 lights take 50 MB at 256.</summary>
    public const int Resolution = 256;
    public const int MaxLights = 64;
    private const int Faces = 6;
    private const uint NoMap = uint.MaxValue; // Must match r3d_light_shadow_map.slang.

    private struct Slot
    {
        public Vector4 Light;
        public long Signature; // of the casters it was drawn with
        public long CheckedVersion;
        public bool Drawn, Used;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CasterPush
    {
        public Vector4 Row0, Row1, Row2;
        public Vector4 Light; // position, near plane
        public ulong Positions;
        public uint Stride, Face;
        public int AlphaTexture, Pad;
    }

    [InlineArray(RenderRates.LightShadowMapDraws)]
    private struct SlotsToDraw
    {
        private int _first;
    }

    private readonly Pipeline _pipeline = new(new PipelineDescription(shader, [], BlendMode.Opaque)
    {
        Depth = new DepthState(Test: true, Write: true, Compare: CompareOp.GreaterOrEqual),
        Raster = new RasterState(CullMode.None)
    });
    private readonly Slot[] _slots = new Slot[MaxLights];
    private readonly Dictionary<Vector4, int> _slotOfLight = [];
    private readonly LightShadowCasters[] _casters = CreateCasters();
    private SlotsToDraw _toDraw;
    private int _drawCount;
    private int _nextCheck;
    private float _meshDetail = 1f;
    private Scene3DData? _scene;
    private float[] _distances = [];
    private int[] _nearest = [];
    private uint[] _mapOfLight = [];

    public GPUTexture Maps { get; } = new()
    {
        Width = Resolution,
        Height = Resolution,
        Dimension = TextureDimension.Texture2DArray,
        DepthOrLayers = MaxLights * Faces,
        Format = TextureFormat.Depth16Unorm,
        Usage = TextureUsage.DepthTarget | TextureUsage.Sampled,
        MipLevels = 1,
        MipmapMode = MipmapMode.Disabled
    };

    /// <summary>The map of each light in the light table, or <see cref="NoMap" />.</summary>
    public GpuBuffer<uint> MapOfLight { get; } = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };

    /// <summary>What is nearer to a light than this isn't in its map.</summary>
    public float NearPlane { get; private set; }

    public bool DrawsThisFrame => _drawCount > 0;

    /// <summary>
    ///     Gives the lights nearest the camera their maps and picks the ones to draw this frame. Returns how far from the camera
    ///     every light has one, in meters.
    /// </summary>
    public float Prepare(Scene3DData scene, Vector3 cameraPosition, float maxDistance, float nearPlane, float meshDetail, int maxDraws)
    {
        nearPlane = MathF.Max(nearPlane, 0.02f);
        if (!ReferenceEquals(scene, _scene) || nearPlane != NearPlane)
        {
            Array.Clear(_slots);
            _slotOfLight.Clear();
            _scene = scene;
            NearPlane = nearPlane;
        }

        var lights = scene.Lights.Bounds;
        var (wanted, reach) = FindNearest(lights, cameraPosition, maxDistance);
        AssignSlots(lights, _nearest.AsSpan(0, wanted));
        _meshDetail = meshDetail;
        PickDraws(scene, lights, _nearest.AsSpan(0, wanted), maxDraws);

        if (_mapOfLight.Length < lights.Length) _mapOfLight = new uint[lights.Length];
        var maps = _mapOfLight.AsSpan(0, lights.Length);
        maps.Fill(NoMap);
        foreach (var light in _nearest.AsSpan(0, wanted))
        {
            var slot = _slotOfLight[lights[light]];
            if (_slots[slot].Drawn) maps[light] = (uint)slot;
        }
        MapOfLight.SetData(maps);
        return reach;
    }

    // Fills _nearest with the lights that get a map, nearest first.
    private (int Count, float Reach) FindNearest(ReadOnlySpan<Vector4> lights, Vector3 cameraPosition, float maxDistance)
    {
        if (_nearest.Length < lights.Length)
        {
            _nearest = new int[lights.Length];
            _distances = new float[lights.Length];
        }
        var count = 0;
        for (var i = 0; i < lights.Length; i++)
        {
            // To where its light ends, so a light left out reaches no surface nearer than that.
            var distance = (lights[i].Xyz - cameraPosition).Length - lights[i].W;
            if (distance >= maxDistance) continue;
            _nearest[count] = i;
            _distances[count++] = distance;
        }
        Array.Sort(_distances, _nearest, 0, count);
        return count <= MaxLights ? (count, maxDistance) : (MaxLights, MathF.Max(_distances[MaxLights], 1f));
    }

    private void AssignSlots(ReadOnlySpan<Vector4> lights, ReadOnlySpan<int> wanted)
    {
        for (var s = 0; s < MaxLights; s++) _slots[s].Used = false;
        foreach (var light in wanted)
            if (_slotOfLight.TryGetValue(lights[light], out var slot)) _slots[slot].Used = true;

        var free = 0;
        foreach (var light in wanted)
        {
            if (_slotOfLight.ContainsKey(lights[light])) continue;
            while (_slots[free].Used) free++;
            if (_slotOfLight.TryGetValue(_slots[free].Light, out var owned) && owned == free) _slotOfLight.Remove(_slots[free].Light);
            _slots[free] = new Slot { Light = lights[light], Used = true };
            _slotOfLight[lights[light]] = free;
        }
    }

    private void PickDraws(Scene3DData scene, ReadOnlySpan<Vector4> lights, ReadOnlySpan<int> wanted, int maxDraws)
    {
        _drawCount = 0;
        var version = scene.OpaqueScene.ChangeVersion;
        foreach (var custom in scene.CustomGeometry) version = version * 31 + custom.LightShadowVersion;

        // Lights without a map come first, the nearest before the others. Then the rest take turns, so that lights with
        // something moving around them don't hold up the others.
        foreach (var light in wanted)
        {
            if (_drawCount == maxDraws) return;
            var slot = _slotOfLight[lights[light]];
            if (!_slots[slot].Drawn) Check(scene, slot, version);
        }
        var checks = 0;
        for (var i = 0; i < MaxLights && checks < RenderRates.LightShadowMapChecks; i++)
        {
            if (_drawCount == maxDraws) return;
            var slot = _nextCheck;
            _nextCheck = (_nextCheck + 1) % MaxLights;
            if (!_slots[slot].Used || _slots[slot].CheckedVersion == version) continue;
            Check(scene, slot, version);
            checks++;
        }
    }

    private void Check(Scene3DData scene, int index, long version)
    {
        ref var slot = ref _slots[index];
        var casters = _casters[_drawCount];
        casters.Reset(slot.Light);
        CollectMeshes(scene, casters);
        foreach (var custom in scene.CustomGeometry) custom.CollectLightShadowCasters(slot.Light, casters);
        slot.CheckedVersion = version;
        if (slot.Drawn && slot.Signature == casters.Signature) return;
        slot.Drawn = true;
        slot.Signature = casters.Signature;
        _toDraw[_drawCount++] = index;
    }

    private void CollectMeshes(Scene3DData scene, LightShadowCasters casters)
    {
        var pool = scene.MeshPool;
        var positions = pool.PositionBuffer.DeviceAddress;
        if (positions == 0) return;
        var transforms = scene.OpaqueScene.Transforms;
        var meshIndices = scene.OpaqueScene.MeshIndices;
        var flags = scene.OpaqueScene.Flags;
        const int stride = 3 * sizeof(float);
        for (var i = 0; i < transforms.Length; i++)
        {
            if (!GpuScene.UnpackCastShadows(flags[i])) continue;
            var mesh = pool.Meshes[(int)meshIndices[i]];
            if (mesh.IndexCount < 3) continue;
            ref readonly var transform = ref transforms[i];
            var scale = MathF.Sqrt(MathF.Max(transform.Row0.Xyz.LengthSquared,
                MathF.Max(transform.Row1.Xyz.LengthSquared, transform.Row2.Xyz.LengthSquared)));
            var bounds = new Vector4(Vector3.TransformPosition(mesh.BoundsCenter, transform), mesh.BoundsRadius * scale);
            var away = (bounds.Xyz - casters.Light.Xyz).Length;
            if (away >= casters.Light.W + bounds.W) continue;
            // A coarser level where that is off by a texel or less, or with less detail by as much more. An error is about
            // 0.0025 of the size that its link has, see MeshLods.ScreenSize.
            var size = bounds.W / MathF.Max(away - bounds.W, 0.35f * bounds.W) * _meshDetail * (0.0025f * Resolution);
            for (var id = (int)meshIndices[i]; scene.Lods.TryGetNext(id, out var next, out var minSize) && size < minSize; id = next)
                mesh = pool.Meshes[next];
            casters.Add(new LightShadowCaster
            {
                Row0 = transform.Column0,
                Row1 = transform.Column1,
                Row2 = transform.Column2,
                Bounds = bounds,
                Positions = positions + mesh.FirstVertex * (ulong)stride,
                VertexStride = stride,
                Indices = pool.DepthIndexBuffer,
                FirstIndex = (int)mesh.FirstIndex,
                IndexCount = (int)mesh.IndexCount
            });
        }
    }

    public void Draw(ICommandList cmd)
    {
        for (var d = 0; d < _drawCount; d++)
        {
            var casters = _casters[d];
            var light = casters.Light;
            for (var face = 0; face < Faces; face++)
            {
                cmd.BeginPass(new PassDescription
                {
                    Depth = new DepthAttachment(Maps, Clear: 0f, Store: true, Layer: _toDraw[d] * Faces + face)
                });
                cmd.SetPipeline(_pipeline);
                foreach (ref readonly var caster in casters.Casters)
                {
                    if (!FaceSees(caster.Bounds.Xyz - light.Xyz, caster.Bounds.W, face)) continue;
                    cmd.SetIndexBuffer(caster.Indices, caster.Index16);
                    cmd.PushConstants(new CasterPush
                    {
                        Row0 = caster.Row0,
                        Row1 = caster.Row1,
                        Row2 = caster.Row2,
                        Light = new Vector4(light.Xyz, NearPlane),
                        Positions = caster.Positions,
                        Stride = (uint)(caster.VertexStride / sizeof(float)),
                        Face = (uint)face,
                        AlphaTexture = caster.AlphaTexture
                    });
                    cmd.DrawIndexed(caster.IndexCount, firstIndex: caster.FirstIndex);
                }
                cmd.EndPass();
            }
        }
    }

    /// <summary>Whether a sphere around a point relative to the light can be in a face. Faces are +X, -X, +Y, -Y, +Z and -Z.</summary>
    internal static bool FaceSees(Vector3 center, float radius, int face)
    {
        var axis = face >> 1;
        var ahead = (face & 1) == 0 ? center[axis] : -center[axis];
        // The face's sides lean out at 45 degrees.
        var slack = ahead + radius * MathF.Sqrt(2f);
        return ahead > -radius && MathF.Abs(center[(axis + 1) % 3]) < slack && MathF.Abs(center[(axis + 2) % 3]) < slack;
    }

    private static LightShadowCasters[] CreateCasters()
    {
        var casters = new LightShadowCasters[RenderRates.LightShadowMapDraws];
        for (var i = 0; i < casters.Length; i++) casters[i] = new LightShadowCasters();
        return casters;
    }

    public void Dispose()
    {
        Maps.Dispose();
        MapOfLight.Dispose();
    }
}
