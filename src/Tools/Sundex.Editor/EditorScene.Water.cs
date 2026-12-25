using OpenTK.Mathematics;
using Sundex.Editor.Terrain;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Water;

namespace Sundex.Editor;

// Water & Hydrology authoring: Lake/Polygon/River/Ocean creation, Inspector editing, 3D wireframe overlay,
// picking, one-click River spline attachment, and gizmo elevation/position/size dragging.
public sealed partial class EditorScene
{
    private static readonly Vector4 WaterOutlineColor = new(0.18f, 0.72f, 0.96f, 0.90f);
    private static readonly Vector4 WaterRiverColor = new(0.20f, 0.88f, 0.86f, 0.92f);

    private Guid? _selectedWaterBodyId;
    private LevelWaterBody? _dragWaterStart;

    private LevelWaterBody? SelectedWaterBody =>
        _selectedWaterBodyId is { } id ? ActiveLevel.FindWaterBody(id) : null;

    private void WireWaterCallbacks()
    {
        _state.OnAddWaterBody = kind =>
        {
            PlaceWaterBodyAt(AddTarget(0f, 18f), kind);
        };
        _state.OnGenerateWater = GenerateWater;
        _state.OnSelectWaterBody = id => SelectWaterBody(id);
        _state.OnWaterBodyChanged = ApplyWaterBodyFromUi;
        _state.OnDeleteSelectedWaterBody = DeleteSelectedWaterBody;
        _state.OnAttachWaterToActiveSpline = AttachWaterToActiveSpline;
        _state.OnToggleWaterPolygon = ToggleSelectedWaterPolygon;
    }

    private void SelectWaterBody(Guid id, bool showInspector = true)
    {
        if (ActiveLevel.FindWaterBody(id) is not { }) return;
        if (!IsShiftDown(_modifiers))
        {
            _selection.Clear();
            _selectedLightId = null;
            _selectedVolumeId = null;
            _selectedAudioEmitterId = null;
            _state.SyncSelectedObject(null);
        }
        _selectedSpawnIndex = -1;
        _selectedWaterBodyId = id;
        if (showInspector) _state.RightTab.Value = "water";
        SyncMarkersUi();
        RefreshOutliner();
    }

    private void SyncWaterBodiesUi()
    {
        var bodies = ActiveLevel.WaterBodies;
        var filter = bodies.Count > MaxSplineRows ? _state.OutlinerFilter.Peek.Trim() : "";
        var rows = new List<WaterBodyRow>(Math.Min(bodies.Count, MaxSplineRows));
        foreach (var wb in bodies)
        {
            // As the splines.
            if (wb.Id != _selectedWaterBodyId && (rows.Count >= MaxSplineRows || !wb.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))) continue;
            var kindLabel = wb.Kind switch
            {
                WaterBodyKind.River => "river",
                WaterBodyKind.Ocean => "ocean",
                _ => wb.Polygon.Count >= 3 ? "poly" : "lake"
            };
            rows.Add(new WaterBodyRow(wb.Id, wb.Name, kindLabel, wb.Id == _selectedWaterBodyId, wb.Enabled));
        }
        _state.WaterBodyRows.Value = rows;
        _state.WaterBodyCount.Value = bodies.Count;
        SyncSelectedWaterBodyUi(SelectedWaterBody);
    }

    private void SyncSelectedWaterBodyUi(LevelWaterBody? selected)
    {
        var splineName = selected is { Kind: WaterBodyKind.River, SplineId: { } sid }
            ? ActiveLevel.FindSpline(sid)?.Name ?? "(missing spline)"
            : "None";
        _state.SyncSelectedWaterBody(selected, splineName);
    }

    private void PlaceWaterBodyAt(Vector3 worldPos, WaterBodyKind kind)
    {
        if (kind == WaterBodyKind.River)
        {
            AttachWaterToActiveSpline();
            return;
        }

        var n = ActiveLevel.WaterBodies.Count + 1;
        var groundY = _runtime.World.HeightAt(worldPos.X, worldPos.Z);
        var elev = kind == WaterBodyKind.Ocean ? groundY - 2.0f : groundY + 0.8f;
        var body = new LevelWaterBody
        {
            Name = kind == WaterBodyKind.Ocean ? $"Ocean {n}" : $"Lake {n}",
            Kind = kind,
            Elevation = MathF.Round(elev, 2),
            Center = worldPos.Xz,
            HalfExtents = new Vector2(24f, 24f),
            WaveScale = kind == WaterBodyKind.Ocean ? 1.35f : 0.85f,
            Clarity = kind == WaterBodyKind.Ocean ? 9.0f : 6.0f,
            ShallowColor = kind == WaterBodyKind.Ocean ? new Vector3(0.10f, 0.28f, 0.30f) : new Vector3(0.15f, 0.17f, 0.11f),
            DeepColor = kind == WaterBodyKind.Ocean ? new Vector3(0.012f, 0.050f, 0.085f) : new Vector3(0.010f, 0.032f, 0.022f),
            FlowSpeed = 0f
        };
        _runtime.AddWaterBody(body);
        var idx = ActiveLevel.WaterBodies.FindIndex(w => w.Id == body.Id);
        _undo.Push(new WaterBodyEditCommand(_runtime, null, body, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SelectWaterBody(body.Id);
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Added {body.Name} at Y={body.Elevation:F1}m";
    }

    /// <summary>Fills the hollows around the camera with lakes and carves the streams between them, as one undo step.</summary>
    private void GenerateWater()
    {
        var radius = Math.Clamp((float)_state.WaterGenerateRadius.Peek, 50f, 1000f);
        var steps = new List<IUndoCommand>();
        var water = AddGeneratedWater(_camera.Position.Xz, radius, (float)_state.WaterGenerateWetness.Peek, steps);
        if (steps.Count == 0)
        {
            _state.StatusMessage.Value = "Found no room for water here. Try a larger radius or more wetness";
            return;
        }
        _undo.Push(new CompositeUndoCommand("Generate water", steps));
        SyncMarkersUi();
        SyncSplineUi();
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Added {water.Lakes.Count} lakes and {water.Streams.Count} streams";
    }

    private GeneratedWater AddGeneratedWater(Vector2 center, float radius, float wetness, List<IUndoCommand> steps)
    {
        var water = WaterGenerator.Generate(_runtime.World, center, radius, wetness);
        var touched = new List<Guid>();
        foreach (var lake in water.Lakes) Add(lake);
        foreach (var (course, body) in water.Streams)
        {
            steps.Add(new SplineEditCommand(ActiveLevel, null, course, ActiveLevel.Splines.Count, () => { }));
            ActiveLevel.Splines.Add(course);
            SplineLayers.Change(ActiveLevel, course, course, SplineStampPlace.Top, steps, touched);
            Add(body);
        }
        FollowSplines(touched, steps);
        return water;

        void Add(LevelWaterBody body)
        {
            steps.Add(new WaterBodyEditCommand(_runtime, null, body, ActiveLevel.WaterBodies.Count,
                () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
            _runtime.AddWaterBody(body);
        }
    }

    private void AttachWaterToActiveSpline()
    {
        if (ActiveSpline() is not { Points.Count: >= 2 } sp)
        {
            _state.StatusMessage.Value = "Select a River spline with at least 2 points first";
            return;
        }

        // Reuse existing water body linked to this spline if one already exists.
        var existing = ActiveLevel.WaterBodies.FirstOrDefault(w => w.Kind == WaterBodyKind.River && w.SplineId == sp.Id);
        if (existing is not null)
        {
            SelectWaterBody(existing.Id);
            _state.StatusMessage.Value = $"Selected linked river water '{existing.Name}'";
            return;
        }

        // Ensure spline kind is River so riverbed carving and hydrology match.
        if (sp.Kind != SplineKind.River)
        {
            var updatedSpline = sp with { Kind = SplineKind.River };
            CommitSplineEdit(sp, updatedSpline);
            sp = updatedSpline;
        }

        var body = new LevelWaterBody
        {
            Name = $"{sp.Name} Water",
            Kind = WaterBodyKind.River,
            SplineId = sp.Id,
            Elevation = -0.15f,
            Center = sp.Points[0].Position.Xz,
            WaveScale = 0.55f,
            Clarity = 4.5f,
            FlowSpeed = 1.6f,
            FoamThreshold = 0.55f
        };
        _runtime.AddWaterBody(body);
        var idx = ActiveLevel.WaterBodies.FindIndex(w => w.Id == body.Id);
        _undo.Push(new WaterBodyEditCommand(_runtime, null, body, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SelectWaterBody(body.Id);
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Attached water ribbon to '{sp.Name}'";
    }

    private void ToggleSelectedWaterPolygon()
    {
        if (SelectedWaterBody is not { Kind: WaterBodyKind.Lake } before) return;
        IReadOnlyList<Vector2> nextPoly;
        if (before.Polygon.Count >= 3)
        {
            nextPoly = [];
        }
        else
        {
            var hx = MathF.Max(2f, before.HalfExtents.X);
            var hz = MathF.Max(2f, before.HalfExtents.Y);
            // Generate an 8-vertex octagon footprint around Center for organic ponds/lakes.
            var pts = new Vector2[8];
            for (var i = 0; i < 8; i++)
            {
                var ang = i * MathF.Tau / 8f + MathF.PI / 8f;
                pts[i] = new Vector2(MathF.Cos(ang) * hx, MathF.Sin(ang) * hz);
            }
            nextPoly = pts;
        }
        var after = before with { Polygon = nextPoly };
        var idx = ActiveLevel.WaterBodies.FindIndex(w => w.Id == before.Id);
        _runtime.UpdateWaterBody(after);
        _undo.Push(new WaterBodyEditCommand(_runtime, before, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        if (after.Name != before.Name || after.Enabled != before.Enabled || after.Kind != before.Kind)
            SyncWaterBodiesUi();
        else
            SyncSelectedWaterBodyUi(after);
        SyncUndoAndChunksUi();
    }

    private void ApplyWaterBodyFromUi()
    {
        if (SelectedWaterBody is not { } before) return;
        var after = before with
        {
            Name = _state.WaterName.Peek.Trim() is { Length: > 0 } name ? name : before.Name,
            Elevation = (float)(_state.WaterElevation.Peek ?? before.Elevation),
            Center = new Vector2(
                (float)(_state.WaterCenterX.Peek ?? before.Center.X),
                (float)(_state.WaterCenterZ.Peek ?? before.Center.Y)),
            HalfExtents = new Vector2(
                MathF.Max(0.5f, (float)(_state.WaterHalfExtentX.Peek ?? before.HalfExtents.X)),
                MathF.Max(0.5f, (float)(_state.WaterHalfExtentZ.Peek ?? before.HalfExtents.Y))),
            Clarity = Math.Clamp((float)_state.WaterClarity.Peek, 0.25f, 40f),
            WaveScale = Math.Clamp((float)_state.WaterWaveScale.Peek, 0f, 3f),
            FlowSpeed = Math.Clamp((float)_state.WaterFlowSpeed.Peek, 0f, 12f),
            FoamThreshold = Math.Clamp((float)_state.WaterFoamThreshold.Peek, 0f, 3f),
            RefractionStrength = Math.Clamp((float)_state.WaterRefractionStrength.Peek, 0f, 0.2f),
            Roughness = Math.Clamp((float)_state.WaterRoughness.Peek, 0.02f, 0.65f),
            ShallowColor = _state.WaterShallowColor.Peek,
            DeepColor = _state.WaterDeepColor.Peek,
            Enabled = _state.WaterEnabled.Peek,
            Tags = ParseTags(_state.WaterTags.Peek)
        };
        if (after == before) return;
        var idx = ActiveLevel.WaterBodies.FindIndex(w => w.Id == before.Id);
        _runtime.UpdateWaterBody(after);
        _undo.Push(new WaterBodyEditCommand(_runtime, before, after, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        if (after.Name != before.Name || after.Enabled != before.Enabled || after.Kind != before.Kind)
            SyncWaterBodiesUi();
        else
            SyncSelectedWaterBodyUi(after);
        SyncUndoAndChunksUi();
    }

    private void DeleteSelectedWaterBody()
    {
        if (SelectedWaterBody is not { } before) return;
        var removed = _runtime.RemoveWaterBody(before.Id, out var idx);
        if (removed is null) return;
        _selectedWaterBodyId = null;
        _undo.Push(new WaterBodyEditCommand(_runtime, removed, null, idx, () => { SyncMarkersUi(); SyncUndoAndChunksUi(); }));
        SyncMarkersUi();
        SyncUndoAndChunksUi();
        _state.StatusMessage.Value = $"Deleted {removed.Name}";
    }

    private bool PickWaterBody(Vector3 origin, Vector3 direction, out Guid id)
    {
        id = Guid.Empty;
        if (MathF.Abs(direction.Y) < 1e-4f) return false;

        var bestT = float.MaxValue;
        foreach (var wb in ActiveLevel.WaterBodies)
        {
            if (wb.Kind == WaterBodyKind.Ocean) continue;
            if (wb.Kind == WaterBodyKind.Lake)
            {
                var t = (wb.Elevation - origin.Y) / direction.Y;
                if (t <= 0f || t >= bestT) continue;
                var hit = origin + direction * t;
                if (wb.ComputeLakeBoundsXZ() is { } b
                    && hit.X >= b.MinXZ.X && hit.X <= b.MaxXZ.X
                    && hit.Z >= b.MinXZ.Y && hit.Z <= b.MaxXZ.Y)
                {
                    bestT = t;
                    id = wb.Id;
                }
            }
            else if (wb.Kind == WaterBodyKind.River && wb.SplineId is { } sid && ActiveLevel.FindSpline(sid) is { Points.Count: >= 2 } sp)
            {
                var pt = sp.Points[0].Position + Vector3.UnitY * wb.Elevation;
                var t = Vector3.Dot(pt - origin, direction);
                if (t <= 0f || t >= bestT) continue;
                var closest = origin + direction * t;
                var rad = MathF.Max(1.0f, sp.Width * 0.5f);
                if ((closest - pt).LengthSquared <= rad * rad)
                {
                    bestT = t;
                    id = wb.Id;
                }
            }
        }
        return id != Guid.Empty;
    }

    private Vector3 WaterBodyGizmoOrigin(LevelWaterBody wb)
    {
        if (wb.Kind == WaterBodyKind.River && wb.SplineId is { } sid && ActiveLevel.FindSpline(sid) is { Points.Count: >= 1 } sp)
            return sp.Points[0].Position + Vector3.UnitY * wb.Elevation;
        if (wb.Kind == WaterBodyKind.Ocean)
            return new Vector3(_editorCamera.Position.X, wb.Elevation, _editorCamera.Position.Z);
        return new Vector3(wb.Center.X, wb.Elevation, wb.Center.Y);
    }

    private void DrawWaterBodiesOverlay()
    {
        foreach (var wb in ActiveLevel.WaterBodies)
        {
            var selected = wb.Id == _selectedWaterBodyId;
            var alpha = wb.Enabled ? (selected ? 1.0f : 0.55f) : 0.25f;
            if (!selected && !_state.ShowSplines.Peek) continue;
            var col = (selected ? ActiveColor : wb.Kind == WaterBodyKind.River ? WaterRiverColor : WaterOutlineColor) with { W = alpha };
            var width = selected ? 2.5f : 1.5f;

            if (wb.Kind == WaterBodyKind.Lake)
            {
                var y = wb.Elevation + 0.05f;
                if (wb.Polygon.Count >= 3)
                {
                    for (var i = 0; i < wb.Polygon.Count; i++)
                    {
                        var a = wb.Center + wb.Polygon[i];
                        var b = wb.Center + wb.Polygon[(i + 1) % wb.Polygon.Count];
                        _debug.Line(new Vector3(a.X, y, a.Y), new Vector3(b.X, y, b.Y), col, DebugDepth.Tested, width);
                    }
                }
                else
                {
                    var minX = wb.Center.X - wb.HalfExtents.X;
                    var maxX = wb.Center.X + wb.HalfExtents.X;
                    var minZ = wb.Center.Y - wb.HalfExtents.Y;
                    var maxZ = wb.Center.Y + wb.HalfExtents.Y;
                    var p0 = new Vector3(minX, y, minZ);
                    var p1 = new Vector3(maxX, y, minZ);
                    var p2 = new Vector3(maxX, y, maxZ);
                    var p3 = new Vector3(minX, y, maxZ);
                    _debug.Line(p0, p1, col, DebugDepth.Tested, width);
                    _debug.Line(p1, p2, col, DebugDepth.Tested, width);
                    _debug.Line(p2, p3, col, DebugDepth.Tested, width);
                    _debug.Line(p3, p0, col, DebugDepth.Tested, width);
                }
                if (selected)
                    DrawCross(new Vector3(wb.Center.X, y, wb.Center.Y), 1.2f, ActiveColor);
            }
            else if (wb.Kind == WaterBodyKind.River && selected && wb.SplineId is { } sid && ActiveLevel.FindSpline(sid) is { Points.Count: >= 2 } sp)
            {
                var samples = LevelSplineMath.SampleBySpacing(sp, MathF.Max(1.5f, sp.Width * 0.4f));
                var hw = MathF.Max(0.25f, sp.Width * 0.5f);
                for (var i = 0; i < samples.Count - 1; i++)
                {
                    var a = samples[i];
                    var b = samples[i + 1];
                    var tA = a.Tangent.Xz;
                    if (tA.LengthSquared > 1e-6f) tA.Normalize(); else tA = Vector2.UnitY;
                    var rA = new Vector2(-tA.Y, tA.X) * hw;
                    var tB = b.Tangent.Xz;
                    if (tB.LengthSquared > 1e-6f) tB.Normalize(); else tB = Vector2.UnitY;
                    var rB = new Vector2(-tB.Y, tB.X) * hw;
                    var yA = a.Position.Y + wb.Elevation + 0.06f;
                    var yB = b.Position.Y + wb.Elevation + 0.06f;
                    _debug.Line(new Vector3(a.Position.X - rA.X, yA, a.Position.Z - rA.Y), new Vector3(b.Position.X - rB.X, yB, b.Position.Z - rB.Y), col, DebugDepth.Tested, width);
                    _debug.Line(new Vector3(a.Position.X + rA.X, yA, a.Position.Z + rA.Y), new Vector3(b.Position.X + rB.X, yB, b.Position.Z + rB.Y), col, DebugDepth.Tested, width);
                }
            }
        }
    }
}
