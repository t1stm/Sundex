using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Quaternion = OpenTK.Mathematics.Quaternion;
using Vector2 = OpenTK.Mathematics.Vector2;
using Vector3 = OpenTK.Mathematics.Vector3;
using Vector4 = OpenTK.Mathematics.Vector4;

namespace Sundex.Cook;

/// <summary>One texture extracted or referenced by a glTF/GLB model, ready to be cooked to <c>.ktx2</c>.</summary>
public sealed record CookedModelTexture(string OutputFileName, byte[] EncodedBytes, bool Srgb, bool IsNormalMap = false);

/// <summary>Result of cooking a single glTF/GLB model together with all external, <c>data:</c> URI, and GLB-packed images.</summary>
public sealed record CookedModelResult(CookedMesh Mesh, IReadOnlyList<CookedModelTexture> Textures);

public static class GltfCooker
{
    public static CookedMesh Cook(string gltfOrGlbPath, bool quantizePositions = true) =>
        CookInternal(gltfOrGlbPath, quantizePositions, extractTextures: false).Mesh;

    /// <summary>
    ///     Cooks a <c>.gltf</c> or <c>.glb</c> together with every referenced texture (external file, GLB
    ///     <c>bufferView</c>, or <c>data:</c> URI), rewriting material texture names to safe flat <c>.ktx2</c> filenames.
    /// </summary>
    public static CookedModelResult CookWithTextures(string gltfOrGlbPath, bool quantizePositions = true) =>
        CookInternal(gltfOrGlbPath, quantizePositions, extractTextures: true);

    private static CookedModelResult CookInternal(string gltfOrGlbPath, bool quantizePositions, bool extractTextures)
    {
        var fullPath = Path.GetFullPath(gltfOrGlbPath);
        var baseDir = Path.GetDirectoryName(fullPath) ?? ".";
        var modelStem = SanitizeName(Path.GetFileNameWithoutExtension(fullPath));
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();

        byte[]? glbBin = null;
        string jsonText;
        if (ext == ".glb")
        {
            (jsonText, glbBin) = ReadGlb(fullPath);
        }
        else
        {
            jsonText = File.ReadAllText(fullPath);
        }

        using var doc = JsonDocument.Parse(jsonText);
        var root = doc.RootElement;

        var buffers = LoadBuffers(root, baseDir, glbBin);
        var bufferViews = root.TryGetProperty("bufferViews", out var bvEl) ? bvEl : default;
        var accessors = root.TryGetProperty("accessors", out var accEl) ? accEl : default;
        var extractedTextures = new List<CookedModelTexture>();
        var materials = LoadMaterials(root, baseDir, modelStem, bufferViews, buffers, extractTextures, extractedTextures);

        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var tangents = new List<Vector4>();
        var uvs = new List<Vector2>();
        var joints = new List<CookedJoints4>();
        var weights = new List<CookedWeights4>();
        var indices = new List<uint>();
        var meshlets = new List<MeshletDescriptor>();
        var meshletVerts = new List<uint>();
        var meshletTris = new List<byte>();
        var submeshes = new List<SubmeshDescriptor>();
        int? primarySkinIndex = null;
        var hasAnySkinning = false;

        void ProcessMesh(int meshIdx, Matrix4 worldTransform, int? skinIdx)
        {
            if (!root.TryGetProperty("meshes", out var meshesEl) || meshIdx >= meshesEl.GetArrayLength())
                return;
            var meshEl = meshesEl[meshIdx];
            if (!meshEl.TryGetProperty("primitives", out var primsEl))
                return;

            var isSkinnedNode = skinIdx.HasValue;
            if (isSkinnedNode && primarySkinIndex is null)
                primarySkinIndex = skinIdx;
            // Per glTF 2.0 §3.7.3.1, skinned mesh vertices stay in mesh-local space; joint matrices drive world pose.
            var vertexTransform = isSkinnedNode ? Matrix4.Identity : worldTransform;

            foreach (var prim in primsEl.EnumerateArray())
            {
                var mode = prim.TryGetProperty("mode", out var modeEl) ? modeEl.GetInt32() : 4;
                if (mode != 4) continue; // Triangles only

                if (!prim.TryGetProperty("attributes", out var attrs) ||
                    !attrs.TryGetProperty("POSITION", out var posAccEl))
                    continue;

                var rawPos = ReadVec3Accessor(posAccEl.GetInt32(), accessors, bufferViews, buffers);
                var vertCount = rawPos.Length;
                if (vertCount == 0) continue;

                var rawNorm = attrs.TryGetProperty("NORMAL", out var normAccEl)
                    ? ReadVec3Accessor(normAccEl.GetInt32(), accessors, bufferViews, buffers)
                    : null;
                var rawTan = attrs.TryGetProperty("TANGENT", out var tanAccEl)
                    ? ReadVec4Accessor(tanAccEl.GetInt32(), accessors, bufferViews, buffers)
                    : null;
                var rawUv = attrs.TryGetProperty("TEXCOORD_0", out var uvAccEl)
                    ? ReadVec2Accessor(uvAccEl.GetInt32(), accessors, bufferViews, buffers)
                    : null;
                var rawJoints = isSkinnedNode && attrs.TryGetProperty("JOINTS_0", out var jointsAccEl)
                    ? ReadJoints4Accessor(jointsAccEl.GetInt32(), accessors, bufferViews, buffers)
                    : null;
                var rawWeights = isSkinnedNode && attrs.TryGetProperty("WEIGHTS_0", out var weightsAccEl)
                    ? ReadWeights4Accessor(weightsAccEl.GetInt32(), accessors, bufferViews, buffers)
                    : null;

                if (rawJoints is not null && rawWeights is not null)
                    hasAnySkinning = true;

                var baseVertex = (uint)positions.Count;
                var subMin = new Vector3(float.MaxValue);
                var subMax = new Vector3(float.MinValue);

                for (var i = 0; i < vertCount; i++)
                {
                    var p = Vector3.TransformPosition(rawPos[i], vertexTransform);
                    positions.Add(p);
                    subMin = Vector3.ComponentMin(subMin, p);
                    subMax = Vector3.ComponentMax(subMax, p);

                    var n = rawNorm is not null && i < rawNorm.Length
                        ? Vector3.Normalize(Vector3.TransformNormal(rawNorm[i], vertexTransform))
                        : Vector3.UnitY;
                    normals.Add(float.IsNaN(n.X) ? Vector3.UnitY : n);

                    if (rawTan is not null && i < rawTan.Length)
                    {
                        var t = Vector3.Normalize(Vector3.TransformNormal(rawTan[i].Xyz, vertexTransform));
                        tangents.Add(new Vector4(float.IsNaN(t.X) ? Vector3.UnitX : t, rawTan[i].W >= 0 ? 1f : -1f));
                    }
                    else
                    {
                        var up = MathF.Abs(n.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
                        var t = Vector3.Normalize(Vector3.Cross(up, n));
                        tangents.Add(new Vector4(t, 1f));
                    }

                    uvs.Add(rawUv is not null && i < rawUv.Length ? rawUv[i] : Vector2.Zero);
                    joints.Add(rawJoints is not null && i < rawJoints.Length ? rawJoints[i] : default);
                    weights.Add(rawWeights is not null && i < rawWeights.Length ? rawWeights[i] : new CookedWeights4 { W0 = 255 });
                }

                uint[] primIndices;
                if (prim.TryGetProperty("indices", out var idxAccEl))
                {
                    primIndices = ReadIndexAccessor(idxAccEl.GetInt32(), accessors, bufferViews, buffers);
                }
                else
                {
                    primIndices = new uint[vertCount];
                    for (uint i = 0; i < vertCount; i++) primIndices[i] = i;
                }

                var subIdxStart = (uint)indices.Count;
                for (var i = 0; i + 2 < primIndices.Length; i += 3)
                {
                    indices.Add(baseVertex + primIndices[i]);
                    indices.Add(baseVertex + primIndices[i + 1]);
                    indices.Add(baseVertex + primIndices[i + 2]);
                }
                var subIdxCount = (uint)indices.Count - subIdxStart;

                // Compute flat normals if NORMAL was absent
                if (rawNorm is null)
                {
                    for (var i = (int)subIdxStart; i + 2 < indices.Count; i += 3)
                    {
                        var i0 = (int)indices[i];
                        var i1 = (int)indices[i + 1];
                        var i2 = (int)indices[i + 2];
                        var fn = Vector3.Cross(positions[i1] - positions[i0], positions[i2] - positions[i0]);
                        if (fn.LengthSquared > 1e-12f)
                        {
                            fn.Normalize();
                            normals[i0] = fn;
                            normals[i1] = fn;
                            normals[i2] = fn;
                        }
                    }
                }

                var meshletStart = (uint)meshlets.Count;
                CookedMesh.BuildMeshlets(
                    CollectionsMarshal.AsSpan(positions),
                    CollectionsMarshal.AsSpan(indices).Slice((int)subIdxStart, (int)subIdxCount),
                    meshlets, meshletVerts, meshletTris);
                var meshletCount = (uint)meshlets.Count - meshletStart;

                var matIdx = prim.TryGetProperty("material", out var matEl) ? matEl.GetInt32() : 0;
                if (materials.Length == 0) matIdx = 0;

                submeshes.Add(new SubmeshDescriptor
                {
                    IndexOffset = subIdxStart,
                    IndexCount = subIdxCount,
                    MeshletOffset = meshletStart,
                    MeshletCount = meshletCount,
                    MaterialIndex = matIdx,
                    BoundsMin = subMin,
                    BoundsMax = subMax
                });
            }
        }

        void TraverseNode(int nodeIdx, Matrix4 parentTransform)
        {
            if (!root.TryGetProperty("nodes", out var nodesEl) || nodeIdx >= nodesEl.GetArrayLength())
                return;
            var nodeEl = nodesEl[nodeIdx];
            var local = ReadNodeTransform(nodeEl);
            var world = local * parentTransform;

            if (nodeEl.TryGetProperty("mesh", out var meshIdxEl))
            {
                int? skinIdx = nodeEl.TryGetProperty("skin", out var skinEl) ? skinEl.GetInt32() : null;
                ProcessMesh(meshIdxEl.GetInt32(), world, skinIdx);
            }

            if (nodeEl.TryGetProperty("children", out var childrenEl))
            {
                foreach (var ch in childrenEl.EnumerateArray())
                    TraverseNode(ch.GetInt32(), world);
            }
        }

        if (root.TryGetProperty("scenes", out var scenesEl) && scenesEl.GetArrayLength() > 0)
        {
            var sceneIdx = root.TryGetProperty("scene", out var sEl) ? sEl.GetInt32() : 0;
            var scene = scenesEl[sceneIdx];
            if (scene.TryGetProperty("nodes", out var sceneNodes))
            {
                foreach (var n in sceneNodes.EnumerateArray())
                    TraverseNode(n.GetInt32(), Matrix4.Identity);
            }
        }
        else if (root.TryGetProperty("meshes", out var meshesEl))
        {
            for (var m = 0; m < meshesEl.GetArrayLength(); m++)
                ProcessMesh(m, Matrix4.Identity, skinIdx: null);
        }

        var posSpan = CollectionsMarshal.AsSpan(positions);
        Vector3 bMin, bMax;
        CookedMesh result;

        if (quantizePositions)
        {
            var (quant, scale, offset) = CookedMesh.QuantizePositions(posSpan, out bMin, out bMax);
            result = new CookedMesh
            {
                PositionMode = MeshPositionMode.Snorm16x4,
                QuantizedPositions = quant,
                DequantScale = scale,
                DequantOffset = offset
            };
        }
        else
        {
            bMin = posSpan.Length > 0 ? new Vector3(float.MaxValue) : Vector3.Zero;
            bMax = posSpan.Length > 0 ? new Vector3(float.MinValue) : Vector3.Zero;
            for (var i = 0; i < posSpan.Length; i++)
            {
                bMin = Vector3.ComponentMin(bMin, posSpan[i]);
                bMax = Vector3.ComponentMax(bMax, posSpan[i]);
            }
            result = new CookedMesh
            {
                PositionMode = MeshPositionMode.Float3,
                FloatPositions = positions.ToArray()
            };
        }

        var center = (bMin + bMax) * 0.5f;
        var maxR2 = 0f;
        for (var i = 0; i < positions.Count; i++)
        {
            var d2 = (positions[i] - center).LengthSquared;
            if (d2 > maxR2) maxR2 = d2;
        }

        var encNorms = new CookedOctahedral16x2[normals.Count];
        var encTans = new CookedOctahedral16x2[tangents.Count];
        var tanSigns = new sbyte[tangents.Count];
        var encUvs = new CookedHalf2[uvs.Count];
        for (var i = 0; i < positions.Count; i++)
        {
            encNorms[i] = CookedMesh.EncodeOctahedral(normals[i]);
            encTans[i] = CookedMesh.EncodeOctahedral(tangents[i].Xyz);
            tanSigns[i] = (sbyte)(tangents[i].W >= 0 ? 1 : -1);
            encUvs[i] = new CookedHalf2 { U = (Half)uvs[i].X, V = (Half)uvs[i].Y };
        }

        result.BoundsMin = bMin;
        result.BoundsMax = bMax;
        result.BoundsCenter = center;
        result.BoundsRadius = MathF.Sqrt(maxR2);
        result.Normals = encNorms;
        result.Tangents = encTans;
        result.TangentSigns = tanSigns;
        result.UVs = encUvs;
        result.Indices = indices.ToArray();
        result.Meshlets = meshlets.ToArray();
        result.MeshletVertices = meshletVerts.ToArray();
        result.MeshletTriangles = meshletTris.ToArray();
        result.Submeshes = submeshes.ToArray();
        result.Lods = [new LodDescriptor { SubmeshOffset = 0, SubmeshCount = (uint)submeshes.Count, ScreenError = 0f }];
        result.Materials = materials.Length > 0 ? materials : [new CookedMaterial()];

        if (hasAnySkinning && primarySkinIndex is { } sIdx)
        {
            result.Joints = joints.ToArray();
            result.Weights = weights.ToArray();
            var (skeleton, nodeToJoint) = LoadSkeleton(root, sIdx, accessors, bufferViews, buffers);
            result.Skeleton = skeleton;
            if (skeleton is not null)
                result.AnimationClips = LoadAnimations(root, nodeToJoint, accessors, bufferViews, buffers);
        }

        MeshOptimizer.Optimize(result);
        MeshOptimizer.CookCollider(result);

        return new CookedModelResult(result, extractedTextures);
    }

    private static (string Json, byte[]? Bin) ReadGlb(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        var magic = br.ReadUInt32();
        if (magic != 0x46546C67) throw new InvalidDataException("Invalid GLB magic.");
        br.ReadUInt32(); // version
        var totalLength = br.ReadUInt32();

        string? json = null;
        byte[]? bin = null;
        while (fs.Position + 8 <= totalLength && fs.Position + 8 <= fs.Length)
        {
            var chunkLen = br.ReadUInt32();
            var chunkType = br.ReadUInt32();
            var data = br.ReadBytes((int)chunkLen);
            if (chunkType == 0x4E4F534A) json = Encoding.UTF8.GetString(data);
            else if (chunkType == 0x004E4942) bin = data;
        }
        return (json ?? throw new InvalidDataException("GLB missing JSON chunk."), bin);
    }

    private static byte[][] LoadBuffers(JsonElement root, string baseDir, byte[]? glbBin)
    {
        if (!root.TryGetProperty("buffers", out var bufsEl)) return [];
        var list = new byte[bufsEl.GetArrayLength()][];
        for (var i = 0; i < list.Length; i++)
        {
            var b = bufsEl[i];
            if (b.TryGetProperty("uri", out var uriEl))
            {
                var uri = uriEl.GetString()!;
                if (uri.StartsWith("data:", StringComparison.Ordinal))
                {
                    var comma = uri.IndexOf(',');
                    list[i] = Convert.FromBase64String(uri[(comma + 1)..]);
                }
                else
                {
                    list[i] = File.ReadAllBytes(Path.Combine(baseDir, Uri.UnescapeDataString(uri)));
                }
            }
            else if (i == 0 && glbBin is not null)
            {
                list[i] = glbBin;
            }
            else
            {
                list[i] = [];
            }
        }
        return list;
    }

    private static CookedMaterial[] LoadMaterials(
        JsonElement root,
        string baseDir,
        string modelStem,
        JsonElement bufferViews,
        byte[][] buffers,
        bool extractTextures,
        List<CookedModelTexture> extractedTextures)
    {
        if (!root.TryGetProperty("materials", out var matsEl)) return [];

        var hasImages = root.TryGetProperty("images", out var imgEl);
        var texImageIndices = new List<int>();
        if (root.TryGetProperty("textures", out var texEl) && hasImages)
        {
            foreach (var t in texEl.EnumerateArray())
            {
                texImageIndices.Add(t.TryGetProperty("source", out var sEl) ? sEl.GetInt32() : -1);
            }
        }

        // Cache extracted image indices so shared images aren't cooked twice.
        var extractedByKey = new Dictionary<(int ImageIndex, bool Srgb, bool IsNormal), string>();

        string? ResolveTexture(JsonElement parent, string prop, bool srgb, bool isNormal = false)
        {
            if (!parent.TryGetProperty(prop, out var p) || !p.TryGetProperty("index", out var idx)) return null;
            var texIdx = idx.GetInt32();
            if (texIdx < 0 || texIdx >= texImageIndices.Count) return null;
            var imgIdx = texImageIndices[texIdx];
            if (imgIdx < 0 || !hasImages || imgIdx >= imgEl.GetArrayLength()) return null;

            var img = imgEl[imgIdx];
            var hasUri = img.TryGetProperty("uri", out var uriEl);
            var uri = hasUri ? uriEl.GetString() : null;

            if (!extractTextures)
            {
                // Preserve existing scene-cook behavior for external URIs, but still provide a deterministic
                // embedded name for GLB bufferView/data URI images so Cook() + SceneCooker match.
                if (!string.IsNullOrEmpty(uri) && !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    return uri;
                return $"{modelStem}_tex{imgIdx}.ktx2";
            }

            if (extractedByKey.TryGetValue((imgIdx, srgb, isNormal), out var cachedName))
                return cachedName;

            byte[]? encoded = null;
            string outName;

            if (!string.IsNullOrEmpty(uri))
            {
                if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    var comma = uri.IndexOf(',');
                    if (comma >= 0)
                        encoded = Convert.FromBase64String(uri[(comma + 1)..]);
                    outName = $"{modelStem}_tex{imgIdx}.ktx2";
                }
                else
                {
                    var decoded = Uri.UnescapeDataString(uri);
                    var srcPath = Path.Combine(baseDir, decoded);
                    if (File.Exists(srcPath))
                        encoded = File.ReadAllBytes(srcPath);
                    var rawStem = SanitizeName(Path.GetFileNameWithoutExtension(decoded));
                    outName = $"{(string.IsNullOrEmpty(rawStem) ? $"{modelStem}_tex{imgIdx}" : rawStem)}.ktx2";
                }
            }
            else if (img.TryGetProperty("bufferView", out var bvIdxEl) && bufferViews.ValueKind == JsonValueKind.Array)
            {
                var bv = bufferViews[bvIdxEl.GetInt32()];
                var bufIdx = bv.TryGetProperty("buffer", out var bi) ? bi.GetInt32() : 0;
                var byteOffset = bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0;
                var byteLength = bv.GetProperty("byteLength").GetInt32();
                if (bufIdx >= 0 && bufIdx < buffers.Length && byteOffset >= 0 && byteOffset + byteLength <= buffers[bufIdx].Length)
                {
                    encoded = new byte[byteLength];
                    Buffer.BlockCopy(buffers[bufIdx], byteOffset, encoded, 0, byteLength);
                }
                var imgName = img.TryGetProperty("name", out var nm) ? SanitizeName(nm.GetString() ?? "") : "";
                outName = string.IsNullOrEmpty(imgName) ? $"{modelStem}_tex{imgIdx}.ktx2" : $"{modelStem}_{imgName}_{imgIdx}.ktx2";
            }
            else
            {
                return null;
            }

            if (encoded is null || encoded.Length == 0)
                return null;

            // Avoid filename collisions if the same image index is ever used as both sRGB and linear.
            if (extractedTextures.Any(t => string.Equals(t.OutputFileName, outName, StringComparison.OrdinalIgnoreCase)))
                outName = Path.GetFileNameWithoutExtension(outName) + (srgb ? "_srgb.ktx2" : "_lin.ktx2");

            extractedTextures.Add(new CookedModelTexture(outName, encoded, srgb, isNormal));
            extractedByKey[(imgIdx, srgb, isNormal)] = outName;
            return outName;
        }

        var mats = new CookedMaterial[matsEl.GetArrayLength()];
        for (var i = 0; i < mats.Length; i++)
        {
            var m = matsEl[i];
            var cm = new CookedMaterial
            {
                Name = m.TryGetProperty("name", out var n) ? n.GetString() ?? $"Mat{i}" : $"Mat{i}"
            };
            if (m.TryGetProperty("pbrMetallicRoughness", out var pbr))
            {
                if (pbr.TryGetProperty("baseColorFactor", out var bc) && bc.GetArrayLength() == 4)
                    cm.BaseColorFactor = new Vector4(bc[0].GetSingle(), bc[1].GetSingle(), bc[2].GetSingle(), bc[3].GetSingle());
                if (pbr.TryGetProperty("metallicFactor", out var mf)) cm.MetallicFactor = mf.GetSingle();
                if (pbr.TryGetProperty("roughnessFactor", out var rf)) cm.RoughnessFactor = rf.GetSingle();
                cm.BaseColorTexture = ResolveTexture(pbr, "baseColorTexture", srgb: true);
                cm.MetallicRoughnessTexture = ResolveTexture(pbr, "metallicRoughnessTexture", srgb: false);
            }
            cm.NormalTexture = ResolveTexture(m, "normalTexture", srgb: false, isNormal: true);
            cm.EmissiveTexture = ResolveTexture(m, "emissiveTexture", srgb: true);
            if (m.TryGetProperty("extras", out var extras) && extras.ValueKind == JsonValueKind.Object)
            {
                if (extras.TryGetProperty("heightDepth", out var depth))
                {
                    cm.HeightTexture = ResolveTexture(extras, "heightTexture", srgb: false);
                    cm.HeightDepth = depth.GetSingle();
                }
                if (extras.TryGetProperty("collides", out var collides)) cm.Collides = collides.ValueKind != JsonValueKind.False;
            }
            if (m.TryGetProperty("emissiveFactor", out var ef) && ef.GetArrayLength() == 3)
                cm.EmissiveFactor = new Vector3(ef[0].GetSingle(), ef[1].GetSingle(), ef[2].GetSingle());
            if (m.TryGetProperty("alphaMode", out var am))
            {
                cm.AlphaMode = am.GetString() switch
                {
                    "MASK" => CookedAlphaMode.Mask,
                    "BLEND" => CookedAlphaMode.Blend,
                    _ => CookedAlphaMode.Opaque
                };
            }
            if (m.TryGetProperty("alphaCutoff", out var ac)) cm.AlphaCutoff = ac.GetSingle();
            mats[i] = cm;
        }
        return mats;
    }

    private static string SanitizeName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_');
        return sb.ToString().Trim('_');
    }

    private static Matrix4 ReadNodeTransform(JsonElement node)
    {
        if (node.TryGetProperty("matrix", out var m) && m.GetArrayLength() == 16)
        {
            return new Matrix4(
                m[0].GetSingle(), m[1].GetSingle(), m[2].GetSingle(), m[3].GetSingle(),
                m[4].GetSingle(), m[5].GetSingle(), m[6].GetSingle(), m[7].GetSingle(),
                m[8].GetSingle(), m[9].GetSingle(), m[10].GetSingle(), m[11].GetSingle(),
                m[12].GetSingle(), m[13].GetSingle(), m[14].GetSingle(), m[15].GetSingle());
        }

        var t = Vector3.Zero;
        if (node.TryGetProperty("translation", out var tr) && tr.GetArrayLength() == 3)
            t = new Vector3(tr[0].GetSingle(), tr[1].GetSingle(), tr[2].GetSingle());

        var r = Quaternion.Identity;
        if (node.TryGetProperty("rotation", out var rot) && rot.GetArrayLength() == 4)
            r = new Quaternion(rot[0].GetSingle(), rot[1].GetSingle(), rot[2].GetSingle(), rot[3].GetSingle());

        var s = Vector3.One;
        if (node.TryGetProperty("scale", out var sc) && sc.GetArrayLength() == 3)
            s = new Vector3(sc[0].GetSingle(), sc[1].GetSingle(), sc[2].GetSingle());

        return Matrix4.CreateScale(s) * Matrix4.CreateFromQuaternion(r) * Matrix4.CreateTranslation(t);
    }

    private static ReadOnlySpan<byte> GetAccessorSpan(
        int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] buffers, int defaultComponents,
        out int stride, out int count, out int compType)
    {
        var acc = accessors[accIdx];
        count = acc.GetProperty("count").GetInt32();
        compType = acc.GetProperty("componentType").GetInt32();
        var accOffset = acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;

        if (!acc.TryGetProperty("bufferView", out var bvIdxEl))
        {
            stride = 0;
            return ReadOnlySpan<byte>.Empty;
        }

        var bv = bufferViews[bvIdxEl.GetInt32()];
        var bufIdx = bv.GetProperty("buffer").GetInt32();
        var bvOffset = bv.TryGetProperty("byteOffset", out var bvo) ? bvo.GetInt32() : 0;
        var compSize = compType switch { 5120 or 5121 => 1, 5122 or 5123 => 2, _ => 4 };
        stride = bv.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : compSize * defaultComponents;
        return buffers[bufIdx].AsSpan(bvOffset + accOffset);
    }

    private static Vector3[] ReadVec3Accessor(int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] buffers)
    {
        var data = GetAccessorSpan(accIdx, accessors, bufferViews, buffers, 3, out var stride, out var count, out _);
        var arr = new Vector3[count];
        for (var i = 0; i < count; i++)
            arr[i] = MemoryMarshal.Read<Vector3>(data.Slice(i * stride, 12));
        return arr;
    }

    private static Vector4[] ReadVec4Accessor(int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] buffers)
    {
        var data = GetAccessorSpan(accIdx, accessors, bufferViews, buffers, 4, out var stride, out var count, out _);
        var arr = new Vector4[count];
        for (var i = 0; i < count; i++)
            arr[i] = MemoryMarshal.Read<Vector4>(data.Slice(i * stride, 16));
        return arr;
    }

    private static Vector2[] ReadVec2Accessor(int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] buffers)
    {
        var data = GetAccessorSpan(accIdx, accessors, bufferViews, buffers, 2, out var stride, out var count, out var compType);
        var arr = new Vector2[count];
        for (var i = 0; i < count; i++)
        {
            var s = data.Slice(i * stride);
            arr[i] = compType switch
            {
                5126 => MemoryMarshal.Read<Vector2>(s),
                5123 => new Vector2(MemoryMarshal.Read<ushort>(s) / 65535f, MemoryMarshal.Read<ushort>(s[2..]) / 65535f),
                5121 => new Vector2(s[0] / 255f, s[1] / 255f),
                _ => Vector2.Zero
            };
        }
        return arr;
    }

    private static uint[] ReadIndexAccessor(int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] buffers)
    {
        var data = GetAccessorSpan(accIdx, accessors, bufferViews, buffers, 1, out var stride, out var count, out var compType);
        var arr = new uint[count];
        for (var i = 0; i < count; i++)
        {
            var s = data.Slice(i * stride);
            arr[i] = compType switch
            {
                5121 => s[0],
                5123 => MemoryMarshal.Read<ushort>(s),
                _ => MemoryMarshal.Read<uint>(s)
            };
        }
        return arr;
    }

    private static float[] ReadScalarFloatAccessor(int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] buffers)
    {
        var data = GetAccessorSpan(accIdx, accessors, bufferViews, buffers, 1, out var stride, out var count, out var compType);
        var arr = new float[count];
        for (var i = 0; i < count; i++)
        {
            var s = data.Slice(i * stride);
            arr[i] = compType switch
            {
                5126 => MemoryMarshal.Read<float>(s),
                5123 => MemoryMarshal.Read<ushort>(s) / 65535f,
                5121 => s[0] / 255f,
                _ => 0f
            };
        }
        return arr;
    }

    private static float[] ReadFloatComponentsAccessor(int accIdx, int components, JsonElement accessors, JsonElement bufferViews, byte[][] buffers)
    {
        var data = GetAccessorSpan(accIdx, accessors, bufferViews, buffers, components, out var stride, out var count, out var compType);
        var arr = new float[count * components];
        for (var i = 0; i < count; i++)
        {
            var s = data.Slice(i * stride);
            var dst = i * components;
            for (var c = 0; c < components; c++)
            {
                arr[dst + c] = compType switch
                {
                    5126 => MemoryMarshal.Read<float>(s.Slice(c * 4, 4)),
                    5122 => Math.Max(MemoryMarshal.Read<short>(s.Slice(c * 2, 2)) / 32767f, -1f),
                    5123 => MemoryMarshal.Read<ushort>(s.Slice(c * 2, 2)) / 65535f,
                    5120 => Math.Max((sbyte)s[c] / 127f, -1f),
                    5121 => s[c] / 255f,
                    _ => 0f
                };
            }
        }
        return arr;
    }

    private static Matrix4[] ReadMat4Accessor(int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] buffers)
    {
        var data = GetAccessorSpan(accIdx, accessors, bufferViews, buffers, 16, out var stride, out var count, out _);
        var arr = new Matrix4[count];
        for (var i = 0; i < count; i++)
        {
            var f = MemoryMarshal.Cast<byte, float>(data.Slice(i * stride, 64));
            arr[i] = new Matrix4(
                f[0], f[1], f[2], f[3],
                f[4], f[5], f[6], f[7],
                f[8], f[9], f[10], f[11],
                f[12], f[13], f[14], f[15]);
        }
        return arr;
    }

    private static CookedJoints4[] ReadJoints4Accessor(int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] buffers)
    {
        var data = GetAccessorSpan(accIdx, accessors, bufferViews, buffers, 4, out var stride, out var count, out var compType);
        var arr = new CookedJoints4[count];
        for (var i = 0; i < count; i++)
        {
            var s = data.Slice(i * stride);
            arr[i] = compType switch
            {
                5121 => new CookedJoints4 { J0 = s[0], J1 = s[1], J2 = s[2], J3 = s[3] },
                5123 => new CookedJoints4
                {
                    J0 = MemoryMarshal.Read<ushort>(s.Slice(0, 2)),
                    J1 = MemoryMarshal.Read<ushort>(s.Slice(2, 2)),
                    J2 = MemoryMarshal.Read<ushort>(s.Slice(4, 2)),
                    J3 = MemoryMarshal.Read<ushort>(s.Slice(6, 2))
                },
                _ => default
            };
        }
        return arr;
    }

    private static CookedWeights4[] ReadWeights4Accessor(int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] buffers)
    {
        var data = GetAccessorSpan(accIdx, accessors, bufferViews, buffers, 4, out var stride, out var count, out var compType);
        var arr = new CookedWeights4[count];
        Span<float> w = stackalloc float[4];
        Span<int> q = stackalloc int[4];
        Span<float> frac = stackalloc float[4];

        for (var i = 0; i < count; i++)
        {
            var s = data.Slice(i * stride);
            switch (compType)
            {
                case 5126:
                    w[0] = MathF.Max(0f, MemoryMarshal.Read<float>(s.Slice(0, 4)));
                    w[1] = MathF.Max(0f, MemoryMarshal.Read<float>(s.Slice(4, 4)));
                    w[2] = MathF.Max(0f, MemoryMarshal.Read<float>(s.Slice(8, 4)));
                    w[3] = MathF.Max(0f, MemoryMarshal.Read<float>(s.Slice(12, 4)));
                    break;
                case 5123:
                    w[0] = MemoryMarshal.Read<ushort>(s.Slice(0, 2)) / 65535f;
                    w[1] = MemoryMarshal.Read<ushort>(s.Slice(2, 2)) / 65535f;
                    w[2] = MemoryMarshal.Read<ushort>(s.Slice(4, 2)) / 65535f;
                    w[3] = MemoryMarshal.Read<ushort>(s.Slice(6, 2)) / 65535f;
                    break;
                case 5121:
                    w[0] = s[0] / 255f;
                    w[1] = s[1] / 255f;
                    w[2] = s[2] / 255f;
                    w[3] = s[3] / 255f;
                    break;
                default:
                    w.Clear();
                    break;
            }

            var sum = w[0] + w[1] + w[2] + w[3];
            if (sum <= 1e-6f)
            {
                arr[i] = new CookedWeights4 { W0 = 255 };
                continue;
            }

            var scale = 255f / sum;
            var qSum = 0;
            for (var c = 0; c < 4; c++)
            {
                var scaled = w[c] * scale;
                q[c] = (int)MathF.Floor(scaled);
                frac[c] = scaled - q[c];
                qSum += q[c];
            }

            var rem = 255 - qSum;
            for (var r = 0; r < rem; r++)
            {
                var best = 0;
                for (var c = 1; c < 4; c++)
                    if (frac[c] > frac[best]) best = c;
                q[best]++;
                frac[best] = -1f;
            }

            arr[i] = new CookedWeights4
            {
                W0 = (byte)q[0],
                W1 = (byte)q[1],
                W2 = (byte)q[2],
                W3 = (byte)q[3]
            };
        }
        return arr;
    }

    private static (Vector3 Translation, Quaternion Rotation, Vector3 Scale) ReadNodeTrs(JsonElement node)
    {
        if (node.TryGetProperty("matrix", out var m) && m.GetArrayLength() == 16)
        {
            var mat = ReadNodeTransform(node);
            var t = mat.ExtractTranslation();
            var s = mat.ExtractScale();
            // Handle negative determinant reflection if present.
            var det3 = Vector3.Dot(mat.Row0.Xyz, Vector3.Cross(mat.Row1.Xyz, mat.Row2.Xyz));
            if (det3 < 0f) s.X = -s.X;
            var r0 = MathF.Abs(s.X) > 1e-6f ? mat.Row0.Xyz / s.X : Vector3.UnitX;
            var r1 = MathF.Abs(s.Y) > 1e-6f ? mat.Row1.Xyz / s.Y : Vector3.UnitY;
            var r2 = MathF.Abs(s.Z) > 1e-6f ? mat.Row2.Xyz / s.Z : Vector3.UnitZ;
            var rotMat = new Matrix3(r0, r1, r2);
            var q = Quaternion.FromMatrix(rotMat);
            if (q.LengthSquared > 1e-12f) q.Normalize();
            else q = Quaternion.Identity;
            return (t, q, s);
        }

        var trans = Vector3.Zero;
        if (node.TryGetProperty("translation", out var tr) && tr.GetArrayLength() == 3)
            trans = new Vector3(tr[0].GetSingle(), tr[1].GetSingle(), tr[2].GetSingle());

        var rot = Quaternion.Identity;
        if (node.TryGetProperty("rotation", out var ro) && ro.GetArrayLength() == 4)
        {
            rot = new Quaternion(ro[0].GetSingle(), ro[1].GetSingle(), ro[2].GetSingle(), ro[3].GetSingle());
            if (rot.LengthSquared > 1e-12f) rot.Normalize();
            else rot = Quaternion.Identity;
        }

        var scl = Vector3.One;
        if (node.TryGetProperty("scale", out var sc) && sc.GetArrayLength() == 3)
            scl = new Vector3(sc[0].GetSingle(), sc[1].GetSingle(), sc[2].GetSingle());

        return (trans, rot, scl);
    }

    private static (CookedSkeleton? Skeleton, Dictionary<int, int> NodeToJoint) LoadSkeleton(
        JsonElement root, int skinIdx, JsonElement accessors, JsonElement bufferViews, byte[][] buffers)
    {
        var nodeToJoint = new Dictionary<int, int>();
        if (!root.TryGetProperty("skins", out var skinsEl) || skinIdx < 0 || skinIdx >= skinsEl.GetArrayLength())
            return (null, nodeToJoint);
        if (!root.TryGetProperty("nodes", out var nodesEl))
            return (null, nodeToJoint);

        var nodeCount = nodesEl.GetArrayLength();
        var nodeParent = new int[nodeCount];
        Array.Fill(nodeParent, -1);
        for (var n = 0; n < nodeCount; n++)
        {
            if (!nodesEl[n].TryGetProperty("children", out var chEl)) continue;
            foreach (var ch in chEl.EnumerateArray())
            {
                var childIdx = ch.GetInt32();
                if ((uint)childIdx < (uint)nodeCount) nodeParent[childIdx] = n;
            }
        }

        var skinEl = skinsEl[skinIdx];
        if (!skinEl.TryGetProperty("joints", out var jointsEl) || jointsEl.GetArrayLength() == 0)
            return (null, nodeToJoint);

        var orderedNodes = new List<int>(jointsEl.GetArrayLength() + 4);
        foreach (var jEl in jointsEl.EnumerateArray())
        {
            var nodeIdx = jEl.GetInt32();
            nodeToJoint[nodeIdx] = orderedNodes.Count;
            orderedNodes.Add(nodeIdx);
        }
        var skinJointCount = orderedNodes.Count;

        // Include any non-joint ancestor nodes (e.g. glTF Z_UP / root scale nodes) after the skin joints
        // so JOINTS_0 indices stay 0..skinJointCount-1 while forward kinematics preserves full hierarchy transforms.
        for (var i = 0; i < orderedNodes.Count; i++)
        {
            var p = nodeParent[orderedNodes[i]];
            while (p >= 0 && !nodeToJoint.ContainsKey(p))
            {
                nodeToJoint[p] = orderedNodes.Count;
                orderedNodes.Add(p);
                p = nodeParent[p];
            }
        }

        var totalJoints = orderedNodes.Count;
        var names = new string[totalJoints];
        var parents = new short[totalJoints];
        var ibms = new Matrix4[totalJoints];
        var bindT = new Vector3[totalJoints];
        var bindR = new Quaternion[totalJoints];
        var bindS = new Vector3[totalJoints];

        Matrix4[]? rawIbms = null;
        if (skinEl.TryGetProperty("inverseBindMatrices", out var ibmAccEl))
            rawIbms = ReadMat4Accessor(ibmAccEl.GetInt32(), accessors, bufferViews, buffers);

        for (var j = 0; j < totalJoints; j++)
        {
            var nodeIdx = orderedNodes[j];
            var nodeEl = nodesEl[nodeIdx];
            names[j] = nodeEl.TryGetProperty("name", out var nameEl) && !string.IsNullOrEmpty(nameEl.GetString())
                ? nameEl.GetString()!
                : $"Joint_{j}";
            var pNode = nodeParent[nodeIdx];
            parents[j] = pNode >= 0 && nodeToJoint.TryGetValue(pNode, out var pJoint) ? (short)pJoint : (short)-1;
            ibms[j] = rawIbms is not null && j < rawIbms.Length ? rawIbms[j] : Matrix4.Identity;
            var (t, r, s) = ReadNodeTrs(nodeEl);
            bindT[j] = t;
            bindR[j] = r;
            bindS[j] = s;
        }

        var skeleton = new CookedSkeleton
        {
            JointNames = names,
            ParentIndices = parents,
            InverseBindMatrices = ibms,
            BindLocalTranslations = bindT,
            BindLocalRotations = bindR,
            BindLocalScales = bindS,
            SkinJointCount = skinJointCount
        };
        return (skeleton, nodeToJoint);
    }

    private static CookedAnimationClip[] LoadAnimations(
        JsonElement root,
        Dictionary<int, int> nodeToJoint,
        JsonElement accessors,
        JsonElement bufferViews,
        byte[][] buffers)
    {
        if (!root.TryGetProperty("animations", out var animsEl) || animsEl.GetArrayLength() == 0)
            return [];

        var clips = new List<CookedAnimationClip>(animsEl.GetArrayLength());
        for (var a = 0; a < animsEl.GetArrayLength(); a++)
        {
            var animEl = animsEl[a];
            if (!animEl.TryGetProperty("samplers", out var samplersEl) ||
                !animEl.TryGetProperty("channels", out var channelsEl))
                continue;

            var name = animEl.TryGetProperty("name", out var nEl) && !string.IsNullOrEmpty(nEl.GetString())
                ? nEl.GetString()!
                : $"Clip_{a}";

            var channels = new List<CookedAnimationChannel>();
            var duration = 0f;

            foreach (var chEl in channelsEl.EnumerateArray())
            {
                if (!chEl.TryGetProperty("target", out var targetEl) ||
                    !targetEl.TryGetProperty("node", out var nodeIdxEl) ||
                    !targetEl.TryGetProperty("path", out var pathEl))
                    continue;

                var nodeIdx = nodeIdxEl.GetInt32();
                if (!nodeToJoint.TryGetValue(nodeIdx, out var jointIdx))
                    continue;

                var path = pathEl.GetString();
                CookedAnimationTarget target;
                int components;
                switch (path)
                {
                    case "translation": target = CookedAnimationTarget.Translation; components = 3; break;
                    case "rotation": target = CookedAnimationTarget.Rotation; components = 4; break;
                    case "scale": target = CookedAnimationTarget.Scale; components = 3; break;
                    default: continue;
                }

                var samplerIdx = chEl.GetProperty("sampler").GetInt32();
                var samplerEl = samplersEl[samplerIdx];
                var interpStr = samplerEl.TryGetProperty("interpolation", out var iEl) ? iEl.GetString() : "LINEAR";
                var interp = interpStr switch
                {
                    "STEP" => CookedAnimationInterpolation.Step,
                    "CUBICSPLINE" => CookedAnimationInterpolation.CubicSpline,
                    _ => CookedAnimationInterpolation.Linear
                };

                var times = ReadScalarFloatAccessor(samplerEl.GetProperty("input").GetInt32(), accessors, bufferViews, buffers);
                var values = ReadFloatComponentsAccessor(samplerEl.GetProperty("output").GetInt32(), components, accessors, bufferViews, buffers);
                if (times.Length == 0 || values.Length == 0) continue;

                var lastTime = times[^1];
                if (lastTime > duration) duration = lastTime;

                channels.Add(new CookedAnimationChannel
                {
                    JointIndex = jointIdx,
                    Target = target,
                    Interpolation = interp,
                    Times = times,
                    Values = values
                });
            }

            if (channels.Count > 0)
            {
                clips.Add(new CookedAnimationClip
                {
                    Name = name,
                    DurationSeconds = duration,
                    Channels = [.. channels]
                });
            }
        }
        return [.. clips];
    }
}
