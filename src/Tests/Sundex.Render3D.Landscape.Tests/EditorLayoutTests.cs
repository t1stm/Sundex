using System.Globalization;
using OpenTK.Mathematics;
using Serilog;
using Sundex.Components;
using Sundex.Components.Abstractions;
using Sundex.Components.Inputs;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Components.Scroll;
using Sundex.Editor;
using Sundex.Editor.Markup;
using Sundex.Editor.Mcp;
using Sundex.Editor.Session;
using Sundex.Editor.Terrain;
using Sundex.Markup;
using Sundex.Reactive;
using Sundex.Render3D.Landscape.Levels;
using Sundex.Testing;
using Region = Sundex.Components.Panels.Region;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>
///     The editor's overlay, laid out without a GPU at the smallest window it supports and three larger
///     ones. Mock glyphs are 0.6 em wide, wider than Lato, so text that fits here fits on screen.
/// </summary>
// The UI's frame loop is shared by the whole process, and the GPU tests that run an editor use it too.
[Collection("VulkanGpu")]
public sealed class EditorLayoutTests : IDisposable
{
    public EditorLayoutTests() => Frame.Install();

    public void Dispose() => Frame.Uninstall();

    /// <summary>The narrowest gap the floating Scene panel and inspector may leave for the scene.</summary>
    private const float MinClearWidth = 480;

    /// <summary>A scroll view shorter than this shows too few rows to work in.</summary>
    private const float MinScrollHeight = 120;

    public static TheoryData<int, int> Sizes => new() { { 1080, 720 }, { 1280, 720 }, { 1920, 1080 }, { 2560, 1440 } };

    [Theory]
    [MemberData(nameof(Sizes))]
    public void NothingClips_AndEveryToolHasAButton(int width, int height)
    {
        var (overlay, _) = Build(width, height, _ => { });
        AssertLaidOutCleanly(overlay, width, height);
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void EveryInspectorTab_FitsAt272Px(int width, int height)
    {
        foreach (var tab in new[] { "object", "light", "volume", "audio", "spawn", "environment", "terrain", "material", "spline", "scatter", "water", "validate", "graphics" })
        {
            var (overlay, _) = Build(width, height, state =>
            {
                state.RightTab.Value = tab;
                state.GraphicsOptions.Value = [GraphicsOption.Create("test", "Tree detail", () => 2, _ => { }, ("Low", 0), ("Medium", 1), ("High", 2), ("Ultra", 3)),
                    GraphicsOption.CreateSlider("slider", "Render scale", () => 0.5f, _ => { }, 33, 100)];
            });
            AssertLaidOutCleanly(overlay, width, height, $"inspector tab '{tab}'");
        }
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void PeopleTab_FitsInEveryState(int width, int height)
    {
        const string longName = "A name of thirty-two characters!";
        SessionGuestSeat Seat(int id) => new(id, "192.168.100.134", null!) { Name = longName };
        SessionPersonRow Person(int id, bool isYou, SessionGuestSeat? seat)
        {
            var person = new SessionPersonRow(id, id % 2 == 0 ? longName : "Mira", AgentActivity.Colors[id], seat);
            person.IsYou.Value = isYou;
            person.Doing.Value = "Moving the old mill house beside the long stream";
            return person;
        }
        var nearby = new NearbySession(Guid.NewGuid(), "192.168.100.134:7430", longName);
        nearby.Title.Value = "The old village beside the long and winding stream";
        nearby.Who.Value = longName + " and 7 more";
        nearby.Picture.Value = "no-such-picture.jpg";

        Check("nobody", _ => { });
        Check("nearby", state => state.NearbySessions.Value = [nearby, new NearbySession(Guid.NewGuid(), "192.168.100.135:7430", "Ines")]);
        Check("problem", state => state.SessionProblem.Value = "No editor answers at 192.168.100.134:7430. A firewall may be in the way.");
        foreach (var view in (string[])["asking", "getting", "version", "lost", "inside"])
            Check(view, state =>
            {
                state.SessionView.Value = view;
                state.SessionHostName.Value = longName;
                state.SessionTitle.Value = nearby.Title.Peek;
                state.SessionProgress.Value = 1f;
                state.SessionProgressText.Value = "1023 MB of 12.6 GB";
                if (view == "lost") state.SessionProblem.Value = $"{longName}'s editor is gone.";
                if (view == "inside") state.SessionPeople.Value = [.. Enumerable.Range(0, 8).Select(i => Person(i, i == 0, null))];
            });
        Check("hosting", state =>
        {
            state.SessionOpen.Value = true;
            state.SessionAddress.Value = "192.168.100.134:7430";
            state.SessionKnocks.Value = [Seat(8)];
            state.SessionPeople.Value = [.. Enumerable.Range(0, 7).Select(i => Person(i, i == 0, i == 0 ? null : Seat(i)))];
            state.FollowedPerson.Value = state.SessionPeople.Peek[1];
        });

        void Check(string what, Action<EditorState> setup)
        {
            var (overlay, _) = Build(width, height, state =>
            {
                state.LeftTab.Value = "people";
                state.PersonName.Value = longName;
                setup(state);
            });
            AssertLaidOutCleanly(overlay, width, height, $"people tab, {what}");
        }
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void AgentsTab_FitsInEveryState(int width, int height)
    {
        var agents = Enumerable.Range(0, 5).Select(i => new AgentConnection($"{i}", i == 0 ? "a name of twenty-four le" : $"Claude Code {i}", new Vector4(1f, 0.6f, 0.3f, 1f))).ToArray();
        foreach (var agent in agents)
        {
            agent.Doing.Value = "Add 14 objects around the market square of the old village";
            agent.Time.Value = "12 min";
        }
        agents[1].Picture.Value = "no-such-picture.jpg";
        var calls = Enumerable.Range(1, 40).Select(i => new AgentCall(i, agents[i % 5], "paint", $"Paint {i} of the meadows beside the long and winding stream", i % 7 == 0, null)).ToArray();
        foreach (var call in calls) call.ShownTime.Value = "12 min";

        Check("off", _ => { });
        Check("port taken", state =>
        {
            state.McpProblem.Value = "Port 65535 is in use, probably by another editor. Close it, or use another port.";
            state.McpPortIsTaken.Value = true;
        });
        Check("waiting", state => state.McpOn.Value = true);
        foreach (var open in (AgentConnection?[])[null, agents[0], agents[1]])
            Check($"busy with {open?.Name ?? "nobody"} open", state =>
            {
                state.McpOn.Value = true;
                state.McpPort.Value = 65535;
                state.AgentRows.Value = agents;
                state.AgentCalls.Value = calls;
                state.OpenAgent.Value = state.FollowedAgent.Value = open;
            });

        void Check(string what, Action<EditorState> setup)
        {
            var (overlay, _) = Build(width, height, state =>
            {
                state.LeftTab.Value = "agents";
                state.McpWord.Value = "Couldn't start";
                setup(state);
            });
            AssertLaidOutCleanly(overlay, width, height, $"agents tab, {what}");
        }
    }

    /// <summary>A slider shows its value, and a drag picks a percentage that sets it, kept inside its range.</summary>
    [Fact]
    public void GraphicsSlider_PicksAPercentage()
    {
        var scale = 0.67f;
        var option = GraphicsOption.CreateSlider("renderScale", "Render scale", () => scale, v => scale = v, 33, 100);
        var picks = new List<string>();
        var (overlay, _) = Build(1280, 720, state =>
        {
            state.RightTab.Value = "graphics";
            state.GraphicsOptions.Value = [option];
            state.OnPickGraphics = (_, choice) => picks.Add(choice);
        });
        var slider = Assert.Single(All(overlay).OfType<ScrubField>(), IsShown);
        Assert.Equal((67, 33, 100), (slider.Value, slider.Min, slider.Max));
        var box = slider.Computed;
        slider.HandlePress(box.AbsoluteX + 1, box.AbsoluteY + 5);
        slider.HandlePointerDrag(box.AbsoluteX + box.Width, box.AbsoluteY + 5);
        slider.HandlePointerDrag(box.AbsoluteX, box.AbsoluteY + 5);
        Assert.Equal(["100%", "33%"], picks);

        option.Apply("50%");
        Assert.Equal(0.5f, scale);
        option.Apply("10%");
        Assert.Equal(0.33f, scale);
        option.Apply("nonsense");
        Assert.Equal((0.33f, "33%"), (scale, option.Picked.Peek));
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void ControlsTab_FitsAt272Px_ForEachDevice(int width, int height)
    {
        foreach (var device in Enum.GetValues<InputDeviceMode>())
        {
            var (overlay, _) = Build(width, height, state =>
            {
                state.RightTab.Value = "controls";
                state.InputDevice.Value = device;
            });
            AssertLaidOutCleanly(overlay, width, height, $"{device} controls");
        }
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void EveryInspectorTab_WithSomethingSelected_FitsAt272Px(int width, int height)
    {
        foreach (var tab in new[] { "object", "light", "volume", "audio", "spawn", "spline", "water" })
        {
            var (overlay, _) = Build(width, height, state =>
            {
                state.RightTab.Value = tab;
                SelectEverything(state);
            });
            AssertLaidOutCleanly(overlay, width, height, $"inspector tab '{tab}' with a selection");
        }
    }

    /// <summary>The lane strip and what's chosen for a lane and for a junction fit with the most lanes a road can have.</summary>
    [Theory]
    [MemberData(nameof(Sizes))]
    public void LanesAndJunctions_FitTheInspector(int width, int height)
    {
        var road = new LevelSpline { Width = 52f, Road = RoadProfile.Country with { Lanes = RoadLanes.Even(RoadLanes.Most) } };
        foreach (var lanes in (ReadOnlySpan<RoadLane[]>)[LaneTool.Fitted(road), .. LaneTool.Layouts.Select(l => l.Lanes)])
        foreach (var picked in (ReadOnlySpan<int>)[-1, 0, lanes.Length - 1])
        {
            var (overlay, _) = Build(width, height, state =>
            {
                state.RightTab.Value = "spline";
                state.HasActiveSpline.Value = true;
                state.ActiveRoad.Value = road.Road;
                state.Lanes.Value = lanes;
                state.SelectedLane.Value = picked;
            });
            AssertLaidOutCleanly(overlay, width, height, $"{lanes.Length} lanes with {picked} picked");
            var strip = All(overlay).OfType<Button>().Where(b => b.Classes.Contains("lane")).ToArray();
            Assert.Equal(lanes.Length, strip.Length);
            Assert.All(strip, lane => Assert.True(lane.Computed is { Width: >= 9, Height: >= 40 }, $"a lane is {lane.Computed.Width} × {lane.Computed.Height}"));
        }

        const RoadTurns all = RoadTurns.Left | RoadTurns.Through | RoadTurns.Right;
        var (junction, _) = Build(width, height, state =>
        {
            state.RightTab.Value = "spline";
            state.EditsJunctions.Value = state.HasJunction.Value = true;
            state.JunctionSummary.Value = "12 arms, 40 lanes in, 40 out, changed by hand";
            state.JunctionArms.Value = [.. Enumerable.Range(0, 12).Select(i => new JunctionArmRow(i, "NW", "Tsar Boris III Boulevard, the long way round", all, RoadTurns.Left, i % 2 == 0, RoadTurns.Right))];
        });
        AssertLaidOutCleanly(junction, width, height, "a junction");

        foreach (var hasLane in (ReadOnlySpan<bool>)[false, true])
        {
            var (connector, _) = Build(width, height, state =>
            {
                state.RightTab.Value = "spline";
                state.EditsJunctions.Value = true;
                state.HasLaneEnd.Value = state.LaneEndHasWays.Value = hasLane;
                state.LaneEndName.Value = "Lane 12 of Tsar Boris III Boulevard, the long way round";
                state.LaneEndHint.Value = "Leads nowhere. Click one of the pink places to connect it.";
                state.LaneLinks.Value = [.. Enumerable.Range(0, 6).Select(i => new LaneLinkRow(i, $"Lane {i} of Tsar Boris III Boulevard, the long way round"))];
            });
            AssertLaidOutCleanly(connector, width, height, hasLane ? "a picked lane" : "nothing picked to connect");
        }
    }

    /// <summary>Sets every <c>Has…</c> flag, so each tab shows the fields of a selected item.</summary>
    private static void SelectEverything(EditorState state)
    {
        foreach (var property in typeof(EditorState).GetProperties())
            if (property.Name.StartsWith("Has", StringComparison.Ordinal) && property.GetValue(state) is State<bool> flag)
                flag.Value = true;
        state.ObjStatic.Value = false; // Adds what it does in Walk mode.
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void HidingTheSidePanels_LeavesTheRestInPlace(int width, int height)
    {
        var (overlay, state) = Build(width, height, state =>
        {
            state.ShowScenePanel.Value = false;
            state.ShowInspector.Value = false;
        });
        AssertLaidOutCleanly(overlay, width, height);
        Assert.False(IsShown(Find(overlay, "scene-panel")));
        Assert.False(IsShown(Find(overlay, "inspector-panel")));

        state.ShowScenePanel.Value = true;
        state.ShowInspector.Value = true;
        Settle(overlay);
        Assert.True(IsShown(Find(overlay, "scene-panel")));
        Assert.True(IsShown(Find(overlay, "inspector-panel")));
    }

    /// <summary>
    ///     The dock widens from its centre for the picked tool's name, clear of both side panels, then goes back.
    ///     Picking another tool while a name is open folds it.
    /// </summary>
    [Theory]
    [InlineData(1080, 720)]
    [InlineData(1280, 720)] // the narrowest window with the larger dock
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void PickedToolName_WidensTheDock_ClearOfTheSidePanels_AndFolds(int windowWidth, int windowHeight)
    {
        var (overlay, state) = Build(windowWidth, windowHeight, _ => { });
        var dock = Find(overlay, "tool-dock")!;
        var scene = Find(overlay, "scene-panel")!;
        var inspector = Find(overlay, "inspector-panel")!;
        var place = (ToolButton)Find(overlay, "tool-place")!;
        var scatter = (ToolButton)Find(overlay, "tool-scatter")!;
        var width = dock.Computed.Width;
        Run(50);

        state.SelectTool(EditorTool.Place);
        Run(300);
        Assert.True(place.NameWidth > 0);
        Assert.True(dock.Computed.Width > width);
        Assert.True(dock.Computed.AbsoluteX > scene.Computed.AbsoluteX + scene.Computed.Width);
        Assert.True(dock.Computed.AbsoluteX + dock.Computed.Width < inspector.Computed.AbsoluteX);
        // Every icon, key and rule is level, and every key is centred under its button, the open button's too.
        float? iconY = null, keyY = null;
        foreach (var tool in Enum.GetValues<EditorTool>())
        {
            var button = (ToolButton)Find(overlay, "tool-" + tool.ToString().ToLowerInvariant())!;
            var key = ((Panel)button.Parent!).Children.Single(child => child.Classes.Contains("dock-key"));
            Assert.Equal(MiddleX(button), MiddleX(key), 0.1f);
            Assert.Equal(iconY ??= MiddleY(button), MiddleY(button.Children.OfType<Label>().First()), 0.5f);
            Assert.Equal(keyY ??= MiddleY(key), MiddleY(key), 0.1f);
        }
        Assert.All(((Panel)dock).Children.Where(child => child.Classes.Contains("dock-sep")),
            rule => Assert.Equal(iconY!.Value, MiddleY(rule), 0.1f));

        state.SelectTool(EditorTool.Scatter);
        Run(400);
        Assert.Equal(0, place.NameWidth);
        Assert.True(scatter.NameWidth > 0);

        Run(1500);
        Assert.Equal(width, dock.Computed.Width);

        static float MiddleX(UIElement e) => e.Computed.AbsoluteX + e.Computed.Width / 2;
        static float MiddleY(UIElement e) => e.Computed.AbsoluteY + e.Computed.Height / 2;

        // Frames for a while: the motion runs on the real clock.
        void Run(double milliseconds)
        {
            for (var end = Frame.Now + milliseconds; Frame.Now < end; Thread.Sleep(10)) Frame.Pump();
            Settle(overlay);
        }
    }

    [Fact]
    public void ClickingAToolsKey_PicksTheTool()
    {
        var (overlay, state) = Build(1280, 720, _ => { });
        foreach (var tool in Enum.GetValues<EditorTool>())
        {
            var slot = (Panel)Find(overlay, "tool-" + tool.ToString().ToLowerInvariant())!.Parent!;
            var key = slot.Children.Single(child => child.Classes.Contains("dock-key"));
            var (x, y) = (key.Computed.AbsoluteX + key.Computed.Width / 2, key.Computed.AbsoluteY + key.Computed.Height / 2);
            overlay.Context.UpdatePointer(overlay, x, y, true, true, false, Vector2.Zero);
            overlay.Context.UpdatePointer(overlay, x, y, false, false, true, Vector2.Zero);
            Assert.Equal(tool, state.Tool.Peek);
            Settle(overlay);
        }
    }

    /// <summary>A name that has folded once is restyled like a fresh one: dark on the fill at every pick.</summary>
    [Fact]
    public void PickedToolName_IsDarkAtEveryPick()
    {
        var (overlay, state) = Build(1280, 720, _ => { });
        Frame.Pump();
        for (var round = 0; round < 2; round++)
            foreach (var tool in Enum.GetValues<EditorTool>())
            {
                state.SelectTool(tool);
                for (var end = Frame.Now + 350; Frame.Now < end; Thread.Sleep(10)) Frame.Pump();
                Settle(overlay);
                var button = (ToolButton)Find(overlay, "tool-" + tool.ToString().ToLowerInvariant())!;
                var icon = button.Children.OfType<Label>().First();
                var name = button.Children.OfType<Panel>().SelectMany(panel => panel.Children).OfType<Label>()
                    .Single(label => label.Value.ToString().TrimEnd('\0') == tool.ToString());
                Assert.True(name.Color == icon.Color && name.Opacity > 0.99f, $"{tool}, round {round + 1}: {name.Color} at {name.Opacity}");
            }
    }

    [Fact]
    public void ToolDigits_RunAlongTheDock()
    {
        var (overlay, _) = Build(1280, 720, _ => { });
        var leftToRight = Enum.GetValues<EditorTool>()
            .OrderBy(tool => Find(overlay, "tool-" + tool.ToString().ToLowerInvariant())!.Computed.AbsoluteX).ToArray();
        Assert.Equal("1234567890", string.Concat(leftToRight.Select(tool => EditorKeys.Tool(tool).Label)));
        Assert.All(leftToRight, tool => Assert.Equal(tool, EditorKeys.ToolFor(EditorKeys.Tool(tool).Key)));
    }

    private static void AssertLaidOutCleanly(Panel overlay, int width, int height, string what = "overlay")
    {
        var problems = new List<string>();
        var window = new Rect(0, 0, width, height);
        foreach (var child in overlay.Children) Check(child, window, "window", window, false, problems);

        foreach (var tool in Enum.GetValues<EditorTool>())
        {
            var button = Find(overlay, "tool-" + tool.ToString().ToLowerInvariant());
            if (button is null || !IsShown(button)) problems.Add($"{tool} has no visible button");
        }

        if (Find(overlay, "scene-panel") is { } scene && Find(overlay, "inspector-panel") is { } inspector &&
            IsShown(scene) && IsShown(inspector))
        {
            var clear = inspector.Computed.AbsoluteX - (scene.Computed.AbsoluteX + scene.Computed.Width);
            if (clear < MinClearWidth) problems.Add($"only {clear:0} px clear between the side panels");
        }
        else if (Find(overlay, "scene-panel") is null || Find(overlay, "inspector-panel") is null)
        {
            problems.Add("no scene-panel or inspector-panel");
        }

        Assert.True(problems.Count == 0,
            $"{what} at {width} × {height}:\n" + string.Join('\n', problems.Distinct().Take(40)));
    }

    private static void Check(UIElement element, Rect parent, string parentName, Rect window, bool scrolled, List<string> problems)
    {
        // A clipped label shortens its own text to fit its box.
        if (!element.Visible || element is ClippedLabel) return;

        // Inside a flex, an <if> or <each> region has no box: its children are the flex's own.
        if (element is Region { IsContents: true } contents)
        {
            foreach (var child in contents.Children) Check(child, parent, parentName, window, scrolled, problems);
            return;
        }

        var rect = RectOf(element);
        var name = Describe(element);

        if (!scrolled)
        {
            if (!parent.Contains(rect)) problems.Add($"{name} {rect} leaves {parentName} {parent}");
            else if (!window.Contains(rect)) problems.Add($"{name} {rect} leaves the window");
        }
        // A scroll view only scrolls up and down: what is wider than its row is cut off.
        else if (!parent.ContainsX(rect)) problems.Add($"{name} {rect} is wider than {parentName} {parent}");

        if (element is ScrollView scroll)
        {
            // A panel is as tall as what it holds, so a short list is fine; a short list that has to scroll isn't.
            if (!scrolled && rect.H < MinScrollHeight && scroll.MaxScroll > 0f)
                problems.Add($"{name} is only {rect.H:0} px tall");
            scrolled = true;
        }

        // A text field scrolls its own text and clips it to the box.
        if (element is Panel panel and not TextInput)
            foreach (var child in panel.Children)
                Check(child, rect, name, window, scrolled, problems);
    }

    private static (Panel Overlay, EditorState State) Build(int width, int height, Action<EditorState> setup)
    {
        var ui = new TestUIContext(new LoggerConfiguration().CreateLogger(), [typeof(EditorState).Assembly])
        {
            Camera = new UICamera(Vector3.Zero, new Vector2i(width, height))
        };
        var state = new EditorState();
        setup(state);
        var overlay = (Panel)new EditorOverlay(new SundexContext<EditorState>(ui, state)).Create();
        overlay.DrawTo(ui);
        Settle(overlay);
        return (overlay, state);
    }

    private static IEnumerable<UIElement> All(UIElement root) =>
        root is Panel panel ? panel.Children.SelectMany(All).Prepend(root) : [root];

    private static void Settle(Panel overlay)
    {
        for (var i = 0; i < 4; i++)
        {
            Rx.Flush();
            overlay.Layout();
        }
    }

    private static bool IsShown(UIElement? element)
    {
        for (var e = element; e is not null; e = e.Parent)
            if (!e.Visible) return false;
        return element is not null;
    }

    internal static UIElement? Find(UIElement root, string id)
    {
        if (root.ID == id) return root;
        if (root is Panel panel)
            foreach (var child in panel.Children)
                if (Find(child, id) is { } found) return found;
        return null;
    }

    private static Rect RectOf(UIElement e) => new(e.Computed.AbsoluteX, e.Computed.AbsoluteY, e.Computed.Width, e.Computed.Height);

    private static string Describe(UIElement e)
    {
        var text = e switch
        {
            Label label => $" \"{label.Value}\"",
            Button { Label: { } label } => $" \"{label.Value}\"",
            _ => ""
        };
        var id = string.IsNullOrEmpty(e.ID) ? "" : "#" + e.ID;
        var classes = e.Classes.Count == 0 ? "" : "." + string.Join('.', e.Classes);
        return $"{e.Tag}{id}{classes}{text}";
    }

    private readonly record struct Rect(float X, float Y, float W, float H)
    {
        private const float Slack = 1f;

        public bool ContainsX(Rect r) => r.X >= X - Slack && r.X + r.W <= X + W + Slack;

        public bool Contains(Rect r) =>
            r.X >= X - Slack && r.Y >= Y - Slack && r.X + r.W <= X + W + Slack && r.Y + r.H <= Y + H + Slack;

        public override string ToString() =>
            string.Create(CultureInfo.InvariantCulture, $"({X:0},{Y:0} {W:0}×{H:0})");
    }
}
