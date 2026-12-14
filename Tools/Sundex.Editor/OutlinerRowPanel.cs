using Sundex.Components.Abstractions;
using Sundex.Components.Attributes;
using Sundex.Components.Panels;

namespace Sundex.Editor;

/// <summary>A row of the outliner, a flex that knows which object it shows, so rows can be dropped onto each other.</summary>
[MarkupTag("outliner-row")]
public sealed class OutlinerRowPanel(UIContext context) : FlexPanel(context)
{
    public override string Tag => "outliner-row";

    /// <summary>The object's ID, or another name for a drop target that isn't an object.</summary>
    public string RowKey { get; set; } = "";
}
