using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Labels;
using Sundex.Core.Renderer.Planes;

namespace Sundex.Components.Panels;

public enum ToastSeverity
{
    Info,
    Success,
    Warning,
    Error
}

/// <summary>
///     Non-blocking notification stack anchored over a corner of the host panel. Toasts never steal focus or
///     intercept viewport clicks (<see cref="PointerEvents.None" />) and expire automatically when <see cref="Update" /> runs.
/// </summary>
[MarkupTag("toast-host")]
public sealed class ToastHost : FlexPanel
{
    private sealed class ToastEntry(Panel card, float remainingSeconds)
    {
        public Panel Card { get; } = card;
        public float Remaining { get; set; } = remainingSeconds;
    }

    private readonly List<ToastEntry> _entries = [];

    public ToastHost(UIContext context) : base(context)
    {
        Direction = LayoutDirection.Vertical;
        HorizontalAlign = Align.End;
        Gap = 6;
        PointerEvents = PointerEvents.None;
    }

    public override string Tag => "toast-host";

    public override int Index
    {
        get => ModalLayer.TopLayerIndex - 50;
        internal set
        {
            foreach (var child in Children) child.Index = ModalLayer.TopLayerIndex - 49;
        }
    }

    public int MaxVisible { get; set; } = 5;
    public int ActiveCount => _entries.Count;

    /// <summary>Shows a new toast message for <paramref name="durationSeconds" /> seconds.</summary>
    public void Show(string message, ToastSeverity severity = ToastSeverity.Info, float durationSeconds = 3.5f)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        while (_entries.Count >= Math.Max(1, MaxVisible))
            RemoveEntry(0);

        var (bg, accent) = severity switch
        {
            ToastSeverity.Success => (new Vector4(0.10f, 0.24f, 0.16f, 0.94f), new Vector4(0.32f, 0.85f, 0.50f, 1f)),
            ToastSeverity.Warning => (new Vector4(0.28f, 0.22f, 0.08f, 0.94f), new Vector4(0.95f, 0.72f, 0.22f, 1f)),
            ToastSeverity.Error => (new Vector4(0.30f, 0.10f, 0.12f, 0.94f), new Vector4(0.95f, 0.35f, 0.38f, 1f)),
            _ => (new Vector4(0.11f, 0.14f, 0.20f, 0.94f), new Vector4(0.35f, 0.68f, 0.98f, 1f))
        };

        var bar = new Panel(Context)
        {
            Width = 3,
            Height = 16,
            Background = new ColoredPlane { Color = accent },
            PointerEvents = PointerEvents.None
        };
        var label = new Label(Context, message)
        {
            FontSizePx = 12f,
            Color = new Vector4(0.94f, 0.96f, 1f, 1f),
            PointerEvents = PointerEvents.None
        };
        var card = new FlexPanel(Context)
        {
            Direction = LayoutDirection.Horizontal,
            VerticalAlign = Align.Center,
            Gap = 8,
            Padding = 8,
            BorderRadius = 6,
            Background = new ColoredPlane { Color = bg },
            PointerEvents = PointerEvents.None,
            Children = [bar, label]
        };
        card.Classes.Add("toast-card");
        card.Classes.Add($"toast-{severity.ToString().ToLowerInvariant()}");

        _entries.Add(new ToastEntry(card, MathF.Max(0.2f, durationSeconds)));
        AddChild(card);
        if (Drawn) card.DrawTo(Context);
    }

    /// <summary>Advances toast lifetimes by <paramref name="dtSeconds" /> and removes expired toasts.</summary>
    public void Update(float dtSeconds)
    {
        if (dtSeconds <= 0f || _entries.Count == 0) return;
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            _entries[i].Remaining -= dtSeconds;
            if (_entries[i].Remaining <= 0f)
                RemoveEntry(i);
        }
    }

    public void Clear()
    {
        while (_entries.Count > 0)
            RemoveEntry(_entries.Count - 1);
    }

    private void RemoveEntry(int index)
    {
        var entry = _entries[index];
        _entries.RemoveAt(index);
        RemoveChild(entry.Card);
        entry.Card.Dispose();
    }
}
