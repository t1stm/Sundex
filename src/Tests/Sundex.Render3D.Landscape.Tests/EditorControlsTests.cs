using System.Reflection;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Serilog;
using Sundex.Components;
using Sundex.Components.Panels;
using Sundex.Editor;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Input;
using Sundex.Engine.Renderer;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>The mouse and trackpad profiles: what a scroll does, how they're saved, and the editor using them.</summary>
[Collection("VulkanGpu")]
public sealed class EditorControlsTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("sundex-controls-").FullName;
    private readonly string? _previousData = Environment.GetEnvironmentVariable("SUNDEX_EDITOR_DATA");

    public EditorControlsTests() => Environment.SetEnvironmentVariable("SUNDEX_EDITOR_DATA", _data);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SUNDEX_EDITOR_DATA", _previousData);
        Directory.Delete(_data, true);
    }

    [Theory]
    // ctrl, shift, alt, top-down, then what a trackpad and a mouse do.
    [InlineData(false, false, false, false, ViewportScrollAction.Look, ViewportScrollAction.MoveSpeed)]
    [InlineData(false, false, false, true, ViewportScrollAction.Pan, ViewportScrollAction.MoveSpeed)]
    [InlineData(false, true, false, false, ViewportScrollAction.Pan, ViewportScrollAction.MoveSpeed)]
    [InlineData(false, false, true, false, ViewportScrollAction.Orbit, ViewportScrollAction.MoveSpeed)]
    [InlineData(true, false, false, false, ViewportScrollAction.MoveSpeed, ViewportScrollAction.MoveSpeed)]
    [InlineData(true, true, true, true, ViewportScrollAction.MoveSpeed, ViewportScrollAction.MoveSpeed)]
    public void Scroll_DoesWhatTheModifiersAsk(bool ctrl, bool shift, bool alt, bool topDown,
        ViewportScrollAction trackpad, ViewportScrollAction mouse)
    {
        var settings = EditorControlsSettings.Default;
        Assert.Equal(mouse, settings.ScrollActionFor(ctrl, shift, alt, topDown));
        Assert.Equal(trackpad, (settings with { Device = InputDeviceMode.Trackpad }).ScrollActionFor(ctrl, shift, alt, topDown));
    }

    [Fact]
    public void EachProfile_AppliesItsOwnSensitivityAndInversion()
    {
        var settings = new EditorControlsSettings(InputDeviceMode.Mouse,
            new MouseControlSettings(LookSensitivity: 2f, InvertX: true),
            new TrackpadControlSettings(ScrollSensitivity: 0.5f, LookSensitivity: 99f, InvertScrollY: true, InvertLookY: true));
        Assert.Equal(new Vector2(-2f, 2f), settings.LookDelta(Vector2.One));

        var trackpad = settings with { Device = InputDeviceMode.Trackpad };
        Assert.Equal(new Vector2(3f, -3f), trackpad.LookDelta(Vector2.One)); // 99 is out of range
        var scroll = trackpad.ScrollPixels(Vector2.One);
        Assert.True(scroll.X > 0f);
        Assert.Equal(-scroll.X, scroll.Y);
    }

    [Fact]
    public void Settings_SurviveASession_AndABrokenFileGivesTheDefaults()
    {
        var settings = new EditorControlsSettings(InputDeviceMode.Trackpad, new MouseControlSettings(ViewportScrollAction.Pan, 1.5f, true),
            new TrackpadControlSettings(ViewportScrollAction.MoveSpeed, 0.4f, 2f, true, false, false, true));
        EditorSession.SaveControls(settings);
        Assert.Equal(settings, EditorSession.LoadControls());

        var state = new EditorState();
        state.SyncControls(settings);
        Assert.Equal(settings, state.ReadControls());

        File.WriteAllText(Path.Combine(_data, "controls.json"), "{ broken");
        Assert.Equal(EditorControlsSettings.Default, EditorSession.LoadControls());
        File.WriteAllText(Path.Combine(_data, "controls.json"), """{ "device": 1, "mouse": null }""");
        Assert.Equal(new TrackpadControlSettings(), EditorSession.LoadControls().EffectiveTrackpad);
        Assert.Equal(1f, EditorSession.LoadControls().LookDelta(Vector2.One).X);
    }

    /// <summary>The whole editor, by scrolling, by key and by the viewport's button.</summary>
    [Fact]
    public void Editor_FollowsTheProfile_AndTheTopDownButtonFollowsTheCamera()
    {
        Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
        EditorSession.SaveControls(EditorControlsSettings.Default with { Device = InputDeviceMode.Trackpad });
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(1280, 720), StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        var host = new EditorCpuPerfReproTests.OffscreenHost(window);
        using var runtime = new GameRuntime(logger,
            [typeof(EditorScene).Assembly, typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, typeof(ComponentsAssembly).Assembly],
            device, host);
        runtime.Initialize();
        var editor = new EditorScene(runtime);
        runtime.SceneManager.LoadScene("editor", _ => editor);
        runtime.SceneManager.TransitionTo("editor");
        try
        {
            T Private<T>(string name) => (T)(typeof(EditorScene).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(editor)!);

            var centre = new Vector2(640f, 330f);
            void Frame(PointerInput pointer, params Keys[] held)
            {
                var keys = new KeySet();
                foreach (var key in held) keys.Add(key);
                runtime.Update(1.0 / 60.0, pointer, new KeyboardInput(keys, default));
            }
            void Scroll(float x, float y, params Keys[] held) => Frame(new PointerInput(centre, default, new Vector2(x, y), 0, 0), held);
            void Press(Keys key, bool repeat = false) => editor.KeyDown(new KeyboardKeyEventArgs(key, 0, 0, repeat));
            void Click(Vector2 at)
            {
                var left = PointerInput.Bit(MouseButton.Left);
                Frame(new PointerInput(at, default, default, 0, 0));
                Frame(new PointerInput(at, default, default, left, 0));
                Frame(new PointerInput(at, default, default, 0, left));
            }

            Scroll(0f, 0f);
            Scroll(0f, 0f);
            editor.SwitchLevel(new Level { Generator = LevelGenerator.Flat });
            Scroll(0f, 0f);
            Scroll(0f, 0f);
            var state = Private<EditorState>("_state");
            var camera = Private<EditorCamera>("_editorCamera");
            Assert.Equal(InputDeviceMode.Trackpad, state.InputDevice.Peek);
            var start = camera.Bookmark();

            // A plain scroll looks: up looks up, right looks right.
            Scroll(-1f, 1f);
            Assert.True(camera.Yaw > start.Yaw && camera.Pitch > start.Pitch);
            Assert.Equal(start.Position, camera.Position);

            // Shift pans without turning. Flying fast with Shift held still looks.
            camera.Restore(start);
            Scroll(1f, 1f, Keys.LeftShift);
            Assert.NotEqual(start.Position, camera.Position);
            Assert.Equal((start.Yaw, start.Pitch), (camera.Yaw, camera.Pitch));
            camera.Restore(start);
            Scroll(-1f, 0f, Keys.LeftShift, Keys.W);
            Assert.True(camera.Yaw > start.Yaw);

            // Alt orbits: a whole swipe keeps its distance to one point.
            camera.Restore(start with { Position = new Vector3(0f, 12f, 0f), Pitch = -0.5f });
            Scroll(0f, 0f);
            Scroll(0f, 0f);
            Scroll(0.5f, 0f, Keys.LeftAlt);
            var pivot = Private<Vector3>("_scrollPivot");
            var distance = (camera.Position - pivot).Length;
            for (var i = 0; i < 20; i++) Scroll(0.5f, 0f, Keys.LeftAlt);
            Assert.Equal(pivot, Private<Vector3>("_scrollPivot"));
            Assert.Equal(distance, (camera.Position - pivot).Length, 0.01f);
            Assert.NotEqual(start.Yaw, camera.Yaw);

            // Ctrl, - and = set the speed, and the keys repeat.
            var speed = camera.Speed;
            Scroll(0f, 1f, Keys.LeftControl);
            Assert.True(camera.Speed > speed);
            speed = camera.Speed;
            Press(Keys.Equal);
            Press(Keys.Equal, repeat: true);
            Assert.Equal(speed * 1.25f * 1.25f, camera.Speed, 0.01f);
            Press(Keys.Minus);
            Press(Keys.KeyPadSubtract);
            Assert.Equal(speed, camera.Speed, 0.01f);

            // ` and the button switch the view, and the button opens its name each time.
            var button = (ToolButton)EditorLayoutTests.Find(Private<Panel>("_overlay"), "toggle-top-down")!;
            Press(Keys.GraveAccent);
            Scroll(0f, 0f);
            Assert.True(camera.TopDown && state.TopDownView.Peek);
            Scroll(0f, 0f); // The markup catches up a frame later.
            Assert.Equal("Top-down view", button.Text);
            for (var i = 0; i < 10 && button.NameWidth == 0f; i++)
            {
                Thread.Sleep(20);
                Scroll(0f, 0f);
            }
            Assert.True(button.NameWidth > 0f, "The button's name didn't open.");

            // Looking down, a plain scroll pans across the map and = comes closer.
            var above = camera.Position;
            Scroll(1f, 1f);
            Assert.Equal(above.Y, camera.Position.Y, 0.01f);
            Assert.NotEqual(above.Xz, camera.Position.Xz);
            Press(Keys.Equal);
            Assert.True(camera.Position.Y < above.Y);

            Scroll(0f, 0f);
            Click(new Vector2(button.Computed.AbsoluteX + button.Computed.Width / 2f, button.Computed.AbsoluteY + button.Computed.Height / 2f));
            Scroll(0f, 0f);
            Scroll(0f, 0f);
            Assert.False(camera.TopDown || state.TopDownView.Peek);
            Assert.Equal("Perspective view", button.Text);

            // Going to the spawn leaves the top-down view without the button.
            Press(Keys.KeyPad7);
            Press(Keys.Home);
            Scroll(0f, 0f);
            Assert.False(state.TopDownView.Peek);

            // The mouse profile, picked in the panel: the wheel sets the speed again, and the choice is saved.
            state.SetControl(state.InputDevice, InputDeviceMode.Mouse);
            var still = camera.Bookmark();
            speed = camera.Speed;
            Scroll(0f, 1f);
            Assert.Equal(still, camera.Bookmark());
            Assert.Equal(speed * 1.25f, camera.Speed, 0.01f);
            Assert.Equal(InputDeviceMode.Mouse, EditorSession.LoadControls().Device);

            // Backspace deletes the selection.
            editor.LevelRuntime.AddLight(new LevelLight { Name = "lamp", Position = new Vector3(0f, 3f, -5f) });
            Assert.Single(editor.ActiveLevel.Lights);
            typeof(EditorScene).GetMethod("SelectLight", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(editor, [editor.ActiveLevel.Lights[0].Id, false]);
            Press(Keys.Backspace);
            Assert.Empty(editor.ActiveLevel.Lights);
        }
        finally
        {
            editor.Shutdown();
        }
    }
}
