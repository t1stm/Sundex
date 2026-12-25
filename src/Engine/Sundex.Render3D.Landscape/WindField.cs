using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.AssetManagement.Helpers;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Buffers;
using Sundex.Engine.Renderer.Textures;
using Sundex.Render3D;
using BufferUsage = Sundex.Engine.Renderer.Buffers.BufferUsage;

namespace Sundex.Render3D.Landscape;

/// <summary>16-byte aligned dynamic wind/trample interactor (32 bytes, AoS).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct WindInteractorGpu
{
    public Vector4 PosAndRadius; // xyz = world pos, w = radius
    public Vector4 VelAndFlags;  // xyz = velocity,  w = strength
}

/// <summary>16-byte aligned wind field uniform block shared by wind_sim, grass, trees, and distant proxies (80 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct WindFieldParamsGpu
{
    public Vector2 OriginXZ;
    public float InvChunkSize;
    public float Time;

    public Vector2 GlobalWindDir;
    public float GustStrength;
    public uint InteractorCount;

    public Vector2 Origin1XZ;
    public float InvSize1;
    public float Dt;

    public Vector2 ObstacleOriginXZ;
    public float InvObstacleSize;
    public uint Flags;

    public Vector4 CascadeSizes; // x = c0Size, y = c1Size, z = worldSize, w = 0
}

/// <summary>Live diagnostics for the wind field and background static obstacle baker.</summary>
public readonly record struct WindFieldStats(
    Vector2 GlobalWind,
    float GustStrength,
    int ActiveInteractors,
    int ObstacleBakeCount,
    bool ObstacleBakePending);

/// <summary>
///     Decoupled 256×256 2-cascade toroidal wind &amp; ground-interaction simulation (producer).
///     CPU snaps clipmap origins to exact texel increments, drives macro weather, filters dynamic interactors,
///     and bakes the 256×256 R8 static obstacle mask on a background worker thread.
/// </summary>
public sealed class WindField : ICustomGeometry3D, IDisposable
{
    public const int GridSize = 256;
    public const float Cascade0Size = 32f;   // 0.125 m / texel (near dynamic interaction + trample)
    public const float Cascade1Size = 128f;  // 0.500 m / texel (mid macro gusts + obstacles)
    public const float ObstacleSize = 128f;  // 0.500 m / texel (256x256 R8 static obstacle mask)
    private const float ObstacleRebakeDistance = 24f;
    private const int MaxInteractors = 64;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindSimPush
    {
        public Vector2i OriginTexel;
        public Vector2i PrevOriginTexel;
        public uint CascadeIndex;
        public uint Reset;
    }

    private readonly World _world;
    private readonly ComputePipeline _simPipeline;

    // Ping-ponged RGBA16F wind textures per cascade.
    private readonly GPUTexture[] _cascade0 = [CreateWindTexture(), CreateWindTexture()];
    private readonly GPUTexture[] _cascade1 = [CreateWindTexture(), CreateWindTexture()];
    private readonly GPUTexture _obstacleMask;

    private readonly GpuBuffer<WindInteractorGpu> _interactorBuffer = new(BufferUsage.Storage) { Placement = MemoryPlacement.DeviceMapped };
    private readonly List<WindInteractorGpu> _submittedInteractors = [];
    private readonly WindInteractorGpu[] _filteredInteractors = new WindInteractorGpu[MaxInteractors];

    private sealed record ObstacleBake(PlacementRequest Request, Vector2 Origin, long LevelRevision, long LevelGeneration, Task<byte[]> Work);

    private ObstacleBake? _obstacleBake;
    private ObstacleBake? _stagedObstacleBake;
    private Vector2 _activeObstacleOrigin;
    private long _activeObstacleRevision = -1;
    private long _activeObstacleGeneration = -1;
    private bool _hasObstacles;
    private int _obstacleBakeCount;

    private Vector2i _prevOrigin0;
    private Vector2i _prevOrigin1;
    private int _pingPong;
    private bool _hasPrevious;
    private bool _initialized;

    internal WindField(World world, ShaderPool shaders)
    {
        _world = world;
        _simPipeline = new ComputePipeline(shaders.GetOrLoad("Assets/Shaders/wind_sim"));

        _obstacleMask = new GPUTexture
        {
            Width = GridSize,
            Height = GridSize,
            Format = TextureFormat.R8Unorm,
            Usage = TextureUsage.Sampled,
            MipLevels = 1,
            MipmapMode = MipmapMode.Disabled
        };

        // Start with open-air (255) until the first background bake finishes (<1 ms).
        var openAir = new byte[GridSize * GridSize];
        Array.Fill(openAir, (byte)255);
        _obstacleMask.QueueUpload(0, 0, openAir);
        _interactorBuffer.SetData(_filteredInteractors);
    }

    /// <summary>Base wind speed in m/s before macro gusts.</summary>
    public float BaseWindSpeed { get; set; } = 2.6f;

    /// <summary>Prevailing wind direction in degrees (0° = +X, 90° = +Z).</summary>
    public float WindDirectionDegrees { get; set; } = 35f;

    /// <summary>Multiplier on <see cref="BaseWindSpeed" /> and gust intensity.</summary>
    public float WindStrength { get; set; } = 1f;

    /// <summary>Current frame's Cascade 0 (near, 32 m) wind texture after <see cref="Prepare" />.</summary>
    public GPUTexture Cascade0Texture => _cascade0[_pingPong];

    /// <summary>Current frame's Cascade 1 (mid, 128 m) wind texture after <see cref="Prepare" />.</summary>
    public GPUTexture Cascade1Texture => _cascade1[_pingPong];

    /// <summary>CPU-baked 256×256 R8 static obstacle mask (0 = blocked, 1 = open air).</summary>
    public GPUTexture ObstacleMaskTexture => _obstacleMask;

    /// <summary>Device-mapped dynamic interactor buffer filtered for the active wind window.</summary>
    internal GpuBuffer<WindInteractorGpu> InteractorBuffer => _interactorBuffer;

    /// <summary>Current frame's packed wind parameters uniform struct.</summary>
    internal WindFieldParamsGpu CurrentParams { get; private set; }

    /// <summary>Last frame's wind parameters, for motion vectors; this frame's on the first frame.</summary>
    internal WindFieldParamsGpu PreviousParams { get; private set; }

    /// <summary>Last frame's Cascade 0 texture, for motion vectors; this frame's on the first frame.</summary>
    public GPUTexture PreviousCascade0Texture => _cascade0[_hasPrevious ? 1 - _pingPong : _pingPong];

    /// <summary>Last frame's Cascade 1 texture, for motion vectors; this frame's on the first frame.</summary>
    public GPUTexture PreviousCascade1Texture => _cascade1[_hasPrevious ? 1 - _pingPong : _pingPong];

    /// <summary>Live diagnostics for the debug overlay.</summary>
    public WindFieldStats LastStats { get; private set; }

    /// <summary>Clears dynamic interactors queued for the current frame.</summary>
    public void ClearInteractors() => _submittedInteractors.Clear();

    /// <summary>Adds a dynamic entity (player, projectile, vehicle, shockwave) for the current frame.</summary>
    public void AddInteractor(Vector3 position, float radius, Vector3 velocity, float strength = 1f)
    {
        _submittedInteractors.Add(new WindInteractorGpu
        {
            PosAndRadius = new Vector4(position, radius),
            VelAndFlags = new Vector4(velocity, strength)
        });
    }

    private float _elapsed;

    public void Prepare(ICommandList cmd, in Render3DContext ctx)
    {
        var camPos = ctx.Camera.Position;
        var time = ctx.Time;
        _elapsed += ctx.DeltaTime;
        // With simple shading the wind and the turbulence take turns.
        if (ctx.SimpleShading && _initialized && (ctx.FrameIndex & 1) != 0)
        {
            PreviousParams = CurrentParams;
            CurrentParams = CurrentParams with { Time = time };
            return;
        }
        var dt = Math.Clamp(_elapsed, 1e-4f, 0.05f);
        _elapsed = 0f;

        // 1. CPU clipmap snapping to exact texel increments (prevents any sub-texel wind shimmer).
        const float texel0 = Cascade0Size / GridSize;
        const float texel1 = Cascade1Size / GridSize;
        var origin0Tex = new Vector2i(
            (int)MathF.Floor((camPos.X - Cascade0Size * 0.5f) / texel0),
            (int)MathF.Floor((camPos.Z - Cascade0Size * 0.5f) / texel0));
        var origin1Tex = new Vector2i(
            (int)MathF.Floor((camPos.X - Cascade1Size * 0.5f) / texel1),
            (int)MathF.Floor((camPos.Z - Cascade1Size * 0.5f) / texel1));
        var origin0XZ = new Vector2(origin0Tex.X * texel0, origin0Tex.Y * texel0);
        var origin1XZ = new Vector2(origin1Tex.X * texel1, origin1Tex.Y * texel1);

        // 2. Poll or schedule background CPU baking of the 256x256 R8 static obstacle mask.
        UpdateObstacleMask(camPos.Xz);

        // 3. Macro weather evaluation (slow wind direction drift + rolling gust envelope).
        var baseAngle = MathHelper.DegreesToRadians(WindDirectionDegrees);
        var strength = Math.Clamp(WindStrength, 0f, 5f);
        var windAngle = baseAngle + MathF.Sin(time * 0.045f) * 0.35f + MathF.Sin(time * 0.017f) * 0.2f;
        var gustEnvelope = (0.72f + 0.38f * MathF.Sin(time * 0.23f) + 0.22f * MathF.Sin(time * 0.61f + 1.3f)) * strength;
        var globalWindDir = new Vector2(MathF.Cos(windAngle), MathF.Sin(windAngle)) * (BaseWindSpeed * strength);

        // 4. Filter dynamic interactors against active Cascade 1 bounds on CPU before uploading.
        var activeCount = 0;
        var c1Min = origin1XZ;
        var c1Max = origin1XZ + new Vector2(Cascade1Size);
        foreach (var inter in _submittedInteractors)
        {
            if (activeCount >= MaxInteractors) break;
            var r = inter.PosAndRadius.W;
            if (r <= 1e-4f) continue;
            if (inter.PosAndRadius.X + r < c1Min.X || inter.PosAndRadius.X - r > c1Max.X ||
                inter.PosAndRadius.Z + r < c1Min.Y || inter.PosAndRadius.Z - r > c1Max.Y)
                continue;
            _filteredInteractors[activeCount++] = inter;
        }
        if (activeCount > 0)
            _interactorBuffer.SetData(_filteredInteractors.AsSpan(0, activeCount));

        var prevIndex = _pingPong;
        var currIndex = 1 - _pingPong;
        var reset = !_initialized;

        var windParams = new WindFieldParamsGpu
        {
            OriginXZ = origin0XZ,
            InvChunkSize = 1f / Cascade0Size,
            Time = time,
            GlobalWindDir = globalWindDir,
            GustStrength = gustEnvelope,
            InteractorCount = (uint)activeCount,
            Origin1XZ = origin1XZ,
            InvSize1 = 1f / Cascade1Size,
            Dt = dt,
            ObstacleOriginXZ = _activeObstacleOrigin,
            InvObstacleSize = 1f / ObstacleSize,
            Flags = reset ? 1u : 0u,
            CascadeSizes = new Vector4(Cascade0Size, Cascade1Size, 0f, 0f)
        };
        // Before the first simulation the other textures hold nothing, so last frame falls back to this one.
        _hasPrevious = !reset;
        PreviousParams = reset ? windParams : CurrentParams;
        CurrentParams = windParams;

        // 5. Dispatch 256x256 compute pass for Cascade 0 (near dynamic) and Cascade 1 (mid macro).
        cmd.SetComputePipeline(_simPipeline);
        cmd.PushUniforms(1, in windParams);
        cmd.SetTexture(3, _obstacleMask, Sampler.LinearClamp);
        cmd.SetStorageBuffer(4, _interactorBuffer, writable: false);

        // Cascade 0: 32x32x1 groups (8x8 threads) -> 256x256.
        cmd.SetTexture(2, _cascade0[prevIndex], Sampler.LinearMipmapRepeat);
        cmd.SetStorageTexture(5, _cascade0[currIndex]);
        cmd.PushConstants(new WindSimPush
        {
            OriginTexel = origin0Tex,
            PrevOriginTexel = reset ? origin0Tex : _prevOrigin0,
            CascadeIndex = 0u,
            Reset = reset ? 1u : 0u
        });
        cmd.Dispatch(GridSize / 8, GridSize / 8);

        // Cascade 1: 32x32x1 groups (8x8 threads) -> 256x256.
        cmd.SetTexture(2, _cascade1[prevIndex], Sampler.LinearMipmapRepeat);
        cmd.SetStorageTexture(5, _cascade1[currIndex]);
        cmd.PushConstants(new WindSimPush
        {
            OriginTexel = origin1Tex,
            PrevOriginTexel = reset ? origin1Tex : _prevOrigin1,
            CascadeIndex = 1u,
            Reset = reset ? 1u : 0u
        });
        cmd.Dispatch(GridSize / 8, GridSize / 8);

        _pingPong = currIndex;
        _prevOrigin0 = origin0Tex;
        _prevOrigin1 = origin1Tex;
        _initialized = true;

        LastStats = new WindFieldStats(globalWindDir, gustEnvelope, activeCount, _obstacleBakeCount, _obstacleBake is not null);
    }

    private static Vector2 ObstacleOrigin(Vector2 camXZ) => new(
        MathF.Floor((camXZ.X - ObstacleSize * 0.5f) / 4f) * 4f,
        MathF.Floor((camXZ.Y - ObstacleSize * 0.5f) / 4f) * 4f);

    private static bool Covers(Vector2 origin, Vector2 target) =>
        (target - origin).LengthSquared < ObstacleRebakeDistance * ObstacleRebakeDistance;

    private ObstacleBake StartObstacleBake(PlacementRequest request, Vector2 origin)
    {
        var rev = _world.LevelRevision;
        var gen = _world.LevelGeneration;
        return new ObstacleBake(request, origin, rev, gen, Streaming.Run(() => BakeObstacleMask(origin, request), request.Token));
    }

    internal void ResetForLevelSwitch()
    {
        _obstacleBake = null;
        _stagedObstacleBake = null;
        _hasObstacles = false;
        _activeObstacleRevision = -1;
        _activeObstacleGeneration = -1;
        _initialized = false;
        var clear = new byte[GridSize * GridSize];
        Array.Fill(clear, (byte)255);
        _obstacleMask.QueueUpload(0, 0, clear);
    }

    internal bool StagePlacement(PlacementRequest request, Vector2 camXZ)
    {
        var origin = ObstacleOrigin(camXZ);
        if (_stagedObstacleBake is not { } staged || staged.Request != request
            || staged.Work.IsCompleted && (!staged.Work.IsCompletedSuccessfully || !Covers(staged.Origin, origin)))
            _stagedObstacleBake = StartObstacleBake(request, origin);
        return _stagedObstacleBake.Work.IsCompletedSuccessfully;
    }

    internal void PublishPlacement(PlacementRequest request)
    {
        if (_stagedObstacleBake is { } staged && staged.Request == request)
            UploadObstacleMask(staged);
        _stagedObstacleBake = null;
        _obstacleBake = null;
    }

    private void UpdateObstacleMask(Vector2 camXZ)
    {
        var request = _world.ActivePlacement;
        var wantedRev = _world.LevelRevision;
        var wantedGen = _world.LevelGeneration;
        if (_obstacleBake is { } bake)
        {
            if (!bake.Work.IsCompleted) return;
            if (bake.Request == request && bake.Work.IsCompletedSuccessfully
                && bake.LevelRevision == wantedRev && bake.LevelGeneration == wantedGen)
                UploadObstacleMask(bake);
            _obstacleBake = null;
        }

        var origin = ObstacleOrigin(camXZ);
        if (!_hasObstacles || !Covers(_activeObstacleOrigin, origin)
            || _activeObstacleRevision != wantedRev || _activeObstacleGeneration != wantedGen)
            _obstacleBake = StartObstacleBake(request, origin);
    }

    private void UploadObstacleMask(ObstacleBake bake)
    {
        _activeObstacleOrigin = bake.Origin;
        _activeObstacleRevision = bake.LevelRevision;
        _activeObstacleGeneration = bake.LevelGeneration;
        _obstacleMask.QueueUpload(0, 0, bake.Work.GetAwaiter().GetResult());
        _hasObstacles = true;
        _obstacleBakeCount++;
    }

    private byte[] BakeObstacleMask(Vector2 originXZ, PlacementRequest request)
    {
        var pixels = new byte[GridSize * GridSize];
        Array.Fill(pixels, (byte)255);
        const float texel = ObstacleSize / GridSize; // 0.5 m

        // 1. Steep stone terrain cliffs act as partial windbreaks (unbounded infinite coordinates).
        for (var z = 0; z < GridSize; z++)
        {
            request.Token.ThrowIfCancellationRequested();
            var wz = originXZ.Y + (z + 0.5f) * texel;
            var row = z * GridSize;
            for (var x = 0; x < GridSize; x++)
            {
                var wx = originXZ.X + (x + 0.5f) * texel;
                if (_world.IsOutsideVoid(wx, wz)) continue;
                if ((request.Features & VistaFeatures.GeologicalMaterials) != 0)
                {
                    var rock = _world.VistaSurfaceAt(wx, wz, VistaFeatures.GeologicalMaterials).Y;
                    pixels[row + x] = (byte)float.Lerp(255f, 110f, rock);
                }
                else if (_world.SurfaceAt(wx, wz) == SurfaceType.Stone)
                    pixels[row + x] = 110;
            }
        }

        // 2. Rasterize 2D circles for tree trunks intersecting the active 128m window.
        var minCx = (int)MathF.Floor((originXZ.X - 4f) / World.ChunkSize);
        var maxCx = (int)MathF.Floor((originXZ.X + ObstacleSize + 4f) / World.ChunkSize);
        var minCz = (int)MathF.Floor((originXZ.Y - 4f) / World.ChunkSize);
        var maxCz = (int)MathF.Floor((originXZ.Y + ObstacleSize + 4f) / World.ChunkSize);

        for (var cz = minCz; cz <= maxCz; cz++)
        for (var cx = minCx; cx <= maxCx; cx++)
        {
            if (_world.IsChunkOutsideVoid(new Vector2i(cx, cz))) continue;
            foreach (var tree in _world.GetChunk(new Vector2i(cx, cz), request.Features).Trees)
            {
                // Effective aerodynamic windbreak radius (trunk + soft deflection halo).
                var coreR = MathF.Max(0.45f, tree.Species.Height * tree.Species.Ratio * tree.Scale * 1.4f);
                var haloR = coreR + 1.4f;
                var fx = (tree.Position.X - originXZ.X) / texel;
                var fz = (tree.Position.Z - originXZ.Y) / texel;
                var rTex = (int)MathF.Ceiling(haloR / texel);
                var x0 = Math.Max(0, (int)MathF.Floor(fx) - rTex);
                var x1 = Math.Min(GridSize - 1, (int)MathF.Ceiling(fx) + rTex);
                var z0 = Math.Max(0, (int)MathF.Floor(fz) - rTex);
                var z1 = Math.Min(GridSize - 1, (int)MathF.Ceiling(fz) + rTex);

                for (var pz = z0; pz <= z1; pz++)
                {
                    var dz = (pz + 0.5f - fz) * texel;
                    var row = pz * GridSize;
                    for (var px = x0; px <= x1; px++)
                    {
                        var dx = (px + 0.5f - fx) * texel;
                        var dist = MathF.Sqrt(dx * dx + dz * dz);
                        if (dist >= haloR) continue;
                        var t = Math.Clamp((dist - coreR) / MathF.Max(haloR - coreR, 0.01f), 0f, 1f);
                        var open = (byte)(t * t * (3f - 2f * t) * 255f);
                        if (open < pixels[row + px])
                            pixels[row + px] = open;
                    }
                }
            }
        }

        return pixels;
    }

    private static GPUTexture CreateWindTexture() => new()
    {
        Width = GridSize,
        Height = GridSize,
        Format = TextureFormat.Rgba16Float,
        Usage = TextureUsage.Storage | TextureUsage.Sampled,
        MipLevels = 1,
        MipmapMode = MipmapMode.Disabled
    };

    public void Dispose()
    {
        foreach (var t in _cascade0) t.Dispose();
        foreach (var t in _cascade1) t.Dispose();
        _obstacleMask.Dispose();
        _interactorBuffer.Dispose();
    }
}
