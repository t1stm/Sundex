using OpenTK.Mathematics;
using Sundex.Cook;
using Sundex.Engine.Renderer.Assets;
using Sundex.Navigation;
using Sundex.Reactive;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// NavMesh baking (background Task.Run with status toast), dirty-tile tracking, and DebugDraw3D overlay.
public sealed partial class EditorScene
{
    private static readonly Vector4 NavFillColor = new(0.22f, 0.58f, 1.0f, 0.28f);
    private static readonly Vector4 NavRoadFillColor = new(0.28f, 0.90f, 0.52f, 0.32f);
    private static readonly Vector4 NavWadeFillColor = new(0.20f, 0.85f, 0.95f, 0.32f);
    private static readonly Vector4 NavEdgeColor = new(0.35f, 0.78f, 1.0f, 0.85f);
    private static readonly Vector4 NavOffMeshColor = new(1.0f, 0.78f, 0.20f, 0.95f);

    private LevelNavigation? _navigation;
    private readonly NavDebugGeometry _navDebug = new();
    private readonly HashSet<Vector2i> _dirtyNavChunks = [];
    private CancellationTokenSource? _navBakeCts;

    private void WireNavMeshCallbacks()
    {
        _state.OnBakeNavDirty = () => BakeNavMeshAsync(dirtyOnly: true);
        _state.OnBakeNavAll = () => BakeNavMeshAsync(dirtyOnly: false);
        _state.OnBakeProbes = BakeProbesNow;
        _state.OnBuildHlods = BuildHlodsAsync;
    }

    public void BakeProbesNow()
    {
        if (ActiveLevel.Probes.Count == 0)
        {
            _state.StatusMessage.Value = "No lighting probes in level";
            return;
        }
        Simulate(false);
        // Queue outside render pass at start of next update frame.
        Runtime.Enqueue(_ =>
        {
            var baked = _runtime.BakeProbes();
            _state.StatusMessage.Value = $"Baked {baked} interior lighting probe(s)";
        });
    }

    public void BuildHlodsAsync()
    {
        var folder = ActiveLevel.FolderPath;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            _state.StatusMessage.Value = "Save the level to a folder before building HLODs";
            return;
        }
        _state.StatusMessage.Value = "Building cell HLODs...";
        _ = Task.Run(() => HlodBaker.BakeLevel(folder)).ContinueWith(t =>
        {
            Runtime.Enqueue(_ =>
            {
                if (t.IsFaulted)
                    _state.StatusMessage.Value = $"HLOD build error: {t.Exception?.GetBaseException().Message}";
                else
                    _state.StatusMessage.Value = $"Built {t.Result.CellsBaked} HLOD cell(s) ({t.Result.TotalSourceTriangles} -> {t.Result.TotalHlodTriangles} tris)";
            });
        }, TaskScheduler.Default);
    }

    internal void MarkNavChunkDirty(Vector2i coord)
    {
        lock (_dirtyNavChunks)
            _dirtyNavChunks.Add(coord);
    }

    internal NavBakeSettings CurrentNavSettings() => new()
    {
        AgentRadius = Math.Clamp((float)_state.NavAgentRadius.Peek, 0.1f, 3f),
        AgentHeight = Math.Clamp((float)_state.NavAgentHeight.Peek, 0.5f, 5f),
        MaxSlopeDegrees = Math.Clamp((float)_state.NavMaxSlope.Peek, 5f, 75f),
        MaxClimb = Math.Clamp((float)_state.NavMaxClimb.Peek, 0.05f, 2f)
    };

    private LevelNavigation EnsureNavigation()
    {
        var settings = CurrentNavSettings();
        if (_navigation is not null && _navigation.Settings == settings)
            return _navigation;

        _navigation?.Dispose();
        _navigation = new LevelNavigation(_runtime.World, ActiveLevel, settings, LoadNavCookedMesh);
        if (ActiveLevel.FolderPath is { } folder && Directory.Exists(Path.Combine(folder, "NavMesh")))
            _navigation.LoadFromFolder(folder);
        return _navigation;
    }

    private CookedMesh? LoadNavCookedMesh(string assetPath)
    {
        try
        {
            if (!_runtime.AssetExists(assetPath)) return null;
            using var stream = _runtime.OpenAsset(assetPath);
            return CookedMesh.Read(stream);
        }
        catch
        {
            return null;
        }
    }

    public void BakeNavMeshAsync(bool dirtyOnly)
    {
        if (_state.NavBaking.Peek) return;
        var nav = EnsureNavigation();
        Vector2i[] dirty;
        lock (_dirtyNavChunks)
        {
            dirty = _dirtyNavChunks.ToArray();
            if (dirtyOnly) _dirtyNavChunks.Clear();
        }

        _navBakeCts?.Cancel();
        _navBakeCts = new CancellationTokenSource();
        var ct = _navBakeCts.Token;
        _state.NavBaking.Value = true;
        _state.NavStatusText.Value = dirtyOnly ? "Baking dirty nav tiles..." : "Baking level navmesh...";

        var folder = ActiveLevel.FolderPath;
        // Posted, not enqueued: a frame runs only one enqueued action, and there's one for each tile.
        var progress = new Progress<float>(p =>
        {
            Frame.Post(() =>
            {
                if (_state.NavBaking.Peek) _state.NavStatusText.Value = $"Baking navmesh... {p * 100f:F0}%";
            });
        });

        _ = Task.Run(() =>
        {
            var count = dirtyOnly && dirty.Length > 0
                ? nav.BakeDirtyTiles(dirty, progress, ct)
                : nav.BakeAll(progress, ct);
            if (folder is not null && count > 0)
                nav.SaveToFolder(folder);
            return count;
        }, ct).ContinueWith(t =>
        {
            Frame.Post(() =>
            {
                _state.NavBaking.Value = false;
                if (t.IsFaulted)
                {
                    _state.NavStatusText.Value = "NavMesh bake failed";
                    _state.StatusMessage.Value = $"NavMesh bake error: {t.Exception?.GetBaseException().Message}";
                }
                else if (!t.IsCanceled)
                {
                    _state.NavStatusText.Value = $"{nav.LoadedTileCount} nav tiles ready";
                    _state.StatusMessage.Value = $"Baked {t.Result} navmesh tiles";
                }
            });
        }, TaskScheduler.Default);
    }

    private void DrawNavMeshOverlay()
    {
        var nav = _navigation;
        if (nav is null || nav.LoadedTileCount == 0) return;

        nav.BuildDebugGeometry(_camera.Position, WireRange, _navDebug);
        foreach (var (a, b, c, area) in _navDebug.Triangles)
        {
            var fill = area switch
            {
                NavArea.Road => NavRoadFillColor,
                NavArea.Wade => NavWadeFillColor,
                _ => NavFillColor
            };
            _debug.Triangle(a, b, c, fill);
        }
        foreach (var (a, b) in _navDebug.Edges)
            _debug.Line(a, b, NavEdgeColor, width: 1.25f);
        foreach (var (start, end, _) in _navDebug.OffMeshLinks)
        {
            _debug.Line(start + Vector3.UnitY * 0.25f, end + Vector3.UnitY * 0.25f, NavOffMeshColor, width: 2.5f);
            _debug.Circle(start + Vector3.UnitY * 0.1f, Vector3.UnitY, 0.45f, NavOffMeshColor, width: 2f, segments: 16);
            _debug.Circle(end + Vector3.UnitY * 0.1f, Vector3.UnitY, 0.45f, NavOffMeshColor, width: 2f, segments: 16);
        }
    }
}
