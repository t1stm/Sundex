using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using SixLabors.ImageSharp.PixelFormats;
using Sundex.Components;
using Sundex.Cook;
using Sundex.Editor;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Render3D.Landscape.Levels;
using Image = SixLabors.ImageSharp.Image;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>Tools of the MCP server that need a running editor, called as an agent does.</summary>
[Collection("VulkanGpu")]
public sealed class EditorMcpToolsGpuTests(ITestOutputHelper output)
{
    [Fact]
    public void Tools_ChangeSettleCastAndTakePictures()
    {
        Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
        var dir = Directory.CreateTempSubdirectory("sundex-mcp-tools-").FullName;
        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(640, 360), StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        using var runtime = new GameRuntime(logger,
            [typeof(EditorScene).Assembly, typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, typeof(ComponentsAssembly).Assembly],
            device, new EditorCpuPerfReproTests.OffscreenHost(window));
        runtime.Initialize();
        var editor = new EditorScene(runtime);
        runtime.SceneManager.LoadScene("editor", _ => editor);
        runtime.SceneManager.TransitionTo("editor");
        using var tools = new EditorScene.McpTools(editor);
        try
        {
            T Wait<T>(Task<T> task)
            {
                for (var end = Environment.TickCount64 + 40_000; !task.IsCompleted && Environment.TickCount64 < end;)
                {
                    runtime.Update(1.0 / 60.0, default, default);
                    runtime.Render(1.0 / 60.0);
                }
                Assert.True(task.IsCompleted, "A tool took too long.");
#pragma warning disable xUnit1031 // The editor's frames belong to this thread.
                return task.GetAwaiter().GetResult();
#pragma warning restore xUnit1031
            }
            JsonElement Call(Task<string> task) => JsonDocument.Parse(Wait(task)).RootElement.Clone();
            JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

            for (var i = 0; i < 2; i++) runtime.Update(1.0 / 60.0, default, default);
            var glb = Path.Combine(dir, "crate.glb");
            TestModels.WriteBoxGlb(glb);
            var mesh = Path.GetRelativePath(dir, SceneCooker.CookModel(glb, Path.Combine(dir, LevelFile.AssetsDirName)));
            LevelFile.Save(new Level { Generator = LevelGenerator.Flat }, dir);
            editor.SwitchLevel(LevelFile.Load(dir));
            for (var i = 0; i < 2; i++) runtime.Update(1.0 / 60.0, default, default);

            // Many at once by what they are, and back in one step.
            var made = Call(tools.create_entities("object", [.. Enumerable.Range(0, 6).Select(i => new Dictionary<string, JsonElement>
            {
                ["name"] = Json(i < 5 ? "crate" : "other"), ["mesh"] = Json(mesh), ["position"] = Json(new object[] { i * 4, "+1.5", 0 })
            })]));
            var ids = made.GetProperty("ids").EnumerateArray().Select(e => Guid.Parse(e.GetString()!)).ToArray();
            LevelObject Object(int i) => editor.ActiveLevel.Objects.Single(o => o.Id == ids[i]);
            var changed = Call(tools.update_entities(where: new EditorScene.McpTools.EntityFilter { Name = "crate" }, set: new() { ["collider"] = Json("Box"), ["static"] = Json(false) }));
            Assert.Equal(5, changed.GetProperty("changed").GetInt32());
            Assert.Equal((ColliderMode.Box, false), (Object(4).Collider, Object(4).Static));
            Assert.Equal((ColliderMode.None, true), (Object(5).Collider, Object(5).Static));
            Assert.Throws<ArgumentException>(() => Wait(tools.update_entities(where: new EditorScene.McpTools.EntityFilter(), set: new() { ["static"] = Json(true) })));

            // Looking changes nothing, applying is one edit.
            var before = Object(0);
            var look = Call(tools.settle_objects(seconds: 2f));
            output.WriteLine(look.ToString());
            Assert.Equal((0, 5, 5), (look.GetProperty("edit").GetInt32(), look.GetProperty("settled").GetInt32(), look.GetProperty("movedCount").GetInt32()));
            Assert.Same(before, Object(0));
            var applied = Call(tools.settle_objects(ids: [ids[0], ids[5]], seconds: 2f, apply: true));
            var top = editor.ActiveLevel.Objects.Where(o => o.Id == ids[0] || o.Id == ids[5]).Select(o => o.Position.Y).ToArray();
            Assert.All(top, y => Assert.True(before.Position.Y - y > 0.5f, $"It stayed at {y}."));
            Assert.True(Object(5).Static);
            Assert.Equal(before.Position.Y, Object(1).Position.Y);
            Wait(tools.undo([applied.GetProperty("edit").GetInt32()]));
            Assert.Equal(before.Position, Object(0).Position);

            // A ray ends where it's told to.
            var (x, y) = (before.Position.X, before.Position.Y);
            Assert.Equal("nothing", Call(tools.raycast([x, y + 20f, 0f], [x, y + 10f, 0f])).GetProperty("hits").GetString());
            Assert.Equal("object", Call(tools.raycast([x, y + 20f, 0f], [x, y + 10f, 0f], beyond: true)).GetProperty("hits").GetString());
            Assert.Equal("object", Call(tools.raycast([x, y + 20f, 0f], [x, y - 20f, 0f])).GetProperty("hits").GetString());
            Assert.Equal(1, Call(tools.list_surfaces(ids[0].ToString())).GetProperty("total").GetInt32());

            // Longer than anyone waits, but quick without physics.
            var ran = Call(tools.run_graphs(200f, physics: false));
            Assert.Equal(200f, ran.GetProperty("seconds").GetSingle(), 0.05f);

            float Brightness(float exposure)
            {
                var shot = Wait(tools.screenshot(position: [10f, y + 3f, 14f], target: [8f, y, 0f], width: 128, height: 72, png: true, exposure: exposure));
                using var image = Image.Load<Rgba32>(shot.Content.OfType<ImageContentBlock>().Single().DecodedData.Span);
                var sum = 0f;
                for (var row = 0; row < image.Height; row++)
                for (var column = 0; column < image.Width; column++) sum += image[column, row].G;
                return sum / (image.Width * image.Height);
            }
            var (dark, normal) = (Brightness(-4f), Brightness(0f));
            output.WriteLine($"Brightness {dark} at -4 stops, {normal} at 0");
            Assert.True(dark < normal * 0.6f);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
