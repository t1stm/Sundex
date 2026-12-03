using System.Numerics;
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

public static class GltfCooker
{
    public static CookedMesh Cook(string gltfOrGlbPath, bool quantizePositions = true)
    {
        var fullPath = Path.GetFullPath(gltfOrGlbPath);
        var baseDir = Path.GetDirectoryName(fullPath) ?? ".";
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
        var materials = LoadMaterials(root);

        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var tangents = new List<Vector4>();
        var uvs = new List<Vector2>();
        var indices = new List<uint>();
        var meshlets = new List<MeshletDescriptor>();
        var meshletVerts = new List<uint>();
        var meshletTris = new List<byte>();
        var submeshes = new List<SubmeshDescriptor>();

        void ProcessMesh(int meshIdx, Matrix4 worldTransform)
        {
            if (!root.TryGetProperty("meshes", out var meshesEl) || meshIdx >= meshesEl.GetArrayLength())
                return;
            var meshEl = meshesEl[meshIdx];
            if (!meshEl.TryGetProperty("primitives", out var primsEl))
                return;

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

                var baseVertex = (uint)positions.Count;
                var subMin = new Vector3(float.MaxValue);
                var subMax = new Vector3(float.MinValue);

                for (var i = 0; i < vertCount; i++)
                {
                    var p = Vector3.TransformPosition(rawPos[i], worldTransform);
                    positions.Add(p);
                    subMin = Vector3.ComponentMin(subMin, p);
                    subMax = Vector3.ComponentMax(subMax, p);

                    var n = rawNorm is not null && i < rawNorm.Length
                        ? Vector3.Normalize(Vector3.TransformNormal(rawNorm[i], worldTransform))
                        : Vector3.UnitY;
                    normals.Add(float.IsNaN(n.X) ? Vector3.UnitY : n);

                    if (rawTan is not null && i < rawTan.Length)
                    {
                        var t = Vector3.Normalize(Vector3.TransformNormal(rawTan[i].Xyz, worldTransform));
                        tangents.Add(new Vector4(float.IsNaN(t.X) ? Vector3.UnitX : t, rawTan[i].W >= 0 ? 1f : -1f));
                    }
                    else
                    {
                        var up = MathF.Abs(n.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
                        var t = Vector3.Normalize(Vector3.Cross(up, n));
                        tangents.Add(new Vector4(t, 1f));
                    }

                    uvs.Add(rawUv is not null && i < rawUv.Length ? rawUv[i] : Vector2.Zero);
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
                ProcessMesh(meshIdxEl.GetInt32(), world);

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
                ProcessMesh(m, Matrix4.Identity);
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

        return result;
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

    private static CookedMaterial[] LoadMaterials(JsonElement root)
    {
        if (!root.TryGetProperty("materials", out var matsEl)) return [];
        var texSources = new List<string?>();
        if (root.TryGetProperty("textures", out var texEl) && root.TryGetProperty("images", out var imgEl))
        {
            foreach (var t in texEl.EnumerateArray())
            {
                if (t.TryGetProperty("source", out var sEl))
                {
                    var img = imgEl[sEl.GetInt32()];
                    texSources.Add(img.TryGetProperty("uri", out var u) ? u.GetString() : null);
                }
                else texSources.Add(null);
            }
        }

        string? TexPath(JsonElement parent, string prop)
        {
            if (!parent.TryGetProperty(prop, out var p) || !p.TryGetProperty("index", out var idx)) return null;
            var i = idx.GetInt32();
            return i >= 0 && i < texSources.Count ? texSources[i] : null;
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
                cm.BaseColorTexture = TexPath(pbr, "baseColorTexture");
                cm.MetallicRoughnessTexture = TexPath(pbr, "metallicRoughnessTexture");
            }
            cm.NormalTexture = TexPath(m, "normalTexture");
            cm.EmissiveTexture = TexPath(m, "emissiveTexture");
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
}
