using Sundex.Components.Abstractions;
using Sundex.Components.Panels;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// The menu bar and the menus the overlay's buttons open: view modes, a Scene panel group's add menu and
// an outliner row's right-click menu. Items whose action has a key show it in a chip.
public sealed partial class EditorScene
{
    private void SetUpChrome()
    {
        if (FindById(_overlay, "menu-bar") is MenuBar menuBar)
        {
            menuBar.MenuHost = _overlay;
            menuBar.Menus =
            [
                new MenuBarEntry("File", FileMenu),
                new MenuBarEntry("Edit", EditMenu),
                new MenuBarEntry("View", ViewMenu),
                new MenuBarEntry("Level", LevelMenu)
            ];
        }

        _state.OnViewModeMenu = anchor => ShowMenuBelow(anchor, ViewModeMenu());
        _state.OnAddMenu = (group, anchor) => ShowMenuBelow(anchor, AddMenu(group));
        _state.OnSplineRoadMatMenu = anchor => ShowMenuBelow(anchor, SplineMaterialMenu(isBank: false));
        _state.OnSplineBankMatMenu = anchor => ShowMenuBelow(anchor, SplineMaterialMenu(isBank: true));
        _state.OnTreeBarkMenu = (species, anchor) => ShowMenuBelow(anchor, TreeBarkMenu(species));
        _state.OnScatterFilterMatMenu = anchor => ShowMenuBelow(anchor, ScatterFilterMaterialMenu());
        _state.OnWeatherMenu = anchor => ShowMenuBelow(anchor, WeatherMenu());
        _state.OnTonemapperMenu = anchor => ShowMenuBelow(anchor, TonemapperMenu());
        _state.OnObjectMenu = (id, _) =>
        {
            if (!_selection.Contains(id)) _state.OnOutlinerClick?.Invoke(id);
            ContextMenu.ShowAt(_ui, _overlay, _lastPointer.X, _lastPointer.Y, SelectionItems());
        };
    }

    private void ShowMenuBelow(object anchor, IReadOnlyList<MenuItemSpec> items)
    {
        if (anchor is UIElement element) ContextMenu.ShowBelow(_ui, _overlay, element, items);
    }

    private static MenuItemSpec Item(string label, Action? action, KeyBind? key = null, bool enabled = true) =>
        new(label, action, key?.Label, enabled);

    private IReadOnlyList<MenuItemSpec> FileMenu() =>
    [
        Item("New level…", _state.OnNewLevel),
        Item("Open…", _state.OnOpenLevel),
        Item("Recent levels…", _state.OnRecentLevels),
        MenuItemSpec.Separator,
        Item(IsSessionCopy ? "Save a copy" : "Save", _state.OnSaveLevel, EditorKeys.Save),
        Item(IsSessionCopy ? "Save a copy as…" : "Save as…", _state.OnSaveLevelAs),
        MenuItemSpec.Separator,
        IsGuest ? Item("Leave the session", _state.OnLeaveSession)
            : _state.SessionOpen.Peek ? Item("Close to LAN", () => _state.OnOpenToLan?.Invoke(false))
            : Item("Open to LAN", () => _state.OnOpenToLan?.Invoke(true)),
        Item("Join a session…", ShowPeopleTab),
        MenuItemSpec.Separator,
        Item("Export…", _state.OnExportLevel),
        Item("Bake", _state.OnBakeLevel, enabled: _state.CanBake.Peek),
        MenuItemSpec.Separator,
        Item("Import glTF / GLB…", _state.OnImportModel),
        Item("Libraries…", _state.OnManageLibraryImports)
    ];

    private IReadOnlyList<MenuItemSpec> EditMenu() =>
    [
        Item("Undo", _state.OnUndo, EditorKeys.Undo, _state.CanUndo.Peek),
        Item("Redo", _state.OnRedo, EditorKeys.Redo, _state.CanRedo.Peek),
        MenuItemSpec.Separator,
        .. SelectionItems()
    ];

    /// <summary>What can be done to the selection: the Edit menu's lower half and a row's right-click menu.</summary>
    private IReadOnlyList<MenuItemSpec> SelectionItems() =>
    [
        Item("Duplicate", DuplicateSelection, EditorKeys.Duplicate),
        Item("Copy", CopySelection, EditorKeys.Copy),
        Item("Paste", PasteClipboard, EditorKeys.Paste),
        Item("Delete", DeleteSelected, EditorKeys.Delete),
        MenuItemSpec.Separator,
        Item("Group", GroupSelection, EditorKeys.Group),
        Item("Ungroup", UngroupSelection, EditorKeys.Ungroup),
        Item("Add light emitter", AddLightEmitter),
        Item("Create prefab", _state.OnCreatePrefab),
        MenuItemSpec.Separator,
        Item("Frame selection", FrameSelection, EditorKeys.Frame),
        Item("Drop to ground", DropSelectionToGround, EditorKeys.DropToGround)
    ];

    private IReadOnlyList<MenuItemSpec> ViewMenu() =>
    [
        Item(_state.ShowScenePanel.Peek ? "Hide Scene panel" : "Show Scene panel",
            () => _state.ShowScenePanel.Value = !_state.ShowScenePanel.Peek),
        Item(_state.ShowInspector.Peek ? "Hide inspector" : "Show inspector",
            () => _state.ShowInspector.Value = !_state.ShowInspector.Peek),
        Item("Hide or show both panels", _state.ToggleAllPanels, EditorKeys.HidePanels),
        MenuItemSpec.Separator,
        Item("Walk the level", StartWalking, EditorKeys.Walk),
        Item(_simulating ? "Stop simulating" : "Simulate", () => Simulate(!_simulating), EditorKeys.Simulate),
        Item(_state.TopDownView.Peek ? "Perspective view" : "Top-down view", ToggleTopDown, EditorKeys.TopDown),
        Item("Go to spawn", JumpCameraToSpawn, EditorKeys.JumpToSpawn),
        Item("Bookmarks", () =>
        {
            _state.LeftTab.Value = "bookmarks";
            _state.ShowScenePanel.Value = true;
        }),
        Item("Bookmark this view…", AddBookmark),
        MenuItemSpec.Separator,
        Item("People", ShowPeopleTab),
        Item("Agents", () =>
        {
            _state.LeftTab.Value = "agents";
            _state.ShowScenePanel.Value = true;
        }),
        Item(_state.WatchAgents.Peek ? "Hide what agents do" : "Show what agents do",
            () => _state.WatchAgents.Value = !_state.WatchAgents.Peek),
        MenuItemSpec.Separator,
        Item("Graphics settings", () => ShowInInspector("graphics")),
        Item("Controls", () => ShowInInspector("controls")),
        Item(_controls.Device == InputDeviceMode.Trackpad ? "Switch to mouse controls" : "Switch to trackpad controls", ToggleInputDeviceMode),
        Item(_state.ShowSplines.Peek ? "Hide splines" : "Show splines",
            () => _state.ShowSplines.Value = !_state.ShowSplines.Peek),
        Item(_state.ShowGpuTimings.Peek ? "Hide GPU timings" : "Show GPU timings",
            () => _state.ShowGpuTimings.Value = !_state.ShowGpuTimings.Peek, EditorKeys.Timings),
        Item(_state.LiveCameraLinkActive.Peek ? "Stop Live Camera Link" : "Start Live Camera Link", _state.OnToggleLiveCameraLink)
    ];

    private IReadOnlyList<MenuItemSpec> LevelMenu() =>
    [
        Item("Spawn at camera", _state.OnDropSpawnAtCamera),
        Item("Go to selected spawn", _state.OnJumpToSelectedSpawn),
        Item("Spawns", () => ShowInInspector("spawn")),
        MenuItemSpec.Separator,
        Item("Environment", () => ShowInInspector("environment")),
        Item("Validate", () =>
        {
            ShowInInspector("validate");
            _state.OnRunValidation?.Invoke();
        })
    ];

    private void ShowInInspector(string tab)
    {
        _state.RightTab.Value = tab;
        _state.ShowInspector.Value = true;
    }

    private IReadOnlyList<MenuItemSpec> SplineMaterialMenu(bool isBank)
    {
        if (ActiveSpline() is not { } sp) return [];
        var items = new List<MenuItemSpec>();
        if (isBank)
        {
            items.Add(Item(sp.BankMaterialId is null ? "• None" : "None", () =>
            {
                if (ActiveSpline() is { } cur) CommitSplineEdit(cur, cur with { BankMaterialId = null });
            }));
            items.Add(MenuItemSpec.Separator);
        }

        foreach (var mat in ActiveLevel.Materials.All)
        {
            if (!mat.Paintable) continue;
            var matId = mat.Id;
            var picked = isBank ? sp.BankMaterialId == matId : sp.MaterialId == matId;
            items.Add(Item(picked ? "• " + mat.Name : mat.Name, () =>
            {
                if (ActiveSpline() is { } cur)
                    CommitSplineEdit(cur, isBank ? cur with { BankMaterialId = matId } : cur with { MaterialId = matId });
            }));
        }
        return items;
    }

    private IReadOnlyList<MenuItemSpec> TreeBarkMenu(int speciesIndex)
    {
        if (speciesIndex < 0 || speciesIndex > 2) return [];
        var current = ActiveLevel.TreeBark[speciesIndex];
        var items = new List<MenuItemSpec>();
        foreach (var mat in ActiveLevel.Materials.All)
        {
            if (!mat.IsBark) continue;
            var matId = mat.Id;
            items.Add(Item(matId == current ? "• " + mat.Name : mat.Name, () => SetTreeBark(speciesIndex, matId)));
        }
        return items;
    }

    private IReadOnlyList<MenuItemSpec> ScatterFilterMaterialMenu()
    {
        var current = _state.ScatterFilterMaterialId.Peek;
        var items = new List<MenuItemSpec>
        {
            Item(current is null ? "• Any" : "Any", () =>
            {
                _state.ScatterFilterMaterialId.Value = null;
                _state.ScatterFilterMaterial.Value = false;
                _state.ScatterFilterMaterialName.Value = "Any";
            }),
            MenuItemSpec.Separator
        };
        foreach (var mat in ActiveLevel.Materials.All)
        {
            if (!mat.Paintable) continue;
            var matId = mat.Id;
            var matName = mat.Name;
            items.Add(Item(current == matId ? "• " + matName : matName, () =>
            {
                _state.ScatterFilterMaterialId.Value = matId;
                _state.ScatterFilterMaterial.Value = true;
                _state.ScatterFilterMaterialName.Value = matName;
            }));
        }
        return items;
    }

    private IReadOnlyList<MenuItemSpec> WeatherMenu()
    {
        var current = ActiveLevel.Environment.Weather;
        (WeatherMode Mode, string Label)[] choices =
        [
            (WeatherMode.Auto, "Auto"),
            (WeatherMode.Clear, "Clear"),
            (WeatherMode.LightSnow, "Light snow"),
            (WeatherMode.HeavySnow, "Heavy snow"),
            (WeatherMode.LightRain, "Light rain"),
            (WeatherMode.HeavyRain, "Heavy rain")
        ];
        var items = new List<MenuItemSpec>(choices.Length);
        foreach (var (mode, label) in choices)
            items.Add(Item(mode == current ? "• " + label : label, () => EditEnvironment(ActiveLevel.Environment with { Weather = mode })));
        return items;
    }

    private IReadOnlyList<MenuItemSpec> TonemapperMenu()
    {
        var current = ActiveLevel.Environment.Tonemapper;
        (Tonemapper Curve, string Label)[] choices =
        [
            (Tonemapper.Aces, "ACES"),
            (Tonemapper.AgX, "AgX"),
            (Tonemapper.AgXPunchy, "AgX Punchy"),
            (Tonemapper.TonyMcMapface, "Tony McMapface")
        ];
        var items = new List<MenuItemSpec>(choices.Length);
        foreach (var (curve, label) in choices)
            items.Add(Item(curve == current ? "• " + label : label, () => EditEnvironment(ActiveLevel.Environment with { Tonemapper = curve })));
        return items;
    }

    private IReadOnlyList<MenuItemSpec> ViewModeMenu()
    {
        var items = new List<MenuItemSpec>();
        foreach (var mode in Enum.GetValues<EditorViewMode>())
        {
            if (mode == EditorViewMode.RtNormals && !_state.RayTracingAvailable.Peek) continue;
            var name = EditorState.ViewModeName(mode);
            items.Add(Item(mode == _state.ViewMode.Peek ? "• " + name : name, () => _state.SelectViewMode(mode)));
        }
        return items;
    }

    private IReadOnlyList<MenuItemSpec> AddMenu(string group) => group switch
    {
        "objects" =>
        [
            Item("Import glTF / GLB…", _state.OnImportModel),
            Item("Place a model", () => _state.SelectTool(EditorTool.Place)),
            Item("Light emitter", AddLightEmitter),
            Item("Create prefab from selection", _state.OnCreatePrefab)
        ],
        "lights" =>
        [
            Item("Point light", () => _state.OnAddLight?.Invoke(LevelLightType.Point)),
            Item("Spot light", () => _state.OnAddLight?.Invoke(LevelLightType.Spot))
        ],
        "volumes" =>
        [
            Item("Trigger", () => _state.OnAddVolume?.Invoke(LevelVolumeKind.Trigger)),
            Item("Audio zone", () => _state.OnAddVolume?.Invoke(LevelVolumeKind.Audio)),
            Item("Fog", () => _state.OnAddVolume?.Invoke(LevelVolumeKind.Fog)),
            Item("Blocker", () => _state.OnAddVolume?.Invoke(LevelVolumeKind.Blocker))
        ],
        "audio" => [Item("Audio emitter", _state.OnAddAudioEmitter)],
        "water" =>
        [
            Item("Lake", () => _state.OnAddWaterBody?.Invoke(WaterBodyKind.Lake)),
            Item("Ocean", () => _state.OnAddWaterBody?.Invoke(WaterBodyKind.Ocean)),
            Item("Natural lakes and streams", _state.OnGenerateWater)
        ],
        "splines" => [Item("New spline", _state.OnNewSpline)],
        "spawns" => [Item("Spawn at camera", _state.OnAddSpawnAtCamera)],
        _ => []
    };
}
