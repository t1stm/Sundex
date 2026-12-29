using System.Collections.Concurrent;
using System.Text.Json;
using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Components.Abstractions;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Editor.Mcp;
using Sundex.Engine;
using Sundex.Engine.AssetManagement.Types.Asset;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Reactive;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;
using Image = Sundex.Components.Panels.Image;
using Region = Sundex.Editor.Mcp.Region;

namespace Sundex.Editor;

// Shows the user what agents do: the Agents tab, marks in the view where they look and what they change, and a camera that
// follows one of them.
public sealed partial class EditorScene
{
    private const float AgentsUiSeconds = 0.5f;
    private const float CopiedSeconds = 1.5f;
    private const float FollowSeconds = 2f; // between two moves of the camera
    private const int MostListedCalls = 40;
    private const int MostShownCalls = 32;
    private const int MostBoxes = 50; // of one call, which gets one around all of them otherwise
    private const long MarkMs = 10_000;
    private const long MarkFadeMs = 3_000;
    private const float MarkRange = 1500f;
    private const int GroundCells = 12; // a side of a marked area

    private readonly List<AgentCall> _shownCalls = []; // in the view, oldest first
    private readonly Dictionary<AgentConnection, AgentLabel> _agentLabels = [];
    private readonly ConcurrentQueue<(AgentConnection By, string File)> _agentPictures = new();
    private readonly Lazy<string> _agentPictureFolder = new(() => Directory.CreateTempSubdirectory("sundex-agents-").FullName);
    private float _sinceAgentsUi = AgentsUiSeconds;
    private float _copiedFor;
    private AgentCall? _followedCall;
    private CameraBookmark _followedView;
    private float _sinceFollowed;
    private EditorViewMode? _followedMode; // that an agent's picture put the view in
    private EditorViewMode _ownMode; // the user's, for when following ends

    internal sealed record AgentLabel(FlexPanel Mark, Label Word);

    private void WireAgentCallbacks()
    {
        _state.OnSwitchMcp = on =>
        {
            if (on) StartMcp(_state.McpPort.Peek);
            else StopMcp();
        };
        _state.OnUseNextMcpPort = () => StartMcp(_state.McpPort.Peek + 1);
        _state.OnCopyMcpSetup = () =>
        {
            Clipboard.Write($"claude mcp add --transport http sundex http://127.0.0.1:{_state.McpPort.Peek}/mcp");
            _state.McpSetupCopied.Value = true;
            _copiedFor = CopiedSeconds;
        };
        _state.OnAgentClick = agent =>
        {
            _state.OpenAgent.Value = _state.OpenAgent.Peek == agent ? null : agent;
            SyncAgentsUi();
        };
        _state.OnShowAllAgentCalls = () =>
        {
            _state.OpenAgent.Value = null;
            SyncAgentsUi();
        };
        _state.OnAgentPictureClick = ShowAgentPicture;
        _state.OnFollowAgent = agent =>
        {
            if (_state.FollowedAgent.Peek == agent) StopFollowing();
            else Follow(agent);
        };
        _state.OnAgentCallClick = GoToAgentCall;
        _state.OnAgentCallMenu = call => ContextMenu.ShowAt(_ui, _overlay, _lastPointer.X, _lastPointer.Y,
        [
            Item("Go to", () => GoToAgentCall(call), enabled: call.Places.Count > 0),
            Item("Undo", () => UndoAgentEdit(call), enabled: _mcpTools?.CanTakeBack(call.Edit) == true)
        ]);
    }

    private void UpdateAgents(float dt)
    {
        while (_agentPictures.TryDequeue(out var picture))
        {
            var before = picture.By.Picture.Peek;
            picture.By.Picture.Value = picture.File;
            DeletePicture(before);
        }
        if (_copiedFor > 0f && (_copiedFor -= dt) <= 0f) _state.McpSetupCopied.Value = false;
        _sinceAgentsUi += dt;
        if (_sinceAgentsUi >= AgentsUiSeconds && _state.LeftTab.Peek == "agents" && _state.ShowScenePanel.Peek) SyncAgentsUi();
        PlaceAgentLabels();
    }

    private void SyncAgentsUi()
    {
        _sinceAgentsUi = 0f;
        var (connections, _) = _agents.Snapshot();
        if (_state.OpenAgent.Peek is { } open && !connections.Contains(open)) _state.OpenAgent.Value = null;
        var (_, calls) = _agents.Snapshot(_state.OpenAgent.Peek);
        var here = connections.Count(c => !c.HasLeft);
        _state.McpWord.Value = _state.McpProblem.Peek.Length > 0 ? "Couldn't start"
            : _mcpHost is null ? "Off"
            : !_mcpListens ? "Starting"
            : here == 0 ? "Waiting" : $"{here} connected";

        var now = Environment.TickCount64;
        foreach (var connection in connections)
        {
            var latest = connection.Latest;
            connection.Doing.Value = connection.HasLeft ? "Left" : latest?.Text ?? "Connected";
            connection.Time.Value = latest is null ? "" : AgoOf(latest);
        }
        if (calls.Length > MostListedCalls) calls = calls[..MostListedCalls];
        foreach (var call in calls)
        {
            call.ShownText.Value = AgentActivity.Short(call.Error ?? call.Text);
            call.ShownTime.Value = AgoOf(call);
            call.Failed.Value = call.Error is not null;
        }
        if (!connections.SequenceEqual(_state.AgentRows.Peek)) _state.AgentRows.Value = connections;
        if (!calls.SequenceEqual(_state.AgentCalls.Peek)) _state.AgentCalls.Value = calls;

        string AgoOf(AgentCall call) => AgentActivity.Ago(call.Ended == 0 ? 0 : now - call.Ended);
    }

    private void UndoAgentEdit(AgentCall call)
    {
        try
        {
            ShowToast($"Undone: {_mcpTools!.TakeBack(call.Edit)}");
            ShowAgentsEdits();
        }
        catch (InvalidOperationException ex)
        {
            ShowToast(ex.Message, ToastSeverity.Warning);
        }
    }

    // ---- Pictures ----

    // Keeps the last one of each agent. On any thread.
    private void KeepAgentPicture(AgentCall call, byte[] bytes, string extension)
    {
        try
        {
            var file = Path.Combine(_agentPictureFolder.Value, call.Id + extension);
            File.WriteAllBytes(file, bytes);
            _agentPictures.Enqueue((call.By, file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "Couldn't keep an agent's picture");
        }
    }

    private void DeletePicture(string file)
    {
        try
        {
            if (file.Length > 0) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Debug(ex, "Couldn't delete {File}", file);
        }
    }

    private void DeleteAgentPictures()
    {
        try
        {
            if (_agentPictureFolder.IsValueCreated) Directory.Delete(_agentPictureFolder.Value, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Debug(ex, "Couldn't delete the agents' pictures");
        }
    }

    private void ShowAgentPicture(AgentConnection agent)
    {
        var modal = new ModalLayer(_ui) { OnDismissRequested = _ => { } };
        var size = (Vector2)Runtime.ClientSize * 0.86f;
        modal.OnDismissRequested = _ => _overlay.RemoveChild(modal);
        modal.Children =
        [
            new Image(_ui)
            {
                Width = size.X, Height = size.Y, TextureFit = TextureFit.Fit, Storage = StorageLocation.Disk, Src = agent.Picture.Peek,
                OnClick = _ => _overlay.RemoveChild(modal)
            }
        ];
        _overlay.AddChild(modal);
    }

    // ---- Following ----

    private void Follow(AgentConnection agent)
    {
        StopFollowing();
        StopFollowingPerson();
        StopWalking();
        _state.FollowedAgent.Value = agent;
        _followedCall = null;
        _followedView = _editorCamera.Bookmark();
        _sinceFollowed = FollowSeconds;
    }

    private void StopFollowing()
    {
        _state.FollowedAgent.Value = null;
        // A mode that the user picked meanwhile stays.
        if (_followedMode == _state.ViewMode.Peek) _state.SelectViewMode(_ownMode);
        _followedMode = null;
    }

    // Shows the buffer that an agent takes a picture of.
    private void FollowMode(ShadingView shading)
    {
        var mode = shading switch
        {
            ShadingView.Albedo => EditorViewMode.Albedo,
            ShadingView.Normals => EditorViewMode.Normals,
            ShadingView.Roughness => EditorViewMode.Roughness,
            ShadingView.ShadowCascades => EditorViewMode.Cascades,
            _ => EditorViewMode.Lit
        };
        if (_followedMode != _state.ViewMode.Peek) _ownMode = _state.ViewMode.Peek;
        _followedMode = mode;
        if (mode != _state.ViewMode.Peek) _state.SelectViewMode(mode);
    }

    // After the user's own moves, so that any of them ends it.
    private void UpdateFollowing(float dt)
    {
        if (_state.FollowedAgent.Peek is not { } agent) return;
        if (_editorCamera.Bookmark() != _followedView)
        {
            StopFollowing();
            return;
        }
        _sinceFollowed += dt;
        if (_sinceFollowed < FollowSeconds || agent.LatestPlaced is not { } call || call == _followedCall || _lastPointer.IsButtonDown(MouseButton.Left)) return;
        _followedCall = call;
        _sinceFollowed = 0f;
        MoveTo(call);
        if (call.Places[^1] is { Shape: PlaceShape.Camera } picture) FollowMode(picture.Mode);
        _followedView = _editorCamera.Bookmark();
    }

    private void GoToAgentCall(AgentCall call)
    {
        if (call.Error is { } error) ShowToast(error, ToastSeverity.Error, 8f);
        if (call.Places.Count == 0)
        {
            if (call.Error is null) ShowHud("This has no place in the level");
            return;
        }
        StopFollowing();
        StopWalking();
        MoveTo(call);
        Mark(call);
    }

    // Looks through the camera of a picture, or at everything a call touched.
    private void MoveTo(AgentCall call)
    {
        var world = _runtime.World;
        if (call.Places[^1].Camera is { } camera)
        {
            if (camera.Front.Y > -0.999f)
            {
                _editorCamera.Restore(new CameraBookmark(camera.Position, MathF.Atan2(camera.Front.Z, camera.Front.X), MathF.Asin(camera.Front.Y), TopDown: false));
                return;
            }
            // A map is taken from far up through a narrow lens. This shows the same area.
            var ground = world.HeightAt(camera.Position.X, camera.Position.Z);
            var up = (camera.Position.Y - ground) * MathF.Tan(camera.FieldOfViewY * 0.5f) / MathF.Tan(_camera.FieldOfViewY * 0.5f);
            _editorCamera.Restore(new CameraBookmark(camera.Position with { Y = ground + up }, -MathHelper.PiOver2, 0f, TopDown: true));
            return;
        }

        var (min, max) = AgentPlace.Around(call.Places);
        if (!_editorCamera.TopDown) _editorCamera.Pitch = MathF.Min(_editorCamera.Pitch, -0.4f);
        _editorCamera.Frame((min + max) * 0.5f, MathF.Max(2f, (max - min).Length * 0.5f), _camera.FieldOfViewY);
        var at = _editorCamera.Position;
        _editorCamera.Position = at with { Y = MathF.Max(at.Y, world.HeightAt(at.X, at.Z) + 2f) };
    }

    // ---- Marks in the view ----

    // What a call that has just run looked at or changed.
    private void ShowPlaces(AgentCall call)
    {
        try
        {
            if (call.Places.Count == 0 && call.Arguments is { } arguments) call.Places = _mcpTools!.PlacesIn(arguments);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException or FormatException)
        {
            // Whatever the agent got wrong, the tool has told it.
            Logger.Debug(ex, "Couldn't tell where {Tool} was", call.Tool);
        }
        if (call.Places.Count == 0) return;
        if (call.Places.Count(p => p.Shape == PlaceShape.Box) > MostBoxes)
        {
            var (min, max) = AgentPlace.Around(call.Places);
            call.Places = [new AgentPlace(PlaceShape.Box, min, max)];
        }
        call.By.LatestPlaced = call;
        Mark(call);
    }

    private void Mark(AgentCall call)
    {
        call.MarkedAt = Environment.TickCount64;
        _shownCalls.Remove(call);
        _shownCalls.Add(call);
        if (_shownCalls.Count > MostShownCalls) _shownCalls.RemoveAt(0);
    }

    // How much of its mark is left, down to 0.
    private static float Remaining(AgentCall call)
    {
        var age = Environment.TickCount64 - Math.Max(call.MarkedAt, call.Ended);
        return call.Ended == 0 ? 1f : Math.Clamp((MarkMs - age) / (float)MarkFadeMs, 0f, 1f);
    }

    private bool ShowsAgents => _state.WatchAgents.Peek && _state.FollowedAgent.Peek is null && _walk is null;

    private void DrawAgentPlaces()
    {
        _shownCalls.RemoveAll(call => Remaining(call) <= 0f);
        if (!ShowsAgents) return;
        foreach (var call in _shownCalls)
        {
            var color = call.By.Color with { W = Remaining(call) };
            foreach (var place in call.Places)
            {
                if ((place.Center - _camera.Position).LengthSquared > MarkRange * MarkRange) continue;
                switch (place.Shape)
                {
                    case PlaceShape.Box:
                        DrawCornerBrackets(place.World, place.Min, place.Max, color);
                        break;
                    case PlaceShape.Ground:
                        DrawMarkedGround(place, color);
                        break;
                    case PlaceShape.Camera:
                        DrawAgentCamera(place.Camera!, color);
                        break;
                    case PlaceShape.Ray:
                        _debug.Line(place.Min, place.Max, color, width: 2.5f);
                        break;
                }
            }
        }
    }

    private void DrawMarkedGround(AgentPlace place, Vector4 color)
    {
        const int side = GroundCells + 1;
        if (place.Ground is not { } points)
        {
            points = new Vector3[side * side];
            for (var j = 0; j < side; j++)
            for (var i = 0; i < side; i++)
            {
                var x = float.Lerp(place.Min.X, place.Max.X, i / (float)GroundCells);
                var z = float.Lerp(place.Min.Z, place.Max.Z, j / (float)GroundCells);
                points[j * side + i] = new Vector3(x, _runtime.World.HeightNow(x, z, float.MinValue) + 0.3f, z);
            }
            place.Ground = points;
        }

        var fill = color with { W = color.W * 0.14f };
        for (var j = 0; j < GroundCells; j++)
        for (var i = 0; i < GroundCells; i++)
        {
            var at = j * side + i;
            _debug.Quad(points[at], points[at + 1], points[at + side + 1], points[at + side], fill, DebugDepth.OnTop);
        }
        for (var i = 0; i < GroundCells; i++)
        {
            Edge(i, i + 1);
            Edge(GroundCells * side + i, GroundCells * side + i + 1);
            Edge(i * side, (i + 1) * side);
            Edge(i * side + GroundCells, (i + 1) * side + GroundCells);
        }

        void Edge(int a, int b) => _debug.Line(points[a], points[b], color, DebugDepth.OnTop, 2.5f);
    }

    // The camera as a small pyramid that opens the way it looks.
    private void DrawAgentCamera(PerspectiveCamera camera, Vector4 color)
    {
        const float depth = 2.5f;
        var front = Vector3.Normalize(camera.Front);
        var right = Vector3.Normalize(Vector3.Cross(front, camera.Up));
        var up = Vector3.Cross(right, front) * (MathF.Tan(camera.FieldOfViewY * 0.5f) * depth);
        right *= up.Length * camera.Viewport.X / Math.Max(1f, camera.Viewport.Y);
        var middle = camera.Position + front * depth;
        Span<Vector3> corners = [middle - right + up, middle + right + up, middle + right - up, middle - right - up];
        _debug.Polyline(corners, color, closed: true, DebugDepth.OnTop, 2.5f);
        foreach (var corner in corners) _debug.Line(camera.Position, corner, color, DebugDepth.OnTop, 2.5f);
    }

    // One label for each agent, over the last place it was at.
    private void PlaceAgentLabels()
    {
        foreach (var (agent, label) in _agentLabels)
            if (!ShowsAgents || agent.LatestPlaced is not { } last || !_shownCalls.Contains(last))
                label.Mark.Visible = false;
        if (!ShowsAgents) return;

        foreach (var call in _shownCalls)
        {
            if (call.By.LatestPlaced != call) continue;
            if (!_agentLabels.TryGetValue(call.By, out var label))
            {
                if (FindById(_overlay, "agent-labels") is not Panel layer) return;
                _agentLabels[call.By] = label = NewAgentLabel(call.By.Name, call.By.Color);
                layer.AddChild(label.Mark);
            }
            var place = call.Places[^1];
            var top = place.Shape switch
            {
                PlaceShape.Camera => place.Min,
                PlaceShape.Ground when place.Ground is { } ground => ground[ground.Length / 2],
                _ => Vector3.TransformPosition(new Vector3((place.Min.X + place.Max.X) * 0.5f, place.Max.Y, (place.Min.Z + place.Max.Z) * 0.5f), place.World)
            };
            var at = (top - _camera.Position).LengthSquared < MarkRange * MarkRange ? EditorCamera.Project(top, Runtime.ClientSize, _camera) : null;
            label.Mark.Visible = at is not null;
            if (at is not { } point) continue;
            if (!label.Word.Value.SequenceEqual(call.Word)) label.Word.Value = call.Word;
            label.Mark.Opacity = Remaining(call);
            label.Mark.TranslateX = MathF.Round(point.X) - 8f;
            label.Mark.TranslateY = MathF.Round(point.Y) - label.Mark.Computed.Height;
        }
    }

    private AgentLabel NewAgentLabel(string name, Vector4 color)
    {
        var word = new Label(_ui) { Classes = ["agent-tag-word"] };
        var tag = new FlexPanel(_ui) { Classes = ["agent-tag"], Fill = color, Children = [new Label(_ui, name) { Classes = ["agent-tag-name"] }, word] };
        var stem = new Panel(_ui) { Classes = ["agent-stem"], Fill = color };
        return new AgentLabel(new FlexPanel(_ui) { Classes = ["agent-mark"], PointerEvents = PointerEvents.None, Children = [tag, stem] }, word);
    }

    internal sealed partial class McpTools
    {
        // The arguments that name things or places in the level.
        private static readonly string[] IdArguments = ["entityId", "objectId", "splineId", "waterId", "instanceId", "id", "ids"];
        private static readonly string[] PlaceArguments = ["center", "position", "near", "at", "points", "edits"];

        /// <summary>Where a call is about, as far as its arguments tell.</summary>
        public List<AgentPlace> PlacesIn(IDictionary<string, JsonElement> arguments)
        {
            var places = new List<AgentPlace>();
            foreach (var key in IdArguments)
            {
                if (!arguments.TryGetValue(key, out var value)) continue;
                foreach (var id in value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [value])
                    if (id.ValueKind == JsonValueKind.String && TryFind(id.GetString()!) is { } found && PlaceAround(found.Item) is { } place)
                        places.Add(place);
            }
            if (places.Count > 0) return places;

            if (arguments.TryGetValue("from", out var from) && arguments.TryGetValue("to", out var to) && Numbers(from) is [var ax, var ay, var az] && Numbers(to) is [var bx, var by, var bz])
                return [new AgentPlace(PlaceShape.Ray, new Vector3(ax, ay, az), new Vector3(bx, by, bz))];

            var points = new List<Vector2>();
            var radius = 0f;
            foreach (var key in PlaceArguments)
                if (arguments.TryGetValue(key, out var value)) Collect(value);
            if (points.Count == 0) return places;
            if (Number("radius") is { } wide) radius = wide;
            else if (Number("size") is { } size) radius = size * 0.5f;
            radius = MathF.Max(radius, 1f);
            var min = points.Aggregate(Vector2.ComponentMin) - new Vector2(radius);
            var max = points.Aggregate(Vector2.ComponentMax) + new Vector2(radius);
            return [GroundPlace(min, max)];

            float? Number(string key) => arguments.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetSingle() : null;

            // [x, z], [x, y, z], a list of them, or regions with points and a radius of their own.
            void Collect(JsonElement value)
            {
                if (value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var part in value.EnumerateObject())
                        if (part.Name is "points" or "polygon") Collect(part.Value);
                        else if (part.Name == "radius" && part.Value.ValueKind == JsonValueKind.Number) radius = MathF.Max(radius, part.Value.GetSingle());
                        else if (part.Name == "rectangle" && part.Value.ValueKind == JsonValueKind.Array && part.Value.GetArrayLength() == 5)
                        {
                            var corners = Region.CornersOf([.. part.Value.EnumerateArray().Select(n => n.GetSingle())]);
                            points.AddRange(corners.Select(c => new Vector2(c[0], c[1])));
                        }
                }
                else if (value.ValueKind == JsonValueKind.Array)
                {
                    if (Numbers(value) is { Length: 2 or 3 } at) points.Add(new Vector2(at[0], at[^1]));
                    else
                        foreach (var part in value.EnumerateArray())
                            Collect(part);
                }
            }

            static float[]? Numbers(JsonElement value) =>
                value.ValueKind == JsonValueKind.Array && value.GetArrayLength() is > 0 and <= 3 && value.EnumerateArray().All(n => n.ValueKind == JsonValueKind.Number)
                    ? [.. value.EnumerateArray().Select(n => n.GetSingle())]
                    : null;
        }

        /// <summary>What an edit changed, things that it took out included.</summary>
        private List<AgentPlace> PlacesOf(IUndoCommand command, AgentCall call)
        {
            var places = new List<AgentPlace>();
            var listed = new HashSet<object>();
            Add(command);
            if (places.Count > 0) return places;

            // The arguments tell the place on the ground closer than its 32 m squares.
            if (call.Arguments is { } arguments && PlacesIn(arguments) is { Count: > 0 } told) return told;
            var chunks = listed.OfType<Vector2i>().ToArray();
            if (chunks.Length == 0) return places;
            var min = chunks.Aggregate(Vector2i.ComponentMin) * LevelChunk.Side;
            var max = (chunks.Aggregate(Vector2i.ComponentMax) + Vector2i.One) * LevelChunk.Side;
            return [GroundPlace(min, max)];

            void Add(IUndoCommand edit)
            {
                switch (edit)
                {
                    case CompositeUndoCommand all:
                        foreach (var one in all.Commands) Add(one);
                        break;
                    case EntitiesCommand entities:
                        places.AddRange(entities.Items.Select(PlaceAround).OfType<AgentPlace>());
                        break;
                    default:
                        foreach (var touched in edit.Touched ?? [])
                            if (listed.Add(touched) && touched is Guid id && TryFind(id.ToString()) is { } found && PlaceAround(found.Item) is { } place)
                                places.Add(place);
                        break;
                }
            }
        }

        private AgentPlace GroundPlace(Vector2 min, Vector2 max)
        {
            var middle = (min + max) * 0.5f;
            var height = scene._runtime.World.HeightNow(middle.X, middle.Y, float.MinValue);
            return new AgentPlace(PlaceShape.Ground, new Vector3(min.X, height, min.Y), new Vector3(max.X, height, max.Y));
        }

        // The box around a thing, or null when it's nowhere.
        private AgentPlace? PlaceAround(object item)
        {
            switch (item)
            {
                case LevelObject obj when scene._runtime.FindObject(obj.Id) is { Asset: { } asset } live:
                    return new AgentPlace(PlaceShape.Box, asset.BoundsMin, asset.BoundsMax) { World = live.WorldMatrix };
                case LevelSpline { Points.Count: > 0 } spline:
                    var min = spline.Points.Select(p => p.Position).Aggregate(Vector3.ComponentMin);
                    var max = spline.Points.Select(p => p.Position).Aggregate(Vector3.ComponentMax);
                    return new AgentPlace(PlaceShape.Box, min - Vector3.One, max + Vector3.One);
                case LevelObject or LevelLight or LevelVolume or LevelAudioEmitter or LevelDecal or LevelProbe or LevelWaterBody:
                    var (center, radius) = SphereOf(item);
                    var half = new Vector3(item is LevelLight or LevelAudioEmitter ? 0.5f : radius / MathF.Sqrt(3f));
                    return new AgentPlace(PlaceShape.Box, center - half, center + half);
                default:
                    return null;
            }
        }
    }
}
