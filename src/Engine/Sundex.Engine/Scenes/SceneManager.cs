using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenTK.Windowing.Common;
using Serilog;
using Sundex.Engine.Input;
using Sundex.Engine.Scenes.Arguments;

namespace Sundex.Engine.Scenes;

public class SceneManager(ILogger logger)
{
    private List<Scene>? _nextScenes = [];
    public Dictionary<string, Scene> Scenes { get; } = new();
    public List<Scene> ActiveScenes { get; private set; } = [];

    private Queue<Scene> ScenesToInitialize { get; } = [];

    public T LoadScene<T>(ReadOnlySpan<char> sceneName, Func<SceneManager, T> factory) where T : Scene
    {
        // Building a scene runs on the render thread and can cost whole frames, so the build
        // is timed and logged per scene.
        var stopwatch = Stopwatch.StartNew();
        var scene = factory(this);
        logger.Debug("[Scene Manager] Built {Scene} in {Elapsed} ms",
            scene.GetType().Name, stopwatch.ElapsedMilliseconds);
        lock (Scenes)
        {
            var alternativeLookup = Scenes.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!alternativeLookup.TryAdd(sceneName, scene))
                throw new Exception($"Duplicated scene name: {sceneName}");
        }

        lock (ScenesToInitialize)
        {
            ScenesToInitialize.Enqueue(scene);
        }

        return scene;
    }

    public void RenderOffscreen(RenderArguments renderArgs)
    {
        foreach (var scene in CollectionsMarshal.AsSpan(ActiveScenes))
            scene.RenderOffscreen(renderArgs);
    }

    public void Render(RenderArguments renderArgs)
    {
        foreach (var scene in CollectionsMarshal.AsSpan(ActiveScenes))
        {
            DebugMarker("Rendering scene: ", scene.GetType().Name, true);
            scene.Render(renderArgs);
        }
    }

    public void Initialize(InitArguments initArguments)
    {
        while (ScenesToInitialize.TryDequeue(out var scene))
        {
            DebugMarker("Initializing scene: ", scene.GetType().Name);
            var stopwatch = Stopwatch.StartNew();
            scene.Initialize(initArguments);
            logger.Debug("[Scene Manager] Initialized {Scene} in {Elapsed} ms",
                scene.GetType().Name, stopwatch.ElapsedMilliseconds);
        }
    }

    private static void DebugMarker(ReadOnlySpan<char> message1, ReadOnlySpan<char> message2, bool hidden = false)
    {
        RenderMarker.Debug(message1, message2, hidden ? MarkerType.Hidden : MarkerType.Visible);
    }

    public void Resize(int eWidth, int eHeight)
    {
        lock (Scenes)
        {
            foreach (var (_, scene) in Scenes)
            {
                if (RenderMarker.Enabled)
                    DebugMarker("Resizing scene: ", $"{scene.GetType().Name} {eWidth}x{eHeight}");
                scene.Resize(eWidth, eHeight);
            }
        }
    }

    public void TransitionTo(ReadOnlySpan<Scene> scenes)
    {
        lock (ActiveScenes)
        {
            _nextScenes = [];
            _nextScenes.AddRange(scenes);

            foreach (var scene in _nextScenes)
            {
                DebugMarker("Transitioning to scene: ", scene.GetType().Name);
                scene.TransitionedTo();
            }
        }
    }

    public void TransitionTo(Scene scene)
    {
        TransitionTo([scene]);
    }

    public void TransitionTo(ReadOnlySpan<char> sceneName)
    {
        lock (Scenes)
        {
            if (!Scenes.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(sceneName, out var scene))
                throw new Exception($"Unable to find scene: {sceneName}");

            TransitionTo(scene);
        }
    }

    /// <summary>
    ///     Applies a hot reload to every loaded scene, not just the active ones, so that a
    ///     scene shown later does not come back stale.
    ///     <para>
    ///         Each scene is isolated: one that throws while parsing a half-saved markup file
    ///         keeps the UI it already had, the error goes to the log, and the other scenes
    ///         still reload.
    ///     </para>
    /// </summary>
    public void Reload(ReloadScope scope)
    {
        lock (Scenes)
        {
            var stopwatch = Stopwatch.StartNew();
            var reloaded = 0;

            foreach (var scene in Scenes.Values)
                try
                {
                    if (scope == ReloadScope.Styles) scene.ReloadStyles();
                    else scene.ReloadUI();
                    reloaded++;
                }
                catch (Exception exception)
                {
                    logger.Error(exception, "[Hot Reload] {Scene} failed to reload; keeping the UI it had",
                        scene.GetType().Name);
                }

            logger.Information("[Hot Reload] {Scope} reload of {Count} scene(s) in {Elapsed} ms",
                scope, reloaded, stopwatch.ElapsedMilliseconds);
        }
    }

    /// <summary>True when every active scene lets the window close. Every scene is asked, so each can prompt.</summary>
    public bool CloseRequested()
    {
        Scene[] scenes;
        lock (ActiveScenes) scenes = [.. ActiveScenes];
        var allow = true;
        foreach (var scene in scenes) allow &= scene.CloseRequested();
        return allow;
    }

    public void Shutdown()
    {
        lock (Scenes)
        {
            foreach (var scene in Scenes.Values)
                scene.Shutdown();
            Scenes.Clear();
        }

        // The window loop can still update and render once after closing starts, so the shut-down
        // scenes stop being active rather than drawing their disposed resources.
        lock (ActiveScenes)
        {
            ActiveScenes = [];
            _nextScenes = null;
        }

        logger.Information("[Scene Manager] Scenes shut down; no scenes left to run, quitting");
    }

    public void FileDropped(string[] locations)
    {
        lock (ActiveScenes)
        {
            foreach (var scene in ActiveScenes) scene.FileDrop(locations);
        }
    }

    public void TextInput(TextInputEventArgs args)
    {
        lock (ActiveScenes)
        {
            foreach (var scene in ActiveScenes) scene.TextInput(args);
        }
    }

    public void KeyDown(KeyboardKeyEventArgs args)
    {
        lock (ActiveScenes)
        {
            foreach (var scene in ActiveScenes) scene.KeyDown(args);
        }
    }

    /// <summary>
    ///     Hands the update's input to the active scenes: the keys while any is down, pressed, or
    ///     released (a browser can see a tap start and end between updates), the pointer, and gamepads.
    /// </summary>
    /// <summary>Tells the active scenes that the app left the screen or came back.</summary>
    public void Suspended(bool suspended)
    {
        lock (ActiveScenes)
        {
            foreach (var scene in ActiveScenes) scene.Suspended(suspended);
        }
    }

    public void Input(PointerInput pointer, KeyboardInput keyboard, GamepadInput gamepad = default, TouchInput touch = default)
    {
        lock (ActiveScenes)
        {
            if (keyboard.IsAnyKeyDown || keyboard.IsAnyKeyPressed || keyboard.IsAnyKeyReleased)
                foreach (var scene in ActiveScenes) scene.Keyboard(keyboard);

            foreach (var scene in ActiveScenes) scene.Mouse(pointer, keyboard);
            foreach (var scene in ActiveScenes) scene.Gamepad(gamepad);
            foreach (var scene in ActiveScenes) scene.Touch(touch);
        }
    }

    public void Update(UpdateArguments updateArgs)
    {
        lock (ActiveScenes)
        {
            if (_nextScenes != null)
                ActiveScenes = _nextScenes;

            foreach (var scene in ActiveScenes)
            {
                DebugMarker("Updating scene: ", scene.GetType().Name, true);
                scene.Update(updateArgs);
            }
        }
    }

    public T Get<T>() where T : Scene
    {
        foreach (var (_, scene) in Scenes)
            if (scene is T scene1)
                return scene1;

        throw new Exception("Unable to find scene");
    }
}
