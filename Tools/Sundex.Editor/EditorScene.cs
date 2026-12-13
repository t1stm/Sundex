using System.Globalization;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Components;
using Sundex.Components.Abstractions;
using Sundex.Components.FileSelector;
using Sundex.Components.Panels;
using Sundex.Editor.Markup;
using Sundex.Engine;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Textures;
using Sundex.Engine.Scenes;
using Sundex.Engine.Scenes.Arguments;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Markup;
using Sundex.Render3D;

namespace Sundex.Editor;

/// <summary>Live 3D level editor scene: sculpts terrain, paints materials, places/edits objects, and saves level folders.</summary>
public sealed class EditorScene(GameRuntime runtime, string? initialLevelPath = null) : Scene(runtime)
{
    private readonly ReferenceRenderer3D _renderer = LandscapeRenderer.Create(runtime.Device);
    private readonly PerspectiveCamera _camera = new(Vector3.Zero, (1, 1));
    private readonly EditorCamera _editorCamera = new();
    private readonly DayNight _dayNight = new() { DayLengthMinutes = 0f };
    private readonly TerrainBrush _brush = new();
    private readonly UndoStack _undo = new();
    private readonly EditorState _state = new();
    private readonly ObjectManager _objects = new();

    private World _world = null!;
    private Level _level = null!;
    private Scene3DData _data = null!;
    private GPUTexture? _frame;

    private UICamera _uiCamera = null!;
    private UIContext _ui = null!;
    private Panel _overlay = null!;
    private UIElement? _middleRow;
    private UIElement? _viewportHole;

    private KeyboardInput _keys;
    private PointerInput _lastPointer;
    private bool _rmbCaptured;
    private bool _skipFirstDelta;
    private bool _lmbStrokeActive;
    private int _selectedObjectIndex = -1;
    private bool _draggingObject;
    private LevelObject? _dragStartObject;
    private bool _hasCursorHit;
    private Vector3 _cursorHit;
    private double _fpsTimer;
    private int _fpsFrames;

    public Level ActiveLevel => _level;
    public World ActiveWorld => _world;
    public ObjectManager Objects => _objects;
    public ReferenceRenderer3D Renderer => _renderer;
    public Scene3DData SceneData => _data;

    public override void Initialize(InitArguments initArguments)
    {
        _renderer.Logger = Logger;

        if (!string.IsNullOrWhiteSpace(initialLevelPath) && Directory.Exists(initialLevelPath))
        {
            try
            {
                _level = LevelFile.Load(initialLevelPath);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to open initial level '{Path}', falling back to default Forest level", initialLevelPath);
                _level = CreateDefaultForestLevel();
            }
        }
        else
        {
            _level = CreateDefaultForestLevel();
        }

        _world = new World(_level, VistaFeatures.All);
        _data = _world.CreateSceneData(Runtime.Device, Runtime.AssetProvider.ShaderPool, grass: true);
        _objects.ReloadLevelObjects(Runtime.Device, _data, _renderer, _level);
        ApplyEnvironmentFromLevel();
        _editorCamera.JumpToSpawn(_level.Spawn, _world);
        _editorCamera.ApplyTo(_camera);

        WireStateCallbacks();
        BuildOverlay(Runtime.ClientSize, Runtime.FramebufferSize);
        SyncAllUiState();
    }

    private static Level CreateDefaultForestLevel()
    {
        var probe = new World(1337);
        return new Level
        {
            Name = "Forest spawn",
            Generator = LevelGenerator.Forest,
            Seed = 1337,
            Spawn = new LevelSpawn(probe.SpawnPosition, -90f, 0f),
            Environment = new LevelEnvironment(Seasons.Summer, 16.83f, 2027, WeatherMode.Auto)
        };
    }

    private void WireStateCallbacks()
    {
        _state.OnNewLevel = () => GuardUnsaved("create a new level", () =>
            EditorDialogs.ShowNewLevelDialog(_ui, _overlay, SwitchLevel));

        _state.OnOpenLevel = () => GuardUnsaved("open another level", () =>
            EditorDialogs.ShowFolderOpen(_ui, _overlay, _level.FolderPath, OpenLevelFromFolder));

        _state.OnSaveLevel = SaveCurrentLevel;

        _state.OnBakeLevel = BakeCurrentLevel;

        _state.OnUndo = () =>
        {
            if (_undo.Undo())
            {
                _state.StatusMessage.Value = "Undone";
                SyncUndoAndChunksUi();
            }
        };

        _state.OnRedo = () =>
        {
            if (_undo.Redo())
            {
                _state.StatusMessage.Value = "Redone";
                SyncUndoAndChunksUi();
            }
        };

        _state.OnSelectMaterial = id =>
        {
            _state.SelectedMaterialId.Value = id;
            _state.SyncSelectedMaterialSliders(_level);
            if (_state.Tool.Peek == EditorTool.Select)
                _state.Tool.Value = EditorTool.Paint;
        };

        _state.OnAddMaterialVariant = () =>
        {
            var template = _level.Materials[_state.SelectedMaterialId.Peek]
                           ?? _level.Materials[SurfaceMaterialTable.BuiltInDirt]!;
            try
            {
                var added = _level.Materials.AddVariant(template);
                _level.NotifyMaterialChanged(affectsVegetation: false);
                _undo.MarkDirty();
                _state.SelectedMaterialId.Value = added.Id;
                _state.SyncMaterialsFromLevel(_level);
                _state.StatusMessage.Value = $"Added material '{added.Name}' (ID {added.Id})";
            }
            catch (InvalidOperationException ex)
            {
                _state.StatusMessage.Value = ex.Message;
            }
        };

        _state.OnMaterialSlidersChanged = ApplyMaterialSliders;

        _state.OnEnvironmentChanged = () =>
        {
            var env = _level.Environment with
            {
                Time = (float)_state.TimeOfDay.Peek,
                Season = Seasons.Wrap((float)_state.Season.Peek)
            };
            _level.Environment = env;
            ApplyEnvironmentFromLevel();
            _undo.MarkDirty();
        };

        _state.OnCycleWeather = () =>
        {
            var next = (WeatherMode)(((int)_level.Environment.Weather + 1) % 6);
            _level.Environment = _level.Environment with { Weather = next };
            _state.WeatherLabel.Value = next.ToString();
            ApplyEnvironmentFromLevel();
            _undo.MarkDirty();
        };

        _state.OnImportModel = () =>
            EditorDialogs.ShowModelOpen(_ui, _overlay, _level.FolderPath, path => ImportModelFile(path));

        _state.OnSelectPlaceMesh = mesh =>
        {
            _state.ActivePlaceMesh.Value = mesh;
            _state.Tool.Value = EditorTool.Place;
        };

        _state.OnSelectedObjectTransformChanged = ApplySelectedObjectInspector;
        _state.OnDeleteSelectedObject = DeleteSelectedObject;
    }

    private void ApplyMaterialSliders()
    {
        var id = _state.SelectedMaterialId.Peek;
        if (_level.Materials[id] is not { } current) return;

        var newGrass = (float)_state.MatGrass.Peek;
        var newTrees = (float)_state.MatTrees.Peek;
        var vegChanged = MathF.Abs(newGrass - current.Grass) > 1e-4f || MathF.Abs(newTrees - current.Trees) > 1e-4f;

        var updated = current with
        {
            Low = new Vector3((float)_state.MatLowR.Peek, (float)_state.MatLowG.Peek, (float)_state.MatLowB.Peek),
            High = new Vector3((float)_state.MatHighR.Peek, (float)_state.MatHighG.Peek, (float)_state.MatHighB.Peek),
            Grass = newGrass,
            Trees = newTrees,
            Snow = (float)_state.MatSnow.Peek,
            Roughness = (float)_state.MatRoughness.Peek
        };
        _level.Materials.Set(updated);
        _level.NotifyMaterialChanged(affectsVegetation: vegChanged, affectsBark: updated.IsBark);
        _undo.MarkDirty();
    }

    private void ApplyEnvironmentFromLevel()
    {
        _world.Season = _level.Environment.Season;
        _world.Weather = _level.Environment.Weather;
        _dayNight.TimeOfDay = _level.Environment.Time;
        _dayNight.Year = _level.Environment.Year;
        _dayNight.MoonAge = Ephemeris.MoonAgeOn(Ephemeris.Day(_dayNight.Year, _world.Season, _dayNight.TimeOfDay));
        _dayNight.Update(0f, 0f, _world, _data.Lights, _renderer.Atmosphere);
        _data.Lights.AmbientGround = Seasons.AmbientGroundColor(_world.Season);
    }

    public void SwitchLevel(Level level)
    {
        _level = level;
        _world.SetLevel(level);
        _undo.Clear();
        SelectObject(-1);
        _objects.ReloadLevelObjects(Runtime.Device, _data, _renderer, _level);
        ApplyEnvironmentFromLevel();
        _editorCamera.JumpToSpawn(level.Spawn, _world);
        _editorCamera.ApplyTo(_camera);
        _renderer.ResetTemporalHistory();
        SyncAllUiState();
        _state.StatusMessage.Value = $"Loaded '{level.Name}'";
    }

    public void OpenLevelFromFolder(string folderPath)
    {
        try
        {
            var loaded = LevelFile.Load(folderPath);
            SwitchLevel(loaded);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to open level from '{Path}'", folderPath);
            MessageDialog.Show(_ui, _overlay, "Failed to open level", ex.Message);
        }
    }

    public void SaveCurrentLevel()
    {
        if (string.IsNullOrWhiteSpace(_level.FolderPath))
        {
            var safeName = SanitizeFolderName(_level.Name);
            EditorDialogs.ShowFolderSave(_ui, _overlay, safeName, Environment.CurrentDirectory, path =>
            {
                SaveToFolder(path);
            });
            return;
        }
        SaveToFolder(_level.FolderPath);
    }

    private void SaveToFolder(string folderPath)
    {
        try
        {
            Directory.CreateDirectory(folderPath);
            _objects.CopyStagedAssetsTo(folderPath);
            LevelFile.Save(_level, folderPath);
            _undo.MarkSaved();
            _state.StatusMessage.Value = $"Saved to {Path.GetFileName(folderPath)}";
            SyncUndoAndChunksUi();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to save level to '{Path}'", folderPath);
            MessageDialog.Show(_ui, _overlay, "Save failed", ex.Message);
        }
    }

    private void BakeCurrentLevel()
    {
        if (_level.Bounds is not { } bounds || _level.Generator != LevelGenerator.Forest) return;
        try
        {
            var baked = Level.BakeFixedToFlat(_world, bounds, _level.Name, _level.Outside);
            baked.FolderPath = _level.FolderPath;
            foreach (var mat in _level.Materials.CustomMaterials)
                baked.Materials.Set(mat);
            foreach (var obj in _level.Objects)
                baked.Objects.Add(obj);
            SwitchLevel(baked);
            _undo.MarkDirty();
            _state.StatusMessage.Value = $"Baked {baked.ChunkCount} chunks onto flat base";
        }
        catch (Exception ex)
        {
            MessageDialog.Show(_ui, _overlay, "Bake failed", ex.Message);
        }
    }

    public void ImportModelFile(string sourcePath, Action<string>? onImported = null)
    {
        _state.StatusMessage.Value = $"Cooking {Path.GetFileName(sourcePath)}...";
        _objects.ImportModelAsync(
            sourcePath,
            _level,
            relPath =>
            {
                try
                {
                    _objects.LoadOrReuseAsset(Runtime.Device, _data, _level, relPath);
                    RefreshLevelMeshesUi();
                    _state.ActivePlaceMesh.Value = relPath;
                    _state.Tool.Value = EditorTool.Place;
                    _state.StatusMessage.Value = $"Imported {Path.GetFileNameWithoutExtension(relPath)}";
                    onImported?.Invoke(relPath);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "Failed to load cooked model '{Path}'", relPath);
                    MessageDialog.Show(_ui, _overlay, "Import failed", ex.Message);
                }
            },
            ex =>
            {
                Logger.Error(ex, "Failed to cook model '{Path}'", sourcePath);
                MessageDialog.Show(_ui, _overlay, "Cook failed", ex.Message);
            });
    }

    private void SelectObject(int index)
    {
        _selectedObjectIndex = index >= 0 && index < _objects.Objects.Count ? index : -1;
        _state.SyncSelectedObject(_selectedObjectIndex >= 0 ? _objects.Objects[_selectedObjectIndex].Data : null);
    }

    private void PlaceActiveMeshAt(Vector3 worldPos)
    {
        var relMesh = _state.ActivePlaceMesh.Peek;
        if (string.IsNullOrWhiteSpace(relMesh)) return;
        var obj = new LevelObject
        {
            Name = Path.GetFileNameWithoutExtension(relMesh),
            Mesh = relMesh,
            Position = worldPos,
            Rotation = Vector3.Zero,
            Scale = 1f
        };
        var idx = _objects.SpawnObject(Runtime.Device, _data, _renderer, _level, obj);
        SelectObject(idx);
        _undo.Push(new ActionUndoCommand(
            $"Place {obj.Name}",
            () =>
            {
                var cur = _level.Objects.IndexOf(obj);
                if (cur >= 0) _objects.RemoveObject(_data, _renderer, _level, cur);
                SelectObject(-1);
            },
            () =>
            {
                var i = _objects.SpawnObject(Runtime.Device, _data, _renderer, _level, obj);
                SelectObject(i);
            }));
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Placed {obj.Name}";
    }

    private void ApplySelectedObjectInspector()
    {
        if (_selectedObjectIndex < 0 || _selectedObjectIndex >= _objects.Objects.Count) return;
        var cur = _objects.Objects[_selectedObjectIndex].Data;
        var updated = cur with
        {
            Position = new Vector3(
                (float)(_state.ObjPosX.Peek ?? cur.Position.X),
                (float)(_state.ObjPosY.Peek ?? cur.Position.Y),
                (float)(_state.ObjPosZ.Peek ?? cur.Position.Z)),
            Rotation = new Vector3(
                (float)(_state.ObjRotX.Peek ?? cur.Rotation.X),
                (float)(_state.ObjRotY.Peek ?? cur.Rotation.Y),
                (float)(_state.ObjRotZ.Peek ?? cur.Rotation.Z)),
            Scale = MathF.Max(0.05f, (float)(_state.ObjScale.Peek ?? cur.Scale))
        };
        _objects.UpdateTransform(_data, _renderer, _level, _selectedObjectIndex, updated);
        _undo.MarkDirty();
        SyncUndoAndChunksUi();
    }

    private void DeleteSelectedObject()
    {
        if (_selectedObjectIndex < 0 || _selectedObjectIndex >= _objects.Objects.Count) return;
        var removedIdx = _selectedObjectIndex;
        if (_objects.RemoveObject(_data, _renderer, _level, removedIdx) is not { } removed) return;
        SelectObject(-1);
        _undo.Push(new ActionUndoCommand(
            $"Delete {removed.Name}",
            () =>
            {
                var i = _objects.SpawnObject(Runtime.Device, _data, _renderer, _level, removed);
                SelectObject(i);
            },
            () =>
            {
                var cur = _level.Objects.IndexOf(removed);
                if (cur >= 0) _objects.RemoveObject(_data, _renderer, _level, cur);
                SelectObject(-1);
            }));
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Deleted {removed.Name}";
    }

    private void RefreshLevelMeshesUi()
    {
        var meshes = _objects.DiscoverLevelMeshes(_level);
        _state.LevelMeshes.Value = meshes;
        if (string.IsNullOrWhiteSpace(_state.ActivePlaceMesh.Peek) && meshes.Count > 0)
            _state.ActivePlaceMesh.Value = meshes[0];
    }

    private void GuardUnsaved(string actionLabel, Action proceed)
    {
        if (_undo.IsDirty)
            EditorDialogs.ShowUnsavedConfirm(_ui, _overlay, actionLabel, proceed);
        else
            proceed();
    }

    private void SyncAllUiState()
    {
        _state.LevelTitle.Value = _level.Name;
        _state.CanBake.Value = _level.Bounds.HasValue && _level.Generator == LevelGenerator.Forest;
        _state.SyncMaterialsFromLevel(_level);
        _state.SyncEnvironmentFromLevel(_level);
        RefreshLevelMeshesUi();
        SyncUndoAndChunksUi();
    }

    private void SyncUndoAndChunksUi()
    {
        _state.CanUndo.Value = _undo.CanUndo;
        _state.CanRedo.Value = _undo.CanRedo;
        var dirtyMark = _undo.IsDirty ? " *" : "";
        _state.LevelTitle.Value = _level.Name + dirtyMark;
        _state.ChunksText.Value = string.Create(CultureInfo.InvariantCulture,
            $"{_level.ChunkCount:N0} of {Level.MaxChunks:N0} chunks");
    }

    private void BuildOverlay(Vector2i clientSize, Vector2i framebufferSize)
    {
        _uiCamera = new UICamera(Vector3.Zero, clientSize);
        _ui = new UIContext { Camera = _uiCamera };
        _overlay = (Panel)new EditorOverlay(new SundexContext<EditorState>(_ui, _state)).Create();
        _overlay.DrawTo(_ui);
        _middleRow = FindById(_overlay, "middle-row");
        _viewportHole = FindById(_overlay, "viewport-hole");
        ResizeUi(clientSize, framebufferSize);
    }

    private void ResizeUi(Vector2i clientSize, Vector2i framebufferSize)
    {
        if (clientSize.X <= 0 || clientSize.Y <= 0) return;
        _uiCamera.Viewport = clientSize;
        _uiCamera.UpdateMatrix();
        _ui.PixelScale = new Vector2((float)framebufferSize.X / clientSize.X, (float)framebufferSize.Y / clientSize.Y);
        _overlay.InvalidateMeasure();
    }

    private bool HasOpenModal()
    {
        foreach (var child in _overlay.Children)
            if (child is ModalLayer) return true;
        return false;
    }

    private bool IsPointerOverUi(float x, float y)
    {
        var hit = _overlay.HitTest(x, y);
        return hit is not null
               && !ReferenceEquals(hit, _overlay)
               && !ReferenceEquals(hit, _middleRow)
               && !ReferenceEquals(hit, _viewportHole);
    }

    public override void Update(UpdateArguments updateArgs)
    {
        _objects.DrainMainThreadQueue();
        var dt = (float)updateArgs.Delta;
        var uiBlockingKeys = HasOpenModal() || _ui.FocusedElement is not null;
        if (!uiBlockingKeys && (_rmbCaptured || !_lastPointer.IsButtonDown(MouseButton.Left)))
        {
            _editorCamera.Update(_keys, dt);
        }
        _editorCamera.ApplyTo(_camera);

        // Apply active terrain brush stroke on LMB hold.
        if (_lmbStrokeActive && _hasCursorHit)
        {
            var tool = _state.Tool.Peek;
            var radius = (float)_state.BrushRadius.Peek;
            var strength = (float)_state.BrushStrength.Peek;
            if (tool == EditorTool.Sculpt)
                _brush.ApplySculpt(_world, _level, _cursorHit.Xz, radius, strength, _state.SculptMode.Peek, dt);
            else if (tool == EditorTool.Paint)
                _brush.ApplyPaint(_level, _cursorHit.Xz, radius, strength, _state.SelectedMaterialId.Peek, dt);

            _brush.FlushFrame(_level);
            if (_brush.HitChunkLimit)
                _state.StatusMessage.Value = $"Chunk limit reached ({Level.MaxChunks:N0} chunks)";
            SyncUndoAndChunksUi();
        }

        _dayNight.Update(dt, 0f, _world, _data.Lights, _renderer.Atmosphere);
        _data.Lights.AmbientGround = Seasons.AmbientGroundColor(_world.Season);
        _keys = default;

        // Update brush ground ring in terrain_forward.
        if (_world.GpuTerrain is { } terrain)
        {
            var showRing = _hasCursorHit && !_rmbCaptured && !HasOpenModal()
                           && _state.Tool.Peek is EditorTool.Sculpt or EditorTool.Paint;
            terrain.BrushParams = showRing
                ? new Vector4(_cursorHit.X, _cursorHit.Z, (float)_state.BrushRadius.Peek,
                    _state.Tool.Peek == EditorTool.Paint ? 1f : 0f)
                : Vector4.Zero;
        }

        // FPS counter
        _fpsTimer += updateArgs.Delta;
        _fpsFrames++;
        if (_fpsTimer >= 0.25)
        {
            _state.FpsText.Value = $"{_fpsFrames / _fpsTimer:F0} fps";
            _fpsTimer = 0;
            _fpsFrames = 0;
        }
        _overlay.Layout();
    }

    public override void RenderOffscreen(RenderArguments renderArgs)
    {
        var size = Runtime.FramebufferSize;
        if (size.X <= 0 || size.Y <= 0) return;

        if (_frame is null || _frame.Width != size.X || _frame.Height != size.Y)
        {
            _frame?.Dispose();
            _frame = new GPUTexture
            {
                Width = size.X,
                Height = size.Y,
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            _camera.Viewport = size;
            _camera.UpdateMatrix();
        }

        _world.BeginVistaFrame(VistaFeatures.All, _camera.Position);
        var baseAltitude = _world.ValleyBaselineAt(_camera.Position.Xz);
        _renderer.Atmosphere.ValleyHaze = (_world.FrameFeatures & VistaFeatures.ValleyHaze) != 0
            ? new Vector4(0.00052f, 1f / 28f, baseAltitude, 0.44f) : Vector4.Zero;

        _data.SunShadowHeight = _data.Lights.SunIntensity > 0f
            ? _world.GpuTerrain?.GetSunShadowHeight(_camera.Position.Xz, -_data.Lights.SunDirection)
            : null;
        _renderer.RenderFrame(renderArgs.Commands, _data, _camera, size.X, size.Y, (float)renderArgs.Delta, _frame);
    }

    public override void Render(RenderArguments renderArgs)
    {
        if (_frame is not null) renderArgs.Commands.CopyToTarget(_frame);
        _ui.Render(renderArgs.Commands);
    }

    public override void Keyboard(KeyboardInput state) => _keys = state;

    public override void Mouse(PointerInput mouseState, KeyboardInput keyboardState)
    {
        _lastPointer = mouseState;
        var host = Runtime.Host;

        if (_rmbCaptured)
        {
            if (_skipFirstDelta)
            {
                _skipFirstDelta = false;
            }
            else
            {
                _editorCamera.Look(mouseState.Delta);
            }

            if (!mouseState.IsButtonDown(MouseButton.Right))
            {
                _rmbCaptured = false;
                host.CursorCaptured = false;
            }
            return;
        }

        var overUi = IsPointerOverUi(mouseState.X, mouseState.Y);
        _ui.UpdatePointer(
            _overlay,
            mouseState.X,
            mouseState.Y,
            mouseState.IsButtonDown(MouseButton.Left),
            mouseState.IsButtonPressed(MouseButton.Left),
            mouseState.IsButtonReleased(MouseButton.Left),
            mouseState.ScrollDelta,
            mouseState.IsButtonDown(MouseButton.Right));

        // RMB started off UI enters look mode.
        if (mouseState.IsButtonPressed(MouseButton.Right) && !overUi && !HasOpenModal())
        {
            _rmbCaptured = true;
            _skipFirstDelta = true;
            host.CursorCaptured = true;
            return;
        }

        // Raymarch cursor against terrain when over viewport.
        var (rayOrigin, rayDir) = _editorCamera.BuildPickRay(new Vector2(mouseState.X, mouseState.Y), Runtime.ClientSize, _camera);
        if (!overUi && !HasOpenModal())
        {
            _hasCursorHit = EditorCamera.RayMarchTerrain(_world, rayOrigin, rayDir, 600f, out _cursorHit);
            if (_hasCursorHit)
            {
                var surf = _world.SurfaceAt(_cursorHit.X, _cursorHit.Z);
                _state.CursorCoordsText.Value = string.Create(CultureInfo.InvariantCulture,
                    $"x {_cursorHit.X:F1}   z {_cursorHit.Z:F1}   h {_cursorHit.Y:F1} m   {surf}");
            }
        }
        else
        {
            _hasCursorHit = false;
        }

        // LMB actions by active tool.
        var tool = _state.Tool.Peek;
        if (mouseState.IsButtonPressed(MouseButton.Left) && !overUi && !HasOpenModal())
        {
            if (tool is EditorTool.Sculpt or EditorTool.Paint && _hasCursorHit)
            {
                var desc = tool == EditorTool.Sculpt ? $"Sculpt ({_state.SculptMode.Peek})" : "Paint material";
                _brush.BeginStroke(desc, _cursorHit.Y);
                _lmbStrokeActive = true;
            }
            else if (tool == EditorTool.Place && _hasCursorHit)
            {
                PlaceActiveMeshAt(_cursorHit);
            }
            else if (tool == EditorTool.Select)
            {
                if (_objects.PickObject(rayOrigin, rayDir, out var hitIdx, out _))
                {
                    SelectObject(hitIdx);
                    _draggingObject = true;
                    _dragStartObject = _objects.Objects[hitIdx].Data;
                }
                else
                {
                    SelectObject(-1);
                }
            }
        }

        if (_draggingObject && _selectedObjectIndex >= 0 && _hasCursorHit && mouseState.IsButtonDown(MouseButton.Left))
        {
            var cur = _objects.Objects[_selectedObjectIndex].Data;
            if ((cur.Position - _cursorHit).LengthSquared > 1e-4f)
            {
                var moved = cur with { Position = _cursorHit };
                _objects.UpdateTransform(_data, _renderer, _level, _selectedObjectIndex, moved);
                _state.SyncSelectedObject(moved);
            }
        }

        if (_draggingObject && (!mouseState.IsButtonDown(MouseButton.Left) || mouseState.IsButtonReleased(MouseButton.Left)))
        {
            _draggingObject = false;
            if (_dragStartObject is { } before && _selectedObjectIndex >= 0 && _selectedObjectIndex < _objects.Objects.Count)
            {
                var after = _objects.Objects[_selectedObjectIndex].Data;
                if (after != before)
                {
                    var idx = _selectedObjectIndex;
                    _undo.Push(new ActionUndoCommand(
                        $"Move {after.Name}",
                        () =>
                        {
                            if (idx < _objects.Objects.Count)
                            {
                                _objects.UpdateTransform(_data, _renderer, _level, idx, before);
                                SelectObject(idx);
                            }
                        },
                        () =>
                        {
                            if (idx < _objects.Objects.Count)
                            {
                                _objects.UpdateTransform(_data, _renderer, _level, idx, after);
                                SelectObject(idx);
                            }
                        }));
                    SyncUndoAndChunksUi();
                }
            }
            _dragStartObject = null;
        }

        if (_lmbStrokeActive && (!mouseState.IsButtonDown(MouseButton.Left) || mouseState.IsButtonReleased(MouseButton.Left)))
        {
            _lmbStrokeActive = false;
            if (_brush.EndStroke(_level) is { } cmd)
            {
                _undo.Push(cmd);
                SyncUndoAndChunksUi();
            }
        }
    }

    public override void KeyDown(KeyboardKeyEventArgs args)
    {
        if (_ui.DispatchKeyDown(args)) return;

        // Forward keys to open FileSelection / ModalLayer before editor shortcuts.
        foreach (var child in _overlay.Children)
        {
            if (child is ModalLayer modal)
            {
                if (args.Key == Keys.Escape)
                {
                    _overlay.RemoveChild(modal);
                    return;
                }
                foreach (var inner in modal.Children)
                    if (inner.HandleKeyDown(args)) return;
                return;
            }
        }

        if (args.Control && !args.IsRepeat)
        {
            if (args.Key == Keys.Z) { _state.OnUndo?.Invoke(); return; }
            if (args.Key == Keys.Y) { _state.OnRedo?.Invoke(); return; }
            if (args.Key == Keys.S) { _state.OnSaveLevel?.Invoke(); return; }
        }

        if (args.Key == Keys.LeftBracket)
        {
            _state.BrushRadius.Value = Math.Clamp(_state.BrushRadius.Peek - 1.0, 1.0, 40.0);
            return;
        }
        if (args.Key == Keys.RightBracket)
        {
            _state.BrushRadius.Value = Math.Clamp(_state.BrushRadius.Peek + 1.0, 1.0, 40.0);
            return;
        }
        if (args.Key == Keys.Home && !args.IsRepeat)
        {
            _editorCamera.JumpToSpawn(_level.Spawn, _world);
            return;
        }
        if (args.Key == Keys.Delete && !args.IsRepeat)
        {
            _state.OnDeleteSelectedObject?.Invoke();
            return;
        }
    }

    public override void TextInput(TextInputEventArgs args) => _ui.DispatchTextInput(args);

    public override void Resize(int width, int height) => ResizeUi(Runtime.ClientSize, new Vector2i(width, height));

    public override void ReloadStyles() => ReloadUI();

    public override void ReloadUI()
    {
        BuildOverlay(Runtime.ClientSize, Runtime.FramebufferSize);
        SyncAllUiState();
    }

    public override void FileDrop(string[] locations)
    {
        foreach (var path in locations)
        {
            var ext = Path.GetExtension(path);
            if (ext.Equals(".gltf", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".glb", StringComparison.OrdinalIgnoreCase))
            {
                ImportModelFile(path);
            }
        }
    }

    public override void Start() { }
    public override void TransitionedTo() { }

    public override void Shutdown()
    {
        _objects.Dispose();
        _renderer.Dispose();
        _data?.Dispose();
        _frame?.Dispose();
    }

    private static UIElement? FindById(UIElement root, string id)
    {
        if (root.ID == id) return root;
        if (root is Panel panel)
        {
            foreach (var child in panel.Children)
                if (FindById(child, id) is { } found) return found;
        }
        return null;
    }

    private static string SanitizeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return chars.Length == 0 ? "Level" : new string(chars);
    }
}
