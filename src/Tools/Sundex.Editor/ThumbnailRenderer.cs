using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using OpenTK.Mathematics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Editor;

/// <summary>
///     Background offscreen 128×128 3D thumbnail renderer for cooked <c>.snx.mesh</c> and <c>.snx.prefab</c> assets,
///     cached in <c>.thumbnails/</c> under the level or staging root so the Content Browser displays textured previews
///     without GPU stalls.
/// </summary>
public static class ThumbnailRenderer
{
    public const string ThumbnailsDirName = ".thumbnails";
    public const int Size = 128;

    private sealed record CpuTexture(int Width, int Height, byte[] Rgba);

    /// <summary>Returns the deterministic disk path where the thumbnail PNG for <paramref name="assetKey" /> is cached.</summary>
    public static string GetThumbnailPath(string cacheRoot, string assetKey)
    {
        var dir = Path.Combine(cacheRoot, ThumbnailsDirName);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(assetKey)))[..12];
        return Path.Combine(dir, hash + ".png");
    }

    /// <summary>Returns the cached thumbnail PNG path for <paramref name="assetKey" />, generating it if missing.</summary>
    public static string EnsureThumbnail(
        string cacheRoot,
        string assetKey,
        Func<Stream> openMesh,
        Func<string, Stream?>? openRelativeTexture = null)
    {
        var pngPath = GetThumbnailPath(cacheRoot, assetKey);
        Directory.CreateDirectory(Path.GetDirectoryName(pngPath)!);
        if (File.Exists(pngPath)) return pngPath;

        CookedMesh mesh;
        using (var s = openMesh()) mesh = CookedMesh.Read(s);
        var rgba = RenderMeshPreview(mesh, Size, Size, openRelativeTexture);
        WritePngAtomic(pngPath, rgba, Size, Size);
        return pngPath;
    }

    /// <summary>Renders and caches a composite 3D thumbnail for a prefab's member meshes.</summary>
    public static string EnsurePrefabThumbnail(
        string cacheRoot,
        string assetKey,
        IReadOnlyList<(CookedMesh Mesh, Matrix4 LocalTransform, Func<string, Stream?>? OpenRelativeTexture)> members)
    {
        var pngPath = GetThumbnailPath(cacheRoot, assetKey);
        Directory.CreateDirectory(Path.GetDirectoryName(pngPath)!);
        if (File.Exists(pngPath)) return pngPath;

        var rgba = RenderCompositePreview(members, Size, Size);
        WritePngAtomic(pngPath, rgba, Size, Size);
        return pngPath;
    }

    /// <summary>Renders a shaded 3D turntable preview of <paramref name="mesh" /> into an RGBA8 buffer.</summary>
    public static byte[] RenderMeshPreview(
        CookedMesh mesh,
        int width = Size,
        int height = Size,
        Func<string, Stream?>? openRelativeTexture = null) =>
        RenderCompositePreview([(mesh, Matrix4.Identity, openRelativeTexture)], width, height);

    /// <summary>Renders one or more transformed meshes together into an RGBA8 preview buffer.</summary>
    public static byte[] RenderCompositePreview(
        IReadOnlyList<(CookedMesh Mesh, Matrix4 LocalTransform, Func<string, Stream?>? OpenRelativeTexture)> members,
        int width = Size,
        int height = Size)
    {
        var pixels = new byte[width * height * 4];
        var zbuf = new float[width * height];
        Array.Fill(zbuf, float.PositiveInfinity);

        // Soft studio gradient background.
        for (var y = 0; y < height; y++)
        {
            var t = y / (float)Math.Max(1, height - 1);
            var bgR = (byte)(28 + (1f - t) * 14);
            var bgG = (byte)(34 + (1f - t) * 16);
            var bgB = (byte)(46 + (1f - t) * 20);
            for (var x = 0; x < width; x++)
            {
                var p = (y * width + x) * 4;
                pixels[p] = bgR;
                pixels[p + 1] = bgG;
                pixels[p + 2] = bgB;
                pixels[p + 3] = 255;
            }
        }

        if (members.Count == 0) return pixels;

        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        var anyVerts = false;
        foreach (var (mesh, xform, _) in members)
        {
            if (mesh.VertexCount == 0 || mesh.Indices.Length < 3) continue;
            anyVerts = true;
            for (var c = 0; c < 8; c++)
            {
                var corner = new Vector3(
                    (c & 1) != 0 ? mesh.BoundsMax.X : mesh.BoundsMin.X,
                    (c & 2) != 0 ? mesh.BoundsMax.Y : mesh.BoundsMin.Y,
                    (c & 4) != 0 ? mesh.BoundsMax.Z : mesh.BoundsMin.Z);
                var w = Vector3.TransformPosition(corner, xform);
                min = Vector3.ComponentMin(min, w);
                max = Vector3.ComponentMax(max, w);
            }
        }
        if (!anyVerts) return pixels;

        var center = (min + max) * 0.5f;
        var radius = MathF.Max(0.05f, (max - min).Length * 0.5f);
        var dist = radius * 2.55f;
        var eye = center + Vector3.Normalize(new Vector3(0.75f, 0.52f, 0.85f)) * dist;
        var view = Matrix4.LookAt(eye, center, Vector3.UnitY);
        var proj = Matrix4.CreatePerspectiveFieldOfView(MathHelper.DegreesToRadians(38f), width / (float)height,
            MathF.Max(0.01f, dist - radius * 2.2f), dist + radius * 3.0f);
        var vp = view * proj;

        var lightDir = Vector3.Normalize(new Vector3(0.6f, 0.85f, 0.5f));
        var rimDir = Vector3.Normalize(new Vector3(-0.7f, 0.35f, -0.6f));

        foreach (var (mesh, xform, openTex) in members)
        {
            if (mesh.VertexCount == 0 || mesh.Indices.Length < 3) continue;

            var positions = new Vector3[mesh.VertexCount];
            var projected = new Vector4[mesh.VertexCount];
            var hasUvs = mesh.UVs.Length == mesh.VertexCount;
            var mvp = xform * vp;
            for (var i = 0; i < positions.Length; i++)
            {
                var localP = mesh.DequantizePosition(i);
                var worldP = Vector3.TransformPosition(localP, xform);
                positions[i] = worldP;
                var clip = new Vector4(localP, 1f) * mvp;
                var invW = clip.W > 1e-6f ? 1f / clip.W : 0f;
                projected[i] = new Vector4(
                    (clip.X * invW * 0.5f + 0.5f) * width,
                    (0.5f - clip.Y * invW * 0.5f) * height,
                    clip.Z * invW,
                    clip.W);
            }

            // Decode albedo textures per material on demand.
            var matTextures = new CpuTexture?[mesh.Materials.Length];
            if (openTex is not null && hasUvs)
            {
                for (var m = 0; m < mesh.Materials.Length; m++)
                {
                    var uri = mesh.Materials[m].BaseColorTexture;
                    if (string.IsNullOrEmpty(uri)) continue;
                    matTextures[m] = TryLoadCpuTexture(uri, openTex);
                }
            }

            var (subOffset, subCount) = mesh.Lods.Length > 0
                ? ((int)mesh.Lods[0].SubmeshOffset, (int)mesh.Lods[0].SubmeshCount)
                : (0, mesh.Submeshes.Length);

            for (var s = subOffset; s < subOffset + subCount; s++)
            {
                var sub = mesh.Submeshes[s];
                var matIdx = sub.MaterialIndex;
                var baseCol = matIdx >= 0 && matIdx < mesh.Materials.Length
                    ? mesh.Materials[matIdx].BaseColorFactor.Xyz
                    : new Vector3(0.72f, 0.74f, 0.78f);
                var tex = matIdx >= 0 && matIdx < matTextures.Length ? matTextures[matIdx] : null;

                var start = (int)sub.IndexOffset;
                var end = start + (int)sub.IndexCount;
                for (var i = start; i + 2 < end; i += 3)
                {
                    var i0 = (int)mesh.Indices[i];
                    var i1 = (int)mesh.Indices[i + 1];
                    var i2 = (int)mesh.Indices[i + 2];
                    var s0 = projected[i0];
                    var s1 = projected[i1];
                    var s2 = projected[i2];
                    if (s0.W <= 0f || s1.W <= 0f || s2.W <= 0f) continue;

                    var fn = Vector3.Cross(positions[i1] - positions[i0], positions[i2] - positions[i0]);
                    if (fn.LengthSquared < 1e-16f) continue;
                    fn.Normalize();

                    var ndl = MathF.Max(0f, Vector3.Dot(fn, lightDir));
                    var rim = MathF.Max(0f, Vector3.Dot(fn, rimDir)) * 0.25f;
                    var hemi = fn.Y * 0.5f + 0.5f;
                    var lightFactor = 0.28f + 0.22f * hemi + 0.75f * ndl;
                    var rimColor = new Vector3(0.55f, 0.65f, 0.85f) * rim;

                    if (tex is not null && hasUvs)
                    {
                        var h0 = mesh.UVs[i0];
                        var h1 = mesh.UVs[i1];
                        var h2 = mesh.UVs[i2];
                        RasterizeTexturedTriangle(
                            s0, s1, s2,
                            new Vector2((float)h0.U, (float)h0.V),
                            new Vector2((float)h1.U, (float)h1.V),
                            new Vector2((float)h2.U, (float)h2.V),
                            baseCol * lightFactor, rimColor, tex,
                            width, height, pixels, zbuf);
                    }
                    else
                    {
                        var shade = baseCol * lightFactor + rimColor;
                        RasterizeTriangle(s0, s1, s2, ToByte(shade.X), ToByte(shade.Y), ToByte(shade.Z), width, height, pixels, zbuf);
                    }
                }
            }
        }

        return pixels;
    }

    private static CpuTexture? TryLoadCpuTexture(string uri, Func<string, Stream?> openRelativeTexture)
    {
        try
        {
            var unescaped = Uri.UnescapeDataString(uri);
            var ktxName = Path.ChangeExtension(unescaped, ".ktx2");
            using var stream = openRelativeTexture(ktxName) ?? openRelativeTexture(unescaped);
            if (stream is null) return null;

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            if (bytes.Length >= 12 && bytes[0] == 0xAB && bytes[1] == 0x4B && bytes[2] == 0x54 && bytes[3] == 0x58)
            {
                ms.Position = 0;
                var ktx = Ktx2Image.Read(ms);
                if (ktx.MipLevels.Length == 0) return null;
                // Pick a mip <= 128 px for fast thumbnail sampling.
                var mipIdx = 0;
                int mw = ktx.Width, mh = ktx.Height;
                while (mipIdx + 1 < ktx.MipLevels.Length && (mw > 128 || mh > 128))
                {
                    mipIdx++;
                    mw = Math.Max(1, mw >> 1);
                    mh = Math.Max(1, mh >> 1);
                }
                var data = ktx.MipLevels[mipIdx];
                if (ktx.Format is TextureFormat.Rgba8Unorm or TextureFormat.Rgba8Srgb)
                    return new CpuTexture(mw, mh, data);
                if (ktx.Format is TextureFormat.Bc7Unorm or TextureFormat.Bc7Srgb)
                    return new CpuTexture(mw, mh, DecodeBc7Blocks(data, mw, mh));
                return null;
            }

            using var img = Image.Load<Rgba32>(bytes);
            var rgba = new byte[img.Width * img.Height * 4];
            img.CopyPixelDataTo(rgba);
            return new CpuTexture(img.Width, img.Height, rgba);
        }
        catch
        {
            return null;
        }
    }

    // Decodes BC7 Mode 6 blocks (written by BlockCompressor.CompressBc7Mode6) into RGBA8, falling back gracefully on other modes.
    private static byte[] DecodeBc7Blocks(byte[] blocks, int width, int height)
    {
        var rgba = new byte[width * height * 4];
        var bxCount = Math.Max(1, (width + 3) / 4);
        var byCount = Math.Max(1, (height + 3) / 4);
        ReadOnlySpan<int> weights4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

        for (var by = 0; by < byCount; by++)
        for (var bx = 0; bx < bxCount; bx++)
        {
            var off = (by * bxCount + bx) * 16;
            if (off + 16 > blocks.Length) continue;
            var lo = BinaryPrimitives.ReadUInt64LittleEndian(blocks.AsSpan(off, 8));
            var hi = BinaryPrimitives.ReadUInt64LittleEndian(blocks.AsSpan(off + 8, 8));
            var bitPos = 0;

            uint ReadBits(int count)
            {
                var val = 0u;
                for (var i = 0; i < count; i++)
                {
                    var b = bitPos < 64 ? (lo >> bitPos) & 1UL : (hi >> (bitPos - 64)) & 1UL;
                    val |= (uint)(b << i);
                    bitPos++;
                }
                return val;
            }

            var modeBits = ReadBits(7);
            if (modeBits != 0x40u)
            {
                // Non-mode-6 fallback: neutral grey.
                for (var py = 0; py < 4; py++)
                for (var px = 0; px < 4; px++)
                {
                    int gx = bx * 4 + px, gy = by * 4 + py;
                    if (gx >= width || gy >= height) continue;
                    var p = (gy * width + gx) * 4;
                    rgba[p] = 160; rgba[p + 1] = 160; rgba[p + 2] = 160; rgba[p + 3] = 255;
                }
                continue;
            }

            var r0 = ReadBits(7); var r1 = ReadBits(7);
            var g0 = ReadBits(7); var g1 = ReadBits(7);
            var b0 = ReadBits(7); var b1 = ReadBits(7);
            var a0 = ReadBits(7); var a1 = ReadBits(7);
            var p0 = ReadBits(1); var p1 = ReadBits(1);
            var er0 = (int)((r0 << 1) | p0); var er1 = (int)((r1 << 1) | p1);
            var eg0 = (int)((g0 << 1) | p0); var eg1 = (int)((g1 << 1) | p1);
            var eb0 = (int)((b0 << 1) | p0); var eb1 = (int)((b1 << 1) | p1);
            var ea0 = (int)((a0 << 1) | p0); var ea1 = (int)((a1 << 1) | p1);

            for (var idx = 0; idx < 16; idx++)
            {
                var q = (int)ReadBits(idx == 0 ? 3 : 4);
                var w = weights4[q];
                int px = idx & 3, py = idx >> 2;
                int gx = bx * 4 + px, gy = by * 4 + py;
                if (gx >= width || gy >= height) continue;
                var p = (gy * width + gx) * 4;
                rgba[p] = (byte)(((64 - w) * er0 + w * er1 + 32) >> 6);
                rgba[p + 1] = (byte)(((64 - w) * eg0 + w * eg1 + 32) >> 6);
                rgba[p + 2] = (byte)(((64 - w) * eb0 + w * eb1 + 32) >> 6);
                rgba[p + 3] = (byte)(((64 - w) * ea0 + w * ea1 + 32) >> 6);
            }
        }
        return rgba;
    }

    private static void WritePngAtomic(string pngPath, byte[] rgba, int width, int height)
    {
        using var img = Image.LoadPixelData<Rgba32>(rgba, width, height);
        var tmp = pngPath + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
        try
        {
            img.SaveAsPng(tmp);
            File.Move(tmp, pngPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static void RasterizeTexturedTriangle(
        Vector4 v0, Vector4 v1, Vector4 v2,
        Vector2 uv0, Vector2 uv1, Vector2 uv2,
        Vector3 tintLight, Vector3 rimColor, CpuTexture tex,
        int width, int height, byte[] pixels, float[] zbuf)
    {
        var area = Edge(v0, v1, v2.X, v2.Y);
        if (MathF.Abs(area) < 1e-5f) return;
        if (area < 0f)
        {
            (v1, v2) = (v2, v1);
            (uv1, uv2) = (uv2, uv1);
            area = -area;
        }

        var minX = Math.Clamp((int)MathF.Floor(MathF.Min(v0.X, MathF.Min(v1.X, v2.X))), 0, width - 1);
        var maxX = Math.Clamp((int)MathF.Ceiling(MathF.Max(v0.X, MathF.Max(v1.X, v2.X))), 0, width - 1);
        var minY = Math.Clamp((int)MathF.Floor(MathF.Min(v0.Y, MathF.Min(v1.Y, v2.Y))), 0, height - 1);
        var maxY = Math.Clamp((int)MathF.Ceiling(MathF.Max(v0.Y, MathF.Max(v1.Y, v2.Y))), 0, height - 1);
        var invArea = 1f / area;

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5f;
            var rowOff = y * width;
            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5f;
                var w0 = Edge(v1, v2, px, py);
                var w1 = Edge(v2, v0, px, py);
                var w2 = Edge(v0, v1, px, py);
                if (w0 < 0f || w1 < 0f || w2 < 0f) continue;

                var b0 = w0 * invArea;
                var b1 = w1 * invArea;
                var b2 = w2 * invArea;
                var z = b0 * v0.Z + b1 * v1.Z + b2 * v2.Z;
                var idx = rowOff + x;
                if (z >= zbuf[idx]) continue;

                var u = b0 * uv0.X + b1 * uv1.X + b2 * uv2.X;
                var v = b0 * uv0.Y + b1 * uv1.Y + b2 * uv2.Y;
                u -= MathF.Floor(u);
                v -= MathF.Floor(v);
                var tx = Math.Clamp((int)(u * tex.Width), 0, tex.Width - 1);
                var ty = Math.Clamp((int)(v * tex.Height), 0, tex.Height - 1);
                var tp = (ty * tex.Width + tx) * 4;
                if (tex.Rgba[tp + 3] < 64) continue;

                zbuf[idx] = z;
                var tr = MathF.Pow(tex.Rgba[tp] / 255f, 2.2f);
                var tg = MathF.Pow(tex.Rgba[tp + 1] / 255f, 2.2f);
                var tb = MathF.Pow(tex.Rgba[tp + 2] / 255f, 2.2f);
                var shade = new Vector3(tr * tintLight.X, tg * tintLight.Y, tb * tintLight.Z) + rimColor;
                var p = idx * 4;
                pixels[p] = ToByte(shade.X);
                pixels[p + 1] = ToByte(shade.Y);
                pixels[p + 2] = ToByte(shade.Z);
                pixels[p + 3] = 255;
            }
        }
    }

    private static void RasterizeTriangle(
        Vector4 v0, Vector4 v1, Vector4 v2,
        byte r, byte g, byte b,
        int width, int height, byte[] pixels, float[] zbuf)
    {
        var area = Edge(v0, v1, v2.X, v2.Y);
        if (MathF.Abs(area) < 1e-5f) return;
        if (area < 0f)
        {
            (v1, v2) = (v2, v1);
            area = -area;
        }

        var minX = Math.Clamp((int)MathF.Floor(MathF.Min(v0.X, MathF.Min(v1.X, v2.X))), 0, width - 1);
        var maxX = Math.Clamp((int)MathF.Ceiling(MathF.Max(v0.X, MathF.Max(v1.X, v2.X))), 0, width - 1);
        var minY = Math.Clamp((int)MathF.Floor(MathF.Min(v0.Y, MathF.Min(v1.Y, v2.Y))), 0, height - 1);
        var maxY = Math.Clamp((int)MathF.Ceiling(MathF.Max(v0.Y, MathF.Max(v1.Y, v2.Y))), 0, height - 1);
        var invArea = 1f / area;

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5f;
            var rowOff = y * width;
            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5f;
                var w0 = Edge(v1, v2, px, py);
                var w1 = Edge(v2, v0, px, py);
                var w2 = Edge(v0, v1, px, py);
                if (w0 < 0f || w1 < 0f || w2 < 0f) continue;

                var z = (w0 * v0.Z + w1 * v1.Z + w2 * v2.Z) * invArea;
                var idx = rowOff + x;
                if (z >= zbuf[idx]) continue;
                zbuf[idx] = z;
                var p = idx * 4;
                pixels[p] = r;
                pixels[p + 1] = g;
                pixels[p + 2] = b;
                pixels[p + 3] = 255;
            }
        }
    }

    private static float Edge(Vector4 a, Vector4 b, float px, float py) =>
        (px - a.X) * (b.Y - a.Y) - (py - a.Y) * (b.X - a.X);

    private static byte ToByte(float linear) =>
        (byte)Math.Clamp(MathF.Round(MathF.Pow(Math.Clamp(linear, 0f, 1f), 1f / 2.2f) * 255f), 0f, 255f);
}
