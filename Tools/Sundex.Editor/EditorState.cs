using System.Globalization;
using OpenTK.Mathematics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Reactive;

namespace Sundex.Editor;

public enum EditorTool
{
    Select,
    Sculpt,
    Paint,
    Place
}

public sealed record MaterialItemView(byte Id, string Name, string SwatchHex, string VariantName);

/// <summary>Reactive UI state bound to <c>Markup/EditorOverlay.snx.xml</c>.</summary>
public sealed class EditorState
{
    public State<EditorTool> Tool { get; } = Rx.State(EditorTool.Sculpt);
    public State<SculptMode> SculptMode { get; } = Rx.State(Editor.SculptMode.Raise);

    public State<double> BrushRadius { get; } = Rx.State(8.0);
    public State<double> BrushStrength { get; } = Rx.State(0.55);

    public State<byte> SelectedMaterialId { get; } = Rx.State(SurfaceMaterialTable.BuiltInDirt);
    public State<IReadOnlyList<MaterialItemView>> Materials { get; } = Rx.State<IReadOnlyList<MaterialItemView>>([]);

    // Selected material live inspector sliders
    public State<string> SelectedMaterialName { get; } = Rx.State("Dirt");
    public State<string> SelectedMaterialVariant { get; } = Rx.State("soil");
    public State<double> MatLowR { get; } = Rx.State(0.115);
    public State<double> MatLowG { get; } = Rx.State(0.072);
    public State<double> MatLowB { get; } = Rx.State(0.040);
    public State<double> MatHighR { get; } = Rx.State(0.155);
    public State<double> MatHighG { get; } = Rx.State(0.102);
    public State<double> MatHighB { get; } = Rx.State(0.056);
    public State<double> MatGrass { get; } = Rx.State(0.0);
    public State<double> MatTrees { get; } = Rx.State(0.0);
    public State<double> MatSnow { get; } = Rx.State(1.0);
    public State<double> MatRoughness { get; } = Rx.State(0.95);

    // Environment live sliders
    public State<double> TimeOfDay { get; } = Rx.State(16.83);
    public State<double> Season { get; } = Rx.State((double)Seasons.Summer);
    public State<string> WeatherLabel { get; } = Rx.State("Auto");

    // Object placement & selection (Step 5)
    public State<IReadOnlyList<string>> LevelMeshes { get; } = Rx.State<IReadOnlyList<string>>([]);
    public State<string> ActivePlaceMesh { get; } = Rx.State("");
    public State<bool> HasSelectedObject { get; } = Rx.State(false);
    public State<string> SelectedObjectName { get; } = Rx.State("");
    public State<double?> ObjPosX { get; } = Rx.State<double?>(0.0);
    public State<double?> ObjPosY { get; } = Rx.State<double?>(0.0);
    public State<double?> ObjPosZ { get; } = Rx.State<double?>(0.0);
    public State<double?> ObjRotX { get; } = Rx.State<double?>(0.0);
    public State<double?> ObjRotY { get; } = Rx.State<double?>(0.0);
    public State<double?> ObjRotZ { get; } = Rx.State<double?>(0.0);
    public State<double?> ObjScale { get; } = Rx.State<double?>(1.0);

    // Status bar & toolbar state
    public State<string> LevelTitle { get; } = Rx.State("Untitled");
    public State<string> FpsText { get; } = Rx.State("0 fps");
    public State<string> CursorCoordsText { get; } = Rx.State("x 0.0   z 0.0   h 0.0 m   Grass");
    public State<string> ChunksText { get; } = Rx.State("0 of 16,384 chunks");
    public State<string> StatusMessage { get; } = Rx.State("");
    public State<bool> CanUndo { get; } = Rx.State(false);
    public State<bool> CanRedo { get; } = Rx.State(false);
    public State<bool> CanBake { get; } = Rx.State(false);

    // Callbacks wired by EditorScene
    public Action? OnNewLevel { get; set; }
    public Action? OnOpenLevel { get; set; }
    public Action? OnSaveLevel { get; set; }
    public Action? OnBakeLevel { get; set; }
    public Action? OnUndo { get; set; }
    public Action? OnRedo { get; set; }
    public Action? OnAddMaterialVariant { get; set; }
    public Action<byte>? OnSelectMaterial { get; set; }
    public Action? OnMaterialSlidersChanged { get; set; }
    public Action? OnCycleWeather { get; set; }
    public Action? OnEnvironmentChanged { get; set; }
    public Action? OnImportModel { get; set; }
    public Action<string>? OnSelectPlaceMesh { get; set; }
    public Action? OnSelectedObjectTransformChanged { get; set; }
    public Action? OnDeleteSelectedObject { get; set; }

    private bool _suppressCallbacks;

    public void SelectTool(EditorTool tool) => Tool.Value = tool;
    public void SelectSculptMode(SculptMode mode) => SculptMode.Value = mode;

    public void SyncMaterialsFromLevel(Level level)
    {
        var items = new List<MaterialItemView>();
        foreach (var mat in level.Materials.All)
        {
            if (!mat.Paintable) continue;
            items.Add(new MaterialItemView(mat.Id, mat.Name, LinearRgbToHex(mat.High), SurfaceMaterial.VariantToJson(mat.Variant)));
        }
        Materials.Value = items;
        if (!level.Materials.Contains(SelectedMaterialId.Peek) || !level.Materials[SelectedMaterialId.Peek]!.Paintable)
            SelectedMaterialId.Value = SurfaceMaterialTable.BuiltInDirt;
        SyncSelectedMaterialSliders(level);
    }

    public void SyncSelectedMaterialSliders(Level level)
    {
        if (level.Materials[SelectedMaterialId.Peek] is not { } mat) return;
        _suppressCallbacks = true;
        try
        {
            SelectedMaterialName.Value = mat.Name;
            SelectedMaterialVariant.Value = SurfaceMaterial.VariantToJson(mat.Variant);
            MatLowR.Value = mat.Low.X;
            MatLowG.Value = mat.Low.Y;
            MatLowB.Value = mat.Low.Z;
            MatHighR.Value = mat.High.X;
            MatHighG.Value = mat.High.Y;
            MatHighB.Value = mat.High.Z;
            MatGrass.Value = mat.Grass;
            MatTrees.Value = mat.Trees;
            MatSnow.Value = mat.Snow;
            MatRoughness.Value = mat.Roughness;
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void SyncEnvironmentFromLevel(Level level)
    {
        _suppressCallbacks = true;
        try
        {
            TimeOfDay.Value = level.Environment.Time;
            Season.Value = level.Environment.Season;
            WeatherLabel.Value = level.Environment.Weather.ToString();
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void SyncSelectedObject(LevelObject? obj)
    {
        _suppressCallbacks = true;
        try
        {
            HasSelectedObject.Value = obj is not null;
            if (obj is null)
            {
                SelectedObjectName.Value = "";
                return;
            }
            SelectedObjectName.Value = obj.Name;
            ObjPosX.Value = Math.Round(obj.Position.X, 2);
            ObjPosY.Value = Math.Round(obj.Position.Y, 2);
            ObjPosZ.Value = Math.Round(obj.Position.Z, 2);
            ObjRotX.Value = Math.Round(obj.Rotation.X, 1);
            ObjRotY.Value = Math.Round(obj.Rotation.Y, 1);
            ObjRotZ.Value = Math.Round(obj.Rotation.Z, 1);
            ObjScale.Value = Math.Round(obj.Scale, 2);
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void NotifyMaterialSliderChanged()
    {
        if (!_suppressCallbacks) OnMaterialSlidersChanged?.Invoke();
    }

    public void NotifyEnvironmentChanged()
    {
        if (!_suppressCallbacks) OnEnvironmentChanged?.Invoke();
    }

    public void NotifyObjectTransformChanged()
    {
        if (!_suppressCallbacks) OnSelectedObjectTransformChanged?.Invoke();
    }

    public static string LinearRgbToHex(Vector3 linear)
    {
        var r = (byte)Math.Clamp(MathF.Round(MathF.Pow(Math.Clamp(linear.X, 0f, 1f), 1f / 2.2f) * 255f), 0f, 255f);
        var g = (byte)Math.Clamp(MathF.Round(MathF.Pow(Math.Clamp(linear.Y, 0f, 1f), 1f / 2.2f) * 255f), 0f, 255f);
        var b = (byte)Math.Clamp(MathF.Round(MathF.Pow(Math.Clamp(linear.Z, 0f, 1f), 1f / 2.2f) * 255f), 0f, 255f);
        return string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}");
    }
}
