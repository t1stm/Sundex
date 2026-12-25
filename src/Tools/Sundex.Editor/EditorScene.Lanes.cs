using System.Diagnostics;
using System.Globalization;
using OpenTK.Mathematics;
using Sundex.Components.Panels;
using Sundex.Editor.Gizmos;
using Sundex.Editor.Terrain;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Editor;

// The lanes of paved roads, and the junctions where they meet.
public sealed partial class EditorScene
{
    private static readonly Vector4 JunctionColor = new(1f, 1f, 1f, 0.55f);
    private static readonly Vector4 JointColor = new(1f, 1f, 1f, 0.2f);

    // What's around the camera, and the lists that the next look around fills.
    private List<RoadJunction> _nearJunctions = [], _foundJunctions = [];
    private readonly List<JunctionArm> _looseEnds = [];
    private readonly List<LaneEnd> _laneEnds = [];
    private double _junctionsSoughtAt = double.MinValue;
    private int _junctionsMissed;
    private RoadJunction? _junction;

    // The picked end of a lane, and those it can be connected to.
    private LaneEnd? _laneEnd;
    private List<LaneTarget> _laneTargets = [];
    private bool _draggingLane;
    private bool _laneWasPicked;

    // Where ends of roads around the camera could meet.
    private List<RoadMeeting> _meetings = [];

    // What's under the cursor, and what a click there would do.
    private LaneEnd? _hoveredEnd;
    private LaneTarget? _hoveredTarget;
    private RoadMeeting? _hoveredMeeting;
    private LevelSpline? _laneRoad;
    private string _laneHint = "";
    private (Vector3 At, bool TakesAll, bool IsThere) _hoveredWith;
    private bool _lanesChanged = true;

    private void WireLanes()
    {
        _state.OnEditLane = edit =>
        {
            var lane = _state.SelectedLane.Peek;
            EditLanes(lanes =>
            {
                if (lane >= 0 && lane < lanes.Length) lanes[lane] = edit(lanes[lane]);
                return lanes;
            }, changed: lane);
        };
        _state.OnAddLane = () =>
        {
            var count = _state.Lanes.Peek.Count;
            if (count == 0) return;
            if (count >= RoadLanes.Most)
            {
                ShowHud($"A road can't have more than {RoadLanes.Most} lanes");
                return;
            }
            var lane = _state.SelectedLane.Peek is >= 0 and var picked && picked < count ? picked : RoadAlignment.Driven(_state.Lanes.Peek).Last;
            if (EditLanes(lanes => LaneTool.Doubled(lanes, lane), i => i <= lane ? i : i + 1, lane + 1)) _state.SelectedLane.Value = lane + 1;
        };
        _state.OnRemoveLane = () => RemoveSelectedLane();
        _state.OnMoveLane = by =>
        {
            var (lane, to) = (_state.SelectedLane.Peek, _state.SelectedLane.Peek + by);
            if (lane < 0 || to < 0 || Math.Max(lane, to) >= _state.Lanes.Peek.Count) return;
            EditLanes(lanes => LaneTool.Swapped(lanes, lane, to), i => i == lane ? to : i == to ? lane : i);
            _state.SelectedLane.Value = to;
        };
        _state.OnLaneLayoutMenu = anchor => ShowMenuBelow(anchor, LaneLayoutMenu());
        _state.OnSplitRoad = SplitRoad;
        _state.OnToggleEmergencyLanes = ToggleEmergencyLanes;
        _state.OnTakeLane = TakeLane;

        _state.OnEditJunction = edit =>
        {
            if (_junction is { } junction) SetJunction(junction, edit(LaneTool.SettingsOf(junction)));
        };
        _state.OnToggleTurn = (arm, turn) =>
        {
            if (_junction is { } junction && arm < junction.Arms.Length) SetJunction(junction, LaneTool.ToggleTurn(junction, junction.Arms[arm], turn));
        };
        _state.OnToggleCrosswalk = ToggleCrosswalk;
        _state.OnToggleTurnLane = ToggleTurnLane;
        _state.OnResetJunction = () =>
        {
            if (_junction is { Settings: not null } junction) SetJunction(junction, new LevelJunction());
        };
        _state.OnDisconnectLane = index =>
        {
            if (_laneEnd is { } end && index < _laneTargets.Count && _laneTargets[index] is { IsLed: true } target) Connect(end, target, takesAll: false);
        };
        _state.OnLeaveLaneToRoads = LeaveToRoads;
        _state.OnCloseLane = () =>
        {
            if (_laneEnd is { LeadsIn: true, Junction: { } junction } end) SetJunction(junction, LaneTool.Led(junction, end.Port.Ref, []));
        };
    }

    // ---- Lanes ----

    /// <summary>Changes the lanes of the active road. False when that changed nothing.</summary>
    /// <param name="moved">Gives where a lane went, or -1 for one that's gone. They stay in place without it.</param>
    /// <param name="changed">The lane that it's about, which the others don't move for.</param>
    private bool EditLanes(Func<RoadLane[], RoadLane[]> edit, Func<int, int>? moved = null, int? changed = null)
    {
        if (ActiveSpline() is not { Road: not null } sp) return false;
        var after = LaneTool.WithLanes(sp, edit(LaneTool.Fitted(sp)), changed);
        if (ReferenceEquals(after, sp)) return false;
        CommitSplineEdit(sp, after, moved);
        return true;
    }

    private bool RemoveSelectedLane()
    {
        var lane = _state.SelectedLane.Peek;
        if (_state.Tool.Peek != EditorTool.Spline || _state.EditsJunctions.Peek || lane < 0 || lane >= _state.Lanes.Peek.Count) return false;
        if (_state.Lanes.Peek.Count == 1)
        {
            ShowHud("A road has at least one lane");
            return true;
        }
        EditLanes(lanes => LaneTool.Without(lanes, lane), i => i == lane ? -1 : i > lane ? i - 1 : i, lane);
        _state.SelectedLane.Value = Math.Min(lane, _state.Lanes.Peek.Count - 1);
        return true;
    }

    private IReadOnlyList<MenuItemSpec> LaneLayoutMenu()
    {
        var items = new List<MenuItemSpec>();
        foreach (var (name, lanes) in LaneTool.Layouts)
            items.Add(new MenuItemSpec(name, () =>
            {
                if (ActiveSpline() is not { Road: { } road } sp) return;
                _state.SelectedLane.Value = -1;
                // A one-way road goes on running the way it did, and lanes run on from those of the roads before and after it.
                var isTurned = RoadLanes.IsOneWay(road.Lanes, out var forward) && !forward && RoadLanes.IsOneWay(lanes, out _);
                var after = LaneTool.WithLanes(sp, isTurned ? RoadLanes.Turned(lanes) : [.. lanes]);
                CommitSplineEdit(sp, LaneTool.Beside(after, RoadAlignment.OffsetFor(ActiveLevel.Splines, after)), _ => -1);
            }));
        items.Add(MenuItemSpec.Separator);
        items.Add(new MenuItemSpec("Swap directions", () =>
        {
            if (ActiveSpline() is not { Road: { } road } sp) return;
            _state.SelectedLane.Value = -1;
            CommitSplineEdit(sp, LaneTool.Beside(LaneTool.WithLanes(sp, RoadLanes.Turned(LaneTool.Fitted(sp))), -road.Offset), i => road.Lanes.Count - 1 - i);
        }));
        items.Add(new MenuItemSpec("Line up with the next roads", () =>
        {
            if (ActiveSpline() is { Road: not null } sp) CommitSplineEdit(sp, LaneTool.Beside(sp, RoadAlignment.OffsetFor(ActiveLevel.Splines, sp)));
        }));
        return items;
    }

    /// <summary>Selects the lane under the cursor. False when the cursor isn't over the active road.</summary>
    private bool PickLane()
    {
        if (!_hasCursorHit || ActiveSpline() is not { Road: not null } sp || RoadPath.Create(sp) is not { } path ||
            !path.TryLocate(_cursorHit.Xz, out _, out var side) || MathF.Abs(side) > path.HalfWidth) return false;
        var lanes = LaneTool.Fitted(sp);
        var (lane, right) = (0, lanes[0].Width - path.HalfWidth);
        while (lane < lanes.Length - 1 && side > right) right += lanes[++lane].Width;
        _state.SelectedLane.Value = lane;
        _selectedSplinePoint = -1;
        return true;
    }

    private void SyncLaneUi(LevelSpline spline)
    {
        var lanes = LaneTool.Fitted(spline);
        if (_laneSpline != spline.Id) _state.SelectedLane.Value = -1;
        _laneSpline = spline.Id;
        if (!lanes.AsSpan().SequenceEqual(_state.Lanes.Peek as RoadLane[] ?? [])) _state.Lanes.Value = lanes;
        if (_state.SelectedLane.Peek >= lanes.Length) _state.SelectedLane.Value = -1;
    }

    private Guid _laneSpline;

    /// <summary>Gives the active road, and all the roads that it goes on as under the same name, emergency lanes, or takes them away.</summary>
    private void ToggleEmergencyLanes()
    {
        if (ActiveSpline() is not { Road.HasRails: false } sp) return;
        var isWanted = !LaneTool.HasEmergencyLane(sp);
        var edits = new List<(LevelSpline Before, LevelSpline After)>();
        var ways = new List<Func<int, int>>();
        foreach (var piece in LaneTool.WholeRoad(ActiveLevel.Splines, sp))
        {
            var after = LaneTool.WithEmergencyLanes(piece, isWanted, out var moved);
            if (ReferenceEquals(after, piece)) continue;
            edits.Add((piece, after));
            ways.Add(moved);
        }
        if (edits.Count == 0) return;
        _undo.EndGesture();
        _state.SelectedLane.Value = -1;
        var steps = new List<IUndoCommand>();
        var touched = new List<Guid>();
        SplineLayers.Change(ActiveLevel, edits.FindAll(e => e.Before.Stamp is not null), SplineStampPlace.Keep, steps, touched);
        foreach (var (before, after) in edits)
            if (before.Stamp is null) Replace(before, after, steps, touched);
        FollowSplines(touched, steps);
        for (var i = 0; i < edits.Count; i++) FollowJunctions(edits[i].After, [], ways[i], steps);
        _undo.Push(new CompositeUndoCommand($"{(isWanted ? "Add" : "Remove")} emergency lanes, {sp.Name}", steps));
        SyncSplineUi();
        SyncUndoAndChunksUi();
        ShowHud((isWanted ? "Added emergency lanes along " : "Removed the emergency lanes along ") + (edits.Count == 1 ? "this road" : $"{edits.Count} pieces of {sp.Name}"), 3f);
    }

    // For splines that didn't shape the ground.
    private void Replace(LevelSpline before, LevelSpline after, List<IUndoCommand> steps, List<Guid> touched)
    {
        var index = ActiveLevel.Splines.FindIndex(s => s.Id == before.Id);
        if (index < 0) return;
        ActiveLevel.Splines[index] = after;
        steps.Add(new SplineEditCommand(ActiveLevel, before, after, index, () => { }));
        touched.Add(after.Id);
    }

    // ---- Ends on the lanes of other roads ----

    private Road? _endRoad;

    /// <summary>The road with an end, or both, on the lanes of the roads that they're over. Ctrl leaves them where they are.</summary>
    private LevelSpline AttachEnds(LevelSpline spline, bool start, bool finish)
    {
        if (spline.Road is null || spline.Closed || spline.Points.Count < 2) return spline;
        foreach (var atStart in (ReadOnlySpan<bool>)[true, false])
        {
            if (!(atStart ? start : finish)) continue;
            spline = IsControlDown(_modifiers) ? RoadAlignment.Release(spline, atStart) : RoadAlignment.Attach(_runtime.World.Roads, spline, atStart);
        }
        return spline;
    }

    /// <summary>Whether the selected point is an end of the active road, and which.</summary>
    private bool IsAtRoadEnd(LevelSpline spline, out bool atStart)
    {
        atStart = _selectedSplinePoint == 0;
        return spline is { Road.HasRails: false, Closed: false, Points.Count: >= 2 } && (atStart || _selectedSplinePoint == spline.Points.Count - 1);
    }

    private void SyncEndUi(LevelSpline spline)
    {
        _endRoad = null;
        if (IsAtRoadEnd(spline, out var atStart))
        {
            var on = atStart ? spline.Road!.StartOn : spline.Road!.FinishOn;
            _runtime.World.Roads.Sync(ActiveLevel);
            _endRoad = _runtime.World.Roads.Of(on?.Road) ?? RoadAlignment.Along(_runtime.World.Roads, spline, atStart);
            _state.EndLane.Value = _endRoad is not null && on is { } place ? place.Lane : -1;
            var (first, last) = RoadAlignment.Driven(spline.Road.Lanes);
            _state.EndLaneCount.Value = last - first + 1;
        }
        var lanes = _endRoad is { } road ? LaneTool.Fitted(road.Spline) : [];
        if (!lanes.AsSpan().SequenceEqual(_state.EndRoadLanes.Peek as RoadLane[] ?? [])) _state.EndRoadLanes.Value = lanes;
        _state.EndRoadName.Value = _endRoad?.Spline.Name ?? "";
    }

    /// <summary>Has the selected end take a lane of the road that it's on, or those that the roads choose without one.</summary>
    private void TakeLane(int? lane)
    {
        if (ActiveSpline() is not { } sp || _endRoad is not { } other || !IsAtRoadEnd(sp, out var atStart)) return;
        var (first, last) = RoadAlignment.Driven(other.Spline.Road!.Lanes);
        if (lane is { } picked) lane = Math.Clamp(picked, first, Math.Max(first, last - _state.EndLaneCount.Peek + 1));
        CommitSplineEdit(sp, RoadAlignment.Take(other, sp, atStart, lane));
    }

    private void DrawEndLanes()
    {
        if (_endRoad is not { } road || _state.EndLane.Peek < 0 || ActiveSpline() is not { } sp || !IsAtRoadEnd(sp, out _)) return;
        for (var i = 0; i < _state.EndLaneCount.Peek; i++)
            LaneTool.DrawLane(_debug, road.Path, _state.EndRoadLanes.Peek, _state.EndLane.Peek + i, sp.Points[_selectedSplinePoint].Position, 40f);
    }

    /// <summary>Cuts the active road in two at the selected point, each with lanes, sidewalks and other settings of its own.</summary>
    private void SplitRoad()
    {
        if (ActiveSpline() is not { } sp || LaneTool.Split(sp, _selectedSplinePoint) is not var (first, second))
        {
            ShowHud("Select a point between the ends of the road to split it there", 3f);
            return;
        }
        _undo.EndGesture();
        var steps = new List<IUndoCommand>();
        PartRoad(sp, first, second, null, steps);
        _undo.Push(new CompositeUndoCommand($"Split road {sp.Name}", steps));
        _activeSplineId = second.Id;
        _selectedSplinePoint = -1;
        SyncSplineUi();
        SyncUndoAndChunksUi();
        RefreshOutliner();
        ShowHud("Split the road. This is the part after the point", 3f);
    }

    /// <summary>Puts the two parts of a road that was cut in its place, with all that belongs to it.</summary>
    /// <param name="at">The junction that it was cut in the middle of, if any.</param>
    private void PartRoad(LevelSpline sp, LevelSpline first, LevelSpline second, RoadJunction? at, List<IUndoCommand> steps)
    {
        var touched = new List<Guid>();
        var index = ActiveLevel.Splines.FindIndex(s => s.Id == sp.Id) + 1;
        ActiveLevel.Splines.Insert(index, second);
        steps.Add(new SplineEditCommand(ActiveLevel, null, second, index, () => { }));
        if (sp.Stamp is not null)
        {
            SplineLayers.Change(ActiveLevel, sp, first, SplineStampPlace.Keep, steps, touched);
            SplineLayers.Change(ActiveLevel, second, second, SplineStampPlace.Keep, steps, touched);
        }
        else
        {
            ActiveLevel.Splines[index - 1] = first;
            steps.Add(new SplineEditCommand(ActiveLevel, sp, first, index - 1, () => { }));
            touched.AddRange([first.Id, second.Id]);
        }

        // What stands along the second part, and what was chosen for the junctions there, goes with it.
        var props = new List<(LevelObject? Before, LevelObject? After)>();
        foreach (var prop in ActiveLevel.Objects)
            if (prop.SplineLink is { } link && link.SplineId == sp.Id && IsOnSecond(prop.Position.Xz))
                props.Add((prop, prop with { SplineLink = link with { SplineId = second.Id } }));
        ApplyProps(props, steps);
        var prefabs = new PrefabChanges();
        foreach (var instance in ActiveLevel.PrefabInstances)
            if (instance.SplineLink is { } link && link.SplineId == sp.Id && IsOnSecond(instance.Position.Xz))
                prefabs.Add(instance, instance with { SplineLink = link with { SplineId = second.Id } });
        ApplyPrefabs(prefabs, steps);
        foreach (var junction in ActiveLevel.Junctions.ToArray())
            if (junction.Id == at?.Settings?.Id) ReplaceJunction(junction, LaneTool.Parted(junction, sp.Id, second.Id), steps);
            else if (IsOnSecond(junction.Position)) ReplaceJunction(junction, LaneTool.Renamed(junction, sp.Id, second.Id), steps);
        foreach (var other in ActiveLevel.Splines.ToArray())
        {
            if (other.Road is not { } road || road.StartOn?.Road != sp.Id && road.FinishOn?.Road != sp.Id) continue;
            if (road.StartOn is { } start && start.Road == sp.Id && IsOnSecond(other.Points[0].Position.Xz)) road = road with { StartOn = start with { Road = second.Id } };
            if (road.FinishOn is { } finish && finish.Road == sp.Id && IsOnSecond(other.Points[^1].Position.Xz)) road = road with { FinishOn = finish with { Road = second.Id } };
            if (!ReferenceEquals(road, other.Road)) Replace(other, other with { Road = road }, steps, touched);
        }

        FollowSplines(touched, steps);

        bool IsOnSecond(Vector2 at) => DistanceTo(second, at) < DistanceTo(first, at);

        static float DistanceTo(LevelSpline spline, Vector2 at) =>
            LevelSplineMath.ClosestPointXZ(LevelSplineMath.SamplePolyline(spline, 16), spline, at, out var distance, out _, out _, out _, out _) ? distance : float.MaxValue;
    }

    // ---- What was chosen for junctions, while roads change ----

    /// <summary>The junctions of a road that something was chosen for.</summary>
    private List<RoadJunction> ChosenJunctionsOf(LevelSpline spline)
    {
        var chosen = new List<RoadJunction>();
        if (ActiveLevel.Junctions.Count == 0 || spline.Road is null || spline.Points.Count < 2) return chosen;
        var (min, max) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        foreach (var point in spline.Points) (min, max) = (Vector2.ComponentMin(min, point.Position.Xz), Vector2.ComponentMax(max, point.Position.Xz));
        const float around = 60f;
        if (!ActiveLevel.Junctions.Exists(j => (Vector2.Clamp(j.Position, min, max) - j.Position).LengthSquared < around * around)) return chosen;
        _runtime.World.Roads.Sync(ActiveLevel);
        foreach (var junction in _runtime.World.Roads.Of(spline.Id)?.Junctions ?? [])
            if (junction.Settings is not null) chosen.Add(junction);
        return chosen;
    }

    /// <summary>Has what was chosen for a road's junctions follow them, and the lanes it's about, after the road changed.</summary>
    private void FollowJunctions(LevelSpline road, List<RoadJunction> before, Func<int, int>? moved, List<IUndoCommand> steps)
    {
        if (moved is not null)
        {
            foreach (var junction in ActiveLevel.Junctions.ToArray())
                ReplaceJunction(junction, LaneTool.Follow(junction, road.Id, road.Road?.Lanes ?? [], moved), steps);
            // Roads that end on some of its lanes.
            var ends = new List<(LevelSpline Before, LevelSpline After)>();
            foreach (var other in ActiveLevel.Splines)
                if (LaneTool.FollowLanes(other, road.Id, moved) is var after && !ReferenceEquals(after, other)) ends.Add((other, after));
            foreach (var (other, after) in ends) Replace(other, after, steps, []);
            if (ends.Count > 0) ActiveLevel.SyncSplines();
        }
        if (before.Count == 0) return;
        _runtime.World.Roads.Sync(ActiveLevel);
        var now = _runtime.World.Roads.Of(road.Id)?.Junctions ?? [];
        foreach (var junction in before)
        {
            RoadJunction? same = null;
            foreach (var other in now)
                if (other.IsSamePlace(junction) && (same is null || Vector2.DistanceSquared(other.Position, junction.Position) < Vector2.DistanceSquared(same.Position, junction.Position)))
                    same = other;
            if (same is null || ActiveLevel.Junctions.Find(j => j.Id == junction.Settings!.Id) is not { } settings) continue;
            // As far from the middle as it was.
            var by = same.Position - junction.Position;
            if (by.LengthSquared > 0.01f) ReplaceJunction(settings, settings with { Position = settings.Position + by }, steps);
        }
    }

    private void ReplaceJunction(LevelJunction before, LevelJunction after, List<IUndoCommand> steps)
    {
        if (ReferenceEquals(before, after)) return;
        var command = new JunctionEditCommand(ActiveLevel, before, after.IsPlain ? null : after, () => { });
        command.Redo();
        steps.Add(command);
    }

    // ---- Junctions ----

    private void SetJunction(RoadJunction junction, LevelJunction settings)
    {
        settings = settings with { Id = junction.Settings?.Id ?? settings.Id, Position = junction.Settings?.Position ?? junction.Position };
        var after = settings.IsPlain ? null : settings;
        if (junction.Settings is null && after is null) return;
        _undo.EndGesture();
        var command = new JunctionEditCommand(ActiveLevel, junction.Settings, after, SyncJunctionUi);
        command.Redo();
        _undo.Push(command);
        SyncUndoAndChunksUi();
    }

    private void ToggleCrosswalk(int index)
    {
        if (_junction is not { } junction || index >= junction.Arms.Length) return;
        var arm = junction.Arms[index];
        if (ActiveLevel.FindSpline(arm.SplineId) is not { Road: { } road } spline) return;
        _undo.EndGesture();
        if (LaneTool.CrosswalkOf(arm, road) is { } there) CommitSplineEdit(spline, spline with { Road = road with { Details = Without(road, there.Id, null) } });
        else if (LaneTool.NewCrosswalk(arm) is { } added) CommitSplineEdit(spline, spline with { Road = road with { Details = [.. road.Details, added] } });
        else ShowHud("This road is too short for a crosswalk");
        _undo.EndGesture();
    }

    /// <summary>Gives an arm of the selected junction a lane that only turns to one side, on a piece of road of its own, or takes it away.</summary>
    private void ToggleTurnLane(int index, RoadTurns turn)
    {
        if (_junction is not { } junction || index >= junction.Arms.Length) return;
        var arm = junction.Arms[index];
        if (arm.In.Length == 0 || ActiveLevel.FindSpline(arm.SplineId) is not { Road: not null } road) return;
        _undo.EndGesture();
        var steps = new List<IUndoCommand>();
        var forward = arm.Forward;
        if (LaneTool.TurnLaneOf(junction, arm, turn) is >= 0 and var there)
            ChangeSpline(road, LaneTool.WithLanes(road, LaneTool.Without(LaneTool.Fitted(road), there), LaneTool.MovesNone(road, turn) ? there : null),
                i => i == there ? -1 : i > there ? i - 1 : i, steps);
        else
        {
            if (road.Road.Lanes.Count >= RoadLanes.Most)
            {
                ShowHud($"A road can't have more than {RoadLanes.Most} lanes");
                return;
            }
            var along = arm.Along;
            // One that runs on beyond the junction only gets the lane on this side.
            if (Array.Exists(junction.Arms, a => a != arm && a.SplineId == arm.SplineId) && !road.Closed && arm.Path.TryLocate(junction.Position, out var middle, out _) &&
                Cut(road, middle, junction) is var (before, after)) (road, along) = forward ? (before, along) : (after, along - middle);
            if (!road.Closed && RoadPath.Create(road) is { } path && LaneTool.TurnLaneStart(path.Length, along, forward) is { } start && Cut(road, start, null) is var (near, far))
                road = forward ? far : near;
            var wider = LaneTool.WithTurnLane(road, forward, turn, out var moved);
            ChangeSpline(road, wider, moved, steps);
        }
        _undo.Push(new SplineChangeCommand(Guid.NewGuid(), "Change turn lane", steps, SyncSplineUi));
        _undo.EndGesture();
        SyncSplineUi();
        SyncUndoAndChunksUi();
        RefreshOutliner();
        SyncJunctionUi();
        FindNearJunctions(now: true);

        (LevelSpline, LevelSpline)? Cut(LevelSpline spline, float along, RoadJunction? at)
        {
            var whole = LaneTool.WithPointAt(spline, along, out var point);
            if (LaneTool.Split(whole, point) is not var (first, second)) return null;
            PartRoad(spline, first, second, at, steps);
            return ActiveLevel.FindSpline(first.Id) is { } a && ActiveLevel.FindSpline(second.Id) is { } b ? (a, b) : null;
        }
    }

    private void SelectJunction(RoadJunction? junction)
    {
        _junction = junction;
        PickLaneEnd(null);
        SyncJunctionUi();
    }

    /// <summary>Finds the selected junction again after an edit and shows it in the inspector.</summary>
    private void SyncJunctionUi()
    {
        _junctionsSoughtAt = double.MinValue;
        if (_junction is { } known)
        {
            _runtime.World.Roads.Sync(ActiveLevel);
            var near = new List<RoadJunction>();
            _runtime.World.Roads.JunctionsNear(known.Position, 40f + known.Radius, near);
            RoadJunction? same = null;
            foreach (var junction in near)
                if (junction.IsSamePlace(known) && (same is null || Vector2.DistanceSquared(junction.Position, known.Position) < Vector2.DistanceSquared(same.Position, known.Position)))
                    same = junction;
            // One of its roads may have come or gone.
            _junction = same ?? LaneTool.Pick(near, known.Position);
        }
        _state.HasJunction.Value = _junction is not null;
        if (_junction is not { } shown) return;
        _state.Junction.Value = LaneTool.SettingsOf(shown);
        var arms = new JunctionArmRow[shown.Arms.Length];
        var (leadIn, leadOut) = (0, 0);
        for (var i = 0; i < arms.Length; i++)
        {
            var arm = shown.Arms[i];
            var (there, allowed) = LaneTool.TurnsOf(shown, arm);
            var spline = ActiveLevel.FindSpline(arm.SplineId);
            var isCrossed = spline?.Road is { } road && LaneTool.CrosswalkOf(arm, road) is not null;
            arms[i] = new JunctionArmRow(i, LaneTool.DirectionOf(arm), spline?.Name ?? "", there, allowed, isCrossed,
                (LaneTool.TurnLaneOf(shown, arm, RoadTurns.Left) >= 0 ? RoadTurns.Left : 0) | (LaneTool.TurnLaneOf(shown, arm, RoadTurns.Right) >= 0 ? RoadTurns.Right : 0));
            leadIn += arm.In.Length;
            leadOut += arm.Out.Length;
        }
        // Clockwise from north, so that they stay in place when a change gives them other roads.
        Array.Sort(arms, (a, b) => LaneTool.BearingOf(shown.Arms[a.Index]).CompareTo(LaneTool.BearingOf(shown.Arms[b.Index])));
        if (!arms.AsSpan().SequenceEqual(_state.JunctionArms.Peek as JunctionArmRow[] ?? [])) _state.JunctionArms.Value = arms;
        _state.JunctionSummary.Value = $"{arms.Length} arms, {leadIn} lanes in, {leadOut} out" + (shown.Settings is null ? "" : ", changed by hand");
    }

    // ---- Connecting lanes ----

    private void PickLaneEnd(LaneEnd? end)
    {
        _draggingLane = false;
        _laneEnd = end;
        // Its junction's settings would be hidden behind the ones of another.
        if (end is { } picked && _junction is { } junction && picked.Junction?.Position != junction.Position)
        {
            _junction = null;
            SyncJunctionUi();
        }
        SyncLaneTargets();
    }

    /// <summary>Finds what the picked end can be connected to and shows it in the inspector.</summary>
    private void SyncLaneTargets()
    {
        _lanesChanged = true;
        _state.HasLaneEnd.Value = _laneEnd is not null;
        _laneTargets = _laneEnd is { } end ? LaneConnector.TargetsOf(end, _laneEnds, ActiveLevel.Splines, (a, b) => MeetingOf(a, b) is not null) : [];
        if (_laneEnd is not { } picked) return;
        var links = new List<LaneLinkRow>();
        for (var i = 0; i < _laneTargets.Count; i++)
            if (_laneTargets[i].IsLed) links.Add(new LaneLinkRow(i, NameOf(_laneTargets[i].End)));
        if (!links.SequenceEqual(_state.LaneLinks.Peek)) _state.LaneLinks.Value = links;
        _state.LaneEndName.Value = NameOf(picked);
        _state.LaneEndHint.Value = (links.Count > 0, picked.IsLed, picked.LeadsIn) switch
        {
            (true, _, true) => "Leads to",
            (true, _, false) => "Comes from",
            (_, true, true) => "Runs into the lane beside it. Click one of the pink places to lead it elsewhere.",
            (_, true, false) => "Reached from the lane beside it. Click one of the pink places to lead another lane here.",
            (_, _, true) => "Leads nowhere. Click one of the pink places to connect it.",
            _ => "Nothing leads here. Click one of the pink places to connect it."
        };
        _state.LaneEndHasWays.Value = picked is { LeadsIn: true, Junction: not null };
        _state.LaneEndIsChosen.Value = picked.Junction?.Settings is { } settings && settings.Routes.Any(r => r.From == picked.Port.Ref);
    }

    private RoadMeeting? MeetingOf(in LaneEnd a, in LaneEnd b) => LaneConnector.MeetingOf(a, b, _meetings, _looseEnds, _runtime.World.Roads);

    private string NameOf(in LaneEnd end) => $"Lane {end.Number} of {RoadNameOf(end)}";

    private string RoadNameOf(in LaneEnd end) => ActiveLevel.FindSpline(end.Port.Ref.Road)?.Name is { Length: > 0 } name ? name : "a road";

    /// <summary>Forgets what was chosen for the picked lane.</summary>
    private void LeaveToRoads()
    {
        if (_laneEnd is { LeadsIn: true, Junction: { Settings: { } settings } junction } end)
            SetJunction(junction, settings with { Routes = settings.Routes.Where(r => r.From != end.Port.Ref).ToArray() });
    }

    /// <summary>Leads one lane to another, or no longer when it does already, over a road that's built for them where they don't meet.</summary>
    /// <param name="takesAll">Whether a new road also has the lanes beside them.</param>
    private void Connect(in LaneEnd picked, in LaneTarget target, bool takesAll)
    {
        var (from, to) = LaneConnector.InOrder(picked, target.End);
        if (target.Link is null && LaneConnector.ShareJunction(from, to))
        {
            SetJunction(from.Junction!, LaneTool.Toggle(from.Junction!, from.Port.Ref, to.Port.Ref));
            FindNearJunctions(now: true);
            return;
        }
        if (target is { IsLed: false, Link: null } && MeetingOf(from, to) is { } meeting)
        {
            Meet(meeting, (from, to));
            return;
        }
        if (ActiveLevel.FindSpline(from.Port.Ref.Road) is not { Road: not null } first || ActiveLevel.FindSpline(to.Port.Ref.Road) is not { Road: not null } last) return;
        _undo.EndGesture();
        var steps = new List<IUndoCommand>();
        if (target is { IsLed: true, Link: { } used })
        {
            if (LaneConnector.Narrowed(used, from, to, out var moved) is { } narrower) ChangeSpline(used.Road, narrower, moved, steps);
            else RemoveSpline(used.Road, steps);
        }
        else if (target.Link is null && (GoesOn(first, from, last, to, picked, out var end) ?? TouchesWith(from, to, picked)) is { } movesFrom)
        {
            var (moved, other) = movesFrom ? LaneConnector.Joined(first, from, last, end) : LaneConnector.Joined(last, to, first, end);
            var (movedBefore, otherBefore) = movesFrom ? (first, last) : (last, first);
            if (!ReferenceEquals(other, otherBefore)) ChangeSpline(otherBefore, other, null, steps);
            ChangeSpline(movedBefore, moved, null, steps);
            Lead(from.Port.Ref, to.Port.Ref, to.Port.At, steps);
        }
        else
        {
            if (target.Link is null) AddRoad(LaneConnector.Between(first, from, last, to, takesAll), steps);
            else if (target.Link is { HasLane: false } link) ChangeSpline(link.Road, LaneConnector.Widened(link, from, to, out var moved), moved, steps);
            if (LaneConnector.LinkOf(ActiveLevel.Splines, from, to) is { HasLane: true } road)
            {
                Lead(from.Port.Ref, road.Lane, from.Port.At, steps);
                Lead(road.Lane, to.Port.Ref, to.Port.At, steps);
            }
        }
        _undo.Push(new SplineChangeCommand(Guid.NewGuid(), target.IsLed ? "Disconnect lanes" : "Connect lanes", steps, SyncSplineUi));
        _undo.EndGesture();
        SyncSplineUi();
        SyncUndoAndChunksUi();
        RefreshOutliner();
        FindNearJunctions(now: true);
    }

    // Whether the road that comes from the one end is made longer, or the one that leaves from the other. The picked one stays
    // where it is if it can.
    private static bool? GoesOn(LevelSpline first, in LaneEnd from, LevelSpline last, in LaneEnd to, in LaneEnd picked, out LaneEnd end)
    {
        var goesOn = LaneConnector.GoesOn(first, from, last, to, !picked.LeadsIn, out end);
        if (goesOn is null) end = TouchesWith(from, to, picked) == false ? from : to;
        return goesOn;
    }

    private static bool? TouchesWith(in LaneEnd from, in LaneEnd to, in LaneEnd picked) =>
        LaneConnector.Touch(from, to) ? from.IsLoose && (!to.IsLoose || !picked.LeadsIn) : null;

    /// <summary>Leads ends of roads to the place where they make a junction.</summary>
    /// <param name="led">A lane that has to lead to another one there.</param>
    private void Meet(RoadMeeting meeting, (LaneEnd From, LaneEnd To)? led)
    {
        _undo.EndGesture();
        var steps = new List<IUndoCommand>();
        foreach (var end in meeting.Ends)
            if (ActiveLevel.FindSpline(end.SplineId) is { } road) ChangeSpline(road, RoadMeeting.Led(road, !end.Forward, meeting.At, meeting.Height), null, steps);
        if (led is var (from, to)) Lead(from.Port.Ref, to.Port.Ref, meeting.At, steps);
        _undo.Push(new SplineChangeCommand(Guid.NewGuid(), "Make a junction", steps, SyncSplineUi));
        _undo.EndGesture();
        SyncSplineUi();
        SyncUndoAndChunksUi();
        FindNearJunctions(now: true);
        if (led is not null) return;
        _runtime.World.Roads.Sync(ActiveLevel);
        var near = new List<RoadJunction>();
        _runtime.World.Roads.JunctionsNear(meeting.At, 30f, near);
        SelectJunction(near.MinBy(j => (j.Position - meeting.At).LengthSquared));
    }

    private void AddRoad(LevelSpline road, List<IUndoCommand> steps)
    {
        var index = ActiveLevel.Splines.Count;
        var touched = new List<Guid>();
        ActiveLevel.Splines.Add(road);
        steps.Add(new SplineEditCommand(ActiveLevel, null, road, index, () => { }));
        SplineLayers.Change(ActiveLevel, road, road, SplineStampPlace.Top, steps, touched);
        FollowSplines(touched, steps);
    }

    /// <summary>Makes sure that the junction at a place leads a lane to another one, which it may not do by itself.</summary>
    private void Lead(LaneRef from, LaneRef to, Vector2 at, List<IUndoCommand> steps)
    {
        _runtime.World.Roads.Sync(ActiveLevel);
        var near = new List<RoadJunction>();
        _runtime.World.Roads.JunctionsNear(at, 60f, near);
        RoadJunction? found = null;
        foreach (var junction in near)
            if (Array.Exists(junction.Arms, a => Array.Exists(a.In, p => p.Ref == from)) && Array.Exists(junction.Arms, a => Array.Exists(a.Out, p => p.Ref == to)) &&
                (found is null || (junction.Position - at).LengthSquared < (found.Position - at).LengthSquared)) found = junction;
        if (found is null || LaneConnector.Leads(found, from, to)) return;
        var settings = LaneTool.Toggle(found, from, to);
        var command = new JunctionEditCommand(ActiveLevel, found.Settings, settings, () => { });
        command.Redo();
        steps.Add(command);
        _runtime.World.Roads.Sync(ActiveLevel);
    }

    // How far around a click still finds the end of a lane: more of it seen from high above.
    private float LaneReach => MathF.Max(1.6f, CurrentView().WorldPerPixel(_cursorHit) * 12f);

    /// <summary>Finds what's under the cursor, and what a click there would do, once that may have changed.</summary>
    private void HoverLanes()
    {
        var with = (_cursorHit, IsShiftDown(_modifiers), _hasCursorHit);
        if (!_lanesChanged && with == _hoveredWith) return;
        (_hoveredWith, _lanesChanged) = (with, false);
        (_hoveredEnd, _hoveredTarget, _hoveredMeeting, _laneRoad, _laneHint) = (null, null, null, null, "");
        if (!_hasCursorHit) return;

        var view = CurrentView();
        var (at, best) = (_cursorHit.Xz, LaneReach);
        foreach (var end in _laneEnds)
            if ((end.Mark - at).Length is var away && away < best && LaneMarks.IsShown(end, view)) (_hoveredEnd, best) = (end, away);
        if (_laneEnd is { } picked)
        {
            if (_hoveredEnd is { } hovered)
            {
                // Between two junctions close to each other, an end can lie on the one that it may lead to.
                best = LaneReach;
                foreach (var target in _laneTargets)
                    if (!hovered.IsSame(picked) && (target.End.Mark - at).Length is var away && away < best && LaneMarks.IsShown(target.End, view))
                        (_hoveredTarget, _hoveredEnd, best) = (target, target.End, away);
            }
            else if (_runtime.World.Roads.Find(at.X, at.Y, out var along, out var side) is { HasPaint: true } road && road.Path != picked.Arm.Path)
            {
                var (there, way) = road.Path.At(along);
                // One that comes from the side ends there, and one that runs along it gets a road to it.
                if (picked.IsLoose && !road.Path.Profile.HasRails && MathF.Abs(Vector2.Dot(way, picked.Arm.Into)) < 0.7f) _hoveredMeeting = RoadMeeting.With(picked.Arm, there.Xz, there.Y);
                if (_hoveredMeeting is not null) _laneHint = $"Click to lead {RoadNameOf(picked)} to {(road.Spline.Name is { Length: > 0 } name ? name : "this road")}";
                else if (LaneConnector.PlaceOn(road, along, side, picked) is { } place) _hoveredTarget = new LaneTarget(place, false, null);
            }
            if (_hoveredTarget is { } over)
            {
                _laneHint = HintFor(picked, over, with.Item2);
                return;
            }
        }
        if (_hoveredEnd is { } alone)
        {
            _laneHint = NameOf(alone) + (alone.IsLed ? "" : alone.LeadsIn ? ". It leads nowhere yet" : ". Nothing leads here yet");
            if (_laneEnd is { } known && !alone.IsSame(known))
                _laneHint = known.LeadsIn == alone.LeadsIn ? $"{NameOf(alone)} also {(alone.LeadsIn ? "ends" : "starts")} here. Click to pick it instead" : $"{NameOf(alone)} can't be reached from here without turning around";
        }
        else if (_laneEnd is null && _meetings.Find(m => (m.At - at).Length < LaneTool.RadiusOf(m)) is { } meeting)
        {
            _hoveredMeeting = meeting;
            _laneHint = meeting.Ends.Length == 2 ? "Click to join these 2 roads" : $"Click to make a junction of these {meeting.Ends.Length} roads";
        }
    }

    private string HintFor(in LaneEnd picked, in LaneTarget target, bool takesAll)
    {
        var (from, to) = LaneConnector.InOrder(picked, target.End);
        if (target.IsLed) return $"Click to disconnect from {NameOf(target.End)}";
        if (target.Link is null && LaneConnector.ShareJunction(from, to) || target.Link is { HasLane: true }) return $"Click to connect to {NameOf(target.End)}";
        if (target.Link is not null) return $"Click to widen the road to {NameOf(target.End)}";
        if (MeetingOf(from, to) is { } meeting)
        {
            _hoveredMeeting = meeting;
            return meeting.Ends.Length == 1 ? $"Click to lead {RoadNameOf(from.IsLoose ? from : to)} to the junction with {RoadNameOf(from.IsLoose ? to : from)}" : $"Click to make a junction of {meeting.Ends.Length} roads";
        }
        if (LaneConnector.Touch(from, to)) return $"Click to join {RoadNameOf(picked)} to {RoadNameOf(target.End)}";
        if (ActiveLevel.FindSpline(from.Port.Ref.Road) is not { Road: not null } first || ActiveLevel.FindSpline(to.Port.Ref.Road) is not { Road: not null } last) return "";
        if (GoesOn(first, from, last, to, picked, out var end) is { } movesFrom)
        {
            _laneRoad = movesFrom ? LaneConnector.Between(first, from, last, end, all: true) : LaneConnector.Between(first, end, last, to, all: true);
            return $"Click to lead {RoadNameOf(movesFrom ? from : to)} on to {RoadNameOf(movesFrom ? to : from)}";
        }
        _laneRoad = LaneConnector.Between(first, from, last, to, takesAll);
        var hint = string.Create(CultureInfo.InvariantCulture, $"Click to build {RoadPath.Create(_laneRoad)?.Length ?? 0f:F0} m of road to {NameOf(target.End)}");
        return takesAll || LaneConnector.Between(first, from, last, to, all: true).Road!.Lanes.Count == 1 ? hint : hint + ". Shift takes the lanes beside it too";
    }

    private void HandleJunctionPress()
    {
        if (!_hasCursorHit) return;
        FindNearJunctions(now: true);
        HoverLanes();
        if (_laneEnd is { } picked && _hoveredTarget is { } target) Connect(picked, target, IsShiftDown(_modifiers));
        else if (_hoveredEnd is { } end)
        {
            _laneWasPicked = _laneEnd is { } last && last.IsSame(end);
            PickLaneEnd(end);
            _draggingLane = true;
        }
        else if (_hoveredMeeting is { } meeting) Meet(meeting, null);
        else SelectJunction(LaneTool.Pick(_nearJunctions, _cursorHit.Xz));
    }

    private void ReleaseLane()
    {
        if (!_draggingLane) return;
        _draggingLane = false;
        HoverLanes();
        if (_laneEnd is not { } picked) return;
        if (_hoveredTarget is { } target) Connect(picked, target, IsShiftDown(_modifiers));
        else if (_hoveredEnd is null && _hoveredMeeting is { } meeting) Meet(meeting, null);
        // A second click on it lets go.
        else if (_laneWasPicked && _hoveredEnd is { } end && end.IsSame(picked)) PickLaneEnd(null);
    }

    /// <summary>Lets go of the picked lane, then of the junction. False when neither was picked.</summary>
    private bool LeaveJunction()
    {
        if (!_state.EditsJunctions.Peek || _laneEnd is null && _junction is null) return false;
        if (_laneEnd is not null) PickLaneEnd(null);
        else SelectJunction(null);
        return true;
    }

    /// <summary>Finds the junctions and the ends of lanes around the camera again.</summary>
    /// <param name="now">Whether to wait for those at the cursor and at the picked end.</param>
    private void FindNearJunctions(bool now)
    {
        // ponytail: looks again four times a second. Follow the roads' version once that shows in the timings.
        if (!now && _junctionClock.Elapsed.TotalSeconds - _junctionsSoughtAt < 0.25) return;
        _junctionsSoughtAt = _junctionClock.Elapsed.TotalSeconds;
        var roads = _runtime.World.Roads;
        if (now) roads.Sync(ActiveLevel);
        _foundJunctions.Clear();
        _looseEnds.Clear();
        var view = CurrentView();
        var ground = _runtime.World.HeightAt(view.Position.X, view.Position.Z);
        var reach = Math.Clamp(120f + (view.Position.Y - ground) * 1.2f, 150f, 500f);
        var isAll = roads.JunctionsNear(view.Position.Xz, reach, _foundJunctions, waits: false, _looseEnds);
        // Those of a road that's being painted again would blink otherwise.
        if (!isAll && !now && _nearJunctions.Count > 0 && _junctionsMissed++ < 12) return;
        _junctionsMissed = 0;
        if (now && _hasCursorHit) roads.JunctionsNear(_cursorHit.Xz, 40f, _foundJunctions, waits: true, _looseEnds);
        if (now && _laneEnd is { } end) roads.JunctionsNear(end.Port.At, 40f, _foundJunctions, waits: true, _looseEnds);
        (_nearJunctions, _foundJunctions) = (_foundJunctions, _nearJunctions);

        _laneEnds.Clear();
        LaneConnector.EndsOf(_nearJunctions, _looseEnds, _laneEnds);
        _meetings = RoadMeeting.Find(_looseEnds, roads);
        _lanesChanged = true;
        if (_laneEnd is not { } picked) return;
        LaneEnd? same = null;
        foreach (var other in _laneEnds)
            if (other.IsSame(picked) && (same is not { } nearest || (other.Port.At - picked.Port.At).LengthSquared < (nearest.Port.At - picked.Port.At).LengthSquared)) same = other;
        // The camera may only have left it behind.
        if (same is null && ActiveLevel.FindSpline(picked.Port.Ref.Road) is { } road && (picked.Port.At - view.Position.Xz).Length > reach - 60f && road.Road is not null) return;
        _laneEnd = same;
        SyncLaneTargets();
    }

    private readonly Stopwatch _junctionClock = Stopwatch.StartNew();

    private void DrawJunctions()
    {
        FindNearJunctions(now: false);
        HoverLanes();
        // It stays for as long as the cursor does.
        if (_laneHint.Length > 0 && (_hudTimer < 0.2f || _state.HudText.Peek != _laneHint)) ShowHud(_laneHint, 0.5f);

        var view = CurrentView();
        var hovered = _hasCursorHit && _hoveredEnd is null && _hoveredTarget is null ? LaneTool.Pick(_nearJunctions, _cursorHit.Xz) : null;
        foreach (var junction in _nearJunctions)
        {
            if (_junction is { } known && junction.Position == known.Position) continue;
            var isHovered = junction == hovered;
            LaneTool.DrawMarker(_debug, junction, isHovered ? Vector4.One : junction.Settings is not null ? ActiveColor : junction.IsJoint ? JointColor : JunctionColor, isHovered ? 3.5f : 2f);
        }
        if (_junction is { } selected)
        {
            LaneTool.DrawMarker(_debug, selected, SelectedColor, 2.5f);
            if (_laneEnd is null && _hoveredEnd is null) LaneTool.DrawWays(_debug, selected);
        }

        if (_laneEnd is { } picked)
        {
            DrawWaysOf(picked, isPicked: true, view);
            foreach (var target in _laneTargets)
                if (target is { IsLed: true, Link: { } link } && _runtime.World.Roads.Of(link.Road.Id) is { } between)
                    LaneTool.DrawLane(_debug, between.Path, between.Path.Profile.Lanes, link.Lane.Lane, view.Position);
            if (_laneRoad is not null) LaneMarks.DrawRoad(_debug, _laneRoad, view);
            else if (_hoveredTarget is { IsLed: false } offered && _hoveredMeeting is null)
            {
                var (from, to) = LaneConnector.InOrder(picked, offered.End);
                LaneMarks.DrawJoin(_debug, from, to, view);
            }
            else if (_draggingLane && _hasCursorHit && _hoveredEnd is null)
                _debug.Line(LaneMarks.PlaceOf(picked), _cursorHit + Vector3.UnitY * 0.35f, SelectedColor, DebugDepth.OnTop, 3f);
        }
        else if (_hoveredEnd is { } end) DrawWaysOf(end, isPicked: false, view);

        foreach (var meeting in _meetings)
            if (meeting != _hoveredMeeting) LaneTool.DrawMeeting(_debug, meeting, JunctionColor, 2f);
        if (_hoveredMeeting is { } chosen) LaneTool.DrawMeeting(_debug, chosen, _laneEnd is null ? Vector4.One : SelectedColor, 3.5f);

        // Targets are in the order of the ends.
        var next = 0;
        foreach (var end in _laneEnds)
        {
            var mark = LaneMark.Plain;
            if (_laneEnd is { } known && known.IsSame(end) && known.Mark == end.Mark) mark = LaneMark.Picked;
            else if (next < _laneTargets.Count && _laneTargets[next].End == end) mark = MarkOf(_laneTargets[next++]);
            LaneMarks.Draw(_debug, end, mark, _laneEnd is not null && mark == LaneMark.Plain, view);
        }
        if (_hoveredTarget is { } place && _hoveredEnd is null) LaneMarks.Draw(_debug, place.End, LaneMark.Led, isFaint: false, view);

        // One under the cursor shows what a click would make of it.
        LaneMark MarkOf(in LaneTarget target) => target.IsLed != (_hoveredTarget is { } over && over.End == target.End) ? LaneMark.Led : LaneMark.Offered;
    }

    private void DrawWaysOf(in LaneEnd end, bool isPicked, in GizmoView view)
    {
        if (end.Junction is not { } junction) return;
        foreach (var connection in junction.Connections)
        {
            if ((end.LeadsIn ? connection.From : connection.To).Ref != end.Port.Ref) continue;
            var other = (end.LeadsIn ? connection.To : connection.From).Ref;
            foreach (var there in _laneEnds)
            {
                if (there.LeadsIn == end.LeadsIn || there.Port.Ref != other || there.Junction?.Position != junction.Position) continue;
                var (from, to) = LaneConnector.InOrder(end, there);
                LaneMarks.DrawWay(_debug, from, to, connection, isPicked, view);
            }
        }
    }
}
