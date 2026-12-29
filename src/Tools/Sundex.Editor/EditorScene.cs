using System.Globalization;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Components;
using Sundex.Components.Abstractions;
using Sundex.Components.FileSelector;
using Sundex.Components.Panels;
using Sundex.Editor.Gizmos;
using Sundex.Editor.Markup;
using Sundex.Editor.Picking;
using Sundex.Editor.Terrain;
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
public sealed partial class EditorScene(
    GameRuntime runtime,
    string? initialLevelPath = null,
    IReadOnlyList<string>? gameAssemblyPaths = null,
    int? mcpPort = null,
    string? joinAddress = null) : Scene(runtime)
{
    // Seconds between autosaves of unsaved changes.
    private const float AutosaveSeconds = 60f;

    private readonly ReferenceRenderer3D _renderer = LandscapeRenderer.Create(runtime.Device);
    private readonly PerspectiveCamera _camera = new(Vector3.Zero, (1, 1));
    private readonly EditorCamera _editorCamera = new();
    private readonly TerrainBrush _brush = new();
    private readonly UndoStack _undo = new();
    private readonly EditorState _state = new();
    private readonly ObjectManager _objects = new();
    private readonly ScenePicker _picker = new();
    private readonly TransformGizmo _gizmo = new();
    private DebugDraw3D _debug = null!;

    private LevelRuntime _runtime = null!;
    private GPUTexture? _frame;
    private Task? _autosave;
    private float _autosaveTimer;
    private bool _closeConfirmed;

    private UICamera _uiCamera = null!;
    private UIContext _ui = null!;
    private Panel _overlay = null!;
    private ToastHost? _toastHost;

    private KeyboardInput _keys;
    private PointerInput _lastPointer;
    private bool _rmbCaptured;
    private bool _skipFirstDelta;
    private bool _lmbStrokeActive;
    private bool _hasCursorHit;
    private Vector3 _cursorHit;
    private (World? World, Vector3 Origin, Vector3 Direction, long Revision) _cursorRay; // that it was found with
    private bool _cursorIsExact;
    private double _fpsTimer;
    private int _fpsFrames;
    private readonly FrameProfilerRecorder _profilerRecorder = new();

    public LevelRuntime LevelRuntime => _runtime;
    public Level ActiveLevel => _runtime.Level;
    public World ActiveWorld => _runtime.World;
    public ObjectManager Objects => _objects;
    public ReferenceRenderer3D Renderer => _renderer;
    public Scene3DData SceneData => _runtime.Scene;

    public override void Initialize(InitArguments initArguments)
    {
        _renderer.Logger = Logger;

        var level = CreateDefaultForestLevel();
        if (!string.IsNullOrWhiteSpace(initialLevelPath) && (Directory.Exists(initialLevelPath) || File.Exists(initialLevelPath)))
        {
            try
            {
                level = LevelFile.Load(initialLevelPath);
                EditorSession.AddRecent(level.FolderPath!);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Logger.Error(ex, "Failed to open initial level '{Path}', falling back to default Forest level", initialLevelPath);
            }
        }

        _runtime = new LevelRuntime(Runtime.Device, Runtime.AssetProvider.ShaderPool, _renderer, level,
            new LevelRuntimeOptions { StagingFolder = _objects.StagingFolder, EnablePhysics = true, EnableAudio = true });
        _runtime.AppendLights = AppendComponentLights;
        _debug = new DebugDraw3D();
        _runtime.Scene.CustomGeometry.Add(_debug);
        _state.RayTracingAvailable.Value = _renderer.SupportsRayTracing;
        _editorCamera.JumpToSpawn(level.Spawn, _runtime.World);
        _editorCamera.ApplyTo(_camera);

        InitializeComponents(gameAssemblyPaths);
        WireStateCallbacks();
        SetUpControls();
        SetUpGraphics();
        BuildOverlay(Runtime.ClientSize, Runtime.FramebufferSize);
        SyncAllUiState();
        OfferRecovery();
        if (mcpPort is { } port) StartMcp(port);
        if (joinAddress is not null) Join(joinAddress);
    }

    private static Level CreateDefaultForestLevel() => LevelRuntime.CreateProceduralLevel(1337, "Forest spawn");

    private void WireStateCallbacks()
    {
        _state.OnNewLevel = () => GuardUnsaved("create a new level", () =>
            EditorDialogs.ShowNewLevelDialog(_ui, _overlay, SwitchLevel));

        _state.OnOpenLevel = () => GuardUnsaved("open another level", () =>
            EditorDialogs.ShowFolderOpen(_ui, _overlay, ActiveLevel.FolderPath, OpenLevelFromFolder));

        _state.OnSaveLevel = SaveCurrentLevel;

        _state.OnSaveLevelAs = () =>
        {
            if (IsSessionCopy) SaveSessionCopy(askWhere: true);
            else ShowSaveAs();
        };

        void ShowSaveAs() => EditorDialogs.ShowFolderSave(_ui, _overlay, SanitizeFolderName(ActiveLevel.Name),
            ActiveLevel.FolderPath is { } folder ? Path.GetDirectoryName(folder) : Environment.CurrentDirectory,
            SaveToFolder);

        _state.OnRecentLevels = () => EditorDialogs.ShowRecentLevels(_ui, _overlay, EditorSession.LoadRecent(),
            path => GuardUnsaved("open another level", () => OpenLevelFromFolder(path)));

        _state.OnBakeLevel = BakeCurrentLevel;
        WireNavMeshCallbacks();

        _state.OnUndo = () =>
        {
            if (_undo.DropChangedByOthers() is { } who)
            {
                ShowToast($"{who} changed that since, so it can't be undone", ToastSeverity.Warning);
                SyncUndoAndChunksUi();
            }
            else if (_undo.Undo())
            {
                _state.StatusMessage.Value = "Undone";
                AfterUndoRedo();
            }
        };

        _state.OnRedo = () =>
        {
            if (_undo.DropChangedByOthers(redo: true) is { } who)
            {
                ShowToast($"{who} changed that since, so it can't be redone", ToastSeverity.Warning);
                SyncUndoAndChunksUi();
            }
            else if (_undo.Redo())
            {
                _state.StatusMessage.Value = "Redone";
                AfterUndoRedo();
            }
        };

        _state.OnSelectMaterial = id =>
        {
            _state.SelectedMaterialId.Value = id;
            _state.SyncSelectedMaterialSliders(ActiveLevel);
            _state.RightTab.Value = "material";
            if (_state.Tool.Peek == EditorTool.Select && ActiveLevel.Materials[id]?.Paintable == true)
                _state.Tool.Value = EditorTool.Paint;
        };

        _state.OnAddMaterialVariant = () =>
        {
            var level = ActiveLevel;
            var template = level.Materials[_state.SelectedMaterialId.Peek]
                           ?? level.Materials[SurfaceMaterialTable.BuiltInDirt]!;
            try
            {
                var added = level.Materials.AddVariant(template);
                level.NotifyMaterialChanged(affectsVegetation: false);
                _undo.Push(new MaterialEditCommand(level, null, added, SyncMaterialsUi));
                _state.SelectedMaterialId.Value = added.Id;
                _state.SyncMaterialsFromLevel(level);
                SyncUndoAndChunksUi();
                _state.StatusMessage.Value = $"Added material '{added.Name}' (ID {added.Id})";
            }
            catch (InvalidOperationException ex)
            {
                _state.StatusMessage.Value = ex.Message;
            }
        };

        _state.OnMaterialSlidersChanged = ApplyCompleteMaterialEdit;

        _state.OnImportModel = () =>
            EditorDialogs.ShowModelOpen(_ui, _overlay, ActiveLevel.FolderPath, path => ImportModelFile(path));

        _state.OnSelectPlaceMesh = mesh =>
        {
            _state.ActivePlaceMesh.Value = mesh;
            _state.ActivePlacePrefab.Value = "";
            _state.Tool.Value = EditorTool.Place;
        };

        _state.OnSelectedObjectTransformChanged = () => ApplyInspectorField("transform");
        _state.OnDeleteSelectedObject = DeleteSelection;
        WireObjectCallbacks();
        WireComponentCallbacks();
        WireTerrainCallbacks();
        WireEnvironmentCallbacks();
        WireLightCallbacks();
        WireVolumeCallbacks();
        WireAudioCallbacks();
        WireWaterCallbacks();
        WireSpawnCallbacks();
        WireBookmarkCallbacks();
        WireAgentCallbacks();
        WireSessionCallbacks();
        WirePrefabCallbacks();
        WireContentBrowserCallbacks();
        WireGraphCallbacks();
        WireLibraryCallbacks();
        WireExportCallbacks();
        WireCameraLinkCallbacks();
    }

    private void SyncMaterialsUi() => _state.SyncMaterialsFromLevel(ActiveLevel);

    public void SwitchLevel(Level level)
    {
        ResetAutosave();
        _undo.Clear();
        ShowLevel(level, jumpToSpawn: true);
        _state.StatusMessage.Value = $"Loaded '{level.Name}'";
    }

    // Puts a level in the view without touching the undo history, which baking and undoing a bake need.
    private void ShowLevel(Level level, bool jumpToSpawn)
    {
        // A session is about the level that was open.
        if (!_opensSharedLevel) EndSession();
        StopWalking();
        Simulate(false);
        _hidden.Clear();
        _locked.Clear();
        _selectedLightId = null;
        _selectedVolumeId = null;
        _selectedAudioEmitterId = null;
        _selectedSpawnIndex = -1;
        SelectJunction(null);
        SetSelection([]);
        _shownCalls.Clear();
        _runtime.SwitchLevel(level);
        foreach (var meshRef in level.Objects.Select(o => o.Mesh).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            _picker.PrebuildAsync(_runtime, meshRef);
        if (jumpToSpawn)
        {
            _editorCamera.JumpToSpawn(level.Spawn, _runtime.World);
            _editorCamera.ApplyTo(_camera);
        }
        SyncAllUiState();
    }

    public void OpenLevelFromFolder(string folderPath)
    {
        try
        {
            var loaded = LevelFile.Load(folderPath);
            SwitchLevel(loaded);
            EditorSession.AddRecent(loaded.FolderPath!);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Logger.Error(ex, "Failed to open level from '{Path}'", folderPath);
            MessageDialog.Show(_ui, _overlay, "Failed to open level", ex.Message);
        }
    }

    public void SaveCurrentLevel()
    {
        if (IsSessionCopy)
        {
            SaveSessionCopy();
            return;
        }
        if (string.IsNullOrWhiteSpace(ActiveLevel.FolderPath))
        {
            _state.OnSaveLevelAs?.Invoke();
            return;
        }
        SaveToFolder(ActiveLevel.FolderPath);
    }

    private void SaveToFolder(string folderPath)
    {
        try
        {
            WriteLevel(folderPath);
            _state.StatusMessage.Value = $"Saved to {Path.GetFileName(Path.TrimEndingDirectorySeparator(folderPath))}";
            ShowToast(_state.StatusMessage.Peek, ToastSeverity.Success);
            SyncAllUiState();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                                       or UnauthorizedAccessException)
        {
            Logger.Error(ex, "Failed to save level to '{Path}'", folderPath);
            MessageDialog.Show(_ui, _overlay, "Save failed", ex.Message);
        }
    }

    private void WriteLevel(string folderPath)
    {
        if (IsGuest)
        {
            WriteSessionCopy(folderPath);
            return;
        }
        var oldRoot = _objects.GetAssetsRoot(ActiveLevel);
        _autosave?.Wait();
        Directory.CreateDirectory(folderPath);
        ObjectManager.CopyAssets(oldRoot, folderPath);
        LevelFile.Save(ActiveLevel, folderPath);
        DeleteAutosave(oldRoot);
        _undo.MarkSaved();
        EditorSession.AddRecent(folderPath);
    }

    // A partitioned level unloads the ground far from the camera, which would lose baked chunks before they're saved.
    private static bool CanBake(Level level) =>
        level is { Bounds: not null, Generator: LevelGenerator.Forest, WorldPartition: null };

    private void BakeCurrentLevel()
    {
        var before = ActiveLevel;
        if (!CanBake(before) || before.Bounds is not { } bounds) return;
        if (InSessionWithOthers || IsGuest)
        {
            ShowToast("A level can't be baked while others edit it", ToastSeverity.Warning);
            return;
        }
        try
        {
            var baked = Level.BakeFixedToFlat(_runtime.World, bounds, before.Name, before.Outside);
            before.CopyContentTo(baked);
            baked.FolderPath = before.FolderPath;
            baked.ArchivePath = before.ArchivePath;
            ShowLevel(baked, jumpToSpawn: false);
            _undo.Push(new SwitchLevelCommand("Bake level", before, baked, l => ShowLevel(l, jumpToSpawn: false)));
            SyncUndoAndChunksUi();
            _state.StatusMessage.Value = $"Baked {baked.ChunkCount} chunks onto flat base";
        }
        catch (InvalidOperationException ex)
        {
            MessageDialog.Show(_ui, _overlay, "Bake failed", ex.Message);
        }
    }

    public void ImportModelFile(string sourcePath, Action<string>? onImported = null)
    {
        _state.StatusMessage.Value = $"Cooking {Path.GetFileName(sourcePath)}...";
        _objects.ImportModelAsync(
            sourcePath,
            ActiveLevel,
            relPath =>
            {
                try
                {
                    _runtime.LoadMesh(relPath);
                    _picker.PrebuildAsync(_runtime, relPath);
                    RefreshLevelMeshesUi();
                    RefreshContentBrowser();
                    _state.ActivePlaceMesh.Value = relPath;
                    _state.Tool.Value = EditorTool.Place;
                    _state.StatusMessage.Value = $"Imported {Path.GetFileNameWithoutExtension(relPath)}";
                    ShowToast(_state.StatusMessage.Peek, ToastSeverity.Success);
                    onImported?.Invoke(relPath);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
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

    private void AfterUndoRedo()
    {
        SetSelection(_selection, showInspector: false);
        RefreshLevelMeshesUi();
        RefreshContentBrowser();
        SyncMarkersUi();
        SyncUndoAndChunksUi();
    }

    private void RefreshLevelMeshesUi()
    {
        var meshes = _objects.DiscoverLevelMeshes(ActiveLevel);
        _state.LevelMeshes.Value = meshes;
        if (string.IsNullOrWhiteSpace(_state.ActivePlaceMesh.Peek) && meshes.Count > 0)
            _state.ActivePlaceMesh.Value = meshes[0];
    }

    private void GuardUnsaved(string actionLabel, Action proceed)
    {
        if (InSessionWithOthers)
            EditorDialogs.ShowChoice(_ui, _overlay, IsGuest ? "Leave the session?" : "End the session?", IsGuest
                ? $"You leave the session if you {actionLabel}."
                : $"The session ends for everybody if you {actionLabel}.", IsGuest ? "Leave" : "End session", Check, danger: true);
        else Check();

        void Check()
        {
            if (_undo.IsDirty)
                EditorDialogs.ShowUnsavedConfirm(_ui, _overlay, actionLabel, proceed);
            else
                proceed();
        }
    }

    private void SyncAllUiState()
    {
        var level = ActiveLevel;
        _state.LevelTitle.Value = level.Name;
        _state.CanBake.Value = CanBake(level);
        _state.SyncMaterialsFromLevel(level);
        _state.SyncEnvironmentFromLevel(level, _runtime.DayNight);
        RefreshGraphicsUi();
        _state.SyncHeightRangeFromLevel(level);
        RefreshLevelMeshesUi();
        RefreshOutliner();
        SyncSplineUi();
        SyncScatterUi();
        SyncMarkersUi();
        SyncBookmarksUi();
        RefreshContentBrowser();
        SyncUndoAndChunksUi();
    }

    private void SyncUndoAndChunksUi()
    {
        _state.CanUndo.Value = _undo.CanUndo;
        _state.CanRedo.Value = _undo.CanRedo;
        _state.Dirty.Value = _undo.IsDirty;
        var dirtyMark = _undo.IsDirty ? " •" : "";
        _state.LevelTitle.Value = ActiveLevel.Name + dirtyMark;
        _state.ChunksText.Value = string.Create(CultureInfo.InvariantCulture,
            $"{ActiveLevel.ChunkCount:N0} of {Level.MaxChunks:N0} chunks");
    }

    private void BuildOverlay(Vector2i clientSize, Vector2i framebufferSize)
    {
        _uiCamera = new UICamera(Vector3.Zero, clientSize);
        _ui = new UIContext { Camera = _uiCamera };
        _overlay = (Panel)new EditorOverlay(new SundexContext<EditorState>(_ui, _state)).Create();
        _overlay.DrawTo(_ui);
        _ui.OverlayHost = _overlay;
        _toastHost = FindById(_overlay, "toasts") as ToastHost;
        _agentLabels.Clear();
        ForgetSessionLabels();
        SetUpChrome();
        ResizeUi(clientSize, framebufferSize);
    }

    internal void ShowToast(string message, ToastSeverity severity = ToastSeverity.Info, float durationSeconds = 3.5f)
    {
        _toastHost?.Show(message, severity, durationSeconds);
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
        // The overlay root and the HUD only pass the pointer through, so any hit is a control.
        var hit = _overlay.HitTest(x, y);
        return hit is not null && !ReferenceEquals(hit, _overlay);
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
                Format = Runtime.Device.Capabilities.WindowFormat,
                Usage = TextureUsage.RenderTarget | TextureUsage.Sampled,
                MipLevels = 1,
                MipmapMode = MipmapMode.Disabled
            };
            _camera.Viewport = size;
            _camera.UpdateMatrix();
        }

        if (_pendingPreviewExport is { } pending)
        {
            _pendingPreviewExport = null;
            _debug.Clear();
            var commands = renderArgs.Commands;
            var delta = (float)renderArgs.Delta;
            byte[]? preview = null;
            _editorCamera.WithExportPreviewCamera(pending.PreviewFromSpawn, ActiveLevel.Spawn, _runtime.World, _camera, () =>
            {
                _runtime.PrepareFrame(_camera.Position);
                // One frame has no history to upscale from.
                var (upscaler, scale) = (_renderer.Upscaler, _renderer.RenderScale);
                (_renderer.Upscaler, _renderer.RenderScale) = (Upscaler.Off, 1f);
                _renderer.RenderFrame(commands, _runtime.Scene, _camera, size.X, size.Y, delta, _frame);
                (_renderer.Upscaler, _renderer.RenderScale) = (upscaler, scale);
                preview = CaptureCleanFramePng(size);
            });
            FinishPendingExport(pending, preview);
            return;
        }

        if (_wantsSessionPicture)
        {
            _wantsSessionPicture = false;
            _debug.Clear();
            _runtime.PrepareFrame(_camera.Position);
            _renderer.RenderFrame(renderArgs.Commands, _runtime.Scene, _camera, size.X, size.Y, (float)renderArgs.Delta, _frame);
            if (CaptureCleanFramePng(size) is { } picture) KeepSessionPicture(picture);
            return;
        }

        DrawViewportOverlay();
        _runtime.PrepareFrame(_camera.Position);
        _renderer.RenderFrame(renderArgs.Commands, _runtime.Scene, _camera, size.X, size.Y, (float)renderArgs.Delta, _frame);
    }

    public override void Render(RenderArguments renderArgs)
    {
        if (_frame is not null) renderArgs.Commands.CopyToTarget(_frame);
        _ui.Render(renderArgs.Commands);
    }

    public override void Keyboard(KeyboardInput state) => _keys = state;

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

    public override bool CloseRequested()
    {
        if (_closeConfirmed || !_undo.IsDirty && !InSessionWithOthers) return true;
        if (!HasOpenModal())
            GuardUnsaved("quit", () =>
            {
                _closeConfirmed = true;
                Runtime.Host.Close();
            });
        return false;
    }

    public override void Shutdown()
    {
        // Closing goes through CloseRequested, so whatever is unsaved now was discarded on purpose.
        ShutDownMcp();
        ShutDownSession();
        StopWalking();
        ResetAutosave();
        _cameraLink?.Dispose();
        _cameraLink = null;
        _componentPlugins.Dispose();
        _objects.Dispose();
        _renderer.Dispose();
        _runtime?.Dispose();
        _frame?.Dispose();
    }

    private void OfferRecovery()
    {
        if (EditorSession.LoadRecovery() is not { } info) return;
        if (!LevelFile.IsLevelFolder(info.Autosave))
        {
            EditorSession.ClearRecovery();
            return;
        }

        var when = info.SavedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        EditorDialogs.ShowChoice(_ui, _overlay, "Recover unsaved work",
            $"The editor closed with unsaved changes to '{info.LevelName}' (autosaved {when}). Recover them?",
            "Recover", () => Recover(info), cancelLabel: "Discard", onCancel: () =>
            {
                TryDeleteFolder(info.Autosave);
                if (info.StagingFolder is { } staging && !string.Equals(staging, _objects.StagingFolder, StringComparison.Ordinal))
                    TryDeleteFolder(staging);
                EditorSession.ClearRecovery();
            });
    }

    private void Recover(RecoveryInfo info)
    {
        try
        {
            var level = LevelFile.Load(info.Autosave);
            level.FolderPath = info.LevelFolder;
            if (info.StagingFolder is { } staging && Directory.Exists(staging))
            {
                _objects.AdoptStagingFolder(staging);
                _runtime.StagingFolder = staging;
            }
            SwitchLevel(level);
            _undo.MarkUnsaved();
            SyncUndoAndChunksUi();
            // Write a fresh autosave on the next frame, since switching cleared the one just read.
            _autosaveTimer = AutosaveSeconds;
            _state.StatusMessage.Value = $"Recovered '{level.Name}'";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Logger.Error(ex, "Failed to recover the autosave in '{Path}'", info.Autosave);
            MessageDialog.Show(_ui, _overlay, "Recovery failed", ex.Message);
        }
    }

    // Writes unsaved changes to the level's .autosave folder off the main thread; the snapshot is taken here.
    private void Autosave()
    {
        // A guest's work is with the host.
        if (!_undo.IsDirty || IsGuest || _autosave is { IsCompleted: false }) return;
        var level = ActiveLevel;
        LevelFile.LevelSnapshot snapshot;
        try
        {
            snapshot = LevelFile.Capture(level);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
        {
            Logger.Warning(ex, "Skipped autosave: the level can't be saved as it is");
            return;
        }

        var folder = Path.Combine(_objects.GetAssetsRoot(level), LevelFile.AutosaveDirName);
        EditorSession.SaveRecovery(new RecoveryInfo(folder, level.FolderPath,
            level.FolderPath is null ? _objects.StagingFolder : null, level.Name, DateTime.UtcNow));
        var logger = Logger;
        _autosave = Task.Run(() =>
        {
            try
            {
                snapshot.WriteTo(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.Warning(ex, "Autosave to '{Folder}' failed", folder);
            }
        });
    }

    // Drops the current level's autosave, once it is saved or its changes are discarded.
    private void ResetAutosave()
    {
        _autosave?.Wait();
        _autosaveTimer = 0f;
        if (_runtime is not null) DeleteAutosave(_objects.GetAssetsRoot(ActiveLevel));
    }

    private static void DeleteAutosave(string root)
    {
        TryDeleteFolder(Path.Combine(root, LevelFile.AutosaveDirName));
        EditorSession.ClearRecovery();
    }

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover autosave only takes disk space; recovery reads the marker, not the folder.
        }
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
