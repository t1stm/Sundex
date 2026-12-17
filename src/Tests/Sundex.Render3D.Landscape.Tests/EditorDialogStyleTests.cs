using OpenTK.Mathematics;
using Serilog;
using Sundex.Components;
using Sundex.Components.Abstractions;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Core.Renderer.Planes;
using Sundex.Editor;
using Sundex.Editor.Markup;
using Sundex.Markup;
using Sundex.Style.DSL;
using Sundex.Style.DSL.Abstract.Values;
using Sundex.Testing;

namespace Sundex.Render3D.Landscape.Tests;

// Shares the UI's frame loop with the tests that run an editor.
[Collection("VulkanGpu")]
public sealed class EditorDialogStyleTests
{
    [Fact]
    public void ADialog_LooksLikeWhateverTheSheetSays()
    {
        var ui = new TestUIContext(new LoggerConfiguration().CreateLogger(), [typeof(EditorState).Assembly])
        {
            Camera = new UICamera(Vector3.Zero, new Vector2i(1080, 720))
        };
        var overlay = (Panel)new EditorOverlay(new SundexContext<EditorState>(ui, new EditorState())).Create();
        overlay.DrawTo(ui);
        var modal = EditorDialogs.ShowChoice(ui, overlay, "Discard changes?", "The level has unsaved changes.",
            "Discard", () => { }, danger: true);
        var card = (Panel)modal.Children[0];
        var title = (Label)card.Children[0];

        // No plane made in code anywhere: a sheet's fill, drawn as a BoxPlane, is the only colour a box gets.
        AssertNoBackgroundPlanes(card);

        modal.ApplyStyleSheet(new StyleSheet(StyleParser.Parse("""
            class dialog { fill = #ff0000ff; }
            class dialog-title { font-size = 30px; }
            """)));

        Assert.Equal(new ColorValue("#ff0000ff").Vector, card.Fill);
        Assert.Equal(30f, title.FontSizePx.Resolve(13f));
    }

    private static void AssertNoBackgroundPlanes(UIElement element)
    {
        if (element is not Panel panel) return;
        Assert.True(panel.Background is null or BoxPlane, $"a {panel.GetType().Name} in the dialog draws its own plane");
        foreach (var child in panel.Children) AssertNoBackgroundPlanes(child);
    }
}
