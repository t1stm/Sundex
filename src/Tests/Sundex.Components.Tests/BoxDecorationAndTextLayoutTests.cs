using OpenTK.Mathematics;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Core.Renderer.Planes;
using Sundex.Style.DSL;

namespace Sundex.Components.Tests;

public class BoxDecorationAndTextLayoutTests
{
    private static StyleSheet Sheet(string dsl) => new(StyleParser.Parse(dsl));

    [Fact]
    public void ParsesOuterAndInsetBoxShadowsOntoBoxPlane()
    {
        var sheet = Sheet("""
                          class outer {
                              fill = #111111;
                              box-shadow = 0 8px 24px 2px #00000080;
                          }
                          class inner {
                              fill = #222222;
                              box-shadow = inset 0 1px 0 #ffffff33;
                          }
                          class ring {
                              box-shadow = 0 0 0 2px #f59e0b;
                          }
                          """);
        var context = new TestUIContext();

        var outer = new Panel(context) { Width = 120, Height = 60, Classes = ["outer"] };
        outer.ApplyStyleSheet(sheet);
        outer.Layout();
        var outerBox = Assert.IsType<BoxPlane>(outer.Background);
        Assert.False(outerBox.ShadowInset);
        Assert.Equal(new Vector4(0, 8, 24, 2), outerBox.ShadowParams);
        Assert.True(outerBox.ShadowColor.W > 0.4f);

        var inner = new Panel(context) { Width = 120, Height = 60, Classes = ["inner"] };
        inner.ApplyStyleSheet(sheet);
        inner.Layout();
        var innerBox = Assert.IsType<BoxPlane>(inner.Background);
        Assert.True(innerBox.ShadowInset);
        Assert.Equal(new Vector4(0, 1, 0, 0), innerBox.ShadowParams);

        var ring = new Panel(context) { Width = 60, Height = 60, Classes = ["ring"] };
        ring.ApplyStyleSheet(sheet);
        ring.Layout();
        var ringBox = Assert.IsType<BoxPlane>(ring.Background);
        Assert.Equal(new Vector4(0, 0, 0, 2), ringBox.ShadowParams);
        Assert.True(ringBox.IsVisible);
    }

    [Fact]
    public void OutlineDrawsWithoutChangingLayoutAndFocusableQueryFindsBoxes()
    {
        var sheet = Sheet("""
                          class btn {
                              outline = 2px solid #f59e0b;
                              outline-offset = 3px;
                          }
                          """);
        var context = new TestUIContext();
        var root = new FlexPanel(context) { Width = 400, Height = 200 };
        var a = new Panel(context) { Width = 100, Height = 40, Focusable = true, Classes = ["btn"] };
        var b = new Panel(context) { Width = 100, Height = 40, Focusable = true };
        var c = new Panel(context) { Width = 100, Height = 40, Focusable = true, Disabled = true };
        root.AddChild(a);
        root.AddChild(b);
        root.AddChild(c);
        root.ApplyStyleSheet(sheet);
        root.Layout();

        // Outline does not alter layout size.
        Assert.Equal(100f, a.Computed.Width, 1);
        Assert.Equal(40f, a.Computed.Height, 1);
        var box = Assert.IsType<BoxPlane>(a.Background);
        Assert.Equal(2f, box.OutlineWidth, 2);
        Assert.Equal(3f, box.OutlineOffset, 2);
        Assert.True(box.OutlineColor.W > 0.9f);

        var focusables = context.GetFocusableElements(root);
        Assert.Equal(2, focusables.Count);
        Assert.Same(a, focusables[0].Element);
        Assert.Equal(new Vector4(0, 0, 100, 40), focusables[0].Bounds);
        Assert.Same(b, focusables[1].Element);
        Assert.Equal(new Vector4(100, 0, 100, 40), focusables[1].Bounds);
    }

    [Fact]
    public void FocusedStateStylePersistsWhileHovered()
    {
        var sheet = Sheet("""
                          class row {
                              state[hovered] = { fill = #222222; };
                              state[focused] = { fill = #222222; outline = 2px solid #a28ffe; outline-offset = -2px; };
                          }
                          """);
        var context = new TestUIContext();
        var row = new Panel(context) { Width = 200, Height = 40, Focusable = true, Classes = ["row"] };
        row.ApplyStyleSheet(sheet);
        row.Layout();

        // Hover first, then move keyboard focus onto the hovered element.
        row.IsHovered = true;
        row.SyncPointerState();
        context.Focus(row);

        var box = Assert.IsType<BoxPlane>(row.Background);
        Assert.Equal(2f, box.OutlineWidth, 2);
        Assert.Equal(-2f, box.OutlineOffset, 2);
        Assert.True(box.OutlineColor.W > 0.9f);

        // Blurring while still hovered removes the focus outline but keeps hover fill.
        context.Blur();
        Assert.Equal(0f, box.OutlineWidth, 2);
        Assert.True(box.Color.W > 0.9f);
    }

    [Fact]
    public void TruncateRunCutsAtTheOverflowingPartAndHidesTrailingParts()
    {
        var context = new TestUIContext();
        var row = new FlexPanel(context) { Width = 140, Height = 24, TruncateRun = true };
        var artist = new Label(context, "Pink Floyd") { FontSizePx = 14 };
        var sep1 = new Label(context, " · ") { FontSizePx = 14 };
        var album = new Label(context, "The Division Bell") { FontSizePx = 14 };
        var sep2 = new Label(context, " · ") { FontSizePx = 14 };
        var source = new Label(context, "Local") { FontSizePx = 14 };
        row.AddChild(artist);
        row.AddChild(sep1);
        row.AddChild(album);
        row.AddChild(sep2);
        row.AddChild(source);
        row.Layout();

        // First part fits intact; album truncates with ellipsis; trailing separator and source are hidden.
        Assert.Equal("Pink Floyd", artist.Shown);
        Assert.Equal(" · ", sep1.Shown);
        Assert.EndsWith("…", album.Shown);
        Assert.Equal(string.Empty, sep2.Shown);
        Assert.Equal(string.Empty, source.Shown);

        // Widening restores the whole run cleanly.
        row.Width = 500;
        row.Layout();
        Assert.Equal("Pink Floyd", artist.Shown);
        Assert.Equal("The Division Bell", album.Shown);
        Assert.Equal("Local", source.Shown);
    }

    [Fact]
    public void ARunInsideARunIsCutWhereTheRoomEnds()
    {
        var context = new TestUIContext();
        var row = new FlexPanel(context) { Width = 140, Height = 24, TruncateRun = true };
        var artists = new FlexPanel(context) { TruncateRun = true };
        var first = new Label(context, "D.J. One") { FontSizePx = 14 };
        var comma = new Label(context, ", ") { FontSizePx = 14 };
        var second = new Label(context, "Somebody Else") { FontSizePx = 14 };
        // As markup nests them: an <each> with an <if> that shows nothing for the first name.
        var each = new Region(context);
        each.AddChild(new Region(context));
        each.AddChild(first);
        each.AddChild(comma);
        each.AddChild(second);
        artists.AddChild(each);
        var album = new Label(context, " · Album") { FontSizePx = 14 };
        row.AddChild(artists);
        row.AddChild(album);
        row.Layout();

        Assert.Equal("D.J. One", first.Shown);
        Assert.EndsWith("…", second.Shown);
        Assert.True(second.Shown.Length > 1);
        Assert.Equal(string.Empty, album.Shown);

        row.Width = 600;
        row.Layout();
        Assert.Equal("Somebody Else", second.Shown);
        Assert.Equal(" · Album", album.Shown);
    }

    [Fact]
    public void TextWrapBalanceAndPrettyAdjustLineBreaks()
    {
        var context = new TestUIContext();
        // TestUIContext advances 10px per char at size 10 (or proportional to font size).
        var normal = new Label(context, "Wish You Were Here Tonight")
        {
            FontSizePx = 14,
            Wrap = true,
            Width = 140
        };
        var balanced = new Label(context, "Wish You Were Here Tonight")
        {
            FontSizePx = 14,
            Wrap = true,
            TextWrap = TextWrap.Balance,
            Width = 140
        };
        normal.Layout();
        balanced.Layout();

        Assert.Equal(normal.LineCount, balanced.LineCount);
        Assert.True(balanced.LineCount >= 2);
        var normalLines = normal.Shown.Split('\n');
        var balancedLines = balanced.Shown.Split('\n');
        var normalDiff = Math.Abs(normalLines[0].Length - normalLines[^1].Length);
        var balancedDiff = Math.Abs(balancedLines[0].Length - balancedLines[^1].Length);
        Assert.True(balancedDiff <= normalDiff);

        var pretty = new Label(context, "One two three four five six")
        {
            FontSizePx = 14,
            Wrap = true,
            TextWrap = TextWrap.Pretty,
            Width = 165
        };
        pretty.Layout();
        var prettyLines = pretty.Shown.Split('\n');
        if (prettyLines.Length >= 2)
            Assert.Contains(' ', prettyLines[^1]);
    }
}
