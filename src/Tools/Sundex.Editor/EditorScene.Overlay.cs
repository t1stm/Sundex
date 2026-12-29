using OpenTK.Mathematics;
using Sundex.Editor.Terrain;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// What the editor draws over the viewport with DebugDraw3D: selection, gizmo, spawns, level bounds and debug views.
public sealed partial class EditorScene
{
    // ponytail: wireframe views draw at most this many triangles a frame; draw edges once from a cached list if more is needed.
    private const int MaxWireTriangles = 8000;
    private const float WireRange = 150f;

    // Canopy's flagging-tape pink, as the selection is drawn in the panels.
    private static readonly Vector4 SelectedColor = new(1f, 0.36f, 0.54f, 1f);
    private static readonly Vector4 ActiveColor = new(1f, 0.85f, 0.25f, 1f);
    private static readonly Vector4 SpawnColor = new(0.3f, 0.95f, 0.8f, 1f);
    private static readonly Vector4 BoundsColor = new(1f, 0.6f, 0.2f, 0.9f);
    private static readonly Vector4 ChunkColor = new(1f, 1f, 1f, 0.35f);
    private static readonly Vector4 ColliderColor = new(0.35f, 1f, 0.45f, 0.9f);
    private static readonly Vector4 TrunkColor = new(1f, 0.75f, 0.35f, 0.9f);
    private static readonly Vector4 DecalColor = new(0.95f, 0.48f, 0.88f, 0.85f);
    private static readonly Vector4 ProbeColor = new(0.35f, 0.88f, 1f, 0.85f);
    private static readonly Vector4 WireColor = new(1f, 1f, 1f, 0.45f);

    // The spawn marker's capsule: the heights of its two centers over the ground, and its radius.
    private const float SpawnLow = 0.3f;
    private const float SpawnHigh = 1.5f;
    private const float SpawnRadius = 0.3f;

    private readonly List<TreeTrunkInfo> _trunks = [];
    private int _wireTriangles;

    private void DrawViewportOverlay()
    {
        _debug.Clear();
        if (_walk is null)
        {
            DrawBounds();
            DrawSpawns();
            DrawDecalsAndProbes();
            DrawMarkerOverlays();
            DrawSelection();
            var editsJunctions = _state.Tool.Peek == EditorTool.Spline && _state.EditsJunctions.Peek;
            if (editsJunctions) DrawJunctions();
            else if (_state.ShowSplines.Peek && ActiveLevel.Splines.Count > 0)
                SplineTool.DrawSplines(_debug, _runtime.World, NearSplines(), _activeSplineId, _selectedSplinePoint, CurrentView());
            if (_state.ShowSplines.Peek && NextSplinePoint(out var nextSegment) is { } extended)
            {
                SplineTool.DrawNext(_debug, _runtime.World, extended, nextSegment);
                if (_measuredAt != _cursorHit) ShowSplineMeasure(extended, nextSegment);
                _measuredAt = _cursorHit;
            }
            if (_state.Tool.Peek == EditorTool.Spline && !editsJunctions && _runtime.World.Roads.Of(_activeSplineId) is { } road)
            {
                RoadTool.Draw(_debug, road.Path, _selectedRoadDetail, CurrentView().Position);
                LaneTool.DrawLane(_debug, road.Path, _state.Lanes.Peek, _state.SelectedLane.Peek, CurrentView().Position);
                DrawEndLanes();
            }
            if (_rampStart is { } rampA)
            {
                DrawCross(rampA + Vector3.UnitY * 0.4f, 0.8f, ActiveColor);
                if (_hasCursorHit)
                    _debug.Line(rampA + Vector3.UnitY * 0.25f, _cursorHit + Vector3.UnitY * 0.25f, ActiveColor, width: 2.5f);
            }
            if (GizmoVisible) _gizmo.Draw(_debug, CurrentView());
            if (_boxSelecting) DrawSelectionBox();
            DrawDragDropGhost();
            DrawAgentPlaces();
            DrawPeople();
        }

        _wireTriangles = 0;
        switch (_state.ViewMode.Peek)
        {
            case EditorViewMode.Wireframe:
                foreach (var live in _runtime.Objects)
                    if (!live.Hidden && InRange(live.Data.Position)) DrawMeshWire(live, WireColor, 1f);
                break;
            case EditorViewMode.Chunks:
                DrawChunkGrid();
                break;
            case EditorViewMode.Collision:
                DrawColliders();
                break;
            case EditorViewMode.NavMesh:
                DrawNavMeshOverlay();
                break;
        }
    }

    private bool InRange(Vector3 point) => (point - _camera.Position).LengthSquared < WireRange * WireRange;

    private void DrawDecalsAndProbes()
    {
        foreach (var decal in ActiveLevel.Decals)
        {
            if (!decal.Enabled || !InRange(decal.Position)) continue;
            var model = decal.BuildModelMatrix();
            _debug.DecalGizmo(in model, DecalColor, width: 1.5f);
        }
        foreach (var probe in ActiveLevel.Probes)
        {
            if (!probe.Enabled || !InRange(probe.Position)) continue;
            _debug.ProbeGizmo(probe.Position, probe.HalfExtents, probe.BuildRotation(), probe.IsSphere, ProbeColor, width: 1.5f);
        }
    }

    private void DrawSelection()
    {
        foreach (var id in _selection)
        {
            if (_runtime.FindObject(id) is not { } live) continue;
            var color = id == ActiveId ? ActiveColor : SelectedColor;
            if (live.Asset is { } asset) DrawCornerBrackets(live.WorldMatrix, asset.BoundsMin, asset.BoundsMax, color);
            else DrawCross(live.WorldMatrix.Row3.Xyz, 0.6f, color);
            DrawSelectedComponentGizmos(live);
        }
    }

    // Short lines along the edges at each corner of a box, a quarter of each edge long.
    private void DrawCornerBrackets(in Matrix4 world, Vector3 min, Vector3 max, Vector4 color)
    {
        var size = max - min;
        for (var i = 0; i < 8; i++)
        {
            var corner = new Vector3((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z);
            var inward = new Vector3((i & 1) == 0 ? 1f : -1f, (i & 2) == 0 ? 1f : -1f, (i & 4) == 0 ? 1f : -1f) * size * 0.25f;
            var at = Vector3.TransformPosition(corner, world);
            _debug.Line(at, Vector3.TransformPosition(corner + new Vector3(inward.X, 0f, 0f), world), color, width: 2.5f);
            _debug.Line(at, Vector3.TransformPosition(corner + new Vector3(0f, inward.Y, 0f), world), color, width: 2.5f);
            _debug.Line(at, Vector3.TransformPosition(corner + new Vector3(0f, 0f, inward.Z), world), color, width: 2.5f);
        }
    }

    private void DrawCross(Vector3 at, float size, Vector4 color)
    {
        _debug.Line(at - Vector3.UnitX * size, at + Vector3.UnitX * size, color, DebugDepth.OnTop);
        _debug.Line(at - Vector3.UnitY * size, at + Vector3.UnitY * size, color, DebugDepth.OnTop);
        _debug.Line(at - Vector3.UnitZ * size, at + Vector3.UnitZ * size, color, DebugDepth.OnTop);
    }

    // Each spawn as a standing capsule with an arrow the way it faces, colored by selection and validity.
    private void DrawSpawns()
    {
        var invalidColor = new Vector4(0.96f, 0.32f, 0.26f, 1f);
        var spawns = ActiveLevel.Spawns;
        for (var i = 0; i < spawns.Count; i++)
        {
            var spawn = spawns[i];
            if ((spawn.Position - _camera.Position.Xz).LengthSquared > 510f * 510f) continue;
            var ground = _runtime.World.HeightAt(spawn.Position.X, spawn.Position.Y);
            var feet = new Vector3(spawn.Position.X, ground, spawn.Position.Y);
            // Inside it, the marker would fill the view.
            var onAxis = feet + Vector3.UnitY * Math.Clamp(_camera.Position.Y - ground, SpawnLow, SpawnHigh);
            var distance = (onAxis - _camera.Position).Length - SpawnRadius;
            if (distance < 0.05f || distance > 500f) continue;
            var valid = _runtime.ValidateSpawn(spawn).IsValid;
            var color = !valid ? invalidColor : i == _selectedSpawnIndex ? ActiveColor : SpawnColor;
            var width = i == _selectedSpawnIndex ? 2.5f : 1.5f;
            _debug.WireCapsule(feet + Vector3.UnitY * SpawnLow, feet + Vector3.UnitY * SpawnHigh, SpawnRadius, color, width: width);
            var yaw = MathHelper.DegreesToRadians(spawn.Yaw);
            var chest = feet + Vector3.UnitY * 1.1f;
            _debug.Arrow(chest, chest + new Vector3(MathF.Cos(yaw), 0f, MathF.Sin(yaw)) * 1.4f, color, 0.35f, 0.12f, width: width);
            if (!valid) DrawCross(feet + Vector3.UnitY * 2.0f, 0.35f, invalidColor);
        }
    }

    // A fixed level's edge, following the ground, with a post at each corner.
    private void DrawBounds()
    {
        if (ActiveLevel.Bounds is not { } bounds) return;
        var min = bounds.MinWorld;
        var max = bounds.MaxWorld;
        var perimeter = 2f * (max.X - min.X + max.Y - min.Y);
        var step = MathF.Max(4f, perimeter / 2000f);
        Span<Vector2> corners = [min, new Vector2(max.X, min.Y), max, new Vector2(min.X, max.Y)];
        for (var c = 0; c < 4; c++)
        {
            var a = corners[c];
            var b = corners[(c + 1) & 3];
            FollowGround(a, b, step, 0.5f, BoundsColor, 2.5f);
            var post = Ground(a, 0f);
            _debug.Line(post, post + Vector3.UnitY * 20f, BoundsColor, width: 3f);
        }
    }

    // The 32 m chunk borders within four chunks of the camera.
    private void DrawChunkGrid()
    {
        const int reach = 4;
        var side = LevelChunk.Side;
        var cx = (int)MathF.Floor(_camera.Position.X / side);
        var cz = (int)MathF.Floor(_camera.Position.Z / side);
        for (var i = -reach; i <= reach + 1; i++)
        {
            var x = (cx + i) * side;
            var z = (cz + i) * side;
            FollowGround(new Vector2(x, (cz - reach) * side), new Vector2(x, (cz + reach + 1) * side), 2f, 0.15f, ChunkColor, 1.5f);
            FollowGround(new Vector2((cx - reach) * side, z), new Vector2((cx + reach + 1) * side, z), 2f, 0.15f, ChunkColor, 1.5f);
        }
    }

    // What the level collides with near the camera: object colliders, tree trunks and the ground's height field.
    private void DrawColliders()
    {
        foreach (var live in _runtime.Objects)
        {
            if (live.Asset is not { } asset || !InRange(live.Data.Position)) continue;
            switch (live.Data.Collider)
            {
                case ColliderMode.Box:
                    _debug.WireBox(live.WorldMatrix, asset.BoundsMin, asset.BoundsMax, ColliderColor);
                    break;
                // ponytail: a convex collider shows as its mesh; draw the hull itself if they differ enough to matter.
                case ColliderMode.Convex:
                case ColliderMode.TriMesh:
                    DrawMeshWire(live, ColliderColor, 1.5f);
                    break;
            }
        }

        var center = _hasCursorHit ? _cursorHit : _camera.Position;
        _trunks.Clear();
        _runtime.QueryTreesInRadius(center.Xz, 30f, _trunks);
        foreach (var trunk in _trunks)
        {
            var radius = MathF.Max(0.05f, trunk.Radius);
            _debug.WireCapsule(trunk.Position + Vector3.UnitY * radius, trunk.Position + Vector3.UnitY * MathF.Max(radius, trunk.Height - radius),
                radius, TrunkColor, width: 1.5f);
        }

        // Vegetation exclusion rectangles (explicit + object clearVegetationPadding).
        var exclColor = new Vector4(0.25f, 0.85f, 1.0f, 0.85f);
        foreach (var ex in ActiveLevel.ActiveExclusions)
        {
            var g = _runtime.World.HeightAt(ex.CenterX, ex.CenterZ);
            var rot = Matrix4.CreateRotationY(-MathF.Atan2(ex.SinYaw, ex.CosYaw));
            var world = rot * Matrix4.CreateTranslation(ex.CenterX, g, ex.CenterZ);
            _debug.WireBox(world, new Vector3(-ex.HalfExtentX, 0.05f, -ex.HalfExtentZ),
                new Vector3(ex.HalfExtentX, 1.2f, ex.HalfExtentZ), exclColor, width: 1.5f);
        }

        // The height field samples every metre, as LandscapeColliders builds it.
        const int half = 10;
        var originX = MathF.Floor(center.X);
        var originZ = MathF.Floor(center.Z);
        for (var i = -half; i <= half; i++)
        {
            FollowGround(new Vector2(originX + i, originZ - half), new Vector2(originX + i, originZ + half), 1f, 0.05f, ColliderColor with { W = 0.5f }, 1f);
            FollowGround(new Vector2(originX - half, originZ + i), new Vector2(originX + half, originZ + i), 1f, 0.05f, ColliderColor with { W = 0.5f }, 1f);
        }
    }

    private void DrawMeshWire(LevelObjectRuntime live, Vector4 color, float width)
    {
        if (_picker.Bvh(_runtime, live.Data.Mesh) is not { } bvh) return;
        var world = live.WorldMatrix;
        for (var t = 0; t < bvh.TriangleCount && _wireTriangles < MaxWireTriangles; t++, _wireTriangles++)
        {
            var (a, b, c) = bvh.Triangle(t);
            a = Vector3.TransformPosition(a, world);
            b = Vector3.TransformPosition(b, world);
            c = Vector3.TransformPosition(c, world);
            _debug.Line(a, b, color, width: width);
            _debug.Line(b, c, color, width: width);
            _debug.Line(c, a, color, width: width);
        }
    }

    // The box being dragged out, drawn on a plane a metre in front of the camera.
    private void DrawSelectionBox()
    {
        var pointer = new Vector2(_lastPointer.X, _lastPointer.Y);
        Span<Vector2> screen = [_pressPosition, new Vector2(pointer.X, _pressPosition.Y), pointer, new Vector2(_pressPosition.X, pointer.Y)];
        Span<Vector3> world = stackalloc Vector3[4];
        var front = Vector3.Normalize(_camera.Front);
        for (var i = 0; i < 4; i++)
        {
            var (origin, direction) = EditorCamera.BuildPickRay(screen[i], Runtime.ClientSize, _camera);
            world[i] = origin + direction * (1f / Vector3.Dot(direction, front));
        }
        _debug.Quad(world[0], world[1], world[2], world[3], SelectedColor with { W = 0.12f }, DebugDepth.OnTop);
        _debug.Polyline(world, SelectedColor, closed: true, DebugDepth.OnTop, 1.5f);
    }

    // A line from a to b over the ground, lifted, in steps about step long.
    private void FollowGround(Vector2 a, Vector2 b, float step, float lift, Vector4 color, float width)
    {
        var steps = Math.Max(1, (int)MathF.Ceiling((b - a).Length / step));
        var previous = Ground(a, lift);
        for (var s = 1; s <= steps; s++)
        {
            var point = Ground(Vector2.Lerp(a, b, (float)s / steps), lift);
            _debug.Line(previous, point, color, width: width);
            previous = point;
        }
    }

    private Vector3 Ground(Vector2 xz, float lift) => new(xz.X, _runtime.World.HeightAt(xz.X, xz.Y) + lift, xz.Y);
}
