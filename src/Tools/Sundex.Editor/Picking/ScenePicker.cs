using System.Collections.Concurrent;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Picking;

/// <summary>Where a pick ray met a placed object.</summary>
public readonly record struct ObjectHit(Guid Id, float Distance, Vector3 Point, Vector3 NearestVertex);

/// <summary>
///     Picks placed objects by their triangles: each object's bounds first, then its mesh's <see cref="MeshBvh" />,
///     pre-built asynchronously on load or built lazily on first use and kept per cooked mesh file.
/// </summary>
public sealed class ScenePicker
{
    private readonly ConcurrentDictionary<string, MeshBvh?> _bvhs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.Ordinal);

    /// <summary>Finds the BVH of a level mesh path; the default loads the cooked mesh the runtime resolves it to.</summary>
    public Func<LevelRuntime, string, MeshBvh?> LoadBvh { get; init; } = DefaultLoad;

    /// <summary>
    ///     The nearest object the ray <paramref name="origin" /> + t <paramref name="direction" /> (unit length) meets,
    ///     leaving out those <paramref name="skip" /> returns true for.
    /// </summary>
    public bool Pick(LevelRuntime runtime, Vector3 origin, Vector3 direction, Func<Guid, bool>? skip, out ObjectHit hit,
        float maxDistance = 5000f)
    {
        hit = default;
        var best = maxDistance;
        foreach (var live in runtime.Objects)
        {
            if (live.Asset is not { } asset || skip?.Invoke(live.Id) == true) continue;
            var world = live.WorldMatrix;
            if (MathF.Abs(world.Determinant) < 1e-12f) continue;
            var inverse = world.Inverted();
            // Not normalised, so t means the same distance in the object's space as in the world.
            var localOrigin = Vector3.TransformPosition(origin, inverse);
            var localDirection = Vector3.TransformNormal(direction, inverse);
            var inverseDirection = new Vector3(1f / localDirection.X, 1f / localDirection.Y, 1f / localDirection.Z);
            if (!MeshBvh.HitsBox(localOrigin, inverseDirection, asset.BoundsMin, asset.BoundsMax, best)) continue;
            if (Bvh(runtime, live.Data.Mesh) is not { } bvh) continue;
            if (!bvh.Raycast(localOrigin, localDirection, best, out var t, out var triangle)) continue;

            best = t;
            var local = localOrigin + localDirection * t;
            var (a, b, c) = bvh.Triangle(triangle);
            var nearest = (a - local).LengthSquared <= (b - local).LengthSquared
                ? (a - local).LengthSquared <= (c - local).LengthSquared ? a : c
                : (b - local).LengthSquared <= (c - local).LengthSquared ? b : c;
            hit = new ObjectHit(live.Id, t, origin + direction * t, Vector3.TransformPosition(nearest, world));
        }
        return best < maxDistance;
    }

    /// <summary>Warms the BVH for <paramref name="meshPath" /> on a background thread so first pick doesn't stall.</summary>
    public void PrebuildAsync(LevelRuntime runtime, string meshPath)
    {
        if (string.IsNullOrEmpty(meshPath)) return;
        string key;
        byte[]? bytes = null;
        try
        {
            key = runtime.ResolveAsset(meshPath);
            if (_bvhs.ContainsKey(key) || !_inFlight.TryAdd(key, 0)) return;
            using var stream = runtime.OpenAsset(meshPath);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            bytes = ms.ToArray();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                                       or UnauthorizedAccessException)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                _bvhs[key] = MeshBvh.FromCookedMesh(CookedMesh.Read(ms));
            }
            catch
            {
                _bvhs.TryAdd(key, null);
            }
            finally
            {
                _inFlight.TryRemove(key, out _);
            }
        });
    }

    /// <summary>The BVH of the level mesh <paramref name="meshPath" />, or null when it can't be read.</summary>
    public MeshBvh? Bvh(LevelRuntime runtime, string meshPath)
    {
        if (string.IsNullOrEmpty(meshPath)) return null;
        string key;
        try
        {
            key = runtime.ResolveAsset(meshPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        {
            return null;
        }
        if (_bvhs.TryGetValue(key, out var cached)) return cached;
        var bvh = LoadBvh(runtime, meshPath);
        _bvhs[key] = bvh;
        return bvh;
    }

    private static MeshBvh? DefaultLoad(LevelRuntime runtime, string meshPath)
    {
        try
        {
            using var stream = runtime.OpenAsset(meshPath);
            return MeshBvh.FromCookedMesh(CookedMesh.Read(stream));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                                       or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
