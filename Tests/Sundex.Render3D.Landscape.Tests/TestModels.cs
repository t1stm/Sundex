using System.Text;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Sundex.Render3D.Landscape.Tests;

internal static class TestModels
{
    /// <summary>Writes a one-triangle GLB whose material samples a packed 4×4 PNG of <paramref name="color" /> (red by default).</summary>
    public static void WriteMinimalGlb(string path, Rgba32? color = null)
    {
        using var img = new Image<Rgba32>(4, 4, color ?? new Rgba32(220, 60, 40, 255));
        using var pngMs = new MemoryStream();
        img.SaveAsPng(pngMs);
        var pngBytes = pngMs.ToArray();

        // Vertex positions (3 verts), UVs (3), indices (3 ushort) + embedded PNG.
        var posBytes = new byte[3 * 3 * 4];
        Buffer.BlockCopy(new float[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f }, 0, posBytes, 0, posBytes.Length);
        var uvBytes = new byte[3 * 2 * 4];
        Buffer.BlockCopy(new float[] { 0f, 0f, 1f, 0f, 0f, 1f }, 0, uvBytes, 0, uvBytes.Length);
        var idxBytes = new byte[3 * 2];
        Buffer.BlockCopy(new ushort[] { 0, 1, 2 }, 0, idxBytes, 0, idxBytes.Length);

        var posOff = 0;
        var uvOff = Align4(posOff + posBytes.Length);
        var idxOff = Align4(uvOff + uvBytes.Length);
        var pngOff = Align4(idxOff + idxBytes.Length);
        var binLen = Align4(pngOff + pngBytes.Length);

        var bin = new byte[binLen];
        Buffer.BlockCopy(posBytes, 0, bin, posOff, posBytes.Length);
        Buffer.BlockCopy(uvBytes, 0, bin, uvOff, uvBytes.Length);
        Buffer.BlockCopy(idxBytes, 0, bin, idxOff, idxBytes.Length);
        Buffer.BlockCopy(pngBytes, 0, bin, pngOff, pngBytes.Length);

        var json = $$"""
        {
          "asset": { "version": "2.0" },
          "scene": 0,
          "scenes": [{ "nodes": [0] }],
          "nodes": [{ "mesh": 0 }],
          "buffers": [{ "byteLength": {{binLen}} }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": {{posOff}}, "byteLength": {{posBytes.Length}} },
            { "buffer": 0, "byteOffset": {{uvOff}}, "byteLength": {{uvBytes.Length}} },
            { "buffer": 0, "byteOffset": {{idxOff}}, "byteLength": {{idxBytes.Length}} },
            { "buffer": 0, "byteOffset": {{pngOff}}, "byteLength": {{pngBytes.Length}} }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC2" },
            { "bufferView": 2, "componentType": 5123, "count": 3, "type": "SCALAR" }
          ],
          "images": [{ "bufferView": 3, "mimeType": "image/png", "name": "albedo" }],
          "textures": [{ "source": 0 }],
          "materials": [{
            "name": "Red",
            "pbrMetallicRoughness": { "baseColorTexture": { "index": 0 } }
          }],
          "meshes": [{
            "primitives": [{
              "attributes": { "POSITION": 0, "TEXCOORD_0": 1 },
              "indices": 2,
              "material": 0
            }]
          }]
        }
        """;

        var jsonRaw = Encoding.UTF8.GetBytes(json);
        var jsonPaddedLen = Align4(jsonRaw.Length);
        var jsonChunk = new byte[jsonPaddedLen];
        Buffer.BlockCopy(jsonRaw, 0, jsonChunk, 0, jsonRaw.Length);
        for (var i = jsonRaw.Length; i < jsonPaddedLen; i++) jsonChunk[i] = 0x20;

        var totalLen = 12 + 8 + jsonChunk.Length + 8 + bin.Length;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);
        bw.Write(0x46546C67u); // "glTF"
        bw.Write(2u);
        bw.Write((uint)totalLen);
        bw.Write((uint)jsonChunk.Length);
        bw.Write(0x4E4F534Au); // "JSON"
        bw.Write(jsonChunk);
        bw.Write((uint)bin.Length);
        bw.Write(0x004E4942u); // "BIN\0"
        bw.Write(bin);

        static int Align4(int n) => (n + 3) & ~3;
    }

    /// <summary>Writes a 3D unit-cube GLB (8 vertices, 12 triangles) with a packed 4×4 texture for 3D convex hull tests.</summary>
    public static void WriteBoxGlb(string path, Rgba32? color = null)
    {
        using var img = new Image<Rgba32>(4, 4, color ?? new Rgba32(180, 140, 100, 255));
        using var pngMs = new MemoryStream();
        img.SaveAsPng(pngMs);
        var pngBytes = pngMs.ToArray();

        float[] pos =
        [
            -0.5f, 0f, -0.5f,   0.5f, 0f, -0.5f,   0.5f, 1f, -0.5f,  -0.5f, 1f, -0.5f,
            -0.5f, 0f,  0.5f,   0.5f, 0f,  0.5f,   0.5f, 1f,  0.5f,  -0.5f, 1f,  0.5f
        ];
        float[] uv = [0, 0, 1, 0, 1, 1, 0, 1, 0, 0, 1, 0, 1, 1, 0, 1];
        ushort[] idx =
        [
            0, 2, 1, 0, 3, 2, // -Z
            4, 5, 6, 4, 6, 7, // +Z
            0, 1, 5, 0, 5, 4, // -Y
            2, 3, 7, 2, 7, 6, // +Y
            0, 4, 7, 0, 7, 3, // -X
            1, 2, 6, 1, 6, 5  // +X
        ];

        var posBytes = new byte[pos.Length * 4]; Buffer.BlockCopy(pos, 0, posBytes, 0, posBytes.Length);
        var uvBytes = new byte[uv.Length * 4]; Buffer.BlockCopy(uv, 0, uvBytes, 0, uvBytes.Length);
        var idxBytes = new byte[idx.Length * 2]; Buffer.BlockCopy(idx, 0, idxBytes, 0, idxBytes.Length);

        var posOff = 0;
        var uvOff = Align4(posOff + posBytes.Length);
        var idxOff = Align4(uvOff + uvBytes.Length);
        var pngOff = Align4(idxOff + idxBytes.Length);
        var binLen = Align4(pngOff + pngBytes.Length);

        var bin = new byte[binLen];
        Buffer.BlockCopy(posBytes, 0, bin, posOff, posBytes.Length);
        Buffer.BlockCopy(uvBytes, 0, bin, uvOff, uvBytes.Length);
        Buffer.BlockCopy(idxBytes, 0, bin, idxOff, idxBytes.Length);
        Buffer.BlockCopy(pngBytes, 0, bin, pngOff, pngBytes.Length);

        var json = $$"""
        {
          "asset": { "version": "2.0" },
          "scene": 0,
          "scenes": [{ "nodes": [0] }],
          "nodes": [{ "mesh": 0 }],
          "buffers": [{ "byteLength": {{binLen}} }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": {{posOff}}, "byteLength": {{posBytes.Length}} },
            { "buffer": 0, "byteOffset": {{uvOff}}, "byteLength": {{uvBytes.Length}} },
            { "buffer": 0, "byteOffset": {{idxOff}}, "byteLength": {{idxBytes.Length}} },
            { "buffer": 0, "byteOffset": {{pngOff}}, "byteLength": {{pngBytes.Length}} }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 8, "type": "VEC3" },
            { "bufferView": 1, "componentType": 5126, "count": 8, "type": "VEC2" },
            { "bufferView": 2, "componentType": 5123, "count": 36, "type": "SCALAR" }
          ],
          "images": [{ "bufferView": 3, "mimeType": "image/png", "name": "house_albedo" }],
          "textures": [{ "source": 0 }],
          "materials": [{
            "name": "HouseMat",
            "pbrMetallicRoughness": { "baseColorTexture": { "index": 0 } }
          }],
          "meshes": [{
            "primitives": [{
              "attributes": { "POSITION": 0, "TEXCOORD_0": 1 },
              "indices": 2,
              "material": 0
            }]
          }]
        }
        """;

        var jsonRaw = Encoding.UTF8.GetBytes(json);
        var jsonPaddedLen = Align4(jsonRaw.Length);
        var jsonChunk = new byte[jsonPaddedLen];
        Buffer.BlockCopy(jsonRaw, 0, jsonChunk, 0, jsonRaw.Length);
        for (var i = jsonRaw.Length; i < jsonPaddedLen; i++) jsonChunk[i] = 0x20;

        var totalLen = 12 + 8 + jsonChunk.Length + 8 + bin.Length;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);
        bw.Write(0x46546C67u);
        bw.Write(2u);
        bw.Write((uint)totalLen);
        bw.Write((uint)jsonChunk.Length);
        bw.Write(0x4E4F534Au);
        bw.Write(jsonChunk);
        bw.Write((uint)bin.Length);
        bw.Write(0x004E4942u);
        bw.Write(bin);

        static int Align4(int n) => (n + 3) & ~3;
    }
}
