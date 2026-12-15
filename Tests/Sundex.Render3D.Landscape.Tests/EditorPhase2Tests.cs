using OpenTK.Mathematics;
using Sundex.Components.Inputs;
using Sundex.Editor;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class EditorPhase2Tests
{
    [Fact]
    public void EraseToBase_RestoresEmptyChunkAndRemovesFromChunkCount()
    {
        var level = new Level { Generator = LevelGenerator.Forest, Seed = 1337 };
        var world = new World(level, VistaFeatures.All);
        var brush = new TerrainBrush();
        var undo = new UndoStack();

        // Sculpt & paint inside chunk (0, 0).
        brush.BeginStroke("Raise", 0f);
        brush.ApplySculpt(world, level, new Vector2(16f, 16f), 6f, 1f, SculptMode.Raise, 0.05f);
        brush.ApplyPaint(level, new Vector2(16f, 16f), 6f, 1f, SurfaceMaterialTable.BuiltInDirt, 0.05f);
        var editCmd = brush.EndStroke(level);
        Assert.NotNull(editCmd);
        undo.Push(editCmd!);
        Assert.Equal(1, level.ChunkCount);
        Assert.NotNull(level.TryGetChunk(new Vector2i(0, 0)));

        // Erase-to-Base with strong Reset brush across the same area -> chunk becomes empty & removed!
        var resetOpts = new BrushOptions { Hardness = 0.95f, Falloff = BrushFalloff.Plateau, ResetTarget = ResetTarget.Both };
        brush.BeginStroke("Erase to base", 0f);
        for (var i = 0; i < 4; i++)
            brush.ApplySculpt(world, level, new Vector2(16f, 16f), 8f, 1f, SculptMode.Reset, 0.05f, resetOpts);
        var resetCmd = brush.EndStroke(level);
        Assert.NotNull(resetCmd);
        undo.Push(resetCmd!);

        Assert.Equal(0, level.ChunkCount);
        Assert.Null(level.TryGetChunk(new Vector2i(0, 0)));

        // Undo brings the edited chunk back cleanly; Redo removes it again.
        Assert.True(undo.Undo());
        Assert.Equal(1, level.ChunkCount);
        Assert.True(undo.Redo());
        Assert.Equal(0, level.ChunkCount);
    }

    [Fact]
    public void Heightmap16BitPng_AndExrAndSplatmap_RoundtripUnder1mmError()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sundex-hm-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var bounds = new LevelBounds(new Vector2i(0, 0), new Vector2i(2, 2)); // 64x64 m
            var range = new LevelHeightRange(0f, 60f); // 60 m / 65535 = 0.915 mm step -> <= 0.46 mm rounding error
            var srcLevel = new Level { Generator = LevelGenerator.Flat, Bounds = bounds, HeightRange = range };
            var srcWorld = new World(srcLevel, VistaFeatures.All);

            // Populate smooth synthetic terrain + 4-material splat pattern.
            for (var cz = 0; cz < 2; cz++)
            for (var cx = 0; cx < 2; cx++)
            {
                var (h, s) = LevelChunk.CreateEmptyBuffers();
                for (var lz = 0; lz < 32; lz++)
                for (var lx = 0; lx < 32; lx++)
                {
                    var wx = cx * 32 + lx;
                    var wz = cz * 32 + lz;
                    var idx = (lz << 5) | lx;
                    h[idx] = 30f + MathF.Sin(wx * 0.12f) * 14f + MathF.Cos(wz * 0.09f) * 12f;
                    var mat = (byte)((((wx / 16) + (wz / 16)) % 4) switch
                    {
                        0 => SurfaceMaterialTable.BuiltInGrass,
                        1 => SurfaceMaterialTable.BuiltInDirt,
                        2 => SurfaceMaterialTable.BuiltInStone,
                        _ => SurfaceMaterialTable.BuiltInForestFloor
                    });
                    s[idx] = LevelChunk.PackSurface(mat, mat, 0, 255);
                }
                Assert.True(srcLevel.TrySetChunk(new Vector2i(cx, cz), new LevelChunk(new Vector2i(cx, cz), h, s, 1)));
            }

            // 1. 16-bit PNG heightmap roundtrip (< 1 mm error!)
            var pngPath = Path.Combine(dir, "terrain_16bit.png");
            HeightmapIO.ExportHeightmap(srcWorld, srcLevel, pngPath);

            var dstLevel = new Level { Generator = LevelGenerator.Flat, Bounds = bounds, HeightRange = range };
            var dstWorld = new World(dstLevel, VistaFeatures.All);
            var importCmd = HeightmapIO.ImportHeightmap(dstWorld, dstLevel, pngPath);
            Assert.NotNull(importCmd);

            var maxErr = 0f;
            for (var z = 0; z < 64; z++)
            for (var x = 0; x < 64; x++)
                maxErr = MathF.Max(maxErr, MathF.Abs(srcWorld.EvalHeight(x, z) - dstWorld.EvalHeight(x, z)));
            Assert.True(maxErr < 0.001f, $"16-bit PNG heightmap roundtrip error {maxErr * 1000f:F3} mm >= 1 mm.");

            // 2. Uncompressed OpenEXR roundtrip (< 0.01 mm error!)
            var exrPath = Path.Combine(dir, "terrain.exr");
            HeightmapIO.ExportHeightmap(srcWorld, srcLevel, exrPath);
            var exrLevel = new Level { Generator = LevelGenerator.Flat, Bounds = bounds, HeightRange = range };
            var exrWorld = new World(exrLevel, VistaFeatures.All);
            Assert.NotNull(HeightmapIO.ImportHeightmap(exrWorld, exrLevel, exrPath));
            var maxExrErr = 0f;
            for (var z = 0; z < 64; z++)
            for (var x = 0; x < 64; x++)
                maxExrErr = MathF.Max(maxExrErr, MathF.Abs(srcWorld.EvalHeight(x, z) - exrWorld.EvalHeight(x, z)));
            Assert.True(maxExrErr < 1e-4f, $"EXR roundtrip error {maxExrErr}m too large.");

            // 3. RGBA Splatmap roundtrip
            var splatPath = Path.Combine(dir, "splat.png");
            HeightmapIO.ExportSplatmap(srcLevel, splatPath);
            var splatLevel = new Level { Generator = LevelGenerator.Flat, Bounds = bounds, HeightRange = range };
            Assert.NotNull(HeightmapIO.ImportSplatmap(splatLevel, splatPath));
            for (var z = 0; z < 64; z += 4)
            for (var x = 0; x < 64; x += 4)
            {
                var (a0, _, _, c0) = LevelChunk.UnpackSurface(srcLevel.SampleSurfacePackedGrid(x, z));
                var (a1, _, _, c1) = LevelChunk.UnpackSurface(splatLevel.SampleSurfacePackedGrid(x, z));
                Assert.Equal(a0, a1);
                Assert.Equal(c0, c1);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SplineGrading_IsMonotonicAlongSegment_AndStampsTerrainAndScattersMeshes()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var world = new World(level, VistaFeatures.All);
        var spline = new LevelSpline
        {
            Name = "Mountain Road",
            Kind = SplineKind.Road,
            Width = 4f,
            BlendWidth = 2f,
            MaterialId = SurfaceMaterialTable.BuiltInDirt,
            BankMaterialId = SurfaceMaterialTable.BuiltInStone,
            ClearVegetation = true,
            ScatterMesh = "Assets/post.snx.mesh",
            ScatterSpacing = 5f,
            Points =
            [
                new LevelSplinePoint(new Vector3(0f, 10f, 0f)),
                new LevelSplinePoint(new Vector3(0f, 25f, 20f)),
                new LevelSplinePoint(new Vector3(15f, 40f, 40f))
            ]
        };

        // Check analytic monotonicity on both rising segments.
        for (var seg = 0; seg < LevelSplineMath.SegmentCount(spline); seg++)
        {
            var prev = LevelSplineMath.EvaluateGradedHeight(spline, seg, 0f);
            for (var s = 1; s <= 100; s++)
            {
                var cur = LevelSplineMath.EvaluateGradedHeight(spline, seg, s / 100f);
                Assert.True(cur >= prev - 1e-6f, $"Non-monotonic graded height on seg {seg} step {s}: {cur} < {prev}");
                prev = cur;
            }
        }

        // Stamp to terrain and verify centerline elevations climb monotonically and surface is painted.
        var stampCmd = SplineLayers.Stamp(world, level, spline);
        Assert.NotNull(stampCmd);
        Assert.True(level.VegetationExclusions.Count > 0);
        Assert.True(level.IsVegetationExcluded(0f, 10f));

        var prevH = world.EvalHeight(0f, 0f);
        for (var z = 1; z <= 20; z++)
        {
            var curH = world.EvalHeight(0f, z);
            Assert.True(curH >= prevH - 0.05f, $"Stamped road dipped at z={z}: {curH} < {prevH}");
            prevH = curH;
        }
        Assert.InRange(world.EvalHeight(0f, 0f), 9.9f, 10.1f);
        Assert.InRange(world.EvalHeight(0f, 20f), 24.9f, 25.1f);
        Assert.Equal(SurfaceMaterialTable.BuiltInDirt, world.QuerySurface(0f, 10f).MaterialId);

        // Scatter meshes along spline and verify spacing.
        var scattered = SplineTool.Scatter(world, spline, spline.ScatterMesh, []).ConvertAll(change => change.After!);
        Assert.True(scattered.Count >= 9, $"Expected >= 9 scattered posts along ~45m spline, got {scattered.Count}");
        for (var i = 1; i < scattered.Count; i++)
        {
            var d = (scattered[i].Position - scattered[i - 1].Position).Xz.Length;
            Assert.InRange(d, 2.5f, 6.0f);
        }
    }

    [Fact]
    public void ExpandedBrushes_RampTerraceNoiseErosionStamp_AndCustomHeightRange_WorkCleanly()
    {
        var level = new Level { Generator = LevelGenerator.Flat, HeightRange = new LevelHeightRange(-200f, 800f) };
        var world = new World(level, VistaFeatures.All);
        var brush = new TerrainBrush();

        // 1. Custom HeightRange allows sculpting past legacy 310 m ceiling.
        brush.BeginStroke("Alpine peak", 0f);
        brush.SetHeightSample(world, level, 10, 10, 550f);
        brush.EndStroke(level);
        Assert.Equal(550f, world.EvalHeight(10f, 10f), 2);

        // 2. Ramp grades linearly between A and B.
        var rampCmd = TerrainBrush.ApplyRamp(world, level, new Vector3(30f, 0f, 0f), new Vector3(30f, 20f, 20f), halfWidth: 5f);
        Assert.NotNull(rampCmd);
        Assert.InRange(world.EvalHeight(30f, 10f), 9.5f, 10.5f);
        Assert.InRange(world.EvalHeight(30f, 20f), 19.5f, 20.5f);

        // 3. Terrace quantizes sloped terrain toward step multiples.
        var beforeTerrace = world.EvalHeight(30f, 12f);
        brush.BeginStroke("Terrace", 0f);
        var terraceOpts = new BrushOptions { TerraceStep = 5f, TerraceSoftness = 0.1f };
        for (var i = 0; i < 12; i++)
            brush.ApplySculpt(world, level, new Vector2(30f, 12f), 6f, 1f, SculptMode.Terrace, 0.05f, terraceOpts);
        brush.EndStroke(level);
        var afterTerrace = world.EvalHeight(30f, 12f);
        Assert.True(MathF.Abs(afterTerrace - 10f) < MathF.Abs(beforeTerrace - 10f));

        // 4. Stamp (Mesa preset) elevates center cleanly.
        var mesa = AlphaStamp.CreatePreset("mesa");
        brush.BeginStroke("Stamp", 0f);
        brush.ApplySculpt(world, level, new Vector2(60f, 60f), 8f, 1f, SculptMode.Stamp, 0.05f,
            new BrushOptions { Stamp = mesa, Hardness = 0.5f });
        brush.EndStroke(level);
        Assert.True(world.EvalHeight(60f, 60f) > 0.3f);

        // 5. Noise + Erosion modify terrain without producing NaN/Inf.
        brush.BeginStroke("Noise & Erode", 0f);
        brush.ApplySculpt(world, level, new Vector2(60f, 60f), 8f, 0.8f, SculptMode.Noise, 0.05f, new BrushOptions { NoiseRidged = true });
        brush.ApplySculpt(world, level, new Vector2(60f, 60f), 8f, 0.8f, SculptMode.Erosion, 0.05f, new BrushOptions { ErosionHydraulic = 0.7f });
        brush.EndStroke(level);
        Assert.True(float.IsFinite(world.EvalHeight(60f, 60f)));
    }

    [Fact]
    public void AutoPaint_FiltersBySlopeAndAltitude()
    {
        var bounds = new LevelBounds(new Vector2i(0, 0), new Vector2i(1, 1));
        var level = new Level { Generator = LevelGenerator.Flat, Bounds = bounds };
        var world = new World(level, VistaFeatures.All);

        // Build a steep cliff ramp on the right half (x >= 16) rising to 25 m.
        TerrainBrush.ApplyRamp(world, level, new Vector3(16f, 0f, 16f), new Vector3(26f, 25f, 16f), halfWidth: 12f);

        var cliffRule = new AutoPaintRule
        {
            MaterialId = SurfaceMaterialTable.BuiltInStone,
            MinSlopeDeg = 35f,
            MaxSlopeDeg = 90f,
            MinAltitude = 2f,
            MaxAltitude = 50f,
            Strength = 1f,
            Feather = 0.05f
        };
        var cmd = AutoPaint.ApplyRules(world, level, [cliffRule]);
        Assert.NotNull(cmd);

        // Flat ground at x=4 stays unpainted; steep cliff at x=21 gets painted Stone.
        Assert.Equal(0u, level.SampleSurfacePackedGrid(4, 16));
        Assert.Equal(SurfaceMaterialTable.BuiltInStone, world.QuerySurface(21f, 16f).MaterialId);
    }

    [Fact]
    public void LevelFileV2_RoundtripsTexturedMaterialSplinesExclusionsAndClearVegPadding()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sundex-p2-file-" + Guid.NewGuid().ToString("N"));
        try
        {
            var level = new Level { Name = "Phase2Map", Generator = LevelGenerator.Flat, HeightRange = new LevelHeightRange(-120f, 650f) };
            var cobble = level.Materials.AddVariant(level.Materials[SurfaceMaterialTable.BuiltInStone]!, "Cobblestone") with
            {
                Variant = SurfaceMaterialVariant.Textured,
                AlbedoTexture = "Assets/cobble_a.png",
                NormalTexture = "Assets/cobble_n.png",
                OrmTexture = "Assets/cobble_orm.png",
                TileMeters = 3.25f,
                FootstepTag = "cobble"
            };
            level.Materials.Set(cobble);

            level.Objects.Add(new LevelObject
            {
                Name = "Lodge",
                Mesh = "Assets/lodge.snx.mesh",
                Position = new Vector3(10f, 2f, 12f),
                ClearVegetationPadding = 1.75f
            });
            level.Splines.Add(new LevelSpline
            {
                Name = "Path",
                Kind = SplineKind.Trail,
                Closed = true,
                Width = 4.5f,
                BlendWidth = 1.5f,
                MaterialId = cobble.Id,
                BankMaterialId = SurfaceMaterialTable.BuiltInDirt,
                ScatterMesh = "Assets/lantern.snx.mesh",
                ScatterSpacing = 6f,
                Points = [new(new Vector3(0, 0, 0)), new(new Vector3(10, 2, 0), new(-2, 0, 0), new(2, 0, 0)), new(new Vector3(5, 1, 10))]
            });
            level.VegetationExclusions.Add(VegetationExclusion.FromCenterHalfExtentsYaw(new Vector2(20f, 20f), new Vector2(4f, 3f), 0.5f));
            level.NotifyExclusionsChanged();

            LevelFile.Save(level, dir);
            var loaded = LevelFile.Load(dir);

            Assert.Equal(new LevelHeightRange(-120f, 650f), loaded.HeightRange);
            var loadedMat = loaded.Materials[cobble.Id];
            Assert.NotNull(loadedMat);
            Assert.Equal(SurfaceMaterialVariant.Textured, loadedMat!.Variant);
            Assert.Equal("Assets/cobble_a.png", loadedMat.AlbedoTexture);
            Assert.Equal("Assets/cobble_n.png", loadedMat.NormalTexture);
            Assert.Equal("Assets/cobble_orm.png", loadedMat.OrmTexture);
            Assert.Equal(3.25f, loadedMat.TileMeters, 3);
            Assert.Equal("cobble", loadedMat.FootstepTag);

            Assert.Single(loaded.Objects);
            Assert.Equal(1.75f, loaded.Objects[0].ClearVegetationPadding, 3);

            Assert.Single(loaded.Splines);
            Assert.Equal("Path", loaded.Splines[0].Name);
            Assert.Equal(SplineKind.Trail, loaded.Splines[0].Kind);
            Assert.True(loaded.Splines[0].Closed);
            Assert.Equal(cobble.Id, loaded.Splines[0].MaterialId);
            Assert.Equal(SurfaceMaterialTable.BuiltInDirt, loaded.Splines[0].BankMaterialId);
            Assert.Equal(3, loaded.Splines[0].Points.Count);

            Assert.Single(loaded.VegetationExclusions);
            Assert.True(loaded.IsVegetationExcluded(20f, 20f));
            Assert.False(loaded.IsVegetationExcluded(50f, 50f));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CustomMaterialRemap_AndColorPickerConversions_Work()
    {
        var level = new Level { Generator = LevelGenerator.Flat };
        var custom = level.Materials.AddVariant(level.Materials[SurfaceMaterialTable.BuiltInDirt]!, "Red Clay");
        var brush = new TerrainBrush();
        brush.BeginStroke("Paint clay", 0f);
        brush.ApplyPaint(level, new Vector2(8f, 8f), 4f, 1f, custom.Id, 0.05f);
        brush.EndStroke(level);

        Assert.True(level.CountMaterialUsage(custom.Id) > 0);
        var changes = level.RemapMaterialInChunks(custom.Id, SurfaceMaterialTable.BuiltInDirt);
        Assert.NotEmpty(changes);
        Assert.Equal(0, level.CountMaterialUsage(custom.Id));

        // Undo remap restores custom material samples.
        var cmd = new ChunkEditCommand(level, "Remap", changes);
        cmd.Undo();
        Assert.True(level.CountMaterialUsage(custom.Id) > 0);

        // ColorPicker HSV & hex roundtrip
        var orig = new Vector3(0.25f, 0.55f, 0.85f);
        ColorPicker.RgbToHsv(orig, out var h, out var s, out var v);
        var back = ColorPicker.HsvToRgb(h, s, v);
        Assert.InRange((orig - back).Length, 0f, 1e-4f);

        var hex = ColorPicker.SrgbToHex(orig);
        Assert.True(ColorPicker.TryParseHex(hex, out var parsed));
        Assert.InRange((orig - parsed).Length, 0f, 0.01f);
    }
}
