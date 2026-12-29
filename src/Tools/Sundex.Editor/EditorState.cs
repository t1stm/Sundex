using System.Globalization;
using OpenTK.Mathematics;
using Sundex.Audio;
using Sundex.Components.Panels;
using Sundex.Editor.Gizmos;
using Sundex.Editor.Graphs;
using Sundex.Editor.Mcp;
using Sundex.Editor.Session;
using Sundex.Editor.Terrain;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;
using Sundex.Reactive;
using BrushFalloffType = Sundex.Editor.Terrain.BrushFalloff;
using GizmoModeType = Sundex.Editor.Gizmos.GizmoMode;
using ResetTargetType = Sundex.Editor.Terrain.ResetTarget;
using SculptModeType = Sundex.Editor.SculptMode;

namespace Sundex.Editor;

/// <summary>The tools in the tool dock's order, which is also the order of their digit keys.</summary>
public enum EditorTool
{
    Select,
    Place,
    Sculpt,
    Paint,
    Spline,
    Scatter,
    Light,
    Volume,
    Audio,
    Water
}

public sealed record MaterialItemView(byte Id, string Name, string SwatchHex, string VariantName, bool IsBark = false);
public sealed record SplineRow(Guid Id, string Name, string Kind, int PointCount, bool Active);
public sealed record ScatterEntryRow(string Mesh, string DisplayName, float Weight);
public sealed record LightRow(Guid Id, string Name, string TypeLabel, bool Active, bool Enabled);
public sealed record VolumeRow(Guid Id, string Name, string KindLabel, bool Active);
public sealed record AudioEmitterRow(Guid Id, string Name, string ClipLabel, bool Active, bool Enabled);
public sealed record WaterBodyRow(Guid Id, string Name, string KindLabel, bool Active, bool Enabled);
public sealed record ContentAssetRow(
    string AssetPath,
    string DisplayName,
    string SourceLabel,
    string Kind,
    bool Selected,
    bool IsLocal,
    string ThumbnailPath = "");
public sealed record ValidationIssueRow(string SeverityTag, string Category, string Message, bool IsError);

/// <summary>What the viewport shows: the lit frame, a shading term, or the lit frame with debug lines over it.</summary>
public enum EditorViewMode
{
    Lit,
    Albedo,
    Normals,
    Roughness,
    Cascades,
    Wireframe,
    Chunks,
    Collision,
    NavMesh,
    RtNormals
}

/// <summary>One placed object in the outliner, indented by how deep it sits under its parents.</summary>
public sealed record OutlinerRow(Guid Id, string Name, int Depth, bool Selected, bool Active, bool Hidden, bool Locked, bool IsGroup, bool IsLight);

public sealed record SpawnRow(int Index, string Id, string Name, string Tags, bool Active, bool Valid, string Warning);

/// <summary>A road that leads to the selected junction: the way it leaves, its name, and the turns one may take from it, and those with a lane of their own.</summary>
public sealed record JunctionArmRow(int Index, string Direction, string Name, RoadTurns There, RoadTurns Allowed, bool HasCrosswalk, RoadTurns TurnLanes);

/// <summary>An end that the picked lane is connected to.</summary>
public sealed record LaneLinkRow(int Index, string Name);

public sealed record BookmarkRow(Guid Id, string Name, string Kind);

/// <summary>A custom property of the inspected object: its key and its value as JSON.</summary>
public sealed record PropertyRow(string Key, string Value);

/// <summary>Reactive UI state bound to <c>Markup/EditorOverlay.snx.xml</c>.</summary>
public sealed class EditorState
{
    public State<EditorTool> Tool { get; } = Rx.State(EditorTool.Sculpt);

    /// <summary>Bumped on every tool pick, so the tool dock shows the picked tool's name even when it was already on.</summary>
    public State<int> ToolPicks { get; } = Rx.State(0);
    public State<SculptMode> SculptMode { get; } = Rx.State(SculptModeType.Raise);

    public State<double> BrushRadius { get; } = Rx.State(8.0);
    public State<double> BrushStrength { get; } = Rx.State(0.55);
    public State<double> BrushHardness { get; } = Rx.State(0.25);
    public State<BrushFalloff> BrushFalloff { get; } = Rx.State(BrushFalloffType.Smooth);
    public State<double> BrushSpacing { get; } = Rx.State(0.0);
    public State<double> BrushJitter { get; } = Rx.State(0.0);
    public State<double?> BrushTargetHeight { get; } = Rx.State<double?>(0.0);
    public State<bool> LockFlattenHeight { get; } = Rx.State(false);
    public State<double> TerraceStep { get; } = Rx.State(3.0);
    public State<double> TerraceSoftness { get; } = Rx.State(0.25);
    public State<double> NoiseScale { get; } = Rx.State(0.12);
    public State<bool> NoiseRidged { get; } = Rx.State(false);
    public State<double> ErosionHydraulic { get; } = Rx.State(0.5);
    public State<string> ActiveStampName { get; } = Rx.State("Cone");
    public State<double> StampRotationDeg { get; } = Rx.State(0.0);
    public State<bool> StampInvert { get; } = Rx.State(false);
    public State<ResetTarget> ResetTarget { get; } = Rx.State(ResetTargetType.Both);
    public State<double> ContourInterval { get; } = Rx.State(0.0);
    public State<string> RampStatus { get; } = Rx.State("Click start A on terrain");

    // Per-level height range
    public State<double?> HeightRangeMin { get; } = Rx.State<double?>(Level.MinSculptHeight);
    public State<double?> HeightRangeMax { get; } = Rx.State<double?>(Level.MaxSculptHeight);
    public State<double?> TreeLine { get; } = Rx.State<double?>(Level.DefaultTreeLine);
    public State<double?> SnowLine { get; } = Rx.State<double?>(Level.DefaultSnowLine);

    // Auto-paint rules
    public State<double> AutoMinSlope { get; } = Rx.State(30.0);
    public State<double> AutoMaxSlope { get; } = Rx.State(90.0);
    public State<double?> AutoMinAlt { get; } = Rx.State<double?>(-80.0);
    public State<double?> AutoMaxAlt { get; } = Rx.State<double?>(310.0);
    public State<double> AutoMinCurvature { get; } = Rx.State(-2.0);
    public State<double> AutoMaxCurvature { get; } = Rx.State(2.0);
    public State<double> AutoNoiseScale { get; } = Rx.State(0.06);
    public State<double> AutoNoiseThresh { get; } = Rx.State(0.0);
    public State<double> AutoFeather { get; } = Rx.State(0.2);

    public State<byte> SelectedMaterialId { get; } = Rx.State(SurfaceMaterialTable.BuiltInDirt);
    public State<IReadOnlyList<MaterialItemView>> Materials { get; } = Rx.State<IReadOnlyList<MaterialItemView>>([]);

    // Complete Material Workbench state
    public State<string> SelectedMaterialName { get; } = Rx.State("Dirt");
    public State<SurfaceMaterialVariant> SelectedMaterialVariantEnum { get; } = Rx.State(SurfaceMaterialVariant.Soil);
    public State<string> SelectedMaterialVariant { get; } = Rx.State("soil");
    public State<bool> SelectedMaterialIsCustom { get; } = Rx.State(false);
    public State<bool> SelectedMaterialIsBark { get; } = Rx.State(false);
    public State<string> MatColorSlot { get; } = Rx.State("low"); // low | high | accent | secondary
    public State<Vector3> MatActiveColor { get; } = Rx.State(new Vector3(0.115f, 0.072f, 0.040f));
    public State<Vector3> MatLow { get; } = Rx.State(new Vector3(0.115f, 0.072f, 0.040f));
    public State<Vector3> MatHigh { get; } = Rx.State(new Vector3(0.155f, 0.102f, 0.056f));
    public State<Vector3> MatAccent { get; } = Rx.State(new Vector3(0.088f, 0.072f, 0.054f));
    public State<Vector3> MatSecondary { get; } = Rx.State(new Vector3(0.115f, 0.072f, 0.040f));
    public State<double> MatGrass { get; } = Rx.State(0.0);
    public State<double> MatTrees { get; } = Rx.State(0.0);
    public State<double> MatGrassHeight { get; } = Rx.State(1.0);
    public State<double> MatSnow { get; } = Rx.State(1.0);
    public State<double> MatRoughness { get; } = Rx.State(0.95);
    public State<double> MatRoughnessHigh { get; } = Rx.State(0.98);
    public State<double> MatUnderstory { get; } = Rx.State(0.0);
    public State<double> MatScale { get; } = Rx.State(4.6);
    public State<double> MatWarp { get; } = Rx.State(0.43);
    public State<double> MatDisplacement { get; } = Rx.State(0.045);
    public State<double> MatNormalIntensity { get; } = Rx.State(0.043);
    public State<double> MatNoiseOctaves { get; } = Rx.State(4.0);
    public State<string> MatFootstepTag { get; } = Rx.State("");
    public State<string> MatAlbedoTex { get; } = Rx.State("");
    public State<string> MatNormalTex { get; } = Rx.State("");
    public State<string> MatOrmTex { get; } = Rx.State("");
    public State<string> MatHeightTex { get; } = Rx.State("");
    public State<double> MatTileMeters { get; } = Rx.State(2.5);

    // Tree Bark assignments
    public State<string> OakBarkName { get; } = Rx.State("Oak bark");
    public State<string> BirchBarkName { get; } = Rx.State("Birch bark");
    public State<string> SpruceBarkName { get; } = Rx.State("Spruce bark");

    // Spline authoring state
    public State<IReadOnlyList<SplineRow>> SplineRows { get; } = Rx.State<IReadOnlyList<SplineRow>>([]);
    public State<int> SplineCount { get; } = Rx.State(0);
    public State<bool> HasActiveSpline { get; } = Rx.State(false);
    public State<string> ActiveSplineName { get; } = Rx.State("");
    public State<SplineKind> ActiveSplineKind { get; } = Rx.State(SplineKind.Road);
    public State<bool> ActiveSplineClosed { get; } = Rx.State(false);
    public State<double> ActiveSplineWidth { get; } = Rx.State(3.5);
    public State<double> ActiveSplineBlend { get; } = Rx.State(2.0);
    public State<double> ActiveSplineChannelDepth { get; } = Rx.State(1.6);
    public State<bool> ActiveSplineClearVeg { get; } = Rx.State(true);
    public State<bool> HasSplinePoint { get; } = Rx.State(false);
    public State<double> SplinePointHeight { get; } = Rx.State(0.0);
    public State<bool> ActiveSplineStamped { get; } = Rx.State(false);
    public State<string> ActiveSplineMatName { get; } = Rx.State("Dirt");
    public State<string> ActiveSplineBankMatName { get; } = Rx.State("None");
    public State<double> ActiveSplineScatterSpacing { get; } = Rx.State(4.0);
    public State<double> ActiveSplineScatterOffsetX { get; } = Rx.State(0.0);
    public State<double> ActiveSplineScatterOffsetY { get; } = Rx.State(0.0);
    public State<double> ActiveSplineScatterOffsetZ { get; } = Rx.State(0.0);
    public State<bool> ActiveSplineAlignTangent { get; } = Rx.State(true);

    // Paved road state
    public State<RoadProfile?> ActiveRoad { get; } = Rx.State<RoadProfile?>(null);
    public State<string> RoadSurfaceName { get; } = Rx.State("");
    public State<string> RoadSidewalkName { get; } = Rx.State("");
    public State<string> RoadCurbName { get; } = Rx.State("");
    public State<RoadDetailKind?> PlacingRoadDetail { get; } = Rx.State<RoadDetailKind?>(null);
    public State<RoadDetail?> SelectedRoadDetail { get; } = Rx.State<RoadDetail?>(null);

    /// <summary>The road's lanes from left to right, with the widths they have on it.</summary>
    public State<IReadOnlyList<RoadLane>> Lanes { get; } = Rx.State<IReadOnlyList<RoadLane>>([]);

    /// <summary>Which of them is selected, or -1.</summary>
    public State<int> SelectedLane { get; } = Rx.State(-1);

    /// <summary>The lanes of the road that the selected end of the active one is on, if it's on one with more lanes.</summary>
    public State<IReadOnlyList<RoadLane>> EndRoadLanes { get; } = Rx.State<IReadOnlyList<RoadLane>>([]);
    public State<string> EndRoadName { get; } = Rx.State("");

    /// <summary>The first of the lanes that were chosen for the end, or -1, and how many it takes.</summary>
    public State<int> EndLane { get; } = Rx.State(-1);
    public State<int> EndLaneCount { get; } = Rx.State(1);

    /// <summary>Whether the Spline tool works on junctions rather than on splines.</summary>
    public State<bool> EditsJunctions { get; } = Rx.State(false);
    public State<bool> HasJunction { get; } = Rx.State(false);
    public State<string> JunctionSummary { get; } = Rx.State("");
    public State<LevelJunction> Junction { get; } = Rx.State(new LevelJunction());
    public State<IReadOnlyList<JunctionArmRow>> JunctionArms { get; } = Rx.State<IReadOnlyList<JunctionArmRow>>([]);

    /// <summary>The picked end of a lane: its name, what's known about where it leads, and the ends it's connected to.</summary>
    public State<bool> HasLaneEnd { get; } = Rx.State(false);
    public State<string> LaneEndName { get; } = Rx.State("");
    public State<string> LaneEndHint { get; } = Rx.State("");
    public State<IReadOnlyList<LaneLinkRow>> LaneLinks { get; } = Rx.State<IReadOnlyList<LaneLinkRow>>([]);

    /// <summary>Whether ways through a junction can be chosen for the picked end, and whether they were.</summary>
    public State<bool> LaneEndHasWays { get; } = Rx.State(false);
    public State<bool> LaneEndIsChosen { get; } = Rx.State(false);

    public RoadLane EndLaneAt(int index) => index >= 0 && index < EndRoadLanes.Value.Count ? EndRoadLanes.Value[index] : default;

    public bool HasEmergencyLane()
    {
        foreach (var lane in Lanes.Value)
            if (lane.Kind == RoadLaneKind.Emergency) return true;
        return false;
    }

    public RoadLane LaneAt(int index) => index >= 0 && index < Lanes.Value.Count ? Lanes.Value[index] : default;

    public static string LaneIcon(RoadLaneKind kind) => kind switch
    {
        RoadLaneKind.Bus => EditorIcons.Bus,
        RoadLaneKind.Bike => EditorIcons.Bike,
        RoadLaneKind.Parking => EditorIcons.Parking,
        RoadLaneKind.Median => EditorIcons.Median,
        RoadLaneKind.Emergency => EditorIcons.Emergency,
        _ => EditorIcons.Car
    };

    public static string LaneWay(RoadLane lane) => !lane.IsDriven ? "" : lane.Direction switch
    {
        RoadLaneDirection.Backward => EditorIcons.Backward,
        RoadLaneDirection.Both => EditorIcons.BothWays,
        _ => EditorIcons.Forward
    };

    public static string TurnIcon(RoadTurns turn) => turn switch
    {
        RoadTurns.Left => EditorIcons.TurnLeft,
        RoadTurns.Right => EditorIcons.TurnRight,
        RoadTurns.UTurn => EditorIcons.TurnBack,
        _ => EditorIcons.Forward
    };

    /// <summary>What the editor calls something placed on a road.</summary>
    public static string RoadDetailName(RoadDetailKind kind) => kind switch
    {
        RoadDetailKind.Drain => "Storm drain",
        _ => kind.ToString()
    };

    public RoadStretch RoadStretchAt(int index) =>
        ActiveRoad.Value is { } road && index < road.Stretches.Count ? road.Stretches[index] : default;

    /// <summary>Changes one of a road's stretches, or takes it out when <paramref name="edit" /> is null.</summary>
    public void EditRoadStretch(int index, Func<RoadStretch, RoadStretch>? edit) => OnEditRoad?.Invoke(road =>
    {
        if (index >= road.Stretches.Count) return road;
        var stretches = new List<RoadStretch>(road.Stretches);
        if (edit is null) stretches.RemoveAt(index);
        else stretches[index] = edit(stretches[index]);
        return edit is not null && stretches[index] == road.Stretches[index] ? road : road with { Stretches = stretches };
    });

    /// <summary>Changes where one of a road's bridges starts or ends, or takes it out when <paramref name="edit" /> is null.</summary>
    public void EditBridge(int index, Func<RoadBridge, RoadBridge>? edit) => OnEditRoad?.Invoke(road =>
    {
        if (index >= road.Bridges.Count) return road;
        var bridges = new List<RoadBridge>(road.Bridges);
        if (edit is null) bridges.RemoveAt(index);
        else bridges[index] = edit(bridges[index]);
        return edit is not null && bridges[index] == road.Bridges[index] ? road : road with { Bridges = bridges };
    });

    public RoadBridge BridgeAt(int index) => ActiveRoad.Value is { } road && index < road.Bridges.Count ? road.Bridges[index] : default;

    // Prop scatter brush state
    public State<IReadOnlyList<ScatterEntryRow>> ScatterEntries { get; } = Rx.State<IReadOnlyList<ScatterEntryRow>>([]);
    public State<bool> ScatterEraseMode { get; } = Rx.State(false);
    public State<double> ScatterMinSpacing { get; } = Rx.State(3.0);
    public State<double> ScatterDensity { get; } = Rx.State(1.0);
    public State<double> ScatterMinScale { get; } = Rx.State(0.85);
    public State<double> ScatterMinSlope { get; } = Rx.State(0.0);
    public State<bool> ScatterRandomYaw { get; } = Rx.State(true);
    public State<double?> ScatterClearVegPad { get; } = Rx.State<double?>(0.0);
    public State<ColliderMode> ScatterCollider { get; } = Rx.State(ColliderMode.None);
    public State<double> ScatterMaxScale { get; } = Rx.State(1.25);
    public State<double> ScatterMaxSlope { get; } = Rx.State(45.0);
    public State<double> ScatterMaxTilt { get; } = Rx.State(6.0);
    public State<bool> ScatterAlignNormal { get; } = Rx.State(true);
    public State<bool> ScatterFilterMaterial { get; } = Rx.State(false);
    public State<byte?> ScatterFilterMaterialId { get; } = Rx.State<byte?>(null);
    public State<string> ScatterFilterMaterialName { get; } = Rx.State("Any");

    // Environment live sliders
    public State<double> TimeOfDay { get; } = Rx.State(16.83);
    public State<bool> DayPlaying { get; } = Rx.State(false);
    public State<double> DayLengthMinutes { get; } = Rx.State(12.0);
    public State<double> Season { get; } = Rx.State((double)Seasons.Summer);
    public State<double?> EnvYear { get; } = Rx.State<double?>(2027);
    public State<double> MoonAge { get; } = Rx.State(0.0);
    public State<bool> MoonAgeAuto { get; } = Rx.State(true);
    public State<string> MoonPhaseLabel { get; } = Rx.State("Auto");
    public State<bool> FollowCalendar { get; } = Rx.State(true);
    public State<double> NightSkyBrightness { get; } = Rx.State(1.0);
    public State<string> WeatherLabel { get; } = Rx.State("Auto");
    public State<double> PrecipitationAmount { get; } = Rx.State(1.0);
    public State<double> FallingLeafAmount { get; } = Rx.State(1.0);
    public State<double> WindDirectionDeg { get; } = Rx.State(35.0);
    public State<double> WindStrength { get; } = Rx.State(1.0);
    public State<double> HazeDensity { get; } = Rx.State(0.00050);
    public State<double> HazeHeightFalloff { get; } = Rx.State(0.016);
    public State<double> CloudCoverage { get; } = Rx.State(0.54);
    public State<double> CloudDensity { get; } = Rx.State(0.90);
    public State<double> CloudShadowStrength { get; } = Rx.State(0.55);
    public State<double> SkyIntensity { get; } = Rx.State(1.0);
    public State<double> MieAnisotropy { get; } = Rx.State(0.78);
    public State<string> TonemapperLabel { get; } = Rx.State("TonyMcMapface");
    public State<bool> AutoExposure { get; } = Rx.State(true);
    public State<double> ExposureEv { get; } = Rx.State(0.0);
    public State<bool> NightVision { get; } = Rx.State(true);
    public State<double> BloomIntensity { get; } = Rx.State(0.5);
    public State<double> BloomThreshold { get; } = Rx.State(1.5);

    // Lights authoring state
    public State<IReadOnlyList<LightRow>> LightRows { get; } = Rx.State<IReadOnlyList<LightRow>>([]);
    public State<bool> HasSelectedLight { get; } = Rx.State(false);
    public State<string> LightName { get; } = Rx.State("");
    public State<LevelLightType> LightType { get; } = Rx.State(LevelLightType.Point);
    public State<double?> LightPosX { get; } = Rx.State<double?>(0.0);
    public State<double?> LightPosY { get; } = Rx.State<double?>(0.0);
    public State<double?> LightPosZ { get; } = Rx.State<double?>(0.0);
    public State<double?> LightRotX { get; } = Rx.State<double?>(0.0);
    public State<double?> LightRotY { get; } = Rx.State<double?>(0.0);
    public State<double?> LightRotZ { get; } = Rx.State<double?>(0.0);
    public State<Vector3> LightColor { get; } = Rx.State(LevelLight.KelvinToLinearRgb(LevelLight.LanternKelvin));
    public State<double> LightIntensity { get; } = Rx.State((double)LevelLight.DefaultIntensityCandela);
    public State<double> LightRadius { get; } = Rx.State(16.0);
    public State<double> LightInnerCone { get; } = Rx.State(22.0);
    public State<double> LightOuterCone { get; } = Rx.State(38.0);
    public State<bool> LightNightOnly { get; } = Rx.State(false);
    public State<bool> LightUseTimeCurve { get; } = Rx.State(false);
    public State<double> LightStartHour { get; } = Rx.State(19.0);
    public State<double> LightEndHour { get; } = Rx.State(6.0);
    public State<double> LightFadeHours { get; } = Rx.State(0.5);
    public State<bool> LightEnabled { get; } = Rx.State(true);
    public State<string> LightTags { get; } = Rx.State("");

    // Volumes authoring state
    public State<IReadOnlyList<VolumeRow>> VolumeRows { get; } = Rx.State<IReadOnlyList<VolumeRow>>([]);
    public State<bool> HasSelectedVolume { get; } = Rx.State(false);
    public State<string> VolumeName { get; } = Rx.State("");
    public State<LevelVolumeKind> VolumeKind { get; } = Rx.State(LevelVolumeKind.Trigger);
    public State<LevelVolumeShape> VolumeShape { get; } = Rx.State(LevelVolumeShape.Box);
    public State<double?> VolumePosX { get; } = Rx.State<double?>(0.0);
    public State<double?> VolumePosY { get; } = Rx.State<double?>(0.0);
    public State<double?> VolumePosZ { get; } = Rx.State<double?>(0.0);
    public State<double?> VolumeRotX { get; } = Rx.State<double?>(0.0);
    public State<double?> VolumeRotY { get; } = Rx.State<double?>(0.0);
    public State<double?> VolumeRotZ { get; } = Rx.State<double?>(0.0);
    public State<double?> VolumeExtX { get; } = Rx.State<double?>(4.0);
    public State<double?> VolumeExtY { get; } = Rx.State<double?>(3.0);
    public State<double?> VolumeExtZ { get; } = Rx.State<double?>(4.0);
    public State<string> VolumeTags { get; } = Rx.State("");
    public State<IReadOnlyList<PropertyRow>> VolumeProperties { get; } = Rx.State<IReadOnlyList<PropertyRow>>([]);
    public State<string> VolumeAudioReverbPreset { get; } = Rx.State("wood_room");
    public State<bool> VolumeAudioMuffleRain { get; } = Rx.State(false);
    public State<bool> VolumeAudioMuffleWind { get; } = Rx.State(false);
    public State<string> VolumeAudioAmbientClip { get; } = Rx.State("");
    public State<double?> VolumeAudioPriority { get; } = Rx.State<double?>(0.0);
    public State<double> VolumeAudioBlendSeconds { get; } = Rx.State(0.6);

    // Spatial Audio Emitter authoring state
    public State<IReadOnlyList<AudioEmitterRow>> AudioEmitterRows { get; } = Rx.State<IReadOnlyList<AudioEmitterRow>>([]);
    public State<bool> HasSelectedAudioEmitter { get; } = Rx.State(false);
    public State<string> AudioEmitterName { get; } = Rx.State("");
    public State<string> AudioEmitterClip { get; } = Rx.State("");
    public State<double?> AudioEmitterPosX { get; } = Rx.State<double?>(0.0);
    public State<double?> AudioEmitterPosY { get; } = Rx.State<double?>(0.0);
    public State<double?> AudioEmitterPosZ { get; } = Rx.State<double?>(0.0);
    public State<double> AudioEmitterVolume { get; } = Rx.State(0.85);
    public State<double> AudioEmitterPitch { get; } = Rx.State(1.0);
    public State<double?> AudioEmitterMinDist { get; } = Rx.State<double?>(2.0);
    public State<double?> AudioEmitterMaxDist { get; } = Rx.State<double?>(28.0);
    public State<double> AudioEmitterRolloff { get; } = Rx.State(1.2);
    public State<AudioAttenuationModel> AudioEmitterAttenuation { get; } = Rx.State(AudioAttenuationModel.Inverse);
    public State<bool> AudioEmitterLooping { get; } = Rx.State(true);
    public State<bool> AudioEmitterOcclude { get; } = Rx.State(true);
    public State<bool> AudioEmitterNightOnly { get; } = Rx.State(false);
    public State<bool> AudioEmitterEnabled { get; } = Rx.State(true);
    public State<string> AudioEmitterTags { get; } = Rx.State("");

    // Water & Hydrology authoring state
    public State<IReadOnlyList<WaterBodyRow>> WaterBodyRows { get; } = Rx.State<IReadOnlyList<WaterBodyRow>>([]);
    public State<int> WaterBodyCount { get; } = Rx.State(0);
    public State<double> WaterGenerateRadius { get; } = Rx.State(400.0);
    public State<double> WaterGenerateWetness { get; } = Rx.State(0.5);
    public State<bool> HasSelectedWaterBody { get; } = Rx.State(false);
    public State<string> WaterName { get; } = Rx.State("");
    public State<WaterBodyKind> WaterKind { get; } = Rx.State(WaterBodyKind.Lake);
    public State<double?> WaterElevation { get; } = Rx.State<double?>(10.0);
    public State<double?> WaterCenterX { get; } = Rx.State<double?>(0.0);
    public State<double?> WaterCenterZ { get; } = Rx.State<double?>(0.0);
    public State<double?> WaterHalfExtentX { get; } = Rx.State<double?>(25.0);
    public State<double?> WaterHalfExtentZ { get; } = Rx.State<double?>(25.0);
    public State<bool> WaterIsPolygon { get; } = Rx.State(false);
    public State<string> WaterLinkedSplineName { get; } = Rx.State("None");
    public State<double> WaterClarity { get; } = Rx.State(6.0);
    public State<double> WaterWaveScale { get; } = Rx.State(1.0);
    public State<double> WaterFlowSpeed { get; } = Rx.State(0.0);
    public State<double> WaterFoamThreshold { get; } = Rx.State(0.45);
    public State<double> WaterRefractionStrength { get; } = Rx.State(0.035);
    public State<double> WaterRoughness { get; } = Rx.State(0.04);
    public State<string> WaterColorSlot { get; } = Rx.State("shallow");
    public State<Vector3> WaterActiveColor { get; } = Rx.State(new Vector3(0.15f, 0.17f, 0.11f));
    public State<Vector3> WaterShallowColor { get; } = Rx.State(new Vector3(0.15f, 0.17f, 0.11f));
    public State<Vector3> WaterDeepColor { get; } = Rx.State(new Vector3(0.010f, 0.032f, 0.022f));
    public State<bool> WaterEnabled { get; } = Rx.State(true);
    public State<string> WaterTags { get; } = Rx.State("swimmable");

    // Spawns authoring state
    public State<bool> HasSelectedSpawn { get; } = Rx.State(false);
    public State<string> SpawnName { get; } = Rx.State("");
    public State<string> SpawnId { get; } = Rx.State("");
    public State<string> SpawnTags { get; } = Rx.State("");
    public State<double?> SpawnPosX { get; } = Rx.State<double?>(0.0);
    public State<double?> SpawnPosZ { get; } = Rx.State<double?>(0.0);
    public State<double?> SpawnYaw { get; } = Rx.State<double?>(-90.0);
    public State<double?> SpawnPitch { get; } = Rx.State<double?>(0.0);
    public State<bool> SpawnValid { get; } = Rx.State(true);
    public State<string> SpawnValidationText { get; } = Rx.State("Valid");

    // Prefabs state
    public State<IReadOnlyList<string>> PrefabPaths { get; } = Rx.State<IReadOnlyList<string>>([]);
    public State<string> ActivePlacePrefab { get; } = Rx.State("");
    public State<bool> HasSelectedPrefabInstance { get; } = Rx.State(false);
    public State<string> SelectedPrefabInfo { get; } = Rx.State("");

    // Content Browser, Validator, Exporter & Live Camera Link state
    public State<string> ContentSourceFilter { get; } = Rx.State("all"); // all | local | imports | prefabs
    public State<string> ContentSearch { get; } = Rx.State("");
    public State<IReadOnlyList<ContentAssetRow>> ContentAssets { get; } = Rx.State<IReadOnlyList<ContentAssetRow>>([]);
    public State<string> SelectedContentAsset { get; } = Rx.State("");
    public State<bool> SelectedContentIsLocal { get; } = Rx.State(false);
    public State<string> SelectedContentKind { get; } = Rx.State("");

    public State<IReadOnlyList<ValidationIssueRow>> ValidationIssues { get; } = Rx.State<IReadOnlyList<ValidationIssueRow>>([]);
    public State<string> ValidationSummary { get; } = Rx.State("Not checked yet");
    public State<string> ValidationVramText { get; } = Rx.State("Est. texture VRAM: 0 MB");
    public State<bool> ExportStandalone { get; } = Rx.State(true);
    public State<bool> ExportPackArchive { get; } = Rx.State(true);
    public State<bool> ExportPruneOrphans { get; } = Rx.State(true);
    public State<bool> ExportPreviewFromSpawn { get; } = Rx.State(false);
    public State<bool> LiveCameraLinkActive { get; } = Rx.State(false);

    // Object placement & selection (Step 5)
    public State<IReadOnlyList<string>> LevelMeshes { get; } = Rx.State<IReadOnlyList<string>>([]);
    public State<string> ActivePlaceMesh { get; } = Rx.State("");

    /// <summary>What the Place tool places and splines scatter: the prefab if one is picked, else the model.</summary>
    public static string PlacedName(string prefab, string mesh) =>
        prefab.Length > 0 ? Path.GetFileName(prefab).Split('.')[0] + " (prefab)"
        : mesh.Length > 0 ? Path.GetFileName(mesh).Split('.')[0]
        : "Pick a model";
    public State<bool> HasSelectedObject { get; } = Rx.State(false);
    public State<string> SelectedObjectName { get; } = Rx.State("");
    public State<double?> ObjPosX { get; } = Rx.State<double?>(0.0);
    public State<double?> ObjPosY { get; } = Rx.State<double?>(0.0);
    public State<double?> ObjPosZ { get; } = Rx.State<double?>(0.0);
    public State<double?> ObjRotX { get; } = Rx.State<double?>(0.0);
    public State<double?> ObjRotY { get; } = Rx.State<double?>(0.0);
    public State<double?> ObjRotZ { get; } = Rx.State<double?>(0.0);
    public State<double?> ObjScaleX { get; } = Rx.State<double?>(1.0);
    public State<double?> ObjScaleY { get; } = Rx.State<double?>(1.0);
    public State<double?> ObjScaleZ { get; } = Rx.State<double?>(1.0);
    public State<bool> UniformScale { get; } = Rx.State(true);
    public State<string> ObjLayer { get; } = Rx.State("");
    public State<string> ObjTags { get; } = Rx.State("");
    public State<bool> ObjStatic { get; } = Rx.State(true);
    public State<bool> ObjCastShadows { get; } = Rx.State(true);
    public State<ColliderMode> ObjCollider { get; } = Rx.State(ColliderMode.None);

    /// <summary>What an object that isn't static does in Simulate and Walk mode with <paramref name="collider" />.</summary>
    public static string MovesHint(ColliderMode collider) => collider switch
    {
        ColliderMode.None => "Pick a collider to let it fall in Simulate and Walk mode.",
        ColliderMode.TriMesh => "Falls in Simulate and Walk mode, with its convex shape. It goes back when you stop.",
        _ => "Falls in Simulate and Walk mode. It goes back when you stop."
    };
    public State<double?> ObjClearVegPadding { get; } = Rx.State<double?>(0.0);
    public State<string> ObjMesh { get; } = Rx.State("");

    /// <summary>The spline the selected prop follows, or empty.</summary>
    public State<string> ObjSplineName { get; } = Rx.State("");
    public State<IReadOnlyList<PropertyRow>> ObjProperties { get; } = Rx.State<IReadOnlyList<PropertyRow>>([]);
    public State<string> SelectionText { get; } = Rx.State("");

    // Gizmo and viewport
    public State<GizmoMode> GizmoMode { get; } = Rx.State(GizmoModeType.Translate);

    /// <summary>Bumped on every gizmo pick, as <see cref="ToolPicks" /> is for tools.</summary>
    public State<int> GizmoPicks { get; } = Rx.State(0);
    public State<bool> LocalSpace { get; } = Rx.State(false);
    public State<bool> PivotActive { get; } = Rx.State(false);
    public State<bool> AlignToNormal { get; } = Rx.State(false);
    public State<EditorViewMode> ViewMode { get; } = Rx.State(EditorViewMode.Lit);
    public State<bool> RayTracingAvailable { get; } = Rx.State(false);
    public State<bool> ShowGpuTimings { get; } = Rx.State(false);

    /// <summary>Whether the view has the lines, points and handles of splines, and the outlines of water that isn't selected. Hidden
    /// points can't be picked.</summary>
    public State<bool> ShowSplines { get; } = Rx.State(true);
    public State<FrameProfilerSnapshot?> ProfilerSnapshot { get; } = Rx.State<FrameProfilerSnapshot?>(null);
    public State<string> HudText { get; } = Rx.State("");
    public State<bool> Walking { get; } = Rx.State(false);
    public State<bool> Simulating { get; } = Rx.State(false);

    // Floating side panels: the top bar's buttons show and hide each one, Ctrl+Space hides both.
    public State<bool> ShowScenePanel { get; } = Rx.State(true);
    public State<bool> ShowInspector { get; } = Rx.State(true);

    // Outliner
    public State<string> LeftTab { get; } = Rx.State("scene");
    public State<string> RightTab { get; } = Rx.State("terrain");
    public State<string> OutlinerFilter { get; } = Rx.State("");
    public State<IReadOnlyList<OutlinerRow>> OutlinerRows { get; } = Rx.State<IReadOnlyList<OutlinerRow>>([]);
    public State<int> OutlinerCount { get; } = Rx.State(0);
    public State<IReadOnlyList<SpawnRow>> SpawnRows { get; } = Rx.State<IReadOnlyList<SpawnRow>>([]);
    public State<string> BookmarkFilter { get; } = Rx.State("");
    public State<IReadOnlyList<BookmarkRow>> BookmarkRows { get; } = Rx.State<IReadOnlyList<BookmarkRow>>([]);

    // Agents
    /// <summary>Whether the MCP server is switched on. It may still be starting.</summary>
    public State<bool> McpOn { get; } = Rx.State(false);
    public State<int> McpPort { get; } = Rx.State(EditorScene.DefaultMcpPort);

    /// <summary>The server and who uses it in a word or two, beside its switch.</summary>
    public State<string> McpWord { get; } = Rx.State("Off");

    /// <summary>Why the server couldn't start, or empty.</summary>
    public State<string> McpProblem { get; } = Rx.State("");
    public State<bool> McpPortIsTaken { get; } = Rx.State(false);
    public State<bool> McpSetupCopied { get; } = Rx.State(false);
    internal State<IReadOnlyList<AgentConnection>> AgentRows { get; } = Rx.State<IReadOnlyList<AgentConnection>>([]);
    internal State<IReadOnlyList<AgentCall>> AgentCalls { get; } = Rx.State<IReadOnlyList<AgentCall>>([]);

    /// <summary>The agent whose picture is open, and whose calls alone are listed.</summary>
    internal State<AgentConnection?> OpenAgent { get; } = Rx.State<AgentConnection?>(null);

    /// <summary>The agent that the user's camera follows.</summary>
    internal State<AgentConnection?> FollowedAgent { get; } = Rx.State<AgentConnection?>(null);

    internal static readonly Vector4 AgentErrorColor = new(1f, 0.553f, 0.522f, 1f);

    /// <summary>Whether the view marks where agents look and what they change.</summary>
    public State<bool> WatchAgents { get; } = Rx.State(true);
    public Action<bool>? OnSwitchMcp { get; set; }
    public Action? OnUseNextMcpPort { get; set; }
    public Action? OnCopyMcpSetup { get; set; }
    internal Action<AgentConnection>? OnAgentClick { get; set; }
    internal Action<AgentConnection>? OnAgentPictureClick { get; set; }
    internal Action<AgentConnection>? OnFollowAgent { get; set; }
    internal Action<AgentCall>? OnAgentCallClick { get; set; }
    internal Action<AgentCall>? OnAgentCallMenu { get; set; }
    public Action? OnShowAllAgentCalls { get; set; }

    // People: a level that several edit over the local network
    /// <summary>Which of the People tab's views shows: none, asking, getting, inside, lost or version.</summary>
    public State<string> SessionView { get; } = Rx.State("none");

    /// <summary>Whether others can join this level.</summary>
    public State<bool> SessionOpen { get; } = Rx.State(false);

    /// <summary>What went wrong, or empty.</summary>
    public State<string> SessionProblem { get; } = Rx.State("");

    /// <summary>The host of the session that this editor joins or is in.</summary>
    public State<string> SessionHostName { get; } = Rx.State("");
    public State<string> SessionTitle { get; } = Rx.State("");
    public State<string> SessionAddress { get; } = Rx.State("");
    public State<bool> SessionAddressCopied { get; } = Rx.State(false);
    public State<float> SessionProgress { get; } = Rx.State(0f);
    public const float PeopleBarWidth = 184f; // people-bar in Editor.snx.ss
    public State<string> SessionProgressText { get; } = Rx.State("");
    public State<string> JoinAddress { get; } = Rx.State("");
    public State<string> PersonName { get; } = Rx.State("");
    internal State<IReadOnlyList<NearbySession>> NearbySessions { get; } = Rx.State<IReadOnlyList<NearbySession>>([]);
    internal State<IReadOnlyList<SessionPersonRow>> SessionPeople { get; } = Rx.State<IReadOnlyList<SessionPersonRow>>([]);
    internal State<IReadOnlyList<SessionGuestSeat>> SessionKnocks { get; } = Rx.State<IReadOnlyList<SessionGuestSeat>>([]);

    /// <summary>The person that the user's camera follows.</summary>
    internal State<SessionPersonRow?> FollowedPerson { get; } = Rx.State<SessionPersonRow?>(null);
    public Action<bool>? OnOpenToLan { get; set; }
    public Action<string>? OnJoin { get; set; }
    public Action? OnJoinAgain { get; set; }
    public Action? OnLeaveSession { get; set; }
    public Action? OnCopySessionAddress { get; set; }
    public Action? OnPersonNameChanged { get; set; }
    internal Action<SessionGuestSeat>? OnLetIn { get; set; }
    internal Action<SessionGuestSeat>? OnDecline { get; set; }
    internal Action<SessionPersonRow>? OnFollowPerson { get; set; }
    internal Action<SessionPersonRow>? OnRemovePerson { get; set; }

    // Status bar & toolbar state
    public State<string> LevelTitle { get; } = Rx.State("Untitled");
    public State<string> FpsText { get; } = Rx.State("0 fps");
    public State<string> CursorCoordsText { get; } = Rx.State("x 0.0   z 0.0   h 0.0 m   Grass");
    public State<string> ChunksText { get; } = Rx.State("0 of 16,384 chunks");
    public State<string> StatusMessage { get; } = Rx.State("");
    /// <summary>Whether the level has changes that aren't saved: Save's key chip lights up.</summary>
    public State<bool> Dirty { get; } = Rx.State(false);
    public State<bool> CanUndo { get; } = Rx.State(false);
    public State<bool> CanRedo { get; } = Rx.State(false);
    public State<bool> CanBake { get; } = Rx.State(false);

    // NavMesh inspector state & bake callbacks
    public State<double> NavAgentRadius { get; } = Rx.State(0.40);
    public State<double> NavAgentHeight { get; } = Rx.State(1.80);
    public State<double> NavMaxSlope { get; } = Rx.State(45.0);
    public State<double> NavMaxClimb { get; } = Rx.State(0.50);
    public State<bool> NavBaking { get; } = Rx.State(false);
    public State<string> NavStatusText { get; } = Rx.State("No navmesh tiles baked");
    public Action? OnBakeNavDirty { get; set; }
    public Action? OnBakeNavAll { get; set; }
    public Action? OnBakeProbes { get; set; }
    public Action? OnBuildHlods { get; set; }

    // Graphics panel
    public State<string> GraphicsPreset { get; } = Rx.State("Custom");
    public State<IReadOnlyList<GraphicsOption>> GraphicsOptions { get; } = Rx.State<IReadOnlyList<GraphicsOption>>([]);
    public Action<string>? OnPickGraphicsPreset { get; set; }
    public Action<GraphicsOption, string>? OnPickGraphics { get; set; }
    public Action? OnResetGraphics { get; set; }

    // Camera & Controls panel (Mouse / Trackpad profiles)
    public State<bool> TopDownView { get; } = Rx.State(false);
    public Action? OnToggleTopDown { get; set; }
    public State<InputDeviceMode> InputDevice { get; } = Rx.State(InputDeviceMode.Mouse);
    public State<ViewportScrollAction> MouseScrollAction { get; } = Rx.State(ViewportScrollAction.MoveSpeed);
    public State<double> MouseLookSensitivity { get; } = Rx.State(1.0);
    public State<bool> MouseInvertX { get; } = Rx.State(false);
    public State<bool> MouseInvertY { get; } = Rx.State(false);
    public State<ViewportScrollAction> TrackpadScrollAction { get; } = Rx.State(ViewportScrollAction.Look);
    public State<double> TrackpadScrollSensitivity { get; } = Rx.State(1.0);
    public State<double> TrackpadLookSensitivity { get; } = Rx.State(1.0);
    public State<bool> TrackpadInvertScrollX { get; } = Rx.State(false);
    public State<bool> TrackpadInvertScrollY { get; } = Rx.State(false);
    public State<bool> TrackpadInvertLookX { get; } = Rx.State(false);
    public State<bool> TrackpadInvertLookY { get; } = Rx.State(false);
    public Action? OnControlsChanged { get; set; }
    public Action? OnResetControls { get; set; }

    // Callbacks wired by EditorScene
    public Action? OnNewLevel { get; set; }
    public Action? OnOpenLevel { get; set; }
    public Action? OnSaveLevel { get; set; }
    public Action? OnSaveLevelAs { get; set; }
    public Action? OnRecentLevels { get; set; }
    public Action? OnBakeLevel { get; set; }
    public Action? OnUndo { get; set; }
    public Action? OnRedo { get; set; }
    public Action? OnAddMaterialVariant { get; set; }
    public Action? OnAddBarkVariant { get; set; }
    public Action? OnDeleteSelectedMaterial { get; set; }
    public Action<byte>? OnSelectMaterial { get; set; }
    public Action? OnMaterialSlidersChanged { get; set; }
    public Action<string>? OnPickMaterialTexture { get; set; } // "albedo" | "normal" | "orm" | "height"
    public Action<int>? OnCycleTreeBark { get; set; } // 0=Oak, 1=Birch, 2=Spruce
    public Action<int, object>? OnTreeBarkMenu { get; set; }
    public Action<object>? OnScatterFilterMatMenu { get; set; }
    public Action<object>? OnWeatherMenu { get; set; }
    public Action<object>? OnTonemapperMenu { get; set; }
    public Action? OnHeightRangeChanged { get; set; }
    public Action<string>? OnSelectStampPreset { get; set; }
    public Action? OnLoadStampFile { get; set; }
    public Action? OnClearRampStart { get; set; }
    public Action? OnImportHeightmap { get; set; }
    public Action? OnExportHeightmap { get; set; }
    public Action? OnImportSplatmap { get; set; }
    public Action? OnExportSplatmap { get; set; }
    public Action? OnAutoPaintLevel { get; set; }
    public Action? OnNewSpline { get; set; }
    public Action? OnDeleteSpline { get; set; }
    public Action<Guid>? OnSelectSpline { get; set; }
    public Action? OnSplinePropertiesChanged { get; set; }
    public Action<object>? OnPickSplineModel { get; set; }
    public Action? OnSplineUseSelectedRoadMat { get; set; }
    public Action<bool>? OnSplineSetBankMat { get; set; } // true = use selected, false = clear
    public Action<object>? OnSplineRoadMatMenu { get; set; }
    public Action<object>? OnSplineBankMatMenu { get; set; }
    public Action? OnStampSpline { get; set; }
    public Action? OnSmoothSpline { get; set; }
    public Action? OnSoftenSpline { get; set; }
    public Action<float>? OnSplinePointHeight { get; set; }
    public Action? OnSplinePointToGround { get; set; }
    public Action<string>? OnPaveSpline { get; set; } // "country", "street", "track", or empty for painted ground
    public Action<Func<RoadProfile, RoadProfile>>? OnEditRoad { get; set; }
    public Action<RoadPart, object>? OnRoadSurfaceMenu { get; set; }
    public Action<RoadDetailKind>? OnPlaceRoadDetail { get; set; }
    public Action<Func<RoadDetail, RoadDetail>>? OnEditRoadDetail { get; set; }
    public Action? OnDeleteRoadDetail { get; set; }
    public Action? OnScatterRoadWear { get; set; }
    public Action? OnAddRoadStretch { get; set; }
    public Action? OnAddBridge { get; set; }
    public Action<Func<RoadLane, RoadLane>>? OnEditLane { get; set; }
    public Action? OnAddLane { get; set; }
    public Action? OnRemoveLane { get; set; }
    public Action<int>? OnMoveLane { get; set; }
    public Action<object>? OnLaneLayoutMenu { get; set; }
    public Action? OnSplitRoad { get; set; }
    public Action? OnToggleEmergencyLanes { get; set; }
    public Action<int?>? OnTakeLane { get; set; }
    public Action<Func<LevelJunction, LevelJunction>>? OnEditJunction { get; set; }
    public Action<int, RoadTurns>? OnToggleTurn { get; set; }
    public Action<int>? OnToggleCrosswalk { get; set; }
    public Action<int, RoadTurns>? OnToggleTurnLane { get; set; }
    public Action? OnResetJunction { get; set; }
    public Action<int>? OnDisconnectLane { get; set; }
    public Action? OnLeaveLaneToRoads { get; set; }
    public Action? OnCloseLane { get; set; }
    public Action? OnUnstampSpline { get; set; }
    public Action? OnScatterSpline { get; set; }
    public Action? OnScatterAddActiveMesh { get; set; }
    public Action<string>? OnScatterRemoveMesh { get; set; }
    public Action? OnScatterClearPalette { get; set; }
    public Action? OnCycleWeather { get; set; }
    public Action? OnCycleTonemapper { get; set; }
    public Action? OnToggleDayPlay { get; set; }
    public Action<double>? OnSetTimePreset { get; set; }
    public Action<double>? OnSetSeasonPreset { get; set; }
    public Action<string>? OnSetSkyPreset { get; set; }
    public Action? OnResetMoonPhaseAuto { get; set; }
    public Action? OnEnvironmentChanged { get; set; }

    // Callbacks: Lights, Volumes, Spawns, Prefabs
    public Action<LevelLightType>? OnAddLight { get; set; }
    public Action<Guid>? OnSelectLight { get; set; }
    public Action? OnLightChanged { get; set; }
    public Action<float>? OnLightKelvinPreset { get; set; }
    public Action? OnDeleteSelectedLight { get; set; }

    public Action<LevelVolumeKind>? OnAddVolume { get; set; }
    public Action<Guid>? OnSelectVolume { get; set; }
    public Action? OnVolumeChanged { get; set; }
    public Action? OnDeleteSelectedVolume { get; set; }
    public Action<string?, string?, string>? OnVolumePropertyEdit { get; set; }
    public Action<string>? OnVolumeAudioPreset { get; set; }

    public Action? OnAddAudioEmitter { get; set; }
    public Action<Guid>? OnSelectAudioEmitter { get; set; }
    public Action? OnAudioEmitterChanged { get; set; }
    public Action? OnDeleteSelectedAudioEmitter { get; set; }
    public Action? OnAuditionSelectedAudioEmitter { get; set; }

    public Action<WaterBodyKind>? OnAddWaterBody { get; set; }
    public Action? OnGenerateWater { get; set; }
    public Action<Guid>? OnSelectWaterBody { get; set; }
    public Action? OnWaterBodyChanged { get; set; }
    public Action? OnDeleteSelectedWaterBody { get; set; }
    public Action? OnAttachWaterToActiveSpline { get; set; }
    public Action? OnToggleWaterPolygon { get; set; }

    public Action? OnDropSpawnAtCamera { get; set; }
    public Action? OnAddSpawnAtCamera { get; set; }
    public Action? OnJumpToSelectedSpawn { get; set; }
    public Action? OnSpawnChanged { get; set; }
    public Action? OnDeleteSelectedSpawn { get; set; }

    public Action? OnCreatePrefab { get; set; }
    public Action<string>? OnSelectPlacePrefab { get; set; }
    public Action? OnApplyPrefabOverrides { get; set; }
    public Action? OnRevertPrefabOverrides { get; set; }
    public Action? OnUnpackPrefab { get; set; }

    // Callbacks: Content Browser, Library Imports, Validator, Exporter, Live Camera Link
    public Action? OnContentFilterChanged { get; set; }
    public Action<string>? OnSelectContentAsset { get; set; }
    public Action? OnRecookSelectedAsset { get; set; }
    public Action? OnReplaceAllWithSelectedAsset { get; set; }
    public Action? OnShowSelectedAssetUsages { get; set; }
    public Action? OnDeleteUnusedSelectedAsset { get; set; }
    public Action? OnPromoteAssetToLibrary { get; set; }
    public Action? OnManageLibraryImports { get; set; }
    public Action? OnRunValidation { get; set; }
    public Action? OnExportLevel { get; set; }
    public Action? OnToggleLiveCameraLink { get; set; }
    public Action? OnImportModel { get; set; }
    public Action<string>? OnSelectPlaceMesh { get; set; }
    public Action? OnSelectedObjectTransformChanged { get; set; }
    public Action? OnDeleteSelectedObject { get; set; }

    /// <summary>An inspector field changed: <c>name</c>, <c>pos</c>, <c>rot</c>, <c>scale</c>, <c>layer</c>, <c>tags</c>, <c>shadows</c> or <c>collider</c>.</summary>
    public Action<string>? OnInspectorField { get; set; }
    public Action<Guid>? OnOutlinerClick { get; set; }
    public Action<Guid>? OnToggleHidden { get; set; }
    public Action<Guid>? OnToggleLocked { get; set; }
    public Action<int>? OnSpawnClick { get; set; }
    public Action? OnOutlinerFilterChanged { get; set; }
    public Action? OnBookmarkFilterChanged { get; set; }
    public Action<Guid>? OnGoToBookmark { get; set; }
    public Action? OnAddBookmark { get; set; }
    public Action<Guid>? OnBookmarkMenu { get; set; }
    public Action? OnViewModeChanged { get; set; }
    public Action? OnToggleWalk { get; set; }
    public Action? OnToggleSimulate { get; set; }
    public Action? OnFrameSelection { get; set; }
    public Action? OnDropToGround { get; set; }
    public Action? OnDuplicate { get; set; }
    public Action? OnGroup { get; set; }
    public Action? OnUngroup { get; set; }

    /// <summary>Sets, renames or removes a custom property: old key (null to add), new key (null to remove), JSON value.</summary>
    public Action<string?, string?, string>? OnPropertyEdit { get; set; }
    public Action<object>? OnAddComponentMenu { get; set; }

    /// <summary>The Object inspector's component list, set by the markup each time that part of the inspector is built.</summary>
    public Panel? ComponentsHost { get; set; }

    public GraphPanelState Graphs { get; } = new();

    /// <summary>Opens the view-mode menu under the viewport header's button.</summary>
    public Action<object>? OnViewModeMenu { get; set; }

    /// <summary>Opens a Scene panel group's add menu: objects, lights, volumes, audio, water, splines or spawns.</summary>
    public Action<string, object>? OnAddMenu { get; set; }

    /// <summary>Opens an outliner row's right-click menu.</summary>
    public Action<Guid, object>? OnObjectMenu { get; set; }

    public static string ViewModeName(EditorViewMode mode) => mode switch
    {
        EditorViewMode.Lit => "Lit",
        EditorViewMode.Albedo => "Albedo",
        EditorViewMode.Normals => "Normals",
        EditorViewMode.Roughness => "Roughness",
        EditorViewMode.Cascades => "Shadow cascades",
        EditorViewMode.Wireframe => "Wireframe",
        EditorViewMode.Chunks => "Chunks",
        EditorViewMode.Collision => "Collision",
        EditorViewMode.NavMesh => "Nav mesh",
        EditorViewMode.RtNormals => "Ray-traced normals",
        _ => mode.ToString()
    };

    /// <summary>The inspector's heading for what it shows: <see cref="RightTab" />'s value.</summary>
    public static string InspectorTitle(string tab) => tab switch
    {
        "object" => "Object",
        "light" => "Light",
        "volume" => "Volume",
        "audio" => "Audio emitter",
        "spawn" => "Spawn",
        "environment" => "Environment",
        "graphics" => "Graphics",
        "controls" => "Controls",
        "terrain" => "Sculpt",
        "material" => "Paint",
        "spline" => "Spline",
        "scatter" => "Scatter",
        "water" => "Water",
        "validate" => "Validate",
        "place" => "Place",
        _ => tab
    };

    public static string InspectorIcon(string tab) => tab switch
    {
        "light" => EditorIcons.Light,
        "volume" => EditorIcons.Volume,
        "audio" => EditorIcons.Audio,
        "spawn" => EditorIcons.Spawn,
        "terrain" => EditorIcons.Sculpt,
        "material" => EditorIcons.Paint,
        "spline" => EditorIcons.Spline,
        "scatter" => EditorIcons.Scatter,
        "water" => EditorIcons.Water,
        "place" => EditorIcons.Place,
        "environment" or "validate" => EditorIcons.Level,
        "graphics" => EditorIcons.Graphics,
        "controls" => EditorIcons.Trackpad,
        _ => EditorIcons.Object
    };

    private bool _suppressCallbacks;

    /// <summary>Hides both side panels, or shows both when both are already hidden.</summary>
    public void ToggleAllPanels()
    {
        var show = !ShowScenePanel.Peek && !ShowInspector.Peek;
        ShowScenePanel.Value = show;
        ShowInspector.Value = show;
    }

    public void SelectTool(EditorTool tool)
    {
        Tool.Value = tool;
        ToolPicks.Value = ToolPicks.Peek + 1;
        if (tool == EditorTool.Select) RightTab.Value = "object";
        else if (tool == EditorTool.Place) RightTab.Value = "place";
        else if (tool == EditorTool.Spline) RightTab.Value = "spline";
        else if (tool == EditorTool.Scatter) RightTab.Value = "scatter";
        else if (tool == EditorTool.Paint) RightTab.Value = "material";
        else if (tool == EditorTool.Sculpt) RightTab.Value = "terrain";
        else if (tool == EditorTool.Light) RightTab.Value = "light";
        else if (tool == EditorTool.Volume) RightTab.Value = "volume";
        else if (tool == EditorTool.Audio) RightTab.Value = "audio";
        else if (tool == EditorTool.Water) RightTab.Value = "water";
    }

    public void AddVolumeProperty()
    {
        var key = "key";
        for (var n = 2; VolumeProperties.Peek.Any(p => p.Key == key); n++) key = "key" + n;
        OnVolumePropertyEdit?.Invoke(null, key, "0");
    }

    public void NotifyLightChanged()
    {
        if (!_suppressCallbacks) OnLightChanged?.Invoke();
    }

    public void NotifyVolumeChanged()
    {
        if (!_suppressCallbacks) OnVolumeChanged?.Invoke();
    }

    public void NotifyAudioEmitterChanged()
    {
        if (!_suppressCallbacks) OnAudioEmitterChanged?.Invoke();
    }

    public void NotifySpawnChanged()
    {
        if (!_suppressCallbacks) OnSpawnChanged?.Invoke();
    }

    public void SelectColorSlot(string slot)
    {
        MatColorSlot.Value = slot;
        MatActiveColor.Value = slot switch
        {
            "high" => MatHigh.Peek,
            "accent" => MatAccent.Peek,
            "secondary" => MatSecondary.Peek,
            _ => MatLow.Peek
        };
    }

    public void UpdateActiveColor(Vector3 color)
    {
        MatActiveColor.Value = color;
        switch (MatColorSlot.Peek)
        {
            case "high": MatHigh.Value = color; break;
            case "accent": MatAccent.Value = color; break;
            case "secondary": MatSecondary.Value = color; break;
            default: MatLow.Value = color; break;
        }
        NotifyMaterialSliderChanged();
    }

    public void SelectGizmo(GizmoMode mode)
    {
        GizmoMode.Value = mode;
        GizmoPicks.Value = GizmoPicks.Peek + 1;
        Tool.Value = EditorTool.Select;
    }

    /// <summary>Adds a custom property with the first free <c>keyN</c> name and the value 0.</summary>
    public void AddProperty()
    {
        var key = "key";
        for (var n = 2; ObjProperties.Peek.Any(p => p.Key == key); n++) key = "key" + n;
        OnPropertyEdit?.Invoke(null, key, "0");
    }

    public void SelectViewMode(EditorViewMode mode)
    {
        ViewMode.Value = mode;
        OnViewModeChanged?.Invoke();
    }

    /// <summary>Sets <paramref name="state" /> from an inspector input and reports <paramref name="field" /> as changed.</summary>
    public void SetField<T>(State<T> state, T value, string field)
    {
        state.Value = value;
        if (!_suppressCallbacks) OnInspectorField?.Invoke(field);
    }
    public void SelectSculptMode(SculptMode mode) => SculptMode.Value = mode;

    public void SyncMaterialsFromLevel(Level level)
    {
        var items = new List<MaterialItemView>();
        foreach (var mat in level.Materials.All)
        {
            items.Add(new MaterialItemView(mat.Id, mat.Name, LinearRgbToHex(mat.High), SurfaceMaterial.VariantToJson(mat.Variant), mat.IsBark));
        }
        Materials.Value = items;
        if (!level.Materials.Contains(SelectedMaterialId.Peek))
            SelectedMaterialId.Value = SurfaceMaterialTable.BuiltInDirt;
        if (ScatterFilterMaterialId.Peek is { } fid)
        {
            if (level.Materials[fid] is { Paintable: true } fm)
                ScatterFilterMaterialName.Value = fm.Name;
            else
            {
                ScatterFilterMaterialId.Value = null;
                ScatterFilterMaterial.Value = false;
                ScatterFilterMaterialName.Value = "Any";
            }
        }
        OakBarkName.Value = level.Materials[level.TreeBark[0]]?.Name ?? $"ID {level.TreeBark[0]}";
        BirchBarkName.Value = level.Materials[level.TreeBark[1]]?.Name ?? $"ID {level.TreeBark[1]}";
        SpruceBarkName.Value = level.Materials[level.TreeBark[2]]?.Name ?? $"ID {level.TreeBark[2]}";
        SyncSelectedMaterialSliders(level);
    }

    public void SyncSelectedMaterialSliders(Level level)
    {
        if (level.Materials[SelectedMaterialId.Peek] is not { } mat) return;
        _suppressCallbacks = true;
        try
        {
            SelectedMaterialName.Value = mat.Name;
            SelectedMaterialVariantEnum.Value = mat.Variant;
            SelectedMaterialVariant.Value = SurfaceMaterial.VariantToJson(mat.Variant);
            SelectedMaterialIsCustom.Value = mat.Id >= SurfaceMaterialTable.FirstCustomId;
            SelectedMaterialIsBark.Value = mat.IsBark;
            MatLow.Value = mat.Low;
            MatHigh.Value = mat.High;
            MatAccent.Value = mat.Accent;
            MatSecondary.Value = mat.Secondary;
            MatActiveColor.Value = MatColorSlot.Peek switch
            {
                "high" => mat.High,
                "accent" => mat.Accent,
                "secondary" => mat.Secondary,
                _ => mat.Low
            };
            MatGrass.Value = mat.Grass;
            MatTrees.Value = mat.Trees;
            MatGrassHeight.Value = mat.GrassHeight;
            MatSnow.Value = mat.Snow;
            MatRoughness.Value = mat.Roughness;
            MatRoughnessHigh.Value = mat.RoughnessHigh;
            MatUnderstory.Value = mat.UnderstoryWeight;
            MatScale.Value = mat.Settings.Scale;
            MatWarp.Value = mat.Settings.WarpStrength;
            MatDisplacement.Value = mat.Settings.DisplacementHeight;
            MatNormalIntensity.Value = mat.Settings.NormalIntensity;
            MatNoiseOctaves.Value = mat.Settings.NoiseOctaves;
            MatFootstepTag.Value = mat.FootstepTag;
            MatAlbedoTex.Value = mat.AlbedoTexture;
            MatNormalTex.Value = mat.NormalTexture;
            MatOrmTex.Value = mat.OrmTexture;
            MatHeightTex.Value = mat.HeightTexture;
            MatTileMeters.Value = mat.TileMeters;
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void SyncHeightRangeFromLevel(Level level)
    {
        _suppressCallbacks = true;
        try
        {
            HeightRangeMin.Value = Math.Round(level.HeightRange.Min, 1);
            HeightRangeMax.Value = Math.Round(level.HeightRange.Max, 1);
            TreeLine.Value = Math.Round(level.TreeLine, 1);
            SnowLine.Value = Math.Round(level.SnowLine, 1);
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void SetLiveTimeOfDay(float timeOfDay)
    {
        _suppressCallbacks = true;
        try { TimeOfDay.Value = timeOfDay; }
        finally { _suppressCallbacks = false; }
    }

    public void SyncEnvironmentFromLevel(Level level, DayNight? dayNight = null)
    {
        _suppressCallbacks = true;
        try
        {
            var env = level.Environment;
            TimeOfDay.Value = env.Time;
            DayPlaying.Value = env.DayLengthMinutes > 0f;
            if (env.DayLengthMinutes > 0f) DayLengthMinutes.Value = env.DayLengthMinutes;
            Season.Value = env.Season;
            EnvYear.Value = env.Year;
            var moonAge = env.MoonAge ?? dayNight?.MoonAge ?? Ephemeris.MoonAgeOn(Ephemeris.Day(env.Year, env.Season, env.Time));
            MoonAge.Value = Math.Round(moonAge, 1);
            MoonAgeAuto.Value = env.MoonAge is null;
            MoonPhaseLabel.Value = FormatMoonPhase(moonAge, env.MoonAge is null);
            FollowCalendar.Value = env.FollowCalendar;
            NightSkyBrightness.Value = env.NightSkyBrightness;
            WeatherLabel.Value = env.Weather.ToString();
            PrecipitationAmount.Value = env.PrecipitationAmount;
            FallingLeafAmount.Value = env.FallingLeafAmount;
            WindDirectionDeg.Value = env.WindDirectionDeg;
            WindStrength.Value = env.WindStrength;
            HazeDensity.Value = env.HazeDensity;
            HazeHeightFalloff.Value = env.HazeHeightFalloff;
            CloudCoverage.Value = env.CloudCoverage;
            CloudDensity.Value = env.CloudDensity;
            CloudShadowStrength.Value = env.CloudShadowStrength;
            SkyIntensity.Value = env.SkyIntensity;
            MieAnisotropy.Value = env.MieAnisotropy;
            TonemapperLabel.Value = env.Tonemapper.ToString();
            AutoExposure.Value = env.AutoExposure;
            ExposureEv.Value = env.ExposureEv;
            NightVision.Value = env.NightVision;
            BloomIntensity.Value = env.BloomIntensity;
            BloomThreshold.Value = env.BloomThreshold;
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    private static string FormatMoonPhase(double age, bool auto)
    {
        var phase = age switch
        {
            < 1.85 or >= 27.7 => $"New ({age:F1} d)",
            >= 5.5 and < 9.25 => $"First quarter ({age:F1} d)",
            >= 12.9 and < 16.6 => $"Full ({age:F1} d)",
            >= 20.3 and < 24 => $"Last quarter ({age:F1} d)",
            _ => $"{age:F1} d"
        };
        return auto ? $"{phase} · auto" : phase;
    }

    public void SyncSelectedLight(LevelLight? light)
    {
        _suppressCallbacks = true;
        try
        {
            HasSelectedLight.Value = light is not null;
            if (light is null)
            {
                LightName.Value = "";
                return;
            }
            LightName.Value = light.Name;
            LightType.Value = light.Type;
            LightPosX.Value = Math.Round(light.Position.X, 2);
            LightPosY.Value = Math.Round(light.Position.Y, 2);
            LightPosZ.Value = Math.Round(light.Position.Z, 2);
            LightRotX.Value = Math.Round(light.Rotation.X, 1);
            LightRotY.Value = Math.Round(light.Rotation.Y, 1);
            LightRotZ.Value = Math.Round(light.Rotation.Z, 1);
            LightColor.Value = light.Color;
            LightIntensity.Value = light.Intensity;
            LightRadius.Value = light.Radius;
            LightInnerCone.Value = light.InnerConeDegrees;
            LightOuterCone.Value = light.OuterConeDegrees;
            LightNightOnly.Value = light.NightOnly;
            LightUseTimeCurve.Value = light.TimeCurve.HasValue;
            if (light.TimeCurve is { } tc)
            {
                LightStartHour.Value = tc.StartHour;
                LightEndHour.Value = tc.EndHour;
                LightFadeHours.Value = tc.FadeHours;
            }
            LightEnabled.Value = light.Enabled;
            LightTags.Value = string.Join(", ", light.Tags);
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void SyncSelectedVolume(LevelVolume? volume)
    {
        _suppressCallbacks = true;
        try
        {
            HasSelectedVolume.Value = volume is not null;
            if (volume is null)
            {
                VolumeName.Value = "";
                return;
            }
            VolumeName.Value = volume.Name;
            VolumeKind.Value = volume.Kind;
            VolumeShape.Value = volume.Shape;
            VolumePosX.Value = Math.Round(volume.Position.X, 2);
            VolumePosY.Value = Math.Round(volume.Position.Y, 2);
            VolumePosZ.Value = Math.Round(volume.Position.Z, 2);
            VolumeRotX.Value = Math.Round(volume.Rotation.X, 1);
            VolumeRotY.Value = Math.Round(volume.Rotation.Y, 1);
            VolumeRotZ.Value = Math.Round(volume.Rotation.Z, 1);
            VolumeExtX.Value = Math.Round(volume.Extents.X, 2);
            VolumeExtY.Value = Math.Round(volume.Extents.Y, 2);
            VolumeExtZ.Value = Math.Round(volume.Extents.Z, 2);
            VolumeTags.Value = string.Join(", ", volume.Tags);
            var properties = new List<PropertyRow>(volume.Properties.Count);
            foreach (var (key, value) in volume.Properties) properties.Add(new PropertyRow(key, value.GetRawText()));
            properties.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            VolumeProperties.Value = properties;
            VolumeAudioReverbPreset.Value = volume.TryGetString("reverbPreset", out var preset) ? preset : "none";
            VolumeAudioMuffleRain.Value = volume.TryGetBool("muffleRain", out var mr) && mr;
            VolumeAudioMuffleWind.Value = volume.TryGetBool("muffleWind", out var mw) && mw;
            VolumeAudioAmbientClip.Value = volume.TryGetString("ambientClip", out var clip) ? clip : "";
            VolumeAudioPriority.Value = volume.TryGetFloat("priority", out var pri) ? Math.Round(pri, 0) : 0.0;
            VolumeAudioBlendSeconds.Value = volume.TryGetFloat("blendSeconds", out var bs) ? bs : 0.6;
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void SyncSelectedAudioEmitter(LevelAudioEmitter? emitter)
    {
        _suppressCallbacks = true;
        try
        {
            HasSelectedAudioEmitter.Value = emitter is not null;
            if (emitter is null)
            {
                AudioEmitterName.Value = "";
                return;
            }
            AudioEmitterName.Value = emitter.Name;
            AudioEmitterClip.Value = emitter.Clip;
            AudioEmitterPosX.Value = Math.Round(emitter.Position.X, 2);
            AudioEmitterPosY.Value = Math.Round(emitter.Position.Y, 2);
            AudioEmitterPosZ.Value = Math.Round(emitter.Position.Z, 2);
            AudioEmitterVolume.Value = emitter.Volume;
            AudioEmitterPitch.Value = emitter.Pitch;
            AudioEmitterMinDist.Value = Math.Round(emitter.MinDistance, 2);
            AudioEmitterMaxDist.Value = Math.Round(emitter.MaxDistance, 2);
            AudioEmitterRolloff.Value = emitter.Rolloff;
            AudioEmitterAttenuation.Value = emitter.Attenuation;
            AudioEmitterLooping.Value = emitter.Looping;
            AudioEmitterOcclude.Value = emitter.Occlude;
            AudioEmitterNightOnly.Value = emitter.NightOnly;
            AudioEmitterEnabled.Value = emitter.Enabled;
            AudioEmitterTags.Value = string.Join(", ", emitter.Tags);
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void SyncSelectedWaterBody(LevelWaterBody? body, string linkedSplineName = "None")
    {
        _suppressCallbacks = true;
        try
        {
            HasSelectedWaterBody.Value = body is not null;
            if (body is null)
            {
                WaterName.Value = "";
                return;
            }
            WaterName.Value = body.Name;
            WaterKind.Value = body.Kind;
            WaterElevation.Value = Math.Round(body.Elevation, 2);
            WaterCenterX.Value = Math.Round(body.Center.X, 2);
            WaterCenterZ.Value = Math.Round(body.Center.Y, 2);
            WaterHalfExtentX.Value = Math.Round(body.HalfExtents.X, 2);
            WaterHalfExtentZ.Value = Math.Round(body.HalfExtents.Y, 2);
            WaterIsPolygon.Value = body.Polygon.Count >= 3;
            WaterLinkedSplineName.Value = linkedSplineName;
            WaterClarity.Value = body.Clarity;
            WaterWaveScale.Value = body.WaveScale;
            WaterFlowSpeed.Value = body.FlowSpeed;
            WaterFoamThreshold.Value = body.FoamThreshold;
            WaterRefractionStrength.Value = body.RefractionStrength;
            WaterRoughness.Value = body.Roughness;
            WaterShallowColor.Value = body.ShallowColor;
            WaterDeepColor.Value = body.DeepColor;
            WaterActiveColor.Value = WaterColorSlot.Peek == "deep" ? body.DeepColor : body.ShallowColor;
            WaterEnabled.Value = body.Enabled;
            WaterTags.Value = string.Join(", ", body.Tags);
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void SelectWaterColorSlot(string slot)
    {
        WaterColorSlot.Value = slot;
        WaterActiveColor.Value = slot == "deep" ? WaterDeepColor.Peek : WaterShallowColor.Peek;
    }

    public void UpdateWaterActiveColor(Vector3 rgb)
    {
        WaterActiveColor.Value = rgb;
        if (WaterColorSlot.Peek == "deep") WaterDeepColor.Value = rgb;
        else WaterShallowColor.Value = rgb;
        NotifyWaterBodyChanged();
    }

    public void NotifyWaterBodyChanged()
    {
        if (!_suppressCallbacks) OnWaterBodyChanged?.Invoke();
    }

    public void SyncSelectedSpawn(LevelSpawn? spawn, SpawnValidation? validation)
    {
        _suppressCallbacks = true;
        try
        {
            HasSelectedSpawn.Value = spawn.HasValue;
            if (spawn is not { } sp)
            {
                SpawnName.Value = "";
                return;
            }
            SpawnName.Value = sp.Name;
            SpawnId.Value = sp.Id;
            SpawnTags.Value = string.Join(", ", sp.Tags);
            SpawnPosX.Value = Math.Round(sp.Position.X, 2);
            SpawnPosZ.Value = Math.Round(sp.Position.Y, 2);
            SpawnYaw.Value = Math.Round(sp.Yaw, 1);
            SpawnPitch.Value = Math.Round(sp.Pitch, 1);
            SpawnValid.Value = validation?.IsValid ?? true;
            SpawnValidationText.Value = validation?.Summary ?? "Valid";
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
            ObjScaleX.Value = Math.Round(obj.Scale.X, 3);
            ObjScaleY.Value = Math.Round(obj.Scale.Y, 3);
            ObjScaleZ.Value = Math.Round(obj.Scale.Z, 3);
            ObjLayer.Value = obj.Layer;
            ObjTags.Value = string.Join(", ", obj.Tags);
            ObjStatic.Value = obj.Static;
            ObjCastShadows.Value = obj.CastShadows;
            ObjCollider.Value = obj.Collider;
            ObjClearVegPadding.Value = Math.Round(obj.ClearVegetationPadding, 2);
            ObjMesh.Value = obj.Mesh.Length > 0 ? obj.Mesh : "(group)";
            var properties = new List<PropertyRow>(obj.Properties.Count);
            foreach (var (key, value) in obj.Properties) properties.Add(new PropertyRow(key, value.GetRawText()));
            properties.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            ObjProperties.Value = properties;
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

    public void SyncControls(EditorControlsSettings controls)
    {
        _suppressCallbacks = true;
        try
        {
            var m = controls.EffectiveMouse;
            var t = controls.EffectiveTrackpad;
            InputDevice.Value = controls.Device;
            MouseScrollAction.Value = m.ScrollAction;
            MouseLookSensitivity.Value = Math.Round(m.LookSensitivity, 2);
            MouseInvertX.Value = m.InvertX;
            MouseInvertY.Value = m.InvertY;
            TrackpadScrollAction.Value = t.ScrollAction;
            TrackpadScrollSensitivity.Value = Math.Round(t.ScrollSensitivity, 2);
            TrackpadLookSensitivity.Value = Math.Round(t.LookSensitivity, 2);
            TrackpadInvertScrollX.Value = t.InvertScrollX;
            TrackpadInvertScrollY.Value = t.InvertScrollY;
            TrackpadInvertLookX.Value = t.InvertLookX;
            TrackpadInvertLookY.Value = t.InvertLookY;
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    /// <summary>The settings as the Controls panel shows them.</summary>
    public EditorControlsSettings ReadControls() => new(InputDevice.Peek,
        new MouseControlSettings(MouseScrollAction.Peek, (float)MouseLookSensitivity.Peek, MouseInvertX.Peek, MouseInvertY.Peek),
        new TrackpadControlSettings(TrackpadScrollAction.Peek, (float)TrackpadScrollSensitivity.Peek,
            (float)TrackpadLookSensitivity.Peek, TrackpadInvertScrollX.Peek, TrackpadInvertScrollY.Peek,
            TrackpadInvertLookX.Peek, TrackpadInvertLookY.Peek));

    /// <summary>Sets <paramref name="state" /> from the Controls panel and reports the change.</summary>
    public void SetControl<T>(State<T> state, T value)
    {
        state.Value = value;
        if (!_suppressCallbacks) OnControlsChanged?.Invoke();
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
