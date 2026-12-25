using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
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

    private readonly BlockingCollection<Action> _mcpQueue = new();
    private WebApplication? _mcpHost;
    private McpTools? _mcpTools;
    private bool _mcpUiStale;
    private float _sinceMcpUi;
    private double _mcpSeconds; // that the last frame spent on calls
    private bool _windowIsHidden;
    private int _hiddenFrames;
    private float _sinceMcpCall = McpActiveSeconds;

    private void StartMcp(int port)
    {
        try
        {
            _mcpTools = new McpTools(this);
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
                .WithHttpTransport(http => http.Stateless = true)
                .WithTools(_mcpTools, McpJson.Options)
                .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (request, cancelled) =>
                {
                    try
                    {
                        return await next(request, cancelled);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The agent has to read what it did wrong, which the server hides by default.
                        var cause = ex.GetBaseException();
                        if (cause is not (ArgumentException or InvalidOperationException or JsonException or IOException or McpException))
                            Logger.Warning(ex, "MCP tool '{Tool}' failed", request.Params?.Name);
                        return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = cause.Message }] };
                    }
                }));

            _mcpHost = builder.Build();
            // A web page in the user's browser can reach this port too. It sends where it's from, which other clients don't.
            _mcpHost.Use(async (HttpContext http, RequestDelegate next) =>
            {
                if (http.Request.Headers.Origin.Count > 0 || http.Request.Host.Host is not ("127.0.0.1" or "localhost" or "[::1]"))
                {
                    http.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                await next(http);
            });
            _mcpHost.MapMcp("/mcp");
            ((IHost)_mcpHost).Start();
            // While the editor starts, nobody minds the wait for its shaders.
            _shots.Enqueue(new Shot(new PerspectiveCamera(_camera.Position, new Vector2i(64)), ShadingView.Lit, false, null, false,
                new TaskCompletionSource<(byte[] Bytes, bool Settled)>()));
            Logger.Information("MCP server listening on http://127.0.0.1:{Port}/mcp", port);
            _state.StatusMessage.Value = $"Agents can edit this level at http://127.0.0.1:{port}/mcp";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Logger.Error(ex, "Couldn't start the MCP server on port {Port}", port);
            _state.StatusMessage.Value = $"Couldn't start the MCP server on port {port}: {ex.Message}";
        }
    }

    private void StopMcp()
    {
        if (_mcpHost is null) return;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
            _mcpHost.StopAsync(timeout.Token).Wait(TimeSpan.FromSeconds(2));
        _mcpHost = null;
        _mcpTools?.Dispose();
        _shotView?.Dispose();
        _shotView = null;
        _shotTarget?.Dispose();
        _shotTarget = null;
    }

    // Clients give up on a call after a minute. One that ran after that would be done twice when the agent tries again.
    private static readonly TimeSpan LongestMcpWait = TimeSpan.FromSeconds(50);

    private async Task<T> OnMainThread<T>(Func<T> work)
    {
        var isTaken = 0;
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mcpQueue.Add(() =>
        {
            if (Interlocked.Exchange(ref isTaken, 1) != 0) return;
            try
            {
                done.SetResult(work());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        Frame.Wake?.Invoke();
        if (await Task.WhenAny(done.Task, Task.Delay(LongestMcpWait)) != done.Task && Interlocked.Exchange(ref isTaken, 1) == 0)
            throw new TimeoutException("The editor is busy, so nothing was done. Try again.");
        return await done.Task;
    }

    private void UpdateMcp(float dt)
    {
        if (_mcpHost is null && _mcpQueue.Count == 0) return;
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
            _mcpUiStale = false;
            _sinceMcpUi = 0f;
            AfterUndoRedo();
            _state.SyncMaterialsFromLevel(ActiveLevel);
            RefreshOutliner();
            SyncSplineUi();
            SyncBookmarksUi();
            RefreshContentBrowser();
        }
    }

    private sealed class NoHostLifetime : IHostLifetime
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
            4. Models: search_cc0 and import_cc0 bring in free photoscanned models and textures, create_model builds buildings, walls, roofs, fences and other shapes from parts with those textures.
            5. Vegetation: plant_trees for single trees, create_plant for bushes, hedges, ivy, flowers, ferns and reeds, scatter to spread them, and ground materials for meadows, lawns ('grassHeight') and forests.
            6. Node graphs: list_graphs and list_node_types show existing graphs and nodes. attach_graph puts ready-made graphs ('door', 'lantern') or custom ones (write_graph, edit_graph) on objects; validate_graphs checks them and run_graphs tests them in place without moving the user's view.

            Working together
            - Other agents may be editing as well. Read list_notes before starting and post_note what area or part you take. Tag what you create, for example with your name, and only change your own things.
            - Every edit returns an 'edit' number. undo takes back edits by number, and leaves what others did since.
            - Save with save_level now and then.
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
            _edits[++_lastEdit] = command;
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

        private string TakeBack(int edit)
        {
            if (!_edits.TryGetValue(edit, out var command) || !scene._undo.Done.Contains(command))
                throw new InvalidOperationException($"There's no edit {edit}. It was undone already, or is too long ago.");
            if (scene._undo.TakeBack(command) is { } later)
                throw new InvalidOperationException($"Edit {edit} has to stay: '{later.Description}' came later and may build on it. Change things back with another edit.");
            _edits.Remove(edit);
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
