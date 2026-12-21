using System.Diagnostics;
using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Labels;

namespace Sundex.Components.Panels;

/// <summary>Which side of its content a <see cref="Tooltip" />'s bubble opens on.</summary>
public enum TooltipSide
{
    Above,
    Below,
    Right
}

/// <summary>
///     A hover hint around its content: after <see cref="DelayMs" /> on the content, <see cref="Text" />
///     shows in a bubble beside it, in <see cref="UIContext.OverlayHost" /> so nothing clips it, over
///     everything else, dialogs included. A press hides it until the pointer comes back. The bubble is a
///     <c>tooltip-bubble</c> panel holding a <c>tooltip-text</c> label, styled by the tooltip's own sheet.
/// </summary>
[MarkupTag("tooltip")]
public class Tooltip : FlexPanel
{
    private const float BubbleGap = 6;
    private const float WindowMargin = 4;

    private readonly Stopwatch _hovered = new();
    private FlexPanel? _bubble;

    public Tooltip(UIContext context) : base(context)
    {
        AlignItems = Align.Center;
    }

    public override string Tag => "tooltip";

    public string Text
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (_bubble?.Children.FirstOrDefault() is Label label) label.Value = value;
        }
    } = "";

    /// <summary>How long the pointer rests before the hint shows.</summary>
    public double DelayMs { get; set; } = 400;

    /// <summary>The widest the bubble gets before its text wraps.</summary>
    public float BubbleMaxWidth { get; set; } = 280;

    /// <summary>The side the bubble opens on. Above and below swap when the window's edge is in the way.</summary>
    [NamedSetting("side")]
    public TooltipSide Side { get; set; } = TooltipSide.Above;

    protected override void HoverChanged(bool hovered)
    {
        base.HoverChanged(hovered);
        if (hovered)
        {
            _hovered.Restart();
            Context.RegisterUpdate(this);
            return;
        }

        Context.UnregisterUpdate(this);
        Hide();
    }

    public override void Update(UIContext uiContext)
    {
        base.Update(uiContext);
        if (IsPressed)
        {
            // Stopped at zero, so the delay never runs out; hovering again restarts it.
            _hovered.Reset();
            Hide();
            return;
        }

        if (_bubble != null || _hovered.Elapsed.TotalMilliseconds < DelayMs || Text.Length == 0) return;
        Show();
    }

    /// <inheritdoc />
    public override bool NeedsFrame =>
        base.NeedsFrame || (IsHovered && !IsPressed && _bubble == null && Text.Length > 0);

    private void Show()
    {
        if (Context.OverlayHost is not { } host) return;
        var label = new Label(Context, Text) { Wrap = true };
        label.Classes.Add("tooltip-text");
        _bubble = new FlexPanel(Context)
        {
            Position = Placement.Absolute,
            PointerEvents = PointerEvents.None,
            ZIndex = ModalLayer.TopLayerIndex + 100,
            MaxWidth = BubbleMaxWidth,
            Padding = 6,
            BorderRadius = 4,
            Fill = new Vector4(0.08f, 0.07f, 0.12f, 0.96f)
        };
        _bubble.Classes.Add("tooltip-bubble");
        _bubble.AddChild(label);
        if (StoredStyleSheet is { } sheet) _bubble.ApplyStyleSheet(sheet);
        host.AddChild(_bubble);

        var (width, height) = _bubble.Measure(BubbleMaxWidth, Context.ViewportHeight);
        var above = Computed.AbsoluteY - height - BubbleGap;
        var below = Computed.AbsoluteY + Computed.Height + BubbleGap;
        var x = Side == TooltipSide.Right
            ? Computed.AbsoluteX + Computed.Width + BubbleGap
            : Computed.AbsoluteX + (Computed.Width - width) / 2;
        var y = Side switch
        {
            TooltipSide.Right => Computed.AbsoluteY + (Computed.Height - height) / 2,
            TooltipSide.Below => below + height > Context.ViewportHeight - WindowMargin ? above : below,
            _ => above < WindowMargin ? below : above
        };
        _bubble.Left = OnScreen(x, width, Context.ViewportWidth) - host.Computed.AbsoluteX;
        _bubble.Top = OnScreen(y, height, Context.ViewportHeight) - host.Computed.AbsoluteY;
        // The bubble is drawn this very frame, before the next layout pass would place it.
        host.Layout();

        static float OnScreen(float start, float size, float window) =>
            Math.Clamp(start, WindowMargin, Math.Max(WindowMargin, window - size - WindowMargin));
    }

    private void Hide()
    {
        _bubble?.Dispose();
        _bubble = null;
    }

    protected override void OnDispose()
    {
        Context.UnregisterUpdate(this);
        Hide();
        base.OnDispose();
    }
}
