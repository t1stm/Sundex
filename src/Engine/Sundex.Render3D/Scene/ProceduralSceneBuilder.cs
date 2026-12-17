using OpenTK.Mathematics;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Scene;
using Sundex.Engine.Renderer.Textures;

namespace Sundex.Render3D;

public static class ProceduralSceneBuilder
{
    /// <summary>A colonnaded courtyard with gold and glowing spheres, glass panels and drifting sparks.</summary>
    public static Scene3DData BuildArchitecturalScene(IGraphicsDevice device)
    {
        var meshPool = new MeshPool();
        var opaqueScene = new GpuScene(256);
        var transScene = new GpuScene(64);
        var materials = new MaterialTable();
        var lights = new LightTable();
        var textures = new List<GPUTexture>();

        var stoneTex = Register(device, textures, MakeCheckerTexture(64, (205, 198, 185, 255), (175, 168, 155, 255)));
        var goldTex = Register(device, textures, MakeCheckerTexture(32, (240, 195, 95, 255), (220, 175, 80, 255)));
        var glassTex = Register(device, textures, MakeCheckerTexture(16, (120, 200, 245, 110), (140, 215, 255, 110)));

        var stoneMat = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.92f, 0.90f, 0.86f, 1f),
            EmissiveAndRoughness = new Vector4(0, 0, 0, 0.72f),
            BaseColorTex = MaterialRecord.Texture(stoneTex)
        });
        var goldMat = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(1f, 0.85f, 0.45f, 1f),
            EmissiveAndRoughness = new Vector4(0, 0, 0, 0.3f),
            BaseColorTex = MaterialRecord.Texture(goldTex),
            MetallicFactor = 1f
        });
        var emissiveMat = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(1f, 0.7f, 0.3f, 1f),
            EmissiveAndRoughness = new Vector4(6.0f, 3.6f, 1.4f, 0.35f)
        });
        var glassMat = materials.Add(new MaterialRecord
        {
            BaseColorFactor = new Vector4(0.55f, 0.85f, 1.0f, 0.6f),
            EmissiveAndRoughness = new Vector4(0, 0, 0, 0.1f),
            BaseColorTex = MaterialRecord.Texture(glassTex),
            AlphaMode = MaterialAlphaMode.Blend
        });

        var box = meshPool.Add(CreateBoxMesh(1f, 1f, 1f));
        var sphere = meshPool.Add(CreateSphereMesh(0.6f, 24, 16));

        // Courtyard floor
        opaqueScene.AddInstance(Matrix4.CreateScale(36f, 0.5f, 36f) * Matrix4.CreateTranslation(0f, -0.25f, 0f), box, stoneMat);

        // Colonnade pillars & roof lintels
        for (var i = -3; i <= 3; i++)
        {
            var z = i * 4.5f;
            opaqueScene.AddInstance(Matrix4.CreateScale(0.9f, 6f, 0.9f) * Matrix4.CreateTranslation(-7f, 3f, z), box, stoneMat);
            opaqueScene.AddInstance(Matrix4.CreateScale(0.9f, 6f, 0.9f) * Matrix4.CreateTranslation( 7f, 3f, z), box, stoneMat);
            opaqueScene.AddInstance(Matrix4.CreateScale(1.1f, 0.6f, 1.1f) * Matrix4.CreateTranslation(-7f, 6.2f, z), box, goldMat);
            opaqueScene.AddInstance(Matrix4.CreateScale(1.1f, 0.6f, 1.1f) * Matrix4.CreateTranslation( 7f, 6.2f, z), box, goldMat);

            if ((i & 1) != 0) continue;
            opaqueScene.AddInstance(Matrix4.CreateTranslation(-5.5f, 1.8f, z), sphere, goldMat);
            opaqueScene.AddInstance(Matrix4.CreateScale(0.45f) * Matrix4.CreateTranslation( 5.5f, 2.4f, z), sphere, emissiveMat);
            lights.AddPointLight(new Vector3(5.5f, 2.4f, z), 9f, new Vector3(1.0f, 0.68f, 0.32f), 12f);
        }

        // Cross lintels
        opaqueScene.AddInstance(Matrix4.CreateScale(1.0f, 0.9f, 30f) * Matrix4.CreateTranslation(-7f, 6.8f, 0f), box, stoneMat);
        opaqueScene.AddInstance(Matrix4.CreateScale(1.0f, 0.9f, 30f) * Matrix4.CreateTranslation( 7f, 6.8f, 0f), box, stoneMat);
        opaqueScene.AddInstance(Matrix4.CreateScale(15f, 0.8f, 1.2f) * Matrix4.CreateTranslation( 0f, 7.2f, -13.5f), box, stoneMat);

        // Transparent glass panels in the center aisle
        transScene.AddInstance(Matrix4.CreateScale(3.5f, 2.8f, 0.12f) * Matrix4.CreateTranslation(0f, 1.8f, -2.5f), box, glassMat);
        transScene.AddInstance(Matrix4.CreateScale(3.5f, 2.8f, 0.12f) * Matrix4.CreateTranslation(0f, 1.8f,  2.5f), box, glassMat);

        return new Scene3DData
        {
            MeshPool = meshPool,
            OpaqueScene = opaqueScene,
            TransparentScene = transScene,
            Materials = materials,
            Lights = lights,
            Textures = textures,
            Particles = new ParticleSystem3D(1024)
            {
                EmitterCenter = new Vector3(5.5f, 1.2f, 0f),
                EmitterRadius = 1.5f,
                Velocity = new Vector3(0f, 0.8f, 0f),
                Gravity = new Vector3(0f, 0.1f, 0f)
            }
        };
    }

    /// <summary>
    ///     A synthetic scene: <paramref name="instanceCount" /> boxes and spheres scattered over a 200 m square
    ///     around the origin, and a wall that hides the far left of the view from the origin down -Z.
    /// </summary>
    public static Scene3DData BuildSyntheticScene(int instanceCount)
    {
        var meshPool = new MeshPool();
        var opaqueScene = new GpuScene(instanceCount + 16);
        var materials = new MaterialTable();
        var box = meshPool.Add(CreateBoxMesh(1f, 1f, 1f));
        var sphere = meshPool.Add(CreateSphereMesh(0.5f, 12, 8));
        var ground = materials.Add(new MaterialRecord { BaseColorFactor = new Vector4(0.5f, 0.5f, 0.48f, 1f), EmissiveAndRoughness = new Vector4(0, 0, 0, 0.9f) });
        var warm = materials.Add(new MaterialRecord { BaseColorFactor = new Vector4(0.9f, 0.6f, 0.3f, 1f), EmissiveAndRoughness = new Vector4(0, 0, 0, 0.5f) });
        var cool = materials.Add(new MaterialRecord { BaseColorFactor = new Vector4(0.3f, 0.5f, 0.9f, 1f), EmissiveAndRoughness = new Vector4(0, 0, 0, 0.4f), MetallicFactor = 1f });

        opaqueScene.AddInstance(Matrix4.CreateScale(220f, 1f, 220f) * Matrix4.CreateTranslation(0f, -0.5f, 0f), box, ground);
        opaqueScene.AddInstance(Matrix4.CreateScale(40f, 30f, 1f) * Matrix4.CreateTranslation(-20f, 15f, -8f), box, ground);

        var random = new Random(1234);
        for (var i = 0; i < instanceCount; i++)
        {
            var position = new Vector3(random.NextSingle() * 200f - 100f, 0.3f + random.NextSingle() * 3f, random.NextSingle() * 200f - 100f);
            var scale = 0.2f + random.NextSingle() * 0.4f;
            var isBox = (i & 1) == 0;
            opaqueScene.AddInstance(Matrix4.CreateScale(scale) * Matrix4.CreateRotationY(random.NextSingle() * 6.28f) *
                                    Matrix4.CreateTranslation(position), isBox ? box : sphere, isBox ? warm : cool);
        }

        return new Scene3DData
        {
            MeshPool = meshPool,
            OpaqueScene = opaqueScene,
            TransparentScene = new GpuScene(16),
            Materials = materials,
            Lights = new LightTable(),
            Textures = []
        };
    }

    private static GPUTexture Register(IGraphicsDevice device, List<GPUTexture> textures, GPUTexture texture)
    {
        device.RegisterBindless(texture);
        textures.Add(texture);
        return texture;
    }

    private static GPUTexture MakeCheckerTexture(int size, (byte R, byte G, byte B, byte A) a, (byte R, byte G, byte B, byte A) b)
    {
        var rgba = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var c = (((x >> 2) ^ (y >> 2)) & 1) == 0 ? a : b;
                var idx = (y * size + x) * 4;
                rgba[idx] = c.R; rgba[idx + 1] = c.G; rgba[idx + 2] = c.B; rgba[idx + 3] = c.A;
            }
        }
        var texture = new GPUTexture { Width = size, Height = size, Format = TextureFormat.Rgba8Srgb };
        texture.QueueUpload(0, 0, rgba);
        return texture;
    }

    public static CookedMesh CreateBoxMesh(float sx, float sy, float sz)
    {
        var hx = sx * 0.5f;
        var hy = sy * 0.5f;
        var hz = sz * 0.5f;

        Vector3[] faceNormals =
        [
            Vector3.UnitZ, -Vector3.UnitZ,
            Vector3.UnitX, -Vector3.UnitX,
            Vector3.UnitY, -Vector3.UnitY
        ];
        Vector3[,] faceCorners =
        {
            { new(-hx, -hy,  hz), new( hx, -hy,  hz), new( hx,  hy,  hz), new(-hx,  hy,  hz) },
            { new( hx, -hy, -hz), new(-hx, -hy, -hz), new(-hx,  hy, -hz), new( hx,  hy, -hz) },
            { new( hx, -hy,  hz), new( hx, -hy, -hz), new( hx,  hy, -hz), new( hx,  hy,  hz) },
            { new(-hx, -hy, -hz), new(-hx, -hy,  hz), new(-hx,  hy,  hz), new(-hx,  hy, -hz) },
            { new(-hx,  hy,  hz), new( hx,  hy,  hz), new( hx,  hy, -hz), new(-hx,  hy, -hz) },
            { new(-hx, -hy, -hz), new( hx, -hy, -hz), new( hx, -hy,  hz), new(-hx, -hy,  hz) }
        };

        var pos = new Vector3[24];
        var norm = new CookedOctahedral16x2[24];
        var tan = new CookedOctahedral16x2[24];
        var sign = new sbyte[24];
        var uv = new CookedHalf2[24];
        var idx = new uint[36];

        Vector2[] cornerUvs = [new(0, 1), new(1, 1), new(1, 0), new(0, 0)];
        for (var f = 0; f < 6; f++)
        {
            var n = faceNormals[f];
            // The tangent follows +U, from the first corner to the second.
            var t = CookedMesh.EncodeOctahedral(faceCorners[f, 1] - faceCorners[f, 0]);
            var on = CookedMesh.EncodeOctahedral(n);
            for (var c = 0; c < 4; c++)
            {
                var vi = f * 4 + c;
                pos[vi] = faceCorners[f, c];
                norm[vi] = on;
                tan[vi] = t;
                sign[vi] = 1;
                uv[vi] = new CookedHalf2 { U = (Half)cornerUvs[c].X, V = (Half)cornerUvs[c].Y };
            }
            var ii = f * 6;
            var vb = (uint)(f * 4);
            idx[ii] = vb; idx[ii + 1] = vb + 1; idx[ii + 2] = vb + 2;
            idx[ii + 3] = vb; idx[ii + 4] = vb + 2; idx[ii + 5] = vb + 3;
        }

        var mesh = new CookedMesh
        {
            PositionMode = MeshPositionMode.Float3,
            FloatPositions = pos,
            Normals = norm,
            Tangents = tan,
            TangentSigns = sign,
            UVs = uv,
            Indices = idx,
            BoundsMin = new Vector3(-hx, -hy, -hz),
            BoundsMax = new Vector3(hx, hy, hz),
            BoundsCenter = Vector3.Zero,
            BoundsRadius = MathF.Sqrt(hx * hx + hy * hy + hz * hz),
            Submeshes = [new SubmeshDescriptor { IndexOffset = 0, IndexCount = 36, BoundsMin = new Vector3(-hx, -hy, -hz), BoundsMax = new Vector3(hx, hy, hz) }],
            Lods = [new LodDescriptor { SubmeshOffset = 0, SubmeshCount = 1 }],
            Materials = [new CookedMaterial()]
        };
        mesh.BuildMeshlets();
        return mesh;
    }

    public static CookedMesh CreateSphereMesh(float radius, int slices, int stacks)
    {
        var pos = new List<Vector3>();
        var norm = new List<CookedOctahedral16x2>();
        var tan = new List<CookedOctahedral16x2>();
        var sign = new List<sbyte>();
        var uv = new List<CookedHalf2>();
        var idx = new List<uint>();

        for (var st = 0; st <= stacks; st++)
        {
            var v = st / (float)stacks;
            var phi = v * MathF.PI;
            for (var sl = 0; sl <= slices; sl++)
            {
                var u = sl / (float)slices;
                var theta = u * MathF.PI * 2f;
                var dir = new Vector3(
                    MathF.Sin(phi) * MathF.Cos(theta),
                    MathF.Cos(phi),
                    MathF.Sin(phi) * MathF.Sin(theta));
                pos.Add(dir * radius);
                norm.Add(CookedMesh.EncodeOctahedral(dir));
                tan.Add(CookedMesh.EncodeOctahedral(new Vector3(-MathF.Sin(theta), 0f, MathF.Cos(theta))));
                sign.Add(1);
                uv.Add(new CookedHalf2 { U = (Half)u, V = (Half)v });
            }
        }

        var stride = slices + 1;
        for (var st = 0; st < stacks; st++)
        {
            for (var sl = 0; sl < slices; sl++)
            {
                var i0 = (uint)(st * stride + sl);
                var i1 = i0 + 1;
                var i2 = i0 + (uint)stride;
                var i3 = i2 + 1;
                // Counter-clockwise seen from outside, like the box.
                idx.Add(i0); idx.Add(i1); idx.Add(i2);
                idx.Add(i1); idx.Add(i3); idx.Add(i2);
            }
        }

        var mesh = new CookedMesh
        {
            PositionMode = MeshPositionMode.Float3,
            FloatPositions = [.. pos],
            Normals = [.. norm],
            Tangents = [.. tan],
            TangentSigns = [.. sign],
            UVs = [.. uv],
            Indices = [.. idx],
            BoundsMin = new Vector3(-radius),
            BoundsMax = new Vector3(radius),
            BoundsCenter = Vector3.Zero,
            BoundsRadius = radius,
            Submeshes = [new SubmeshDescriptor { IndexOffset = 0, IndexCount = (uint)idx.Count, BoundsMin = new Vector3(-radius), BoundsMax = new Vector3(radius) }],
            Lods = [new LodDescriptor { SubmeshOffset = 0, SubmeshCount = 1 }],
            Materials = [new CookedMaterial()]
        };
        mesh.BuildMeshlets();
        return mesh;
    }
}
