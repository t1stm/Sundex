using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Panels;

namespace Sundex.Editor.Graphs;

/// <summary>An edge that is dragged up and down to resize what it belongs to.</summary>
[MarkupTag("drag-handle")]
public sealed class DragHandle : Panel
{
    private float _last;

    public DragHandle(UIContext context) : base(context) => Cursor = CursorType.ResizeY;

    public override string Tag => "drag-handle";

    /// <summary>How far the pointer went down since the last call.</summary>
    public Action<float>? OnDrag { get; set; }

    public override bool HandlePress(float x, float y)
    {
        _last = y;
        return true;
    }

    public override void HandlePointerDrag(float x, float y)
    {
        OnDrag?.Invoke(y - _last);
        _last = y;
    }

    public override bool HandlePointerRelease(float x, float y) => true;
}
