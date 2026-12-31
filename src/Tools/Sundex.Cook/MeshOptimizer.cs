using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;

namespace Sundex.Cook;

/// <summary>
///     Mesh cooking optimizer: Forsyth post-transform vertex cache optimization, vertex fetch reordering,
///     adjacency-aware meshlet packing, LOD0–LOD5 simplification, and pre-cooked static collider extraction.
/// </summary>
public static class MeshOptimizer
{
    private const int VertexCacheSize = 32;
    private const int MinTrianglesForLods = 120;

    // Levels of detail switch where their stated error is 2.7 pixels high at 1080p. Window bars are still seen at that size, so
    // they're held to about one.
    private const float ShownError = 0.4f;
    private const int MaxColliderTriangles = 2048;

    // Larger colliders are simplified only as far as this moves no surface by more, in metres, and takes no floor, shelf or
    // step away. What still has too many triangles then, such as a scanned tree, is simplified without that.
    private const float MaxColliderError = 0.02f;
    private const float ColliderKeptArea = 0.98f;
    private const int MaxCloseColliderTriangles = 32_768;

    // Of the surface of each connected part, how much a level keeps from the one before. Planes alone let bars that are thinner
    // than the error shrink to nothing, such as the legs of a bench. Only for materials with at least MainShare of the mesh's
    // surface: what else is that thin lies on something bigger, such as the trims of a house. And only for solid shapes, since
    // leaves and blades of grass are too many to keep.
    private const float KeptArea = 0.8f;
    private const float MainShare = 0.15f;

    // From this error on, a level is for something so small that its bars don't show.
    private const float FarError = 0.2f;

    /// <summary>
    ///     Runs vertex-cache optimization, vertex-fetch compaction, multi-LOD generation (LOD0–LOD5), and
    ///     adjacency-aware meshlet packing on <paramref name="mesh" /> in-place.
    /// </summary>
    public static void Optimize(CookedMesh mesh)
    {
        if (mesh.VertexCount == 0 || mesh.Indices.Length < 3 || mesh.Submeshes.Length == 0)
            return;

        JoinVertices(mesh);

        // 1. Optimize vertex cache per LOD0 submesh.
        var baseSubCount = mesh.Lods.Length > 0 ? (int)mesh.Lods[0].SubmeshCount : mesh.Submeshes.Length;
        var baseSubOffset = mesh.Lods.Length > 0 ? (int)mesh.Lods[0].SubmeshOffset : 0;
        var baseSubmeshes = new SubmeshDescriptor[baseSubCount];
        Array.Copy(mesh.Submeshes, baseSubOffset, baseSubmeshes, 0, baseSubCount);

        var optimizedIndices = new List<uint>(mesh.Indices.Length);
        for (var s = 0; s < baseSubmeshes.Length; s++)
        {
            var sub = baseSubmeshes[s];
            var slice = mesh.Indices.AsSpan((int)sub.IndexOffset, (int)sub.IndexCount);
            var reordered = OptimizeVertexCache(slice, mesh.VertexCount);
            sub.IndexOffset = (uint)optimizedIndices.Count;
            sub.IndexCount = (uint)reordered.Length;
            optimizedIndices.AddRange(reordered);
            baseSubmeshes[s] = sub;
        }
        mesh.Indices = [.. optimizedIndices];
        mesh.Submeshes = baseSubmeshes;

        // 2. Optimize vertex fetch order (sequential first-use vertex layout).
        OptimizeVertexFetch(mesh);

        // 3. Extract float positions once for LOD simplification and spatial meshlets.
        var positions = new Vector3[mesh.VertexCount];
        for (var i = 0; i < positions.Length; i++) positions[i] = mesh.DequantizePosition(i);

        // 4. Generate LOD0..LOD5 when the mesh is complex enough to benefit.
        var allIndices = new List<uint>(mesh.Indices);
        var allSubmeshes = new List<SubmeshDescriptor>(mesh.Submeshes);
        var lods = new List<LodDescriptor>
        {
            new() { SubmeshOffset = 0, SubmeshCount = (uint)baseSubmeshes.Length, ScreenError = 0f }
        };

        // What the vertices of each submesh become in the next level, for every submesh of all levels but the last.
        var submeshMorphs = new List<Dictionary<uint, uint>>();
        var totalTris = mesh.Indices.Length / 3;
        if (totalTris >= MinTrianglesForLods)
        {
            // The most triangles are about one for each pixel that the level covers at 1080p.
            ReadOnlySpan<(float Ratio, float ScreenError, int MaxTriangles)> lodTargets =
            [
                (0.50f, 0.015f, int.MaxValue),
                (0.25f, 0.040f, 4000),
                (0.12f, 0.095f, 1000),
                // For what is only 12 and 6 thousandths of the screen high.
                (0.03f, 0.210f, 250),
                (0.008f, 0.420f, 60)
            ];
            var diag = (mesh.BoundsMax - mesh.BoundsMin).Length;
            if (diag > 1e-5f)
            {
                var prevLodTris = totalTris;
                var areas = baseSubmeshes.Select(s => SurfaceArea(positions, mesh.Indices.AsSpan((int)s.IndexOffset, (int)s.IndexCount))).ToArray();
                var mainArea = areas.Sum() * MainShare;
                var kept = baseSubmeshes.Select((s, i) => areas[i] >= mainArea
                    && IsSolid(positions, mesh.Indices.AsSpan((int)s.IndexOffset, (int)s.IndexCount)) ? KeptArea : 0f).ToArray();
                // Each level is made from the one before it, whose vertices then know what they become.
                var previous = baseSubmeshes.Select(s => mesh.Indices.AsSpan((int)s.IndexOffset, (int)s.IndexCount).ToArray()).ToArray();
                foreach (var (ratio, error, maxTriangles) in lodTargets)
                {
                    var share = MathF.Min(ratio, (float)maxTriangles / totalTris);
                    var lodIndices = new List<uint>();
                    var lodSubmeshes = new List<SubmeshDescriptor>(baseSubmeshes.Length);
                    var lodTris = 0;
                    var level = new uint[baseSubmeshes.Length][];
                    var levelMorphs = new Dictionary<uint, uint>[baseSubmeshes.Length];
                    for (var s = 0; s < baseSubmeshes.Length; s++)
                    {
                        var src = baseSubmeshes[s];
                        var srcIdx = previous[s];
                        var targetTris = Math.Max(4, (int)MathF.Round(src.IndexCount / 3 * share));
                        var morphs = levelMorphs[s] = [];
                        var simplified = SimplifySubmesh(positions, srcIdx, src.BoundsMin, src.BoundsMax, targetTris,
                            error * ShownError * (src.BoundsMax - src.BoundsMin).Length, morphs, error < FarError ? kept[s] : 0f);
                        // Keep a 1:1 submesh mapping across LODs so CookedSceneLoader links lodHandles[s] accurately.
                        if (simplified.Length < 3)
                        {
                            simplified = srcIdx;
                            morphs.Clear();
                        }
                        level[s] = simplified;
                        var cached = OptimizeVertexCache(simplified, mesh.VertexCount);
                        var subOffset = (uint)(allIndices.Count + lodIndices.Count);
                        lodIndices.AddRange(cached);
                        lodSubmeshes.Add(new SubmeshDescriptor
                        {
                            IndexOffset = subOffset,
                            IndexCount = (uint)cached.Length,
                            MaterialIndex = src.MaterialIndex,
                            BoundsMin = src.BoundsMin,
                            BoundsMax = src.BoundsMax
                        });
                        lodTris += cached.Length / 3;
                    }
                    if (lodSubmeshes.Count == baseSubmeshes.Length && lodTris < prevLodTris * 0.95f)
                    {
                        var lodSubStart = (uint)allSubmeshes.Count;
                        allIndices.AddRange(lodIndices);
                        allSubmeshes.AddRange(lodSubmeshes);
                        lods.Add(new LodDescriptor { SubmeshOffset = lodSubStart, SubmeshCount = (uint)lodSubmeshes.Count, ScreenError = error });
                        prevLodTris = lodTris;
                        previous = level;
                        submeshMorphs.AddRange(levelMorphs);
                    }
                }
            }
        }

        mesh.Indices = [.. allIndices];
        mesh.Submeshes = [.. allSubmeshes];
        mesh.Lods = [.. lods];

        // 5. Build adjacency-aware spatial meshlets for every submesh across all LODs.
        BuildOptimizedMeshlets(mesh, positions, submeshMorphs);
    }

    /// <summary>
    ///     Makes one vertex of those in a submesh that are at the same place and look the same, and drops the unused ones.
    ///     Exporters often give every face its own, which the GPU then runs the vertex shader for, and which simplifying can't join.
    /// </summary>
    public static void JoinVertices(CookedMesh mesh)
    {
        var count = mesh.VertexCount;
        if (mesh.Joints.Length > 0 || mesh.Normals.Length != count || mesh.Tangents.Length != count || mesh.UVs.Length != count) return;

        var material = new int[count];
        foreach (var sub in mesh.Submeshes)
            foreach (var v in mesh.Indices.AsSpan((int)sub.IndexOffset, (int)sub.IndexCount)) material[v] = sub.MaterialIndex;

        var joined = new Dictionary<(Vector3, (int, int), (int, int), int, (int, int), int), uint>(count);
        var kept = new List<int>(count);
        var remap = new int[count];
        Array.Fill(remap, -1);
        for (var i = 0; i < mesh.Indices.Length; i++)
        {
            var v = (int)mesh.Indices[i];
            if (remap[v] < 0)
            {
                var (uvX, uvY) = ((float)mesh.UVs[v].U, (float)mesh.UVs[v].V);
                var sign = mesh.TangentSigns.Length == count ? mesh.TangentSigns[v] : 0;
                var key = (mesh.DequantizePosition(v), Direction(mesh.Normals[v]), Direction(mesh.Tangents[v]), sign,
                    ((int)MathF.Round(uvX * 2048f), (int)MathF.Round(uvY * 2048f)), material[v]);
                if (!joined.TryGetValue(key, out var to))
                {
                    joined[key] = to = (uint)kept.Count;
                    kept.Add(v);
                }
                remap[v] = (int)to;
            }
            mesh.Indices[i] = (uint)remap[v];
        }

        if (mesh.FloatPositions.Length == count) mesh.FloatPositions = Kept(mesh.FloatPositions);
        if (mesh.QuantizedPositions.Length == count) mesh.QuantizedPositions = Kept(mesh.QuantizedPositions);
        mesh.Normals = Kept(mesh.Normals);
        mesh.Tangents = Kept(mesh.Tangents);
        if (mesh.TangentSigns.Length == count) mesh.TangentSigns = Kept(mesh.TangentSigns);
        mesh.UVs = Kept(mesh.UVs);

        T[] Kept<T>(T[] all) => [.. kept.Select(v => all[v])];

        // To about half a degree.
        static (int, int) Direction(CookedOctahedral16x2 d) => ((d.X + 32768 + 128) >> 8, (d.Y + 32768 + 128) >> 8);
    }

    // Whether most edges have a triangle on both sides, by where their ends are: faces with hard edges don't share vertices. A
    // leaf with a back side has that too, but nothing in between.
    private static bool IsSolid(Vector3[] positions, ReadOnlySpan<uint> indices)
    {
        var at = new Dictionary<Vector3, int>();
        var edges = new Dictionary<(int, int), int>();
        var volume = 0f;
        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            volume += Vector3.Dot(positions[indices[t]], Vector3.Cross(positions[indices[t + 1]], positions[indices[t + 2]])) / 6f;
            for (var i = 0; i < 3; i++)
            {
                var (a, b) = (At(positions[indices[t + i]]), At(positions[indices[t + (i + 1) % 3]]));
                var edge = a < b ? (a, b) : (b, a);
                edges[edge] = edges.GetValueOrDefault(edge) + 1;
            }
        }
        const float thinnest = 0.001f;
        return edges.Values.Count(n => n == 1) < edges.Count * 0.2f
            && MathF.Abs(volume) > SurfaceArea(positions, indices) * thinnest;

        int At(Vector3 p)
        {
            if (!at.TryGetValue(p, out var id)) at[p] = id = at.Count;
            return id;
        }
    }

    private static float SurfaceArea(Vector3[] positions, ReadOnlySpan<uint> indices)
    {
        var area = 0f;
        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            var a = positions[indices[t]];
            area += Vector3.Cross(positions[indices[t + 1]] - a, positions[indices[t + 2]] - a).Length * 0.5f;
        }
        return area;
    }

    /// <summary>Populates <see cref="CookedMesh.ColliderHullVertices" />, <see cref="CookedMesh.ColliderVertices" /> and <see cref="CookedMesh.ColliderIndices" />.</summary>
    public static void CookCollider(CookedMesh mesh)
    {
        if (mesh.VertexCount == 0 || mesh.Indices.Length < 3)
        {
            mesh.ColliderHullVertices = [];
            mesh.ColliderVertices = [];
            mesh.ColliderIndices = [];
            return;
        }

        var positions = new Vector3[mesh.VertexCount];
        for (var i = 0; i < positions.Length; i++) positions[i] = mesh.DequantizePosition(i);

        // Gather LOD0 triangles.
        var (subOffset, subCount) = mesh.Lods.Length > 0
            ? ((int)mesh.Lods[0].SubmeshOffset, (int)mesh.Lods[0].SubmeshCount)
            : (0, mesh.Submeshes.Length);
        var rawTris = new List<uint>();
        var hasSoftParts = false;
        for (var s = subOffset; s < subOffset + subCount; s++)
        {
            var sub = mesh.Submeshes[s];
            if (sub.MaterialIndex < mesh.Materials.Length && !mesh.Materials[(int)sub.MaterialIndex].Collides)
            {
                hasSoftParts = true;
                continue;
            }
            for (var i = 0; i < sub.IndexCount; i++)
                rawTris.Add(mesh.Indices[sub.IndexOffset + i]);
        }

        // Convex hull extreme-point set (up to 64 extremal points over 62 directions for Box3D convex hulls).
        var solid = hasSoftParts && rawTris.Count > 0 ? rawTris.Distinct().Select(i => positions[(int)i]).ToArray() : positions;
        mesh.ColliderHullVertices = ExtractExtremeHullPoints(solid, maxPoints: 64);

        var colIndices = rawTris.ToArray();
        if (colIndices.Length / 3 > MaxColliderTriangles)
        {
            var error = MathF.Min(MaxColliderError, (mesh.BoundsMax - mesh.BoundsMin).Length * 0.01f);
            var close = SimplifySubmesh(positions, colIndices, mesh.BoundsMin, mesh.BoundsMax, MaxColliderTriangles, error, keptArea: ColliderKeptArea);
            colIndices = close.Length / 3 <= MaxCloseColliderTriangles ? close
                : SimplifySubmesh(positions, colIndices, mesh.BoundsMin, mesh.BoundsMax, MaxCloseColliderTriangles);
        }

        // Compact only referenced vertices into ColliderVertices/ColliderIndices.
        var remap = new Dictionary<uint, uint>();
        var colVerts = new List<Vector3>();
        var compacted = new List<uint>(colIndices.Length);
        for (var i = 0; i + 2 < colIndices.Length; i += 3)
        {
            var a = Map(colIndices[i]);
            var b = Map(colIndices[i + 1]);
            var c = Map(colIndices[i + 2]);
            if (a == b || b == c || c == a) continue;
            compacted.Add(a);
            compacted.Add(b);
            compacted.Add(c);
        }
        mesh.ColliderVertices = [.. colVerts];
        mesh.ColliderIndices = [.. compacted];

        uint Map(uint oldIdx)
        {
            if (remap.TryGetValue(oldIdx, out var mapped)) return mapped;
            mapped = (uint)colVerts.Count;
            remap[oldIdx] = mapped;
            colVerts.Add(positions[(int)oldIdx]);
            return mapped;
        }
    }

    /// <summary>Forsyth linear-speed vertex cache optimization (LRU cache size 32).</summary>
    public static uint[] OptimizeVertexCache(ReadOnlySpan<uint> indices, int vertexCount)
    {
        var triCount = indices.Length / 3;
        if (triCount <= 1 || vertexCount <= 0) return indices.ToArray();

        var valences = new int[vertexCount];
        for (var i = 0; i < triCount * 3; i++)
            valences[indices[i]]++;

        var offsets = new int[vertexCount + 1];
        for (var v = 0; v < vertexCount; v++) offsets[v + 1] = offsets[v] + valences[v];
        var adjTris = new int[triCount * 3];
        var cursor = new int[vertexCount];
        Array.Copy(offsets, cursor, vertexCount);
        for (var t = 0; t < triCount; t++)
        {
            adjTris[cursor[indices[t * 3]]++] = t;
            adjTris[cursor[indices[t * 3 + 1]]++] = t;
            adjTris[cursor[indices[t * 3 + 2]]++] = t;
        }

        var cachePos = new sbyte[vertexCount];
        Array.Fill(cachePos, (sbyte)-1);
        var vertScore = new float[vertexCount];
        for (var v = 0; v < vertexCount; v++) vertScore[v] = VertexScore(-1, valences[v]);

        var triScore = new float[triCount];
        for (var t = 0; t < triCount; t++)
            triScore[t] = vertScore[indices[t * 3]] + vertScore[indices[t * 3 + 1]] + vertScore[indices[t * 3 + 2]];

        var emitted = new bool[triCount];
        var output = new uint[triCount * 3];
        var outPos = 0;
        var cache = new int[VertexCacheSize + 3];
        var cacheCount = 0;
        var scanCursor = 0;
        var bestTri = 0;
        var bestScore = -1f;
        for (var t = 0; t < triCount; t++)
        {
            if (triScore[t] > bestScore) { bestScore = triScore[t]; bestTri = t; }
        }

        for (var step = 0; step < triCount; step++)
        {
            if (bestTri < 0 || emitted[bestTri])
            {
                bestTri = -1;
                bestScore = -1f;
                while (scanCursor < triCount)
                {
                    if (!emitted[scanCursor])
                    {
                        bestTri = scanCursor;
                        break;
                    }
                    scanCursor++;
                }
                if (bestTri < 0) break;
            }

            emitted[bestTri] = true;
            var v0 = (int)indices[bestTri * 3];
            var v1 = (int)indices[bestTri * 3 + 1];
            var v2 = (int)indices[bestTri * 3 + 2];
            output[outPos++] = (uint)v0;
            output[outPos++] = (uint)v1;
            output[outPos++] = (uint)v2;

            Span<int> triVerts = [v0, v1, v2];
            for (var k = 0; k < 3; k++)
            {
                var v = triVerts[k];
                valences[v]--;
                var pos = cachePos[v];
                if (pos >= 0)
                {
                    for (var i = pos; i > 0; i--) cache[i] = cache[i - 1];
                    cache[0] = v;
                }
                else
                {
                    var limit = Math.Min(cacheCount, VertexCacheSize + 2);
                    for (var i = limit; i > 0; i--) cache[i] = cache[i - 1];
                    cache[0] = v;
                    if (cacheCount < VertexCacheSize + 3) cacheCount++;
                }
            }

            // Re-score cached vertices & find next best triangle among cache neighbors.
            bestTri = -1;
            bestScore = -1f;
            for (var i = 0; i < cacheCount; i++)
            {
                var v = cache[i];
                var slot = i < VertexCacheSize ? (sbyte)i : (sbyte)-1;
                cachePos[v] = slot;
                var oldScore = vertScore[v];
                var newScore = VertexScore(slot, valences[v]);
                var diff = newScore - oldScore;
                vertScore[v] = newScore;

                var start = offsets[v];
                var end = offsets[v + 1];
                for (var a = start; a < end; a++)
                {
                    var nt = adjTris[a];
                    if (emitted[nt]) continue;
                    triScore[nt] += diff;
                    if (triScore[nt] > bestScore)
                    {
                        bestScore = triScore[nt];
                        bestTri = nt;
                    }
                }
            }
            if (cacheCount > VertexCacheSize) cacheCount = VertexCacheSize;
        }

        return output;
    }

    private static float VertexScore(int cachePosition, int activeValence)
    {
        if (activeValence <= 0) return -1f;
        float score = 0f;
        if (cachePosition >= 0)
        {
            if (cachePosition < 3) score = 0.75f;
            else
            {
                var s = 1f - (cachePosition - 3) / (float)(VertexCacheSize - 3);
                score = MathF.Pow(MathF.Max(0f, s), 1.5f);
            }
        }
        return score + 2f * MathF.Pow(activeValence, -0.5f);
    }

    /// <summary>Reorders vertices in first-use order to maximize GPU vertex-fetch cache locality.</summary>
    public static void OptimizeVertexFetch(CookedMesh mesh)
    {
        var vertCount = mesh.VertexCount;
        if (vertCount == 0 || mesh.Indices.Length == 0) return;

        var remap = new int[vertCount];
        Array.Fill(remap, -1);
        var nextVert = 0;
        var indices = mesh.Indices;
        for (var i = 0; i < indices.Length; i++)
        {
            var old = (int)indices[i];
            var mapped = remap[old];
            if (mapped < 0)
            {
                mapped = nextVert++;
                remap[old] = mapped;
            }
            indices[i] = (uint)mapped;
        }
        // Append any unreferenced vertices to avoid losing data.
        for (var v = 0; v < vertCount; v++)
            if (remap[v] < 0) remap[v] = nextVert++;

        if (mesh.PositionMode == MeshPositionMode.Float3 && mesh.FloatPositions.Length == vertCount)
            mesh.FloatPositions = RemapArray(mesh.FloatPositions, remap);
        else if (mesh.QuantizedPositions.Length == vertCount)
            mesh.QuantizedPositions = RemapArray(mesh.QuantizedPositions, remap);

        if (mesh.Normals.Length == vertCount) mesh.Normals = RemapArray(mesh.Normals, remap);
        if (mesh.Tangents.Length == vertCount) mesh.Tangents = RemapArray(mesh.Tangents, remap);
        if (mesh.TangentSigns.Length == vertCount) mesh.TangentSigns = RemapArray(mesh.TangentSigns, remap);
        if (mesh.UVs.Length == vertCount) mesh.UVs = RemapArray(mesh.UVs, remap);
        if (mesh.Joints.Length == vertCount) mesh.Joints = RemapArray(mesh.Joints, remap);
        if (mesh.Weights.Length == vertCount) mesh.Weights = RemapArray(mesh.Weights, remap);
    }

    private static T[] RemapArray<T>(T[] src, int[] remap)
    {
        var dst = new T[src.Length];
        for (var i = 0; i < src.Length; i++) dst[remap[i]] = src[i];
        return dst;
    }

    /// <summary>
    ///     Simplifies a submesh index list toward <paramref name="targetTriangles" /> using Garland-Heckbert QEM
    ///     edge-collapse decimation (selecting the lower-error existing endpoint vertex to preserve UV/normal streams),
    ///     with a spatial grid-cluster fallback for huge submeshes. Keeps more triangles than the target when fewer would
    ///     move the surface by more than <paramref name="maxError" />. Fills <paramref name="morphs" /> with the vertices that
    ///     others were merged into. Each connected part that is bigger than the error keeps <paramref name="keptArea" /> of
    ///     its surface.
    /// </summary>
    public static uint[] SimplifySubmesh(
        ReadOnlySpan<Vector3> positions,
        ReadOnlySpan<uint> indices,
        Vector3 boundsMin,
        Vector3 boundsMax,
        int targetTriangles,
        float maxError = float.PositiveInfinity,
        Dictionary<uint, uint>? morphs = null,
        float keptArea = 0f)
    {
        var triCount = indices.Length / 3;
        if (triCount <= targetTriangles) return indices.ToArray();
        if (triCount <= 60_000)
        {
            var qem = SimplifySubmeshQem(positions, indices, targetTriangles, maxError, morphs, keptArea);
            if (qem.Length >= 3 && (qem.Length / 3 < triCount || float.IsFinite(maxError)))
                return qem;
            morphs?.Clear();
        }

        // Spatial vertex-cluster fallback for very large submeshes or disconnected clouds.
        var extent = Vector3.ComponentMax(boundsMax - boundsMin, new Vector3(1e-4f));
        var ratio = Math.Clamp((float)targetTriangles / triCount, 0.05f, 0.9f);
        var gridDim = Math.Clamp((int)MathF.Ceiling(MathF.Pow(triCount * ratio * 1.4f, 1f / 3f)), 2, 128);
        var invCell = new Vector3(gridDim / extent.X, gridDim / extent.Y, gridDim / extent.Z);

        var cellRep = new Dictionary<(int X, int Y, int Z), uint>();
        var result = new List<uint>(targetTriangles * 3);

        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            var r0 = Representative(indices[t], positions[(int)indices[t]]);
            var r1 = Representative(indices[t + 1], positions[(int)indices[t + 1]]);
            var r2 = Representative(indices[t + 2], positions[(int)indices[t + 2]]);
            if (r0 == r1 || r1 == r2 || r2 == r0) continue;
            result.Add(r0);
            result.Add(r1);
            result.Add(r2);
        }

        return result.Count >= 3 ? [.. result] : indices[..Math.Min(indices.Length, 3)].ToArray();

        uint Representative(uint v, Vector3 pos)
        {
            var p = pos - boundsMin;
            var key = ((int)MathF.Floor(p.X * invCell.X), (int)MathF.Floor(p.Y * invCell.Y), (int)MathF.Floor(p.Z * invCell.Z));
            if (cellRep.TryGetValue(key, out var rep))
            {
                if (rep != v) morphs?.TryAdd(v, rep);
                return rep;
            }
            cellRep[key] = v;
            return v;
        }
    }

    private struct Quadric
    {
        public double A00, A01, A02, A03, A11, A12, A13, A22, A23, A33;

        public void AddPlane(double a, double b, double c, double d)
        {
            A00 += a * a; A01 += a * b; A02 += a * c; A03 += a * d;
            A11 += b * b; A12 += b * c; A13 += b * d;
            A22 += c * c; A23 += c * d;
            A33 += d * d;
        }

        public static Quadric operator +(in Quadric l, in Quadric r) => new()
        {
            A00 = l.A00 + r.A00, A01 = l.A01 + r.A01, A02 = l.A02 + r.A02, A03 = l.A03 + r.A03,
            A11 = l.A11 + r.A11, A12 = l.A12 + r.A12, A13 = l.A13 + r.A13,
            A22 = l.A22 + r.A22, A23 = l.A23 + r.A23, A33 = l.A33 + r.A33
        };

        public readonly double Evaluate(Vector3 p)
        {
            double x = p.X, y = p.Y, z = p.Z;
            var e = A00 * x * x + 2.0 * A01 * x * y + 2.0 * A02 * x * z + 2.0 * A03 * x
                  + A11 * y * y + 2.0 * A12 * y * z + 2.0 * A13 * y
                  + A22 * z * z + 2.0 * A23 * z + A33;
            return e < 0.0 ? 0.0 : e;
        }
    }

    private static uint[] SimplifySubmeshQem(ReadOnlySpan<Vector3> positions, ReadOnlySpan<uint> indices, int targetTriangles, float maxError, Dictionary<uint, uint>? morphs, float keptArea)
    {
        var triCount = indices.Length / 3;
        // Compact referenced vertices to local 0..n-1 indices.
        var globalToLocal = new Dictionary<uint, int>();
        var localToGlobal = new List<uint>();
        var tris = new (int A, int B, int C, bool Alive)[triCount];

        int Local(uint g)
        {
            if (globalToLocal.TryGetValue(g, out var id)) return id;
            id = localToGlobal.Count;
            globalToLocal[g] = id;
            localToGlobal.Add(g);
            return id;
        }

        for (var t = 0; t < triCount; t++)
        {
            var a = Local(indices[t * 3]);
            var b = Local(indices[t * 3 + 1]);
            var c = Local(indices[t * 3 + 2]);
            tris[t] = (a, b, c, a != b && b != c && c != a);
        }

        var vCount = localToGlobal.Count;
        var vertices = new Vector3[vCount];
        for (var i = 0; i < vCount; i++) vertices[i] = positions[(int)localToGlobal[i]];
        var quadrics = new Quadric[vCount];
        var vertTris = new List<int>[vCount];
        for (var i = 0; i < vCount; i++) vertTris[i] = [];

        // Not packed into a long: its hash is the same for every edge of loose triangles, which have vertices of their own.
        var edgeCounts = new Dictionary<(int A, int B), int>(triCount * 3 / 2);
        var aliveTris = 0;

        for (var t = 0; t < triCount; t++)
        {
            if (!tris[t].Alive) continue;
            aliveTris++;
            var (a, b, c, _) = tris[t];
            vertTris[a].Add(t);
            vertTris[b].Add(t);
            vertTris[c].Add(t);

            var pa = positions[(int)localToGlobal[a]];
            var pb = positions[(int)localToGlobal[b]];
            var pc = positions[(int)localToGlobal[c]];
            var n = Vector3.Cross(pb - pa, pc - pa);
            var len = n.Length;
            if (len > 1e-8f)
            {
                n /= len;
                var d = -Vector3.Dot(n, pa);
                quadrics[a].AddPlane(n.X, n.Y, n.Z, d);
                quadrics[b].AddPlane(n.X, n.Y, n.Z, d);
                quadrics[c].AddPlane(n.X, n.Y, n.Z, d);
            }

            CountEdge(a, b);
            CountEdge(b, c);
            CountEdge(c, a);
        }

        var isBoundary = new bool[vCount];
        foreach (var (edge, count) in edgeCounts)
        {
            if (count == 1)
            {
                isBoundary[edge.A] = true;
                isBoundary[edge.B] = true;
            }
        }

        // A flat face has no error along itself, so without planes that stand on its open edges, whole quads would go for free.
        foreach (var (a, b, c, alive) in tris)
        {
            if (!alive) continue;
            HoldEdge(a, b, c);
            HoldEdge(b, c, a);
            HoldEdge(c, a, b);
        }

        void HoldEdge(int from, int to, int opposite)
        {
            if (edgeCounts[EdgeKey(from, to)] != 1) return;
            var (p, along) = (At(from), At(to) - At(from));
            var n = At(opposite) - p;
            n -= along * (Vector3.Dot(n, along) / MathF.Max(along.LengthSquared, 1e-12f));
            var len = n.Length;
            if (len <= 1e-8f) return;
            n /= len;
            var d = -Vector3.Dot(n, p);
            quadrics[from].AddPlane(n.X, n.Y, n.Z, d);
            quadrics[to].AddPlane(n.X, n.Y, n.Z, d);
        }

        Vector3 At(int local) => vertices[local];

        // Union-find for collapsed vertex redirection.
        var parent = new int[vCount];
        for (var i = 0; i < vCount; i++) parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        var heap = new PriorityQueue<(int U, int V, int Keep), double>(edgeCounts.Count);
        foreach (var (u, v) in edgeCounts.Keys)
            EnqueueEdge(u, v, positions);

        void EnqueueEdge(int u, int v, ReadOnlySpan<Vector3> pos)
        {
            if (u == v) return;
            var q = quadrics[u] + quadrics[v];
            var pu = pos[(int)localToGlobal[u]];
            var pv = pos[(int)localToGlobal[v]];
            var eu = q.Evaluate(pu);
            var ev = q.Evaluate(pv);
            var edgeLen2 = (pv - pu).LengthSquared;
            // Mildly penalize collapsing boundary vertices to preserve silhouette edges.
            var penalty = (isBoundary[u] ? 4.0 : 1.0) * (isBoundary[v] ? 4.0 : 1.0);
            int keep;
            double cost;
            if (isBoundary[u] && !isBoundary[v]) { keep = u; cost = eu * penalty + edgeLen2 * 1e-4; }
            else if (isBoundary[v] && !isBoundary[u]) { keep = v; cost = ev * penalty + edgeLen2 * 1e-4; }
            else if (eu <= ev) { keep = u; cost = eu * penalty + edgeLen2 * 1e-4; }
            else { keep = v; cost = ev * penalty + edgeLen2 * 1e-4; }
            heap.Enqueue((u, v, keep), cost);
        }

        // The connected parts, by one of their vertices.
        var part = new int[vCount];
        for (var i = 0; i < vCount; i++) part[i] = i;
        foreach (var (a, b) in edgeCounts.Keys) part[Part(a)] = Part(b);
        var areas = new float[vCount];
        foreach (var (a, b, c, alive) in tris)
            if (alive) areas[Part(a)] += Area(a, b, c);
        var (low, high) = (new Vector3[vCount], new Vector3[vCount]);
        Array.Fill(low, new Vector3(float.PositiveInfinity));
        Array.Fill(high, new Vector3(float.NegativeInfinity));
        for (var i = 0; i < vCount; i++)
        {
            var p = Part(i);
            low[p] = Vector3.ComponentMin(low[p], vertices[i]);
            high[p] = Vector3.ComponentMax(high[p], vertices[i]);
        }
        // What is smaller than the error may go.
        var leastAreas = new float[vCount];
        for (var i = 0; i < vCount; i++)
            leastAreas[i] = (high[i] - low[i]).Length > maxError ? areas[i] * keptArea : float.NegativeInfinity;

        int Part(int x)
        {
            while (part[x] != x) x = part[x] = part[part[x]];
            return x;
        }

        float Area(int a, int b, int c) => Vector3.Cross(vertices[b] - vertices[a], vertices[c] - vertices[a]).Length * 0.5f;

        var maxCost = (double)maxError * maxError;
        while (aliveTris > targetTriangles && heap.TryDequeue(out var cand, out _))
        {
            var u = Find(cand.U);
            var v = Find(cand.V);
            if (u == v) continue;
            var keep = Find(cand.Keep);
            if (keep != u && keep != v) keep = u;
            var drop = keep == u ? v : u;
            if ((quadrics[u] + quadrics[v]).Evaluate(vertices[keep]) > maxCost) continue;

            var ofPart = Part(drop);
            var area = areas[ofPart];
            foreach (var t in vertTris[drop])
            {
                if (!tris[t].Alive) continue;
                var (a, b, c) = (Find(tris[t].A), Find(tris[t].B), Find(tris[t].C));
                area += Area(a == drop ? keep : a, b == drop ? keep : b, c == drop ? keep : c) - Area(a, b, c);
            }
            if (area < leastAreas[ofPart]) continue;
            areas[ofPart] = area;

            parent[drop] = keep;
            quadrics[keep] = quadrics[keep] + quadrics[drop];
            isBoundary[keep] |= isBoundary[drop];

            // Update incident triangles of drop and collect newly formed edges to keep.
            var neighbors = new HashSet<int>();
            foreach (var t in vertTris[drop])
            {
                if (!tris[t].Alive) continue;
                var a = Find(tris[t].A);
                var b = Find(tris[t].B);
                var c = Find(tris[t].C);
                if (a == b || b == c || c == a)
                {
                    tris[t].Alive = false;
                    aliveTris--;
                    continue;
                }
                tris[t] = (a, b, c, true);
                vertTris[keep].Add(t);
                if (a != keep) neighbors.Add(a);
                if (b != keep) neighbors.Add(b);
                if (c != keep) neighbors.Add(c);
            }
            vertTris[drop].Clear();

            foreach (var nb in neighbors)
                EnqueueEdge(keep, nb, positions);
        }

        var outIdx = new List<uint>(aliveTris * 3);
        for (var t = 0; t < triCount; t++)
        {
            if (!tris[t].Alive) continue;
            var a = Find(tris[t].A);
            var b = Find(tris[t].B);
            var c = Find(tris[t].C);
            if (a == b || b == c || c == a) continue;
            outIdx.Add(localToGlobal[a]);
            outIdx.Add(localToGlobal[b]);
            outIdx.Add(localToGlobal[c]);
        }
        if (morphs is not null)
            for (var i = 0; i < vCount; i++)
                if (Find(i) is var kept && kept != i) morphs[localToGlobal[i]] = localToGlobal[kept];
        return [.. outIdx];

        void CountEdge(int a, int b)
        {
            var key = EdgeKey(a, b);
            edgeCounts.TryGetValue(key, out var c);
            edgeCounts[key] = c + 1;
        }

        static (int A, int B) EdgeKey(int a, int b) => a < b ? (a, b) : (b, a);
    }

    /// <summary>Builds adjacency-aware meshlets prioritizing shared vertices and tight spatial/normal bounds.</summary>
    private static void BuildOptimizedMeshlets(CookedMesh mesh, ReadOnlySpan<Vector3> positions, List<Dictionary<uint, uint>> submeshMorphs)
    {
        var meshlets = new List<MeshletDescriptor>();
        var vertices = new List<uint>();
        var triangles = new List<byte>();

        for (var s = 0; s < mesh.Submeshes.Length; s++)
        {
            ref var sub = ref mesh.Submeshes[s];
            sub.MeshletOffset = (uint)meshlets.Count;
            BuildSubmeshMeshletsAdjacency(positions, mesh.Indices.AsSpan((int)sub.IndexOffset, (int)sub.IndexCount),
                meshlets, vertices, triangles);
            sub.MeshletCount = (uint)meshlets.Count - sub.MeshletOffset;
        }

        mesh.Meshlets = [.. meshlets];
        mesh.MeshletVertices = [.. vertices];
        mesh.MeshletTriangles = [.. triangles];
        mesh.MeshletMorphs = [];
        if (submeshMorphs.Count == 0) return;

        var targets = new uint[mesh.MeshletVertices.Length];
        mesh.MeshletVertices.CopyTo(targets, 0);
        for (var s = 0; s < submeshMorphs.Count; s++)
        {
            var sub = mesh.Submeshes[s];
            for (var m = sub.MeshletOffset; m < sub.MeshletOffset + sub.MeshletCount; m++)
            {
                ref var meshlet = ref mesh.Meshlets[m];
                for (var v = meshlet.VertexOffset; v < meshlet.VertexOffset + meshlet.VertexCount; v++)
                {
                    if (!submeshMorphs[s].TryGetValue(targets[v], out var target)) continue;
                    targets[v] = target;
                    // It's culled by its bounds on the way there too.
                    meshlet.BoundsRadius = MathF.Max(meshlet.BoundsRadius, (positions[(int)target] - meshlet.BoundsCenter).Length);
                }
            }
        }
        mesh.MeshletMorphs = targets;
    }

    private static void BuildSubmeshMeshletsAdjacency(
        ReadOnlySpan<Vector3> positions,
        ReadOnlySpan<uint> indices,
        List<MeshletDescriptor> meshlets,
        List<uint> meshletVertices,
        List<byte> meshletTriangles)
    {
        var triCount = indices.Length / 3;
        if (triCount == 0) return;

        // Build vertex -> adjacent triangle lists for O(1) frontier expansion.
        var vertAdj = new Dictionary<uint, List<int>>();
        var triCentroids = new Vector3[triCount];
        var triNormals = new Vector3[triCount];
        for (var t = 0; t < triCount; t++)
        {
            var i0 = indices[t * 3];
            var i1 = indices[t * 3 + 1];
            var i2 = indices[t * 3 + 2];
            AddAdj(i0, t); AddAdj(i1, t); AddAdj(i2, t);
            var p0 = positions[(int)i0];
            var p1 = positions[(int)i1];
            var p2 = positions[(int)i2];
            triCentroids[t] = (p0 + p1 + p2) * (1f / 3f);
            var n = Vector3.Cross(p1 - p0, p2 - p0);
            triNormals[t] = n.LengthSquared > 1e-20f ? Vector3.Normalize(n) : Vector3.UnitY;
        }

        var order = SpatialOrder(triCentroids);
        var used = new bool[triCount];
        var localMap = new Dictionary<uint, byte>(CookedMesh.MaxMeshletVertices);
        var curVerts = new List<uint>(CookedMesh.MaxMeshletVertices);
        var curTris = new List<byte>(CookedMesh.MaxMeshletTriangles * 3);
        var curNormals = new List<Vector3>(CookedMesh.MaxMeshletTriangles);
        var frontier = new HashSet<int>();
        var remaining = triCount;
        var seedCursor = 0;

        while (remaining > 0)
        {
            while (seedCursor < triCount && used[order[seedCursor]]) seedCursor++;
            if (seedCursor >= triCount) break;

            localMap.Clear();
            curVerts.Clear();
            curTris.Clear();
            curNormals.Clear();
            frontier.Clear();

            var centroidSum = Vector3.Zero;
            var normalSum = Vector3.Zero;
            var reach = 0f;
            var currentTri = order[seedCursor];

            while (currentTri >= 0)
            {
                var i0 = indices[currentTri * 3];
                var i1 = indices[currentTri * 3 + 1];
                var i2 = indices[currentTri * 3 + 2];
                var needed = (localMap.ContainsKey(i0) ? 0 : 1) +
                             (localMap.ContainsKey(i1) || i1 == i0 ? 0 : 1) +
                             (localMap.ContainsKey(i2) || i2 == i0 || i2 == i1 ? 0 : 1);
                if (curVerts.Count + needed > CookedMesh.MaxMeshletVertices || curNormals.Count >= CookedMesh.MaxMeshletTriangles)
                    break;

                used[currentTri] = true;
                remaining--;
                frontier.Remove(currentTri);

                curTris.Add(Local(i0));
                curTris.Add(Local(i1));
                curTris.Add(Local(i2));
                curNormals.Add(triNormals[currentTri]);
                centroidSum += triCentroids[currentTri];
                normalSum += triNormals[currentTri];
                reach = MathF.Max(reach, MathF.Max((positions[(int)i0] - triCentroids[currentTri]).Length, (triCentroids[currentTri] - centroidSum / curNormals.Count).Length));

                AddFrontier(i0); AddFrontier(i1); AddFrontier(i2);

                // Pick highest-scoring frontier triangle (max shared verts, closest to meshlet centroid, aligned normal).
                var center = centroidSum / curNormals.Count;
                var coneAxis = normalSum.LengthSquared > 1e-8f ? Vector3.Normalize(normalSum) : Vector3.UnitY;
                var nextTri = -1;
                var bestScore = float.NegativeInfinity;
                foreach (var cand in frontier)
                {
                    var c0 = indices[cand * 3];
                    var c1 = indices[cand * 3 + 1];
                    var c2 = indices[cand * 3 + 2];
                    var shared = (localMap.ContainsKey(c0) ? 1 : 0) +
                                 (localMap.ContainsKey(c1) ? 1 : 0) +
                                 (localMap.ContainsKey(c2) ? 1 : 0);
                    var addV = 3 - shared;
                    if (curVerts.Count + addV > CookedMesh.MaxMeshletVertices) continue;
                    var dist = (triCentroids[cand] - center).Length;
                    var align = Vector3.Dot(triNormals[cand], coneAxis);
                    var score = shared * 2.5f + align * 0.5f - dist * 0.25f;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        nextTri = cand;
                    }
                }
                currentTri = nextTri >= 0 ? nextTri : NearbyLoose(center, reach);
            }

            FlushMeshlet(positions, curVerts, curTris, curNormals, meshlets, meshletVertices, meshletTriangles);
        }

        // Leaves, and the faces of boxes, share no vertices. Without the ones beside them each would be a meshlet of its own.
        int NearbyLoose(Vector3 center, float reach)
        {
            const int looksAt = 12;
            var (best, nearest) = (-1, reach * 5f);
            var seen = 0;
            for (var i = seedCursor; i < triCount && i < seedCursor + 512 && seen < looksAt; i++)
            {
                var t = order[i];
                if (used[t]) continue;
                seen++;
                var away = (triCentroids[t] - center).Length;
                if (away < nearest) (best, nearest) = (t, away);
            }
            return best;
        }

        void AddAdj(uint v, int t)
        {
            if (!vertAdj.TryGetValue(v, out var list)) vertAdj[v] = list = [];
            list.Add(t);
        }

        void AddFrontier(uint v)
        {
            if (!vertAdj.TryGetValue(v, out var list)) return;
            foreach (var nt in list)
                if (!used[nt]) frontier.Add(nt);
        }

        byte Local(uint v)
        {
            if (localMap.TryGetValue(v, out var idx)) return idx;
            idx = (byte)curVerts.Count;
            localMap[v] = idx;
            curVerts.Add(v);
            return idx;
        }
    }

    // The points along a Morton curve, so that those next to each other are close.
    private static int[] SpatialOrder(Vector3[] points)
    {
        var (min, max) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        foreach (var p in points) (min, max) = (Vector3.ComponentMin(min, p), Vector3.ComponentMax(max, p));
        var size = max - min;
        var perCell = 1023f / MathF.Max(1e-6f, MathF.Max(size.X, MathF.Max(size.Y, size.Z)));
        var keys = Array.ConvertAll(points, p =>
        {
            var at = (p - min) * perCell;
            return Spread((uint)at.X) | Spread((uint)at.Y) << 1 | Spread((uint)at.Z) << 2;
        });
        var order = new int[points.Length];
        for (var i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (a, b) => keys[a] != keys[b] ? keys[a].CompareTo(keys[b]) : a.CompareTo(b));
        return order;

        static uint Spread(uint v)
        {
            v = (v | v << 16) & 0x030000FF;
            v = (v | v << 8) & 0x0300F00F;
            v = (v | v << 4) & 0x030C30C3;
            return (v | v << 2) & 0x09249249;
        }
    }

    private static void FlushMeshlet(
        ReadOnlySpan<Vector3> positions,
        List<uint> vertices,
        List<byte> triangles,
        List<Vector3> faceNormals,
        List<MeshletDescriptor> meshlets,
        List<uint> meshletVertices,
        List<byte> meshletTriangles)
    {
        if (faceNormals.Count == 0) return;

        var center = Vector3.Zero;
        foreach (var v in vertices) center += positions[(int)v];
        center /= vertices.Count;
        var radius2 = 0f;
        foreach (var v in vertices) radius2 = MathF.Max(radius2, (positions[(int)v] - center).LengthSquared);

        var axis = Vector3.Zero;
        foreach (var n in faceNormals) axis += n;
        var cutoff = 1f;
        if (axis.LengthSquared > 1e-8f)
        {
            axis = Vector3.Normalize(axis);
            var minDot = 1f;
            foreach (var n in faceNormals) minDot = MathF.Min(minDot, Vector3.Dot(n, axis));
            if (minDot > 0f) cutoff = MathF.Sqrt(1f - minDot * minDot);
        }
        else
        {
            axis = Vector3.UnitY;
        }

        meshlets.Add(new MeshletDescriptor
        {
            VertexOffset = (uint)meshletVertices.Count,
            VertexCount = (uint)vertices.Count,
            TriangleOffset = (uint)meshletTriangles.Count,
            TriangleCount = (uint)faceNormals.Count,
            BoundsCenter = center,
            BoundsRadius = MathF.Sqrt(radius2),
            ConeApex = center,
            ConeAxis = axis,
            ConeCutoff = cutoff
        });
        meshletVertices.AddRange(vertices);
        meshletTriangles.AddRange(triangles);
    }

    private static Vector3[] ExtractExtremeHullPoints(ReadOnlySpan<Vector3> positions, int maxPoints)
    {
        if (positions.Length <= maxPoints)
            return positions.ToArray();

        // Sample extremal vertices along the 26 cardinal/diagonal axes plus a Fibonacci sphere
        // so non-axis-aligned shapes retain accurate convex hull corners up to maxPoints.
        var picked = new HashSet<int>();
        void PickAlong(Vector3 dir, ReadOnlySpan<Vector3> pos)
        {
            var bestIdx = 0;
            var bestDot = float.NegativeInfinity;
            for (var i = 0; i < pos.Length; i++)
            {
                var d = Vector3.Dot(pos[i], dir);
                if (d > bestDot) { bestDot = d; bestIdx = i; }
            }
            picked.Add(bestIdx);
        }

        for (var dx = -1; dx <= 1; dx++)
        for (var dy = -1; dy <= 1; dy++)
        for (var dz = -1; dz <= 1; dz++)
        {
            if (dx == 0 && dy == 0 && dz == 0) continue;
            PickAlong(Vector3.Normalize(new Vector3(dx, dy, dz)), positions);
        }

        var samples = Math.Max(128, maxPoints * 2);
        const float goldenAngle = 2.3999632297286533f;
        for (var i = 0; i < samples && picked.Count < maxPoints; i++)
        {
            var y = 1f - (2f * i + 1f) / samples;
            var r = MathF.Sqrt(MathF.Max(0f, 1f - y * y));
            var theta = goldenAngle * i;
            PickAlong(new Vector3(MathF.Cos(theta) * r, y, MathF.Sin(theta) * r), positions);
        }

        var result = new List<Vector3>(Math.Min(maxPoints, picked.Count));
        foreach (var idx in picked)
        {
            if (result.Count >= maxPoints) break;
            result.Add(positions[idx]);
        }
        return [.. result];
    }
}
