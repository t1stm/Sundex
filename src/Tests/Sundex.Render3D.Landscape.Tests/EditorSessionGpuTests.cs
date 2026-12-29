using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Sundex.Components;
using Sundex.Editor;
using Sundex.Editor.Session;
using Sundex.Engine;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>Three editors that share a level over real connections on this computer.</summary>
[Collection("VulkanGpu")]
public sealed class EditorSessionGpuTests(ITestOutputHelper output)
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed record Person(GameRuntime Runtime, EditorScene Editor)
    {
        public T Field<T>(string name) => (T)typeof(EditorScene).GetField(name, Private)!.GetValue(Editor)!;
        public EditorState State => Field<EditorState>("_state");
        public Level Level => Editor.ActiveLevel;
        public UndoStack Undo => Field<UndoStack>("_undo");
        public LevelRuntime World => Field<LevelRuntime>("_runtime");
    }

    [Fact]
    public void Guests_Join_EditTogether_AndSaveOnlyForThemselves()
    {
        Assert.SkipUnless(EditorCpuPerfReproTests.HasDisplay(), "No display server available for Vulkan GPU test.");
        var folder = Directory.CreateTempSubdirectory("sundex-session-test-").FullName;
        var dataBefore = Environment.GetEnvironmentVariable("SUNDEX_EDITOR_DATA");
        Environment.SetEnvironmentVariable("SUNDEX_EDITOR_DATA", Path.Combine(folder, "data"));
        try
        {
            Run(folder);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SUNDEX_EDITOR_DATA", dataBefore);
            Directory.Delete(folder, recursive: true);
        }
    }

    private void Run(string folder)
    {
        // The host's level, with an asset and a library.
        var hosted = Path.Combine(folder, "hosted");
        var library = Path.Combine(folder, "library");
        Directory.CreateDirectory(Path.Combine(hosted, "Assets"));
        Directory.CreateDirectory(library);
        File.WriteAllText(Path.Combine(hosted, "Assets", "note.json"), "{}");
        File.WriteAllText(Path.Combine(hosted, "Assets", "secret.txt"), "not a level's");
        File.WriteAllText(Path.Combine(library, "shared.json"), "{}");
        var level = new Level { Name = "Mill", Generator = LevelGenerator.Flat, Imports = { new LevelImport("../library", "lib") } };
        var lamp = new LevelLight { Name = "Lamp", Position = new Vector3(10f, 5f, 10f) };
        level.Lights.Add(lamp);
        LevelFile.Save(level, hosted);

        GLFWProvider.CheckForMainThread = false;
        var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
        var logger = new LoggerConfiguration().MinimumLevel.Warning().CreateLogger();
        var settings = new NativeWindowSettings { ClientSize = new Vector2i(1080, 720), StartVisible = false };
        backend.ConfigureWindow(settings);
        using var window = new NativeWindow(settings);
        using var device = backend.CreateDevice(window, logger);
        var people = new List<Person>();
        Person Open(string? path)
        {
            var runtime = new GameRuntime(logger,
                [typeof(EditorScene).Assembly, typeof(World).Assembly, typeof(ReferenceRenderer3D).Assembly, typeof(ComponentsAssembly).Assembly],
                device, new EditorCpuPerfReproTests.OffscreenHost(window));
            runtime.Initialize();
            var editor = new EditorScene(runtime, path);
            runtime.SceneManager.LoadScene("editor", _ => editor);
            runtime.SceneManager.TransitionTo("editor");
            for (var i = 0; i < 2; i++) runtime.Update(1.0 / 60.0, default, default);
            var person = new Person(runtime, editor);
            people.Add(person);
            return person;
        }
        void Until(Func<bool> isDone, string what)
        {
            output.WriteLine($"Waiting for {what}");
            for (var end = Environment.TickCount64 + 15_000; !isDone(); Thread.Sleep(1))
            {
                Assert.True(Environment.TickCount64 < end, $"Waited too long for {what}. {string.Join(" | ", people.Select(p => $"{p.State.SessionView.Peek} {p.State.SessionProblem.Peek}"))}");
                foreach (var person in people) person.Runtime.Update(1.0 / 60.0, default, default);
            }
        }

        var host = Open(hosted);
        host.State.PersonName.Value = "Mira";
        int port;
        using (var free = new TcpListener(IPAddress.Loopback, 0))
        {
            free.Start();
            port = ((IPEndPoint)free.LocalEndpoint).Port;
        }
        host.Editor.OpenToLan(port);
        Until(() => host.State.SessionAddress.Peek.Length > 0, "the level to open");
        var address = $"127.0.0.1:{port}";

        // Without being let in there's nothing to get, and a web page can't even ask.
        using (var http = new HttpClient())
        {
            Assert.Equal(HttpStatusCode.Forbidden, http.GetAsync($"http://{address}/file?path=Assets/note.json", TestContext.Current.CancellationToken).Result.StatusCode);
            using var page = new HttpRequestMessage(HttpMethod.Get, $"http://{address}/picture") { Headers = { { "Origin", "http://example.com" } } };
            Assert.Equal(HttpStatusCode.Forbidden, http.Send(page, TestContext.Current.CancellationToken).StatusCode);
        }

        // Another version is turned away.
        var refusal = "";
        using (var socket = new ClientWebSocket())
        {
            socket.ConnectAsync(new Uri($"ws://{address}/session"), TestContext.Current.CancellationToken).Wait(TestContext.Current.CancellationToken);
            var link = new SessionLink(socket);
            link.Send(new SessionMessage { Kind = SessionKind.Ask, Name = "Old", Build = "0" });
            var old = link.RunAsync((message, _) => refusal = message.Reason);
            Until(() => old.IsCompleted, "an old editor to be refused");
        }
        Assert.Equal(RefusalReason.Version, refusal);
        Assert.Empty(host.State.SessionKnocks.Peek);

        // Declined, then let in.
        var tomas = Open(null);
        var ines = Open(null);
        tomas.State.PersonName.Value = "Tomas";
        ines.State.PersonName.Value = "Ines";
        void Join(Person guest)
        {
            guest.Editor.Join(address);
            Until(() => host.State.SessionKnocks.Peek.Count == 1, "a guest to ask");
        }
        Join(tomas);
        host.State.OnDecline!(host.State.SessionKnocks.Peek[0]);
        Until(() => tomas.State.SessionView.Peek == "none", "the guest to hear no");
        Assert.Contains("didn't let you in", tomas.State.SessionProblem.Peek);
        foreach (var guest in (Person[])[tomas, ines])
        {
            Join(guest);
            host.State.OnLetIn!(host.State.SessionKnocks.Peek[0]);
            Until(() => guest.State.SessionView.Peek == "inside", "the guest to come in");
        }
        Assert.Equal("Mill", tomas.Level.Name);
        Assert.Equal(lamp.Id, tomas.Level.Lights.Single().Id);
        var own = tomas.Level.FolderPath!;
        Assert.NotEqual(own, ines.Level.FolderPath);
        Assert.True(File.Exists(Path.Combine(own, "Assets", "note.json")));
        Assert.False(File.Exists(Path.Combine(own, "Assets", "secret.txt")));
        Assert.True(File.Exists(Path.Combine(own, tomas.Level.Imports.Single().Path, "shared.json")));
        Until(() => people.All(p => p.State.SessionPeople.Peek.Count == 3), "everybody to see everybody");

        // An edit of a guest reaches all. Who changed it since can keep it.
        void Move(Person person, float x)
        {
            var before = person.Level.Lights.Single();
            var edit = new LightEditCommand(person.World, before, before with { Position = new Vector3(x, 5f, 10f) }, 0, () => { });
            edit.Redo();
            person.Undo.Push(edit);
        }
        bool AllAt(float x) => people.All(p => p.Level.Lights.Single().Position.X == x);
        Move(tomas, 20f);
        Until(() => AllAt(20f), "a guest's edit");
        Move(host, 30f);
        Until(() => AllAt(30f), "the host's edit");
        tomas.State.OnUndo!();
        Until(() => true, "a frame");
        Assert.True(AllAt(30f));
        host.State.OnUndo!();
        Until(() => AllAt(20f), "the host's undo");

        // Who follows somebody is seen as spectating, and no longer once they stop.
        SessionPersonRow Tomas(Person person) => person.State.SessionPeople.Peek.Single(p => p.Name == "Tomas");
        bool AllSee(string doing, bool spectates) => people.All(p => Tomas(p).Doing.Peek == doing) && new[] { host, ines }.All(p => Tomas(p).Presence?.Spectates == spectates);
        tomas.State.OnFollowPerson!(tomas.State.SessionPeople.Peek.Single(p => p.Name == "Mira"));
        Until(() => AllSee("Spectating Mira", true), "a guest to spectate");
        tomas.State.OnFollowPerson!(tomas.State.FollowedPerson.Peek!);
        Until(() => AllSee("Looking around", false), "the guest to stop");

        // Files that come later.
        File.WriteAllText(Path.Combine(own, "Assets", "later.json"), "[1]");
        Until(() => people.All(p => File.Exists(Path.Combine(p.Level.FolderPath!, "Assets", "later.json"))), "a guest's new file");
        File.WriteAllText(Path.Combine(hosted, "Assets", "note.json"), "{\"a\":1}");
        Until(() => File.ReadAllText(Path.Combine(own, "Assets", "note.json")).Length > 2, "the host's changed file");

        // A guest's Save is a copy, and the host's level stays unsaved and as it was on the disk.
        Assert.True(host.Undo.IsDirty);
        var onDisk = Directory.EnumerateFiles(hosted, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => (File.GetLastWriteTimeUtc(f), Convert.ToHexString(File.ReadAllBytes(f))));
        var copy = Path.Combine(folder, "copy");
        typeof(EditorScene).GetField("_copyFolder", Private)!.SetValue(tomas.Editor, copy);
        tomas.State.OnSaveLevel!();
        Until(() => File.Exists(Path.Combine(copy, LevelFile.ManifestFileName)) && EditorSession.LoadRecent().Contains(copy), "the copy");
        var again = Environment.TickCount64 + 1000;
        Until(() => Environment.TickCount64 > again, "whatever the host might do");
        Assert.True(host.Undo.IsDirty);
        Assert.Equal(onDisk, Directory.EnumerateFiles(hosted, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => (File.GetLastWriteTimeUtc(f), Convert.ToHexString(File.ReadAllBytes(f)))));
        Assert.Equal(own, tomas.Level.FolderPath);
        Assert.Equal("inside", tomas.State.SessionView.Peek);
        var saved = LevelFile.Load(copy);
        Assert.Equal(20f, saved.Lights.Single().Position.X);
        Assert.True(File.Exists(Path.Combine(copy, saved.Imports.Single().Path, "shared.json")));

        // One leaves, one is removed, one comes back, then the host closes.
        ines.State.OnLeaveSession!();
        Until(() => host.State.SessionPeople.Peek.Count == 2, "a guest to leave");
        Assert.True(ines.Undo.IsDirty);
        ines.Undo.MarkSaved(); // else it asks before it opens the level again
        Join(ines);
        host.State.OnLetIn!(host.State.SessionKnocks.Peek[0]);
        Until(() => ines.State.SessionView.Peek == "inside", "the guest to come back");
        host.State.OnRemovePerson!(host.State.SessionPeople.Peek.Single(p => p.Name == "Ines"));
        Until(() => ines.State.SessionView.Peek == "lost", "the removed guest to hear");
        Move(host, 40f);
        Until(() => tomas.Level.Lights.Single().Position.X == 40f, "the last edit");
        Assert.Equal(20f, ines.Level.Lights.Single().Position.X);
        host.Editor.Shutdown();
        people.Remove(host);
        Until(() => tomas.State.SessionView.Peek == "lost", "the guest to lose the host");
        Assert.True(tomas.Undo.IsDirty);
        Assert.False(tomas.Editor.IsGuest);
        foreach (var person in people) person.Editor.Shutdown();
    }

    [Theory]
    [InlineData("192.168.1.20", "192.168.1.20:7430")]
    [InlineData(" mira-pc:8000 ", "mira-pc:8000")]
    [InlineData("fe80::1", "[fe80::1]:7430")]
    [InlineData("", null)]
    [InlineData("a b", null)]
    [InlineData("host/path", null)]
    [InlineData("me@host", null)]
    public void Address_IsReadAsPeopleTypeIt(string typed, string? expected) => Assert.Equal(expected, SessionGuest.Parse(typed));

    [Theory]
    [InlineData("Assets/a.mesh", true, true)]
    [InlineData("Prefabs/a.prefab", true, true)]
    [InlineData("libraries/ab/a.png", false, true)]
    [InlineData("Graphs/a.graph", false, true)]
    [InlineData("level.snx.json", false, true)]
    [InlineData("Assets/a.dll", false, false)]
    [InlineData("Assets/a.sh", false, false)]
    [InlineData("Assets", false, false)]
    [InlineData("a.png", false, false)]
    [InlineData("Assets/../../a.png", false, false)]
    [InlineData("Assets/../level.snx.json", false, false)]
    [InlineData("/etc/a.json", false, false)]
    [InlineData("Assets/.hidden/a.png", false, false)]
    [InlineData("Other/a.png", false, false)]
    public void Files_GoOnlyWhereTheyBelong(string path, bool fromGuest, bool fromHost)
    {
        var root = Path.Combine(Path.GetTempPath(), "sundex-no-such-level");
        Assert.Equal((fromGuest, fromHost), (Goes(false), Goes(true)));

        bool Goes(bool isWholeLevel)
        {
            try
            {
                return SessionFiles.Place(root, new SessionFile(path, 1, ""), isWholeLevel).StartsWith(root, StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is InvalidDataException)
            {
                return false;
            }
        }
    }
}
