using System.Globalization;
using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Components.Panels;
using Sundex.Cook;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Editor;

// Terrain authoring: brushes, heightmap/splatmap I/O, complete material workbench,
// tree bark assignments, non-destructive splines, and prop scatter brush.
public sealed partial class EditorScene
{
    private readonly PropScatterBrush _scatter = new();
    private readonly List<ScatterPaletteEntry> _scatterPalette = [];
    private AlphaStamp _activeStamp = AlphaStamp.CreatePreset("cone");

    // Ramp A -> B interactive state
    private Vector3? _rampStart;

    // Spline editing state
    private Guid? _activeSplineId;
    private int _selectedSplinePoint = -1;
    private SplineHandleKind _dragSplineHandle;
    private bool _draggingSpline;
    private bool _splineDragLifts;
    private Vector3 _measuredAt;
    private bool _splineHandleMoved;
    private Vector3 _splineDragRay;

    private bool _scatterStrokeActive;

    private void WireTerrainCallbacks()
    {
        _state.OnAddBarkVariant = AddBarkVariant;
        _state.OnDeleteSelectedMaterial = DeleteSelectedMaterial;
        _state.OnPickMaterialTexture = PickMaterialTexture;
        _state.OnCycleTreeBark = CycleTreeBark;
        _state.OnHeightRangeChanged = ApplyHeightRange;

        _state.OnSelectStampPreset = preset =>
        {
            _activeStamp = AlphaStamp.CreatePreset(preset);
            _state.ActiveStampName.Value = _activeStamp.Name;
            _state.StatusMessage.Value = $"Stamp: {_activeStamp.Name}";
        };
        _state.OnLoadStampFile = () => EditorDialogs.ShowFileOpen(_ui, _overlay,
            [".png", ".raw", ".r16", ".r32", ".exr"], "Load", ActiveLevel.FolderPath, "Load alpha stamp", path =>
            {
                try
                {
                    _activeStamp = AlphaStamp.Load(path);
                    _state.ActiveStampName.Value = _activeStamp.Name;
                    _state.StatusMessage.Value = $"Loaded stamp '{_activeStamp.Name}' ({_activeStamp.Width}×{_activeStamp.Height})";
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
                {
                    MessageDialog.Show(_ui, _overlay, "Stamp load failed", ex.Message);
                }
            });

        _state.OnClearRampStart = () =>
        {
            _rampStart = null;
            _state.RampStatus.Value = "Click start A on terrain";
        };

        _state.OnImportHeightmap = () =>
        {
            if (!ActiveLevel.Bounds.HasValue)
            {
                _state.StatusMessage.Value = "Heightmap import requires a fixed-bounds level";
                return;
            }
            EditorDialogs.ShowFileOpen(_ui, _overlay, [".png", ".raw", ".r16", ".r32", ".exr"], "Import",
                ActiveLevel.FolderPath, "Import heightmap", path =>
                {
                    try
                    {
                        if (HeightmapIO.ImportHeightmap(_runtime.World, ActiveLevel, path) is { } cmd)
                        {
                            _undo.Push(cmd);
                            SyncUndoAndChunksUi();
                            _state.StatusMessage.Value = $"Imported heightmap '{Path.GetFileName(path)}'";
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or NotSupportedException)
                    {
                        MessageDialog.Show(_ui, _overlay, "Heightmap import failed", ex.Message);
                    }
                });
        };

        _state.OnExportHeightmap = () =>
        {
            if (!ActiveLevel.Bounds.HasValue)
            {
                _state.StatusMessage.Value = "Heightmap export requires a fixed-bounds level";
                return;
            }
            EditorDialogs.ShowFileSave(_ui, _overlay, SanitizeFolderName(ActiveLevel.Name) + "_height.png",
                [".png", ".raw", ".r16", ".r32", ".exr"], "Export", ActiveLevel.FolderPath, "Export heightmap", path =>
                {
                    try
                    {
                        HeightmapIO.ExportHeightmap(_runtime.World, ActiveLevel, path);
                        _state.StatusMessage.Value = $"Exported heightmap '{Path.GetFileName(path)}'";
                    }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                    {
                        MessageDialog.Show(_ui, _overlay, "Heightmap export failed", ex.Message);
                    }
                });
        };

        _state.OnImportSplatmap = () =>
        {
            if (!ActiveLevel.Bounds.HasValue)
            {
                _state.StatusMessage.Value = "Splatmap import requires a fixed-bounds level";
                return;
            }
            EditorDialogs.ShowFileOpen(_ui, _overlay, [".png"], "Import",
                ActiveLevel.FolderPath, "Import RGBA splatmap", path =>
                {
                    try
                    {
                        if (HeightmapIO.ImportSplatmap(ActiveLevel, path) is { } cmd)
                        {
                            _undo.Push(cmd);
                            SyncUndoAndChunksUi();
                            _state.StatusMessage.Value = $"Imported splatmap '{Path.GetFileName(path)}'";
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
                    {
                        MessageDialog.Show(_ui, _overlay, "Splatmap import failed", ex.Message);
                    }
                });
        };

        _state.OnExportSplatmap = () =>
        {
            if (!ActiveLevel.Bounds.HasValue)
            {
                _state.StatusMessage.Value = "Splatmap export requires a fixed-bounds level";
                return;
            }
            EditorDialogs.ShowFileSave(_ui, _overlay, SanitizeFolderName(ActiveLevel.Name) + "_splat.png",
                [".png"], "Export", ActiveLevel.FolderPath, "Export RGBA splatmap", path =>
                {
                    try
                    {
                        HeightmapIO.ExportSplatmap(ActiveLevel, path);
                        _state.StatusMessage.Value = $"Exported splatmap '{Path.GetFileName(path)}'";
                    }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                    {
                        MessageDialog.Show(_ui, _overlay, "Splatmap export failed", ex.Message);
                    }
                });
        };

        _state.OnAutoPaintLevel = ApplyAutoPaintRule;

        _state.OnNewSpline = CreateNewSpline;
        _state.OnDeleteSpline = DeleteActiveSpline;
        _state.OnSelectSpline = id =>
        {
            _activeSplineId = id;
            _selectedSplinePoint = -1;
            _state.EditsJunctions.Value = false;
            _state.Tool.Value = EditorTool.Spline;
            _state.RightTab.Value = "spline";
            SyncSplineUi();
        };
        _state.OnSplinePropertiesChanged = ApplySplineProperties;
        _state.OnSplineUseSelectedRoadMat = () =>
        {
            if (ActiveSpline() is not { } sp) return;
            var matId = _state.SelectedMaterialId.Peek;
            if (ActiveLevel.Materials[matId] is not { Paintable: true }) return;
            CommitSplineEdit(sp, sp with { MaterialId = matId });
        };
        _state.OnSplineSetBankMat = useSelected =>
        {
            if (ActiveSpline() is not { } sp) return;
            byte? next = useSelected && ActiveLevel.Materials[_state.SelectedMaterialId.Peek] is { Paintable: true }
                ? _state.SelectedMaterialId.Peek
                : null;
            CommitSplineEdit(sp, sp with { BankMaterialId = next });
        };
        _state.OnStampSpline = StampActiveSpline;
        _state.OnSmoothSpline = () => { if (ActiveSpline() is { } sp) CommitSplineEdit(sp, SplineTool.SmoothCurve(sp)); };
        _state.OnSoftenSpline = () => { if (ActiveSpline() is { } sp) CommitSplineEdit(sp, SplineTool.SoftenSlopes(sp)); };
        _state.OnSplinePointHeight = height => EditSplinePoint(point =>
            // The field shows a rounded height and hands it back when a drag changes it.
            MathF.Abs(point.Position.Y - height) < 0.006f ? point : point with { Position = point.Position with { Y = height } });
        _state.OnSplinePointToGround = () => DropSplinePointToGround();
        WireRoads();
        _state.OnUnstampSpline = UnstampActiveSpline;
        _state.OnScatterSpline = ScatterAlongActiveSpline;
        _state.OnPickSplineModel = ShowSplineModelMenu;

        _state.OnScatterAddActiveMesh = AddActiveMeshToScatterPalette;
        _state.OnScatterRemoveMesh = RemoveMeshFromScatterPalette;
        _state.OnScatterClearPalette = () =>
        {
            _scatterPalette.Clear();
            SyncScatterUi();
        };
    }

    private BrushOptions CurrentBrushOptions() => new()
    {
        Falloff = _state.BrushFalloff.Peek,
        Hardness = (float)_state.BrushHardness.Peek,
        Spacing = (float)_state.BrushSpacing.Peek,
        Jitter = (float)_state.BrushJitter.Peek,
        TargetHeight = (float)(_state.BrushTargetHeight.Peek ?? 0.0),
        LockFlattenHeight = _state.LockFlattenHeight.Peek,
        TerraceStep = (float)_state.TerraceStep.Peek,
        TerraceSoftness = (float)_state.TerraceSoftness.Peek,
        NoiseScale = (float)_state.NoiseScale.Peek,
        NoiseRidged = _state.NoiseRidged.Peek,
        ErosionHydraulic = (float)_state.ErosionHydraulic.Peek,
        StampRotationDeg = (float)_state.StampRotationDeg.Peek,
        StampInvert = _state.StampInvert.Peek,
        Stamp = _activeStamp,
        ResetTarget = _state.ResetTarget.Peek
    };

    private ScatterBrushSettings CurrentScatterSettings()
    {
        var minScale = (float)_state.ScatterMinScale.Peek;
        var maxScale = MathF.Max(minScale, (float)_state.ScatterMaxScale.Peek);
        var entries = new List<ScatterPaletteEntry>(_scatterPalette.Count);
        foreach (var e in _scatterPalette)
        {
            entries.Add(e with
            {
                MinScale = minScale,
                MaxScale = maxScale,
                MaxTiltDeg = (float)_state.ScatterMaxTilt.Peek,
                RandomYaw = _state.ScatterRandomYaw.Peek,
                AlignToNormal = _state.ScatterAlignNormal.Peek,
                ClearVegetationPadding = MathF.Max(0f, (float)(_state.ScatterClearVegPad.Peek ?? 0.0)),
                Collider = _state.ScatterCollider.Peek
            });
        }
        return new ScatterBrushSettings
        {
            Entries = entries,
            MinSpacing = (float)_state.ScatterMinSpacing.Peek,
            Density = (float)_state.ScatterDensity.Peek,
            MinSlopeDeg = (float)_state.ScatterMinSlope.Peek,
            MaxSlopeDeg = (float)_state.ScatterMaxSlope.Peek,
            MaterialFilter = _state.ScatterFilterMaterialId.Peek,
            EraseMode = _state.ScatterEraseMode.Peek
        };
    }

    private void ApplyCompleteMaterialEdit()
    {
        var level = ActiveLevel;
        var id = _state.SelectedMaterialId.Peek;
        if (level.Materials[id] is not { } current) return;

        var name = _state.SelectedMaterialName.Peek.Trim();
        var variant = _state.SelectedMaterialVariantEnum.Peek;
        var settings = new SurfaceMaterialSettings(
            scale: Math.Clamp((float)_state.MatScale.Peek, 0.2f, 32f),
            noiseOctaves: (uint)Math.Clamp((int)Math.Round(_state.MatNoiseOctaves.Peek), 1, 8),
            warpStrength: Math.Clamp((float)_state.MatWarp.Peek, 0f, 2f),
            displacementHeight: Math.Clamp((float)_state.MatDisplacement.Peek, 0f, 0.5f),
            normalIntensity: Math.Clamp((float)_state.MatNormalIntensity.Peek, 0f, 0.5f));

        var updated = current with
        {
            Name = name.Length > 0 ? name : current.Name,
            Variant = variant,
            Low = _state.MatLow.Peek,
            High = _state.MatHigh.Peek,
            Accent = _state.MatAccent.Peek,
            Secondary = _state.MatSecondary.Peek,
            Grass = (float)_state.MatGrass.Peek,
            Trees = (float)_state.MatTrees.Peek,
            GrassHeight = Math.Clamp((float)_state.MatGrassHeight.Peek, SurfaceMaterial.MinGrassHeight, SurfaceMaterial.MaxGrassHeight),
            Snow = (float)_state.MatSnow.Peek,
            Roughness = (float)_state.MatRoughness.Peek,
            RoughnessHigh = (float)_state.MatRoughnessHigh.Peek,
            UnderstoryWeight = (float)_state.MatUnderstory.Peek,
            Settings = settings,
            FootstepTag = _state.MatFootstepTag.Peek.Trim(),
            AlbedoTexture = _state.MatAlbedoTex.Peek.Trim(),
            NormalTexture = _state.MatNormalTex.Peek.Trim(),
            OrmTexture = _state.MatOrmTex.Peek.Trim(),
            HeightTexture = _state.MatHeightTex.Peek.Trim(),
            TileMeters = Math.Clamp((float)_state.MatTileMeters.Peek, 0.1f, 256f)
        };
        if (updated == current) return;

        level.Materials.Set(updated);
        var vegChanged = updated.Variant != current.Variant
                         || MathF.Abs(updated.Grass - current.Grass) > 1e-4f
                         || MathF.Abs(updated.Trees - current.Trees) > 1e-4f
                         || MathF.Abs(updated.GrassHeight - current.GrassHeight) > 1e-4f;
        level.NotifyMaterialChanged(affectsVegetation: vegChanged, affectsBark: current.IsBark || updated.IsBark);
        _undo.Push(new MaterialEditCommand(level, current, updated, SyncMaterialsUi));
        if (updated.Name != current.Name || updated.Variant != current.Variant)
            _state.SyncMaterialsFromLevel(level);
        SyncUndoAndChunksUi();
    }

    private void AddBarkVariant()
    {
        var level = ActiveLevel;
        var template = level.Materials[SurfaceMaterialTable.BuiltInOakBark]!;
        try
        {
            var added = level.Materials.AddVariant(template, "Custom bark");
            level.NotifyMaterialChanged(affectsVegetation: false, affectsBark: true);
            _undo.Push(new MaterialEditCommand(level, null, added, SyncMaterialsUi));
            _state.SelectedMaterialId.Value = added.Id;
            _state.SyncMaterialsFromLevel(level);
            SyncUndoAndChunksUi();
            _state.StatusMessage.Value = $"Added bark '{added.Name}' (ID {added.Id})";
        }
        catch (InvalidOperationException ex)
        {
            _state.StatusMessage.Value = ex.Message;
        }
    }

    private void DeleteSelectedMaterial()
    {
        var level = ActiveLevel;
        var id = _state.SelectedMaterialId.Peek;
        if (id < SurfaceMaterialTable.FirstCustomId || level.Materials[id] is not { } mat)
        {
            _state.StatusMessage.Value = "Built-in materials cannot be deleted";
            return;
        }

        var usage = level.CountMaterialUsage(id);
        var usedByBark = false;
        for (var i = 0; i < 3; i++)
            if (level.TreeBark[i] == id) usedByBark = true;

        void PerformDelete()
        {
            var commands = new List<IUndoCommand>();
            RemoveMaterial(mat, commands);
            SyncSplineUi();
            _undo.Push(commands.Count == 1 ? commands[0] : new CompositeUndoCommand($"Delete material '{mat.Name}'", commands));
            _state.SelectedMaterialId.Value = SurfaceMaterialTable.BuiltInDirt;
            _state.SyncMaterialsFromLevel(level);
            SyncUndoAndChunksUi();
            _state.StatusMessage.Value = $"Deleted material '{mat.Name}'";
        }

        if (usage > 0 || usedByBark)
        {
            EditorDialogs.ShowChoice(_ui, _overlay, "Delete material in use?",
                $"'{mat.Name}' is used in {usage:N0} terrain samples{(usedByBark ? " and tree bark" : "")}. Delete and remap to Dirt/default bark?",
                "Delete & Remap", PerformDelete, danger: true);
        }
        else
        {
            PerformDelete();
        }
    }

    // What used the material gets the ground's or the tree's usual one.
    private void RemoveMaterial(SurfaceMaterial mat, List<IUndoCommand> commands)
    {
        var level = ActiveLevel;
        var id = mat.Id;
        var chunkChanges = level.RemapMaterialInChunks(id, SurfaceMaterialTable.BuiltInDirt);
        if (chunkChanges.Count > 0)
            commands.Add(new ChunkEditCommand(level, $"Remap '{mat.Name}' chunks", chunkChanges));
        var usedByBark = false;
        for (var s = 0; s < 3; s++)
        {
            if (level.TreeBark[s] != id) continue;
            usedByBark = true;
            var fallback = (byte)(SurfaceMaterialTable.BuiltInOakBark + s);
            level.SetTreeBark(s, fallback);
            commands.Add(new TreeBarkEditCommand(level, s, id, fallback, SyncMaterialsUi));
        }
        SplineLayers.RemapMaterial(level, id, SurfaceMaterialTable.BuiltInDirt, commands);
        level.Materials.RemoveCustom(id);
        level.NotifyMaterialChanged(affectsVegetation: chunkChanges.Count > 0, affectsBark: mat.IsBark || usedByBark);
        commands.Add(new MaterialEditCommand(level, mat, null, SyncMaterialsUi));
    }

    private void PickMaterialTexture(string channel)
    {
        EditorDialogs.ShowFileOpen(_ui, _overlay, [".ktx2", ".png", ".jpg", ".jpeg", ".tga", ".bmp"], "Select",
            ActiveLevel.FolderPath, $"Select {channel} texture", fullPath =>
            {
                try
                {
                    var root = _objects.GetAssetsRoot(ActiveLevel);
                    var assetsDir = Path.Combine(root, LevelFile.AssetsDirName);
                    var cookedFull = SceneCooker.CookTexture(
                        fullPath,
                        assetsDir,
                        srgb: channel == "albedo",
                        isNormalMap: channel == "normal");
                    var fileName = Path.GetFileName(cookedFull);
                    var relPath = $"{LevelFile.AssetsDirName}/{fileName}";
                    switch (channel)
                    {
                        case "albedo": _state.MatAlbedoTex.Value = relPath; break;
                        case "normal": _state.MatNormalTex.Value = relPath; break;
                        case "orm": _state.MatOrmTex.Value = relPath; break;
                        case "height": _state.MatHeightTex.Value = relPath; break;
                    }
                    ApplyCompleteMaterialEdit();
                    _state.StatusMessage.Value = $"Cooked {channel} texture '{fileName}'";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    MessageDialog.Show(_ui, _overlay, "Texture load failed", ex.Message);
                }
            });
    }

    private void CycleTreeBark(int speciesIndex)
    {
        var level = ActiveLevel;
        var barkIds = new List<byte>();
        foreach (var mat in level.Materials.All)
            if (mat.IsBark) barkIds.Add(mat.Id);
        if (barkIds.Count == 0) return;

        var before = level.TreeBark[speciesIndex];
        var pos = barkIds.IndexOf(before);
        var after = barkIds[(pos + 1) % barkIds.Count];
        SetTreeBark(speciesIndex, after);
    }

    private void SetTreeBark(int speciesIndex, byte after)
    {
        if (speciesIndex < 0 || speciesIndex > 2) return;
        var level = ActiveLevel;
        var before = level.TreeBark[speciesIndex];
        if (after == before) return;

        level.SetTreeBark(speciesIndex, after);
        _undo.Push(new TreeBarkEditCommand(level, speciesIndex, before, after, SyncMaterialsUi));
        SyncMaterialsUi();
        SyncUndoAndChunksUi();
        var speciesName = speciesIndex == 0 ? "Oak" : speciesIndex == 1 ? "Birch" : "Spruce";
        _state.StatusMessage.Value = $"{speciesName} bark -> {level.Materials[after]?.Name}";
    }

    private void ApplyHeightRange()
    {
        var level = ActiveLevel;
        var min = (float)(_state.HeightRangeMin.Peek ?? level.HeightRange.Min);
        var max = (float)(_state.HeightRangeMax.Peek ?? level.HeightRange.Max);
        if (!float.IsFinite(min) || !float.IsFinite(max) || max <= min + 1f) return;
        var treeLine = (float)(_state.TreeLine.Peek ?? level.TreeLine);
        var snowLine = (float)(_state.SnowLine.Peek ?? level.SnowLine);
        if (!float.IsFinite(treeLine) || !float.IsFinite(snowLine)) return;
        var next = new LevelHeights(new LevelHeightRange(min, max), treeLine, snowLine);
        var before = LevelHeights.Of(level);
        if (next == before) return;

        next.ApplyTo(level);
        _undo.Push(new HeightRangeEditCommand(level, before, next, () => _state.SyncHeightRangeFromLevel(ActiveLevel)));
        SyncUndoAndChunksUi();
    }

    private void ApplyAutoPaintRule()
    {
        var matId = _state.SelectedMaterialId.Peek;
        if (ActiveLevel.Materials[matId] is not { Paintable: true })
        {
            _state.StatusMessage.Value = "Select a paintable material first";
            return;
        }
        var rule = new AutoPaintRule
        {
            MaterialId = matId,
            MinSlopeDeg = (float)_state.AutoMinSlope.Peek,
            MaxSlopeDeg = (float)_state.AutoMaxSlope.Peek,
            MinAltitude = (float)(_state.AutoMinAlt.Peek ?? ActiveLevel.HeightRange.Min),
            MaxAltitude = (float)(_state.AutoMaxAlt.Peek ?? ActiveLevel.HeightRange.Max),
            MinCurvature = (float)_state.AutoMinCurvature.Peek,
            MaxCurvature = (float)_state.AutoMaxCurvature.Peek,
            NoiseScale = _state.AutoNoiseThresh.Peek > 0.01 ? (float)_state.AutoNoiseScale.Peek : 0f,
            NoiseThreshold = (float)_state.AutoNoiseThresh.Peek,
            Feather = (float)_state.AutoFeather.Peek,
            Strength = (float)_state.BrushStrength.Peek
        };

        try
        {
            ChunkEditCommand? cmd;
            if (ActiveLevel.Bounds.HasValue)
            {
                cmd = AutoPaint.ApplyRules(_runtime.World, ActiveLevel, [rule]);
            }
            else if (_hasCursorHit)
            {
                cmd = AutoPaint.ApplyRules(_runtime.World, ActiveLevel, [rule], _cursorHit.Xz, (float)_state.BrushRadius.Peek * 2f);
            }
            else
            {
                cmd = AutoPaint.ApplyRules(_runtime.World, ActiveLevel, [rule], _camera.Position.Xz, 64f);
            }

            if (cmd is not null)
            {
                _undo.Push(cmd);
                SyncUndoAndChunksUi();
                _state.StatusMessage.Value = $"Auto-painted '{ActiveLevel.Materials[matId]?.Name}'";
            }
            else
            {
                _state.StatusMessage.Value = "Auto-paint matched no terrain samples";
            }
        }
        catch (InvalidOperationException ex)
        {
            _state.StatusMessage.Value = ex.Message;
        }
    }

    // ---- Splines ----

    private LevelSpline? ActiveSpline() => _activeSplineId is { } id ? ActiveLevel.FindSpline(id) : null;

    private void CreateNewSpline()
    {
        var spline = new LevelSpline
        {
            Name = $"Spline {ActiveLevel.Splines.Count + 1}",
            MaterialId = ActiveLevel.Materials[_state.SelectedMaterialId.Peek] is { Paintable: true }
                ? _state.SelectedMaterialId.Peek
                : SurfaceMaterialTable.BuiltInDirt
        };
        var idx = ActiveLevel.Splines.Count;
        ActiveLevel.Splines.Add(spline);
        _activeSplineId = spline.Id;
        _selectedSplinePoint = -1;
        _undo.Push(new SplineEditCommand(ActiveLevel, null, spline, idx, SyncSplineUi));
        _state.Tool.Value = EditorTool.Spline;
        _state.RightTab.Value = "spline";
        SyncSplineUi();
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Created '{spline.Name}' — click terrain to place points";
    }

    private void DeleteActiveSpline()
    {
        if (ActiveSpline() is not { } sp) return;
        var steps = new List<IUndoCommand>();
        var propCount = RemoveSpline(sp, steps);
        _activeSplineId = ActiveLevel.Splines.Count > 0 ? ActiveLevel.Splines[0].Id : null;
        _selectedSplinePoint = -1;
        _undo.Push(new CompositeUndoCommand($"Delete spline {sp.Name}", steps));
        SyncMarkersUi();
        SyncSplineUi();
        SyncSelectionUi();
        SyncUndoAndChunksUi();
        var restored = sp.Stamp is not null ? " and restored the terrain under it" : "";
        _state.StatusMessage.Value = propCount > 0
            ? $"Deleted spline '{sp.Name}' with its {propCount} props{restored}"
            : $"Deleted spline '{sp.Name}'{restored}";
    }

    /// <summary>Takes a spline out of the level with all that follows it.</summary>
    /// <returns>How many props went with it.</returns>
    private int RemoveSpline(LevelSpline sp, List<IUndoCommand> steps)
    {
        var touched = new List<Guid>();
        // A stamped spline takes its stamp with it: the terrain goes back to how it was, keeping later edits.
        if (sp.Stamp is not null)
            SplineLayers.Change(ActiveLevel, sp, sp, SplineStampPlace.Remove, steps, touched: touched);
        // River water and props along the spline have nothing left to follow, so they go too.
        foreach (var water in ActiveLevel.WaterBodies.Where(w => w.SplineId == sp.Id).ToArray())
            if (_runtime.RemoveWaterBody(water.Id, out var waterIdx) is not null)
                steps.Add(new WaterBodyEditCommand(_runtime, water, null, waterIdx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        var props = ActiveLevel.Objects.FindAll(o => o.SplineLink?.SplineId == sp.Id);
        var propCount = props.Count + ActiveLevel.PrefabInstances.Count(p => p.SplineLink?.SplineId == sp.Id);
        ApplyPrefabs(SplinePrefabs.Remove(ActiveLevel, sp.Id), steps);
        ApplyProps(props.ConvertAll(o => ((LevelObject?)o, (LevelObject?)null)), steps);

        var idx = ActiveLevel.Splines.FindIndex(s => s.Id == sp.Id);
        steps.Add(new SplineEditCommand(ActiveLevel, ActiveLevel.Splines[idx], null, idx, SyncSplineUi));
        ActiveLevel.Splines.RemoveAt(idx);
        FollowSplines(touched, steps);
        FollowJunctions(sp with { Road = null }, [], _ => -1, steps);
        return propCount;
    }

    /// <param name="laneMoved">Gives where a lane of the road went, or -1 for one that's gone, when they changed places.</param>
    private void CommitSplineEdit(LevelSpline before, LevelSpline after, Func<int, int>? laneMoved = null)
    {
        if (before == after) return;
        PushSplineEdit(TakeBackSplineEdit(before), after, laneMoved);
        if (!_lastPointer.IsButtonDown(MouseButton.Left)) RefreshOutliner();
    }

    /// <summary>
    ///     Takes back the last step of the drag or scrub that's changing the spline, if one is, so the next step
    ///     starts from what the gesture found: what a road passes over on the way isn't left changed.
    /// </summary>
    private LevelSpline TakeBackSplineEdit(LevelSpline spline)
    {
        if (_undo.OpenCommand is not SplineChangeCommand change || change.SplineId != spline.Id) return spline;
        change.TakeBack();
        _runtime.World.Roads.Sync(ActiveLevel);
        return ActiveLevel.FindSpline(spline.Id) ?? spline;
    }

    /// <summary>Puts the edited spline in the level with the terrain, props and water that follow it, as one undo step.</summary>
    private void PushSplineEdit(LevelSpline before, LevelSpline after, Func<int, int>? laneMoved = null)
    {
        var steps = new List<IUndoCommand>();
        if (!ChangeSpline(before, after, laneMoved, steps)) return;
        var id = after.Id;
        NotifyRiverMoved(id);
        _undo.Push(new SplineChangeCommand(id, $"Edit spline {before.Name}", steps, () =>
        {
            NotifyRiverMoved(id);
            SyncSplineUi();
        }));
        SyncSplineUi();
        SyncUndoAndChunksUi();
    }

    private bool ChangeSpline(LevelSpline before, LevelSpline after, Func<int, int>? laneMoved, List<IUndoCommand> steps)
    {
        var junctions = ChosenJunctionsOf(before);
        var touched = new List<Guid>();
        after = after with { Stamp = before.Stamp };
        if (!ReferenceEquals(before.Points, after.Points) || before.Closed != after.Closed) after = RoadTool.KeepInPlace(before, after);
        // A paved road needs its bed, so it's stamped as soon as it's there.
        var paves = before.Stamp is null && after is { Road: not null, Points.Count: >= 2 } && (before.Road is null || before.Points.Count < 2);
        if (paves || before.Stamp is not null && ChangesStamp(before, after))
        {
            var place = paves ? SplineStampPlace.Top : SplineStampPlace.Keep;
            SplineLayers.Change(ActiveLevel, before, after, place, steps, touched);
        }
        else
        {
            var idx = ActiveLevel.Splines.FindIndex(s => s.Id == before.Id);
            if (idx < 0) return false;
            ActiveLevel.Splines[idx] = after;
            steps.Add(new SplineEditCommand(ActiveLevel, before, after, idx, () => { }));
            touched.Add(after.Id);
        }
        if (paves || before.Closed != after.Closed || before.Stamp is not null || !before.Points.SequenceEqual(after.Points))
            FollowSplines(touched, steps);
        if (!ReferenceEquals(before.Road?.Lanes, after.Road?.Lanes)) laneMoved ??= i => i;
        FollowJunctions(after, junctions, laneMoved, steps);
        return true;
    }

    private readonly Dictionary<Guid, LevelSpline> _sculptSplineOriginals = [];
    private readonly Dictionary<Guid, LevelObject> _sculptPropOriginals = [];
    private PrefabChanges _sculptPrefabs = new();

    private void SyncSculptedSplinesLive(List<Guid> splineIds)
    {
        foreach (var id in splineIds)
        {
            if (ActiveLevel.FindSpline(id) is not { } spline) continue;
            if (_sculptSplineOriginals.TryGetValue(id, out var before) && !ReferenceEquals(before.Points, spline.Points)) NotifyRiverMoved(id);
            var plan = SplineTool.FollowSpline(_runtime.World, spline, ActiveLevel.Objects);
            foreach (var (prop, after) in plan)
            {
                if (prop is null || after is null) continue;
                _sculptPropOriginals.TryAdd(prop.Id, prop);
                _runtime.UpdateObject(after);
            }
            var prefabs = SplinePrefabs.Follow(_runtime.World, spline, ActiveLevel, TryLoadPrefab);
            new PrefabInstancesCommand(_runtime, "", prefabs).Redo();
            _sculptPrefabs.Add(prefabs);
        }
    }

    private void CommitBrushStroke()
    {
        var chunkCmd = _brush.EndStroke(ActiveLevel);
        var steps = new List<IUndoCommand>();
        if (chunkCmd is not null) steps.Add(chunkCmd);

        foreach (var (id, before) in _sculptSplineOriginals)
        {
            var idx = ActiveLevel.Splines.FindIndex(s => s.Id == id);
            if (idx < 0 || ActiveLevel.Splines[idx] == before) continue;
            var after = ActiveLevel.Splines[idx];
            steps.Add(new SplineEditCommand(ActiveLevel, before, after, idx, () =>
            {
                NotifyRiverMoved(id);
                SyncSplineUi();
            }));
        }

        if (_sculptPropOriginals.Count > 0)
        {
            var propChanges = new List<ObjectChange>(_sculptPropOriginals.Count);
            foreach (var (id, before) in _sculptPropOriginals)
            {
                var idx = _runtime.IndexOf(id);
                if (idx < 0) continue;
                var after = ActiveLevel.Objects[idx];
                if (after != before) propChanges.Add(new ObjectChange(id, before, after, idx));
            }
            if (propChanges.Count > 0)
                steps.Add(new ObjectsEditCommand(_runtime, "Move spline props", propChanges));
        }
        if (_sculptPrefabs.Count > 0)
            steps.Add(new PrefabInstancesCommand(_runtime, "Move spline prefabs", _sculptPrefabs));

        _sculptSplineOriginals.Clear();
        _sculptPropOriginals.Clear();
        _sculptPrefabs = new PrefabChanges();

        if (steps.Count > 0)
        {
            _undo.Push(steps.Count == 1
                ? steps[0]
                : new CompositeUndoCommand(chunkCmd?.Description ?? "Sculpt terrain", steps));
            SyncUndoAndChunksUi();
        }
    }

    private IUndoCommand? ApplyRampWithSplines(Vector3 start, Vector3 end, float halfWidth, float strength, BrushFalloff falloff, float hardness)
    {
        var ab = end.Xz - start.Xz;
        if (ab.LengthSquared < 0.04f || halfWidth <= 0.1f) return null;

        var pad = halfWidth + 1f;
        var minXZ = Vector2.ComponentMin(start.Xz, end.Xz) - new Vector2(pad);
        var maxXZ = Vector2.ComponentMax(start.Xz, end.Xz) + new Vector2(pad);

        var brush = new TerrainBrush();
        brush.BeginStroke("Sculpt ramp", start.Y);
        var splineOriginals = new Dictionary<Guid, LevelSpline>();
        var touchedSplines = SplineLayers.SculptUnderStamps(
            brush, _runtime.World, ActiveLevel, minXZ, maxXZ,
            () => brush.ApplyRampInStroke(_runtime.World, ActiveLevel, start, end, halfWidth, strength, falloff, hardness),
            splineOriginals);
        var chunkCmd = brush.EndStroke(ActiveLevel);
        if (chunkCmd is null && splineOriginals.Count == 0) return null;

        var steps = new List<IUndoCommand>();
        if (chunkCmd is not null) steps.Add(chunkCmd);
        foreach (var (id, before) in splineOriginals)
        {
            var idx = ActiveLevel.Splines.FindIndex(s => s.Id == id);
            if (idx < 0 || ActiveLevel.Splines[idx] == before) continue;
            var after = ActiveLevel.Splines[idx];
            steps.Add(new SplineEditCommand(ActiveLevel, before, after, idx, () =>
            {
                NotifyRiverMoved(id);
                SyncSplineUi();
            }));
            NotifyRiverMoved(id);
        }
        if (touchedSplines.Count > 0)
            FollowSplines(touchedSplines, steps);

        return steps.Count == 0 ? null
            : steps.Count == 1 ? steps[0]
            : new CompositeUndoCommand("Sculpt ramp", steps);
    }

    private void NotifyRiverMoved(Guid splineId)
    {
        if (ActiveLevel.WaterBodies.Any(w => w.SplineId == splineId)) ActiveLevel.NotifyWaterBodiesChanged();
    }

    /// <summary>Moves the props of splines that were reshaped, or whose ground changed, to where they belong now.</summary>
    private void FollowSplines(List<Guid> splineIds, List<IUndoCommand> steps)
    {
        _runtime.World.Roads.Sync(ActiveLevel);
        foreach (var id in splineIds)
        {
            if (ActiveLevel.FindSpline(id) is not { } spline) continue;
            ApplyProps(SplineTool.FollowSpline(_runtime.World, spline, ActiveLevel.Objects), steps);
            ApplyPrefabs(SplinePrefabs.Follow(_runtime.World, spline, ActiveLevel, TryLoadPrefab), steps);
        }
    }

    private void ApplyPrefabs(PrefabChanges changes, List<IUndoCommand> steps)
    {
        if (changes.Count == 0) return;
        var command = new PrefabInstancesCommand(_runtime, "Move spline prefabs", changes);
        command.Redo();
        steps.Add(command);
    }

    private LevelPrefab? TryLoadPrefab(string path)
    {
        try
        {
            return _runtime.LoadPrefab(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        {
            Logger.Warning(ex, "Failed to load prefab '{Path}'", path);
            _state.StatusMessage.Value = $"Prefab error: {ex.Message}";
            return null;
        }
    }

    private void ApplyProps(List<(LevelObject? Before, LevelObject? After)> plan, List<IUndoCommand> steps)
    {
        if (plan.Count == 0) return;
        var changes = new List<ObjectChange>(plan.Count);
        foreach (var (before, after) in plan)
        {
            if (after is null)
            {
                // What hangs on a removed prop stays, on its own.
                foreach (var child in ActiveLevel.Objects.FindAll(o => o.ParentId == before!.Id))
                {
                    var freed = child with { ParentId = null };
                    _runtime.UpdateObject(freed);
                    changes.Add(new ObjectChange(child.Id, child, freed, _runtime.IndexOf(child.Id)));
                }
                if (_runtime.RemoveObject(before!.Id, out var index) is { } removed)
                    changes.Add(new ObjectChange(removed.Id, removed, null, index));
                continue;
            }
            if (before is null) _runtime.AddObject(after);
            else _runtime.UpdateObject(after);
            changes.Add(new ObjectChange(after.Id, before, after, _runtime.IndexOf(after.Id)));
        }
        steps.Add(new ObjectsEditCommand(_runtime, "Move spline props", changes));
    }

    // Whether the edit changes what stamping the spline does to the terrain.
    private static bool ChangesStamp(LevelSpline before, LevelSpline after) =>
        before.Kind != after.Kind || before.Closed != after.Closed || before.Width != after.Width ||
        before.BlendWidth != after.BlendWidth || before.MaterialId != after.MaterialId ||
        before.BankMaterialId != after.BankMaterialId || before.ClearVegetation != after.ClearVegetation ||
        !RoadProfile.ShareGround(before.Road, after.Road) || after.Kind == SplineKind.River && before.ChannelDepth != after.ChannelDepth ||
        !before.Points.SequenceEqual(after.Points);

    private void ApplySplineProperties()
    {
        if (ActiveSpline() is not { } sp) return;
        var name = _state.ActiveSplineName.Peek.Trim();
        var updated = sp with
        {
            Name = name.Length > 0 ? name : sp.Name,
            Kind = _state.ActiveSplineKind.Peek,
            Road = _state.ActiveSplineKind.Peek is SplineKind.Road or SplineKind.Trail ? sp.Road : null,
            Closed = _state.ActiveSplineClosed.Peek,
            Width = (float)_state.ActiveSplineWidth.Peek,
            BlendWidth = (float)_state.ActiveSplineBlend.Peek,
            ClearVegetation = _state.ActiveSplineClearVeg.Peek,
            ChannelDepth = MathF.Max(0f, (float)_state.ActiveSplineChannelDepth.Peek),
            ScatterSpacing = (float)_state.ActiveSplineScatterSpacing.Peek,
            ScatterOffset = new Vector3((float)_state.ActiveSplineScatterOffsetX.Peek,
                (float)_state.ActiveSplineScatterOffsetY.Peek, (float)_state.ActiveSplineScatterOffsetZ.Peek),
            ScatterAlignTangent = _state.ActiveSplineAlignTangent.Peek
        };
        CommitSplineEdit(sp, updated);
    }

    private void StampActiveSpline()
    {
        if (ActiveSpline() is not { Points.Count: >= 2 } sp)
        {
            _state.StatusMessage.Value = "Spline needs at least 2 points to stamp";
            return;
        }
        ChangeStamp(sp, SplineStampPlace.Top, $"Stamp spline {sp.Name}");
        _state.StatusMessage.Value = sp.Kind == SplineKind.River && sp.ChannelDepth > 0f
            ? $"Carved river channel '{sp.Name}' ({sp.ChannelDepth:F1}m deep)"
            : $"Stamped '{sp.Name}' to terrain";
    }

    /// <summary>Takes the active spline's stamp back out of the terrain and keeps the spline.</summary>
    private void UnstampActiveSpline()
    {
        if (ActiveSpline() is not { Stamp: not null } sp) return;
        ChangeStamp(sp, SplineStampPlace.Remove, $"Unstamp spline {sp.Name}");
        _state.StatusMessage.Value = $"Took '{sp.Name}' out of the terrain";
    }

    private void ChangeStamp(LevelSpline spline, SplineStampPlace place, string description)
    {
        var steps = new List<IUndoCommand>();
        var touched = new List<Guid>();
        SplineLayers.Change(ActiveLevel, spline, spline, place, steps, touched: touched);
        FollowSplines(touched, steps);
        _undo.Push(new CompositeUndoCommand(description, steps));
        SyncSplineUi();
        SyncUndoAndChunksUi();
    }

    private void ScatterAlongActiveSpline()
    {
        if (ActiveSpline() is not { Points.Count: >= 2 } sp)
        {
            _state.StatusMessage.Value = "Spline needs at least 2 points";
            return;
        }
        var steps = new List<IUndoCommand>();
        if (_state.ActivePlacePrefab.Peek is { Length: > 0 } prefabPath)
        {
            if (TryLoadPrefab(prefabPath) is not { } prefab) return;
            ApplyPrefabs(SplinePrefabs.Scatter(_runtime.World, sp, prefabPath, prefab, ActiveLevel), steps);
        }
        else
        {
            var mesh = string.IsNullOrWhiteSpace(sp.ScatterMesh) ? _state.ActivePlaceMesh.Peek : sp.ScatterMesh;
            if (string.IsNullOrWhiteSpace(mesh))
            {
                _state.StatusMessage.Value = "Pick a model or a prefab to scatter first";
                return;
            }
            ApplyProps(SplineTool.Scatter(_runtime.World, sp, mesh, ActiveLevel.Objects), steps);
        }
        if (steps.Count > 0) _undo.Push(new CompositeUndoCommand($"Scatter along '{sp.Name}'", steps));
        SyncMarkersUi();
        SyncSelectionUi();
        SyncUndoAndChunksUi();
        var count = ActiveLevel.Objects.Count(o => o.SplineLink?.SplineId == sp.Id)
                    + ActiveLevel.PrefabInstances.Count(p => p.SplineLink?.SplineId == sp.Id);
        _state.StatusMessage.Value = $"'{sp.Name}' has {count} props, which follow it";
    }

    /// <summary>Picks what to scatter from the level's prefabs, then its models, without leaving the spline.</summary>
    private void ShowSplineModelMenu(object anchor)
    {
        var items = new List<MenuItemSpec>();
        foreach (var prefab in _runtime.DiscoverPrefabs()) Add(prefab, "");
        if (items.Count > 0) items.Add(MenuItemSpec.Separator);
        foreach (var mesh in _objects.DiscoverLevelMeshes(ActiveLevel)) Add("", mesh);
        if (items.Count == 0) items.Add(new MenuItemSpec("The level has no models or prefabs", Enabled: false));
        // ponytail: the menu doesn't scroll; the Assets tab has the rest.
        if (items.Count > 24) items.RemoveRange(24, items.Count - 24);
        ShowMenuBelow(anchor, items);

        void Add(string prefab, string mesh) => items.Add(new MenuItemSpec(EditorState.PlacedName(prefab, mesh), () =>
        {
            _state.ActivePlacePrefab.Value = prefab;
            _state.ActivePlaceMesh.Value = mesh;
        }));
    }

    // As many as the outliner lists. An imported map has tens of thousands, which its search and the view still reach.
    private const int MaxSplineRows = 200;

    private void SyncSplineRows()
    {
        var splines = ActiveLevel.Splines;
        var filter = splines.Count > MaxSplineRows ? _state.OutlinerFilter.Peek.Trim() : "";
        var rows = new List<SplineRow>(Math.Min(splines.Count, MaxSplineRows));
        foreach (var sp in splines)
        {
            var active = sp.Id == _activeSplineId;
            if (!active && (rows.Count >= MaxSplineRows || !sp.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))) continue;
            rows.Add(new SplineRow(sp.Id, sp.Name, sp.Kind.ToString(), sp.Points.Count, active));
        }
        _state.SplineRows.Value = rows;
        _state.SplineCount.Value = splines.Count;
    }

    // Beyond this many splines, only those near the camera are drawn as lines and can be clicked.
    private const int MaxFarSplines = 500;
    private const float SplineRange = SplineTool.SeenFrom;
    private readonly List<LevelSpline> _nearSplines = [];
    private LevelSpline[] _nearSplinesOf = [];
    private (Vector2 Min, Vector2 Max)[] _nearSplinesBoxes = [];
    private int _nearSplinesCount = -1;
    private Vector2 _nearSplinesTo;
    private Guid? _nearSplinesActive;

    private IReadOnlyList<LevelSpline> NearSplines()
    {
        var splines = ActiveLevel.Splines;
        if (splines.Count <= MaxFarSplines) return splines;
        var camera = CurrentView().Position.Xz;
        if (_nearSplinesOf.Length < splines.Count)
        {
            Array.Resize(ref _nearSplinesOf, splines.Count + splines.Count / 8);
            Array.Resize(ref _nearSplinesBoxes, _nearSplinesOf.Length);
        }
        var same = splines.Count == _nearSplinesCount && _activeSplineId == _nearSplinesActive &&
                   (camera - _nearSplinesTo).LengthSquared < 16f * 16f;
        for (var i = 0; i < splines.Count; i++)
        {
            var spline = splines[i];
            if (ReferenceEquals(spline, _nearSplinesOf[i])) continue;
            same = false;
            var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
            for (var p = 0; p < spline.Points.Count; p++)
            {
                var at = spline.Points[p].Position.Xz;
                (min, max) = (Vector2.ComponentMin(min, at), Vector2.ComponentMax(max, at));
            }
            (_nearSplinesOf[i], _nearSplinesBoxes[i]) = (spline, (min, max));
        }
        if (same) return _nearSplines;

        (_nearSplinesTo, _nearSplinesActive, _nearSplinesCount) = (camera, _activeSplineId, splines.Count);
        _nearSplines.Clear();
        for (var i = 0; i < splines.Count; i++)
        {
            var (min, max) = _nearSplinesBoxes[i];
            if ((Vector2.Clamp(camera, min, max) - camera).LengthSquared < SplineRange * SplineRange || splines[i].Id == _activeSplineId)
                _nearSplines.Add(splines[i]);
        }
        return _nearSplines;
    }

    private void SyncSplineUi()
    {
        var splines = ActiveLevel.Splines;
        if (_activeSplineId is { } aid && ActiveLevel.FindSpline(aid) is null)
            _activeSplineId = splines.Count > 0 ? splines[0].Id : null;

        SyncSplineRows();
        SyncJunctionUi();

        var active = ActiveSpline();
        _state.HasActiveSpline.Value = active is not null;
        if (active is null)
        {
            _state.PlacingRoadDetail.Value = null;
            _state.SelectedRoadDetail.Value = null;
            _state.HasSplinePoint.Value = false;
            return;
        }
        SyncRoadUi(active);
        _state.HasSplinePoint.Value = _selectedSplinePoint >= 0 && _selectedSplinePoint < active.Points.Count;
        SyncEndUi(active);
        if (_state.HasSplinePoint.Peek) _state.SplinePointHeight.Value = Math.Round(active.Points[_selectedSplinePoint].Position.Y, 2);

        _state.ActiveSplineName.Value = active.Name;
        _state.ActiveSplineKind.Value = active.Kind;
        _state.ActiveSplineClosed.Value = active.Closed;
        _state.ActiveSplineWidth.Value = active.Width;
        _state.ActiveSplineBlend.Value = active.BlendWidth;
        _state.ActiveSplineClearVeg.Value = active.ClearVegetation;
        _state.ActiveSplineChannelDepth.Value = Math.Round(active.ChannelDepth, 2);
        _state.ActiveSplineStamped.Value = active.Stamp is not null;
        _state.ActiveSplineMatName.Value = ActiveLevel.Materials[active.MaterialId]?.Name ?? $"ID {active.MaterialId}";
        _state.ActiveSplineBankMatName.Value = active.BankMaterialId is { } bm
            ? (ActiveLevel.Materials[bm]?.Name ?? $"ID {bm}")
            : "None";
        _state.ActiveSplineScatterSpacing.Value = active.ScatterSpacing;
        _state.ActiveSplineScatterOffsetX.Value = Math.Round(active.ScatterOffset.X, 3);
        _state.ActiveSplineScatterOffsetY.Value = Math.Round(active.ScatterOffset.Y, 3);
        _state.ActiveSplineScatterOffsetZ.Value = Math.Round(active.ScatterOffset.Z, 3);
        _state.ActiveSplineAlignTangent.Value = active.ScatterAlignTangent;
    }

    private void HandleSplinePress(Vector3 rayOrigin, Vector3 rayDir, bool shiftDown)
    {
        if (_state.EditsJunctions.Peek)
        {
            HandleJunctionPress();
            return;
        }
        if (_state.PlacingRoadDetail.Peek is not null && HandleRoadPress()) return;
        // From one end onto the other closes the loop.
        if (_state.ShowSplines.Peek && !shiftDown && ActiveSpline() is { Closed: false, Points.Count: >= 3 } open && ExtendsSpline(open) &&
            SplineTool.PickHandle([open], null, -1, rayOrigin, rayDir, 0.7f, out _, out var end, out _) &&
            end == (AtSplineStart(open) ? open.Points.Count - 1 : 0))
        {
            _selectedSplinePoint = -1;
            CommitSplineEdit(open, open with { Closed = true });
            return;
        }
        if (_state.ShowSplines.Peek && SplineTool.PickHandle(NearSplines(), _activeSplineId, _selectedSplinePoint,
                rayOrigin, rayDir, 0.7f, out var hitSpline, out var hitPoint, out var kind))
        {
            _activeSplineId = hitSpline;
            _selectedSplinePoint = hitPoint;
            _dragSplineHandle = kind;
            _splineDragLifts = shiftDown && kind == SplineHandleKind.Point;
            _draggingSpline = true;
            _splineHandleMoved = false;
            _splineDragRay = rayDir;
            _selectedRoadDetail = null;
            SyncSplineUi();
            return;
        }

        if (!_hasCursorHit) return;
        var sp = ActiveSpline();
        if (shiftDown && sp is { Points.Count: >= 2 })
        {
            var updated = SplineTool.InsertPointOnClosestSegment(sp, _cursorHit, out var inserted);
            _selectedRoadDetail = null;
            _selectedSplinePoint = inserted;
            CommitSplineEdit(sp, updated);
            return;
        }

        if (sp is null && SplineTool.SplineAt(NearSplines(), _cursorHit.Xz) is { } first)
        {
            _activeSplineId = first.Id;
            SyncSplineUi();
            return;
        }

        if (sp is null || ExtendsSpline(sp))
        {
            if (sp is null)
            {
                CreateNewSpline();
                sp = ActiveSpline()!;
            }
            _selectedRoadDetail = null;
            CommitSplineEdit(sp, Extended(sp, out _selectedSplinePoint));
            return;
        }

        if (HandleRoadPress()) return;
        _selectedRoadDetail = null;
        if (PickLane())
        {
            SyncSplineUi();
            return;
        }
        _selectedSplinePoint = -1;
        if (SplineTool.SplineAt(NearSplines(), _cursorHit.Xz) is { } under) _activeSplineId = under.Id;
        else ShowHud("Pick an end of the spline to extend it, or Shift+click to add a point to it", 3f);
        SyncSplineUi();
    }

    // Clicks add points to a spline that was just started or while one of its ends is selected.
    private bool ExtendsSpline(LevelSpline spline) =>
        spline.Points.Count < 2 || !spline.Closed && (_selectedSplinePoint == 0 || _selectedSplinePoint == spline.Points.Count - 1);

    // To the place under the cursor, or onto the lane of a road there.
    private LevelSpline Extended(LevelSpline spline, out int added)
    {
        var atStart = AtSplineStart(spline);
        var extended = SplineTool.Extend(RoadAlignment.Release(spline, atStart), atStart, _cursorHit, out added);
        // The first point couldn't tell which way the road would go.
        return AttachEnds(extended, atStart || extended.Points.Count == 2, !atStart);
    }

    private bool AtSplineStart(LevelSpline spline) => _selectedSplinePoint == 0 && spline.Points.Count >= 2;

    /// <summary>The active spline as a click under the cursor would extend it, or null when it wouldn't.</summary>
    private LevelSpline? NextSplinePoint(out int segment)
    {
        segment = 0;
        if (_state.Tool.Peek != EditorTool.Spline || _state.EditsJunctions.Peek || !_hasCursorHit || _draggingSpline || _rmbCaptured || _state.PlacingRoadDetail.Peek is not null ||
            _lastPointer.IsButtonDown(MouseButton.Left) || IsShiftDown(_modifiers) ||
            ActiveSpline() is not { Points.Count: > 0 } sp || !ExtendsSpline(sp)) return null;
        var extended = Extended(sp, out var added);
        segment = Math.Min(added, extended.Points.Count - 2);
        return extended;
    }

    private void ShowSplineMeasure(LevelSpline spline, int segment)
    {
        var (length, slope) = SplineTool.MeasureSegment(spline, segment);
        ShowHud(string.Create(CultureInfo.InvariantCulture, $"{length:F0} m, up to {slope * 100f:F0}% steep"));
    }

    private void HandleSplineDrag(Vector2 pointer, Vector3 rayOrigin, Vector3 rayDir)
    {
        // A click only picks the handle.
        if (!_splineHandleMoved && (pointer - _pressPosition).Length <= ClickSlopPixels) return;
        if (!_hasCursorHit && !_splineDragLifts || rayDir == _splineDragRay || ActiveSpline() is not { } sp) return;
        if (_selectedSplinePoint < 0 || _selectedSplinePoint >= sp.Points.Count) return;
        _splineHandleMoved = true;
        _splineDragRay = rayDir;

        // The ground as the drag found it: a road being dragged would lift the point that shapes it, a bit every step.
        var start = TakeBackSplineEdit(sp);
        sp = start;
        var pts = new List<LevelSplinePoint>(sp.Points);
        var cur = pts[_selectedSplinePoint];
        if (_splineDragLifts)
        {
            var by = (_pressPosition.Y - pointer.Y) * CurrentView().WorldPerPixel(cur.Position);
            var height = Math.Clamp(cur.Position.Y + by, ActiveLevel.HeightRange.Min, ActiveLevel.HeightRange.Max);
            pts[_selectedSplinePoint] = cur with { Position = cur.Position with { Y = height } };
        }
        else if (EditorCamera.RayMarchTerrain(_runtime.World, rayOrigin, rayDir, out var hit))
        {
            var (tangentIn, tangentOut) = LevelSplineMath.Tangents(sp, _selectedSplinePoint);
            var tangent = (hit - cur.Position) with { Y = 0f };
            // The other side stays in line, so that the road doesn't kink, unless Ctrl is held.
            var turn = tangent.LengthSquared > 1e-4f && !IsControlDown(_modifiers) ? -Vector3.Normalize(tangent) : (Vector3?)null;
            pts[_selectedSplinePoint] = _dragSplineHandle switch
            {
                SplineHandleKind.TangentIn => cur with { TangentIn = tangent, TangentOut = turn * tangentOut.Length ?? tangentOut },
                SplineHandleKind.TangentOut => cur with { TangentOut = tangent, TangentIn = turn * tangentIn.Length ?? tangentIn },
                _ => cur with { Position = hit }
            };
        }
        sp = sp with { Points = pts };
        if (_dragSplineHandle == SplineHandleKind.Point && !_splineDragLifts)
            sp = AttachEnds(sp, _selectedSplinePoint == 0, _selectedSplinePoint == pts.Count - 1);
        PushSplineEdit(start, sp);
        if (_endRoad is { } on && _state.EndLane.Peek >= 0) ShowHud($"On lane {_state.EndLane.Peek + 1} of {on.Spline.Name}. Hold Ctrl to place it freely");
        else if (pts.Count >= 2) ShowSplineMeasure(ActiveSpline() ?? sp, Math.Min(_selectedSplinePoint, LevelSplineMath.SegmentCount(sp) - 1));
    }

    private void EditSplinePoint(Func<LevelSplinePoint, LevelSplinePoint> edit)
    {
        if (ActiveSpline() is not { } sp || _selectedSplinePoint < 0 || _selectedSplinePoint >= sp.Points.Count) return;
        var points = sp.Points.ToArray();
        points[_selectedSplinePoint] = edit(points[_selectedSplinePoint]);
        if (points[_selectedSplinePoint] == sp.Points[_selectedSplinePoint]) return;
        CommitSplineEdit(sp, sp with { Points = points });
    }

    private bool DropSplinePointToGround()
    {
        if (_state.Tool.Peek != EditorTool.Spline || _selectedSplinePoint < 0) return false;
        EditSplinePoint(point => point with
        {
            Position = point.Position with { Y = _runtime.World.HeightWithoutSplines(point.Position.X, point.Position.Z) }
        });
        return true;
    }

    private bool DeleteSelectedSplinePoint()
    {
        if (_state.Tool.Peek != EditorTool.Spline || ActiveSpline() is not { } sp) return false;
        if (_selectedSplinePoint < 0 || _selectedSplinePoint >= sp.Points.Count) return false;
        var rest = IsAtRoadEnd(sp, out var atStart) ? RoadAlignment.Release(sp, atStart) : sp;
        var pts = new List<LevelSplinePoint>(rest.Points);
        pts.RemoveAt(_selectedSplinePoint);
        _selectedSplinePoint = Math.Min(_selectedSplinePoint, pts.Count - 1);
        CommitSplineEdit(sp, rest with { Points = pts });
        return true;
    }

    // ---- Prop Scatter Palette ----

    private void AddActiveMeshToScatterPalette()
    {
        var mesh = _state.ActivePlaceMesh.Peek;
        if (string.IsNullOrWhiteSpace(mesh))
        {
            _state.StatusMessage.Value = "Select a model in the Models tab first";
            return;
        }
        if (_scatterPalette.Any(e => string.Equals(e.Mesh, mesh, StringComparison.Ordinal))) return;
        _scatterPalette.Add(new ScatterPaletteEntry { Mesh = mesh });
        SyncScatterUi();
        _state.StatusMessage.Value = $"Added '{Path.GetFileNameWithoutExtension(mesh)}' to scatter palette";
    }

    private void RemoveMeshFromScatterPalette(string mesh)
    {
        _scatterPalette.RemoveAll(e => string.Equals(e.Mesh, mesh, StringComparison.Ordinal));
        SyncScatterUi();
    }

    private void SyncScatterUi()
    {
        var rows = new List<ScatterEntryRow>(_scatterPalette.Count);
        foreach (var e in _scatterPalette)
            rows.Add(new ScatterEntryRow(e.Mesh, Path.GetFileNameWithoutExtension(e.Mesh).Split('.')[0], e.Weight));
        _state.ScatterEntries.Value = rows;
    }

    // ---- Eyedropper ----

    private void RunTerrainEyedropper()
    {
        if (!_hasCursorHit) return;
        var tool = _state.Tool.Peek;
        if (tool == EditorTool.Sculpt)
        {
            var h = Math.Round(_cursorHit.Y, 2);
            _state.BrushTargetHeight.Value = h;
            ShowHud(string.Create(CultureInfo.InvariantCulture, $"Sampled height {h:F2} m"));
        }
        else if (tool == EditorTool.Paint)
        {
            var surf = _runtime.QuerySurface(_cursorHit.X, _cursorHit.Z);
            if (ActiveLevel.Materials[surf.MaterialId] is { Paintable: true } mat)
            {
                _state.SelectedMaterialId.Value = mat.Id;
                _state.SyncSelectedMaterialSliders(ActiveLevel);
                ShowHud($"Sampled material: {mat.Name}");
            }
        }
    }
}
