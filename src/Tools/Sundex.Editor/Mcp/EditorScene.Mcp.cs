using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpenTK.Windowing.GraphicsLibraryFramework;
using OpenTK.Mathematics;
using Sundex.Editor.Mcp;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Reactive;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

/// <summary>
///     The MCP server that agents edit the open level through, on this machine only. Any number of them can use it at once:
///     their calls run one by one on the main thread, and none of them changes the user's view, selection or tool.
/// </summary>
public sealed partial class EditorScene
{
    public const int DefaultMcpPort = 7420;

    // How long a frame may spend on agents' calls. A single long one goes over it.
    private const double McpBudgetMs = 8;

    // The desktop shows a hidden window about once a second. Calls can't wait for that, so they get most of such a frame.
    private const float HiddenFrameSeconds = 0.5f;
    private const float McpActiveSeconds = 30f; // since the last call

    // Agents make many small edits, which shouldn't push out the user's.
    private const int McpUndoDepth = 1024;

    private readonly BlockingCollection<Action> _mcpQueue = new();
    private readonly AgentActivity _agents = new();
    private readonly AsyncLocal<AgentCall?> _mcpCall = new(); // that this code runs for
    private AgentCall? _acting; // the call whose work runs on the main thread now
    private Task<WebApplication>? _mcpHost; // from switching on to switching off
    private Task _mcpStopping = Task.CompletedTask;
    private bool _mcpListens;
    private volatile bool _mcpIsOff;
    private McpTools? _mcpTools; // stay when the server goes off, with the edits that can be undone
    private bool _mcpUiStale;
    private float _sinceMcpUi;
    private double _mcpSeconds; // that the last frame spent on calls
    private bool _windowIsHidden;
    private int _hiddenFrames;
    private float _sinceMcpCall = McpActiveSeconds;

    /// <summary>Switches the server on. It listens a moment later, or <see cref="UpdateMcp" /> says why it couldn't.</summary>
    internal void StartMcp(int port)
    {
        if (_mcpHost is not null) return;
        _mcpTools ??= new McpTools(this);
        _undo.MaxDepth = McpUndoDepth;
        _mcpIsOff = false;
        _state.McpPort.Value = port;
        _state.McpProblem.Value = "";
        _state.McpOn.Value = true;
        _mcpHost = Task.Run(async () =>
        {
            // The one before may still hold the port.
            await _mcpStopping;
            var host = BuildMcpHost(port);
            try
            {
                await host.StartAsync();
                return host;
            }
            catch
            {
                await host.DisposeAsync();
                throw;
            }
            finally
            {
                Frame.Wake?.Invoke();
            }
        });
    }

    private WebApplication BuildMcpHost(int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.ListenLocalhost(port);
            kestrel.Limits.MaxRequestBodySize = 64L * 1024 * 1024;
        });
        // The usual one takes Ctrl+C and SIGTERM for itself, and the editor would go on running.
        builder.Services.AddSingleton<IHostLifetime, NoHostLifetime>();
        builder.Services
            .AddMcpServer(server =>
            {
                server.ServerInfo = new Implementation { Name = "sundex-editor", Version = "1.0" };
                server.ServerInstructions = McpTools.Instructions;
            })
            // A session is what tells one client from another.
            .WithHttpTransport(http => http.SessionMode = HttpServerSessionMode.Stateful)
            .WithTools(_mcpTools!, McpJson.Options)
            .WithRequestFilters(filters =>
            {
                // Clients ask for the tools as they connect.
                filters.AddListToolsFilter(next => (request, cancelled) =>
                {
                    ConnectionOf(request.Server);
                    return next(request, cancelled);
                });
                filters.AddCallToolFilter(next => async (request, cancelled) =>
                {
                    var isReadOnly = request.MatchedPrimitive is McpServerTool { ProtocolTool.Annotations.ReadOnlyHint: true };
                    var call = _agents.Begin(ConnectionOf(request.Server), request.Params?.Name ?? "", isReadOnly, request.Params?.Arguments);
                    _mcpCall.Value = call;
                    string? error = null;
                    try
                    {
                        var result = await next(request, cancelled);
                        if (result.IsError == true) error = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "It failed.";
                        return result;
                    }
                    catch (OperationCanceledException)
                    {
                        error = "The agent cancelled it.";
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // The agent has to read what it did wrong, which the server hides by default.
                        var cause = ex.GetBaseException();
                        if (cause is not (ArgumentException or InvalidOperationException or JsonException or IOException or McpException))
                            Logger.Warning(ex, "MCP tool '{Tool}' failed", request.Params?.Name);
                        error = cause.Message;
                        return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = cause.Message }] };
                    }
                    finally
                    {
                        _agents.End(call, error);
                        Frame.Wake?.Invoke();
                    }
                });
            });

        var host = builder.Build();
        host.Use(async (HttpContext http, RequestDelegate next) =>
        {
            // A web page in the user's browser can reach this port too. It sends where it's from, which other clients don't.
            if (http.Request.Headers.Origin.Count > 0 || http.Request.Host.Host is not ("127.0.0.1" or "localhost" or "[::1]"))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var session = http.Request.Headers["Mcp-Session-Id"].ToString();
            if (session.Length > 0) _agents.Seen(session, http.Request.Path.Value?.Split('/').ElementAtOrDefault(2), hasLeft: false, listens: HttpMethods.IsGet(http.Request.Method));
            try
            {
                await next(http);
            }
            finally
            {
                // A client holds a GET open for as long as it's there.
                if (session.Length > 0 && (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsDelete(http.Request.Method)))
                    _agents.Seen(session, null, hasLeft: true);
            }
        });
        host.MapMcp("/mcp");
        host.MapMcp("/mcp/{agent}");
        return host;

        AgentConnection ConnectionOf(McpServer server) => _agents.Connect(server.SessionId ?? "", server.ClientInfo?.Title ?? server.ClientInfo?.Name ?? "Agent");
    }

    /// <summary>Switches the server off. Calls that wait fail, and what agents have done stays.</summary>
    internal void StopMcp()
    {
        if (_mcpHost is not { } starting) return;
        _mcpHost = null;
        _mcpListens = false;
        _mcpIsOff = true;
        while (_mcpQueue.TryTake(out var action)) action();
        while (_shots.TryDequeue(out var shot)) shot.Done.TrySetException(new InvalidOperationException(McpOffMessage));
        _shotFrames = _shotCalmFrames = 0;
        _shotView?.Dispose();
        _shotTarget?.Dispose();
        (_shotView, _shotTarget, _shotLines, _lastShotAt) = (null, null, null, null);
        _agents.EveryoneLeft();
        StopFollowing();
        _state.McpOn.Value = false;
        _state.StatusMessage.Value = "MCP server off";
        // Not here: it waits for the streams that clients hold open.
        _mcpStopping = Task.Run(async () =>
        {
            try
            {
                await using var host = await starting;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await host.StopAsync(timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
            {
                Logger.Debug(ex, "The MCP server didn't stop cleanly");
            }
        });
    }

    private void ShutDownMcp()
    {
        StopMcp();
        _mcpStopping.Wait(TimeSpan.FromSeconds(2));
        _mcpTools?.Dispose();
        DeleteAgentPictures();
    }

    // Says how switching it on went.
    private void FinishMcpStart(Task<WebApplication> starting)
    {
        var port = _state.McpPort.Peek;
        if (starting.IsCompletedSuccessfully)
        {
            _mcpListens = true;
            // Better now than in the middle of the user's work: the view for pictures takes seconds to make.
            _shots.Enqueue(new Shot(new PerspectiveCamera(_camera.Position, new Vector2i(64)), ShadingView.Lit, false, null, false,
                new TaskCompletionSource<(byte[] Bytes, bool Settled)>(), null));
            Logger.Information("MCP server listening on http://127.0.0.1:{Port}/mcp", port);
            _state.StatusMessage.Value = "Agents can edit this level";
            return;
        }

        var cause = starting.Exception!.GetBaseException();
        var isTaken = starting.Exception.InnerException?.InnerException is AddressInUseException;
        if (isTaken) Logger.Warning("The MCP server's port {Port} is in use", port);
        else Logger.Error(cause, "Couldn't start the MCP server on port {Port}", port);
        _mcpHost = null;
        _state.McpOn.Value = false;
        _state.McpPortIsTaken.Value = isTaken;
        _state.McpProblem.Value = isTaken
            ? $"Port {port} is in use, probably by another editor. Close it, or use another port."
            : $"The server couldn't start: {cause.Message}";
        _state.StatusMessage.Value = $"Couldn't start the MCP server on port {port}";
    }

    // Clients give up on a call after a minute. One that ran after that would be done twice when the agent tries again.
    private static readonly TimeSpan LongestMcpWait = TimeSpan.FromSeconds(50);
    private const string McpOffMessage = "The user switched the editor's MCP server off, so nothing was done.";

    private async Task<T> OnMainThread<T>(Func<T> work)
    {
        var isTaken = 0;
        var call = _mcpCall.Value;
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mcpQueue.Add(() =>
        {
            if (Interlocked.Exchange(ref isTaken, 1) != 0) return;
            if (_mcpIsOff)
            {
                done.SetException(new InvalidOperationException(McpOffMessage));
                return;
            }
            _acting = call;
            try
            {
                done.SetResult(work());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
            finally
            {
                _acting = null;
                if (call is not null) ShowPlaces(call);
            }
        });
        Frame.Wake?.Invoke();
        if (await Task.WhenAny(done.Task, Task.Delay(LongestMcpWait)) != done.Task && Interlocked.Exchange(ref isTaken, 1) == 0)
            throw new TimeoutException("The editor is busy, so nothing was done. Try again.");
        return await done.Task;
    }

    private void UpdateMcp(float dt)
    {
        if (_mcpHost is { IsCompleted: true } starting && !_mcpListens) FinishMcpStart(starting);
        if (_mcpHost is null && _mcpQueue.Count == 0 && _shots.Count == 0) return;
        _sinceMcpCall += dt;
        // An edit in the middle of the user's stroke or drag would end up inside it.
        if (_lmbStrokeActive || _lastPointer.IsButtonDown(MouseButton.Left)) return;
        // Only a frame that agents took little of tells. Every third one stays short, to notice that the window is back.
        if (_mcpSeconds < 0.1) _windowIsHidden = dt > HiddenFrameSeconds;
        var isHidden = _windowIsHidden && _sinceMcpCall < McpActiveSeconds && ++_hiddenFrames % 3 != 0;
        var budget = isHidden ? 900.0 : McpBudgetMs;
        var started = Stopwatch.GetTimestamp();
        do
        {
            var left = budget - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            while (left > 0.0 && _mcpQueue.TryTake(out var action, isHidden && _shots.Count == 0 ? (int)left : 0))
            {
                action();
                _sinceMcpCall = 0f;
                left = budget - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            // After the calls, which would wait for all pictures otherwise.
            UpdateShots(dt);
        } while (isHidden && Stopwatch.GetElapsedTime(started).TotalMilliseconds < budget);
        _mcpSeconds = Stopwatch.GetElapsedTime(started).TotalSeconds;

        _sinceMcpUi += dt;
        if (_mcpUiStale && _sinceMcpUi > 0.5f)
        {
            _sinceMcpUi = 0f;
            ShowAgentsEdits();
        }
    }

    // The panels show what agents changed.
    private void ShowAgentsEdits()
    {
        _mcpUiStale = false;
        AfterUndoRedo();
        _state.SyncMaterialsFromLevel(ActiveLevel);
        RefreshOutliner();
        SyncSplineUi();
        SyncBookmarksUi();
        RefreshContentBrowser();
    }

    internal sealed class NoHostLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>The tools themselves. Each call can come from any agent, on any thread.</summary>
    [McpServerToolType]
    internal sealed partial class McpTools(EditorScene scene) : IDisposable
    {
        public const string Instructions = """
            Sundex Editor: build and look at a 3D level that is open in a running editor. Several agents can work in the same level at once, and a user may be watching it.

            Conventions
            - Metres. Y is up, the ground is the XZ plane. North is -Z, east is +X. Yaw -90 looks along -Z, 0 along +X.
            - Rotations are Euler degrees [x, y, z]. A positive rotation about Y turns counterclockwise seen from above.
            - Positions of things: [x, y, z], or [x, z] to stand on the ground there, or [x, "+2.5", z] for its origin 2.5 m above the ground. With [x, z] a model whose lowest point is well below its origin stands on that point; use [x, "+0", z] to sink such roots in.
            - Colours of lights and ground materials are linear RGB in 0..1. Model materials take "#rrggbb".
            - The ground is a 1 m grid. It has one material per place, and materials grow their own grass and trees (fields 'grass' and 'trees'). Forest Floor grows a dense forest, Grass a meadow, Dirt and Stone nothing. Paint the ground to put vegetation there or take it away; objects and splines can clear it around them too.

            Where to start
            1. level_info, then screenshot from a person's height and with top_view. Look at your work often: you only see what you take a picture of. No call moves the user's view.
            2. describe(kind) lists every field of a kind of entity. The same create/update/delete/find tools work for all kinds.
            3. Order that works well: heights, then roads and water, then ground materials, then buildings, then props and vegetation, then lights, then environment and graphics.
            4. Models: search_cc0 and import_cc0 bring in free photoscanned models and textures, create_model builds buildings, walls, roofs, fences and other shapes from parts with those textures. list_surfaces gives the floors, tables, shelves and window sills of a model to put things on, and settle_objects drops things onto them.
            5. Vegetation: plant_trees for single trees, create_plant for bushes, hedges, ivy, flowers, ferns and reeds, scatter to spread them, and ground materials for meadows, lawns ('grassHeight') and forests.
            6. Node graphs: list_graphs and list_node_types show existing graphs and nodes. attach_graph puts ready-made graphs ('door', 'lantern') or custom ones (write_graph, edit_graph) on objects; validate_graphs checks them and run_graphs tests them in place without moving the user's view.

            Working together
            - Other agents may be editing as well. Read list_notes before starting and post_note what area or part you take. Tag what you create, for example with your name, and only change your own things.
            - Every edit returns an 'edit' number. undo takes back edits by number, and leaves what others did since.
            - Save with save_level now and then. validate_level finds broken colliders, and settle_objects without ids tells which moving objects don't stay where they are.
            """;

        private const string NotesFile = "agent-notes.json";
        private List<Note> _notes = [];
        private Level? _notesLevel;
        private string? _notesFolder;
        private readonly Dictionary<int, IUndoCommand> _edits = [];
        private int _lastEdit;

        private Level Level => scene.ActiveLevel;

        public void Dispose()
        {
            _library.Dispose();
            _cooking.Dispose();
        }

        private Task<string> Do(Func<object> work) => scene.OnMainThread(() => McpJson.Write(work()));

        /// <summary>Records what a call changed as one undo step, and gives the number the agent can undo it by.</summary>
        private int Commit(string description, List<IUndoCommand> steps)
        {
            if (steps.Count == 0) return 0;
            var command = steps.Count == 1 ? steps[0] : new CompositeUndoCommand(description, steps);
            scene._undo.EndGesture();
            scene._undo.Push(command);
            scene._undo.EndGesture();
            Stale();
            return Number(command);
        }

        // The number to undo an edit by. The call that made it shows what it was and where.
        private int Number(IUndoCommand command)
        {
            _edits[++_lastEdit] = command;
            if (scene._acting is not { } call) return _lastEdit;
            call.Edit = _lastEdit;
            call.Text = AgentActivity.Short(command.Description);
            call.Places = [.. call.Places, .. PlacesOf(command, call)];
            return _lastEdit;
        }

        // The panels follow a little later, once for many edits.
        private void Stale() => scene._mcpUiStale = true;

        [McpServerTool, Description("Takes back edits by the numbers that their calls returned. Everything done since by you, others and the user stays. It can't take back an edit when a later one changed the same things, or the ground within the same 32 m squares.")]
        public Task<string> undo(int[] edits) => Do(() =>
        {
            var results = edits.Distinct().OrderDescending().Select(edit =>
            {
                try
                {
                    return new { edit, undone = (string?)TakeBack(edit), error = (string?)null };
                }
                catch (InvalidOperationException ex)
                {
                    return new { edit, undone = (string?)null, error = (string?)ex.Message };
                }
            }).ToArray();
            Stale();
            return Array.Exists(results, r => r.error is null) ? results : throw new InvalidOperationException(string.Join(' ', results.Select(r => r.error)));
        });

        internal bool CanTakeBack(int edit) => _edits.TryGetValue(edit, out var command) && scene._undo.Done.Contains(command);

        internal string TakeBack(int edit)
        {
            if (!CanTakeBack(edit) || !_edits.TryGetValue(edit, out var command))
                throw new InvalidOperationException($"There's no edit {edit}. It was undone already, or is too long ago.");
            if (scene._undo.ChangedSince(command) is { } who)
                throw new InvalidOperationException($"Edit {edit} has to stay: {who} changed the same things since. Change things back with another edit.");
            if (scene._undo.TakeBack(command) is { } later)
                throw new InvalidOperationException($"Edit {edit} has to stay: '{later.Description}' came later and may build on it. Change things back with another edit.");
            _edits.Remove(edit);
            if (scene._acting is { } call)
            {
                call.Text = AgentActivity.Short($"Undo: {command.Description}");
                call.Places = [.. call.Places, .. PlacesOf(command, call)];
            }
            return command.Description;
        }

        [McpServerTool(ReadOnly = true), Description("The latest edits of everyone, newest first, with the number to undo each by.")]
        public Task<string> history(int limit = 20) => Do(() =>
        {
            var numbers = _edits.ToDictionary(e => (object)e.Value, e => e.Key, ReferenceEqualityComparer.Instance);
            return scene._undo.Done.Reverse().Take(limit).Select(c => new
            {
                edit = numbers.TryGetValue(c, out var number) ? number : (int?)null, c.Description, by = numbers.ContainsKey(c) ? "agent" : "user"
            });
        });

        [McpServerTool, Description("Leaves a note for the other agents: what you're about to do and where, what's done, or what you need.")]
        public Task<string> post_note(string author, string text) => Do(() =>
        {
            var notes = Notes();
            notes.Add(new Note(notes.Count + 1, DateTime.Now.ToString("yyyy-MM-dd HH:mm"), author, text));
            if (_notesFolder is not null) File.WriteAllText(Path.Combine(_notesFolder, NotesFile), JsonSerializer.Serialize(notes, McpJson.Options));
            return new { id = notes.Count };
        });

        [McpServerTool(ReadOnly = true), Description("The notes agents left for each other, oldest first. Give the id of the last one you read to get only newer ones.")]
        public Task<string> list_notes(int after = 0) => Do(() => Notes().Skip(after).ToArray());

        // They stay with the level, for whoever goes on with it another day.
        private List<Note> Notes()
        {
            if (Level.FolderPath == _notesFolder && _notesLevel == Level) return _notes;
            var file = Level.FolderPath is { } folder ? Path.Combine(folder, NotesFile) : null;
            var isSaved = _notesLevel == Level && _notesFolder is null; // for the first time
            (_notesLevel, _notesFolder) = (Level, Level.FolderPath);
            if (isSaved && _notes.Count > 0) File.WriteAllText(file!, JsonSerializer.Serialize(_notes, McpJson.Options));
            else _notes = file is not null && File.Exists(file) ? JsonSerializer.Deserialize<List<Note>>(File.ReadAllText(file), McpJson.Options)! : [];
            return _notes;
        }

        private sealed record Note(int Id, string Time, string Author, string Text);


        /// <summary>A height above the ground at a place, or on it.</summary>
        private float GroundAt(float x, float z) => scene._runtime.World.HeightAt(x, z);

        private static JsonObject[] Items(Dictionary<string, JsonElement>[] items) =>
            [.. items.Select(item => new JsonObject(item.Select(p => KeyValuePair.Create(p.Key, NodeOf(p.Value)))))];

        private static JsonNode? NodeOf(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.Object => JsonObject.Create(value),
            JsonValueKind.Array => JsonArray.Create(value),
            _ => JsonValue.Create(value)
        };
    }
}
