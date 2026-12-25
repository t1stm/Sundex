using OpenTK.Mathematics;
using Sundex.Components.Panels;
using Sundex.Editor.Terrain;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Render3D.Landscape.Roads;

namespace Sundex.Editor;

// Paved roads: what a spline is paved with, its sidewalks, and the potholes, crosswalks and other details on it.
public sealed partial class EditorScene
{
    private Guid? _selectedRoadDetail;
    private bool _draggingRoadDetail;
    private RoadPath? _dragRoad;

    private void WireRoads()
    {
        _state.OnPaveSpline = PaveActiveSpline;
        _state.OnEditRoad = EditRoad;
        _state.OnRoadSurfaceMenu = (part, anchor) => ShowMenuBelow(anchor, RoadSurfaceMenu(part));
        _state.OnPlaceRoadDetail = kind =>
        {
            _state.PlacingRoadDetail.Value = _state.PlacingRoadDetail.Peek == kind ? null : kind;
            if (_state.PlacingRoadDetail.Peek is not null) ShowHud($"Click the road to place: {EditorState.RoadDetailName(kind)}");
        };
        _state.OnEditRoadDetail = edit =>
        {
            if (_state.SelectedRoadDetail.Peek is { } detail) ReplaceRoadDetail(detail, edit(detail) with { Scattered = false });
        };
        _state.OnDeleteRoadDetail = () => DeleteSelectedRoadDetail();
        _state.OnScatterRoadWear = () =>
        {
            if (ActiveSpline() is not { Road: not null } sp) return;
            CommitSplineEdit(sp, sp with { Road = RoadTool.Scatter(sp) });
        };
        _state.OnAddRoadStretch = AddRoadStretch;
        _state.OnAddBridge = AddBridge;
        WireLanes();
    }

    private void PaveActiveSpline(string preset)
    {
        if (ActiveSpline() is not { } sp) return;
        if (preset.Length == 0)
        {
            CommitSplineEdit(sp, sp with { Road = null });
            return;
        }
        var paved = Paved(sp, preset);
        CommitSplineEdit(sp, sp.Road is null ? AttachEnds(paved, start: true, finish: true) : paved);
    }

    private static LevelSpline Paved(LevelSpline sp, string preset)
    {
        var (road, width) = preset switch
        {
            "street" => (RoadProfile.Street, 7f),
            "track" => (RoadProfile.Track, 3.5f),
            "tram" => (RoadProfile.Tram, 2.4f),
            _ => (RoadProfile.Country, 6.5f)
        };
        // Another preset keeps what was placed on the road.
        if (sp.Road is { } old) road = road with { Details = old.Details, Stretches = old.Stretches, Bridges = old.Bridges };
        return sp with
        {
            Road = road, Width = width, BlendWidth = MathF.Max(4f, sp.BlendWidth), Kind = preset == "track" ? SplineKind.Trail : SplineKind.Road
        };
    }

    private void EditRoad(Func<RoadProfile, RoadProfile> edit)
    {
        if (ActiveSpline() is { Road: { } road } sp) CommitSplineEdit(sp, sp with { Road = edit(road) });
    }

    private IReadOnlyList<MenuItemSpec> RoadSurfaceMenu(RoadPart part)
    {
        if (ActiveSpline() is not { Road: { } road }) return [];
        var current = part switch { RoadPart.Curb => road.CurbSurface, RoadPart.Sidewalk => road.SidewalkSurface, _ => road.Surface };
        var items = new List<MenuItemSpec>();
        foreach (var texture in Enum.GetValues<RoadTexture>()) Add(new RoadSurface(texture), texture.ToString());
        var first = true;
        foreach (var material in ActiveLevel.Materials.All)
        {
            if (string.IsNullOrEmpty(material.AlbedoTexture)) continue;
            if (first) items.Add(MenuItemSpec.Separator);
            first = false;
            Add(new RoadSurface(current.Texture, material.Id), material.Name);
        }
        return items;

        void Add(RoadSurface surface, string name) => items.Add(new MenuItemSpec(surface == current ? "• " + name : name, () => EditRoad(r => part switch
        {
            RoadPart.Curb => r with { CurbSurface = surface },
            RoadPart.Sidewalk => r with { SidewalkSurface = surface },
            _ => r with { Surface = surface }
        })));
    }

    private void SyncRoadUi(LevelSpline spline)
    {
        _state.ActiveRoad.Value = spline.Road;
        if (spline.Road is not { } road)
        {
            _state.PlacingRoadDetail.Value = null;
            _state.SelectedRoadDetail.Value = null;
            _state.SelectedLane.Value = -1;
            return;
        }
        SyncLaneUi(spline);
        _state.RoadSurfaceName.Value = Name(road.Surface);
        _state.RoadSidewalkName.Value = Name(road.SidewalkSurface);
        _state.RoadCurbName.Value = Name(road.CurbSurface);
        RoadDetail? selected = null;
        foreach (var detail in road.Details)
            if (detail.Id == _selectedRoadDetail)
                selected = detail;
        _state.SelectedRoadDetail.Value = selected;

        string Name(RoadSurface surface) =>
            surface.MaterialId is { } id ? ActiveLevel.Materials[id]?.Name ?? $"ID {id}" : surface.Texture.ToString();
    }

    private void SelectRoadDetail(Guid? id)
    {
        _selectedRoadDetail = id;
        if (id is not null) _selectedSplinePoint = -1;
        SyncSplineUi();
    }

    /// <summary>Places the armed detail or picks the one under the cursor. False when the press isn't about details.</summary>
    private bool HandleRoadPress()
    {
        if (!_hasCursorHit || ActiveSpline() is not { Road: { } road } sp || RoadPath.Create(sp) is not { } path) return false;
        var onRoad = path.TryLocate(_cursorHit.Xz, out var along, out var side);
        if (_state.PlacingRoadDetail.Peek is { } kind)
        {
            if (!onRoad)
            {
                ShowHud("Click on the road");
                return true;
            }
            var detail = RoadTool.PlaceAt(path, RoadDetail.Create(kind, along, side), along, side);
            _selectedRoadDetail = detail.Id;
            _selectedSplinePoint = -1;
            CommitSplineEdit(sp, sp with { Road = road with { Details = [.. road.Details, detail] } });
            return true;
        }
        if (!onRoad || RoadTool.Pick(path, along, side) is not { } picked) return false;
        SelectRoadDetail(picked.Id);
        _draggingRoadDetail = true;
        _dragRoad = path;
        _splineHandleMoved = false;
        return true;
    }

    private void DragRoadDetail(Vector2 pointer)
    {
        if (!_splineHandleMoved && (pointer - _pressPosition).Length <= ClickSlopPixels) return;
        if (!_hasCursorHit || _dragRoad is not { } path || _state.SelectedRoadDetail.Peek is not { } detail) return;
        if (!path.TryLocate(_cursorHit.Xz, out var along, out var side)) return;
        _splineHandleMoved = true;
        ReplaceRoadDetail(detail, RoadTool.PlaceAt(path, detail, along, side) with { Scattered = false });
    }

    private void ReplaceRoadDetail(RoadDetail before, RoadDetail after)
    {
        if (before != after) EditRoad(road => road with { Details = Without(road, before.Id, after) });
    }

    private bool DeleteSelectedRoadDetail()
    {
        if (_state.Tool.Peek != EditorTool.Spline || _state.SelectedRoadDetail.Peek is not { } detail) return false;
        _selectedRoadDetail = null;
        EditRoad(road => road with { Details = Without(road, detail.Id, null) });
        return true;
    }

    private static List<RoadDetail> Without(RoadProfile road, Guid id, RoadDetail? instead)
    {
        var details = new List<RoadDetail>(road.Details.Count);
        foreach (var detail in road.Details)
            if (detail.Id != id) details.Add(detail);
            else if (instead is { } other) details.Add(other);
        return details;
    }

    private void AddRoadStretch()
    {
        if (ActiveSpline() is { Road: not null } sp && RoadPath.Create(sp) is { } path && InView(path, 5f) is var (from, to))
            EditRoad(road => road with { Stretches = [.. road.Stretches, new RoadStretch(from, to, 0f, null)] });
    }

    private void AddBridge()
    {
        if (ActiveSpline() is { Road: not null } sp && RoadPath.Create(sp) is { } path && InView(path, 15f) is var (from, to))
            EditRoad(road => road with { Bridges = [.. road.Bridges, new RoadBridge(from, to)] });
    }

    // Around the part of the road that's closest to what the camera looks at.
    private (float From, float To) InView(RoadPath path, float reach)
    {
        var view = CurrentView();
        var (best, middle) = (float.MaxValue, path.Length * 0.5f);
        for (var along = 0f; along <= path.Length; along += 1f)
        {
            var away = (path.At(along).Position - view.Position - view.Front * 12f).LengthSquared;
            if (away < best) (best, middle) = (away, along);
        }
        return (MathF.Round(MathF.Max(0f, middle - reach)), MathF.Round(MathF.Min(path.Length, middle + reach)));
    }
}
