using System.Reflection;
using Sundex.Style.DSL;

namespace Sundex.Components.Abstractions;

/// <summary>
///     <c>media[min-width = 640px] = { … }</c> in a rule: applied while the viewport (or, for
///     <c>media[reduced-motion]</c>, <see cref="UIContext.ReducedMotion" />, and for <c>media[pointer-coarse]</c>,
///     <see cref="UIContext.CoarsePointer" />) matches, and re-styled when it
///     stops or starts matching. Only elements whose rules have such a block are
///     watched for it.
/// </summary>
public abstract partial class UIElement
{
    private long _mediaKey;
    private bool _usesMedia;
    private bool _usesViewportUnits;
    private bool _usesContainerUnits;

    /// <summary>Marks this element as a CSS container query reference (<c>size</c> or <c>inline-size</c>).</summary>
    [Attributes.NamedSetting("container-type")]
    public string? ContainerType { get; set; }

    internal bool UsesContainerUnits => _usesContainerUnits;

    internal void MarkUsesViewportUnits()
    {
        _usesViewportUnits = true;
        _usesMedia = true;
        Context.WatchMedia(this);
    }

    internal void MarkUsesContainerUnits() => _usesContainerUnits = true;

    internal (float Width, float Height) GetContainerSize()
    {
        for (var p = Parent; p != null; p = p.Parent)
        {
            if (!string.IsNullOrEmpty(p.ContainerType) &&
                !string.Equals(p.ContainerType, "normal", StringComparison.OrdinalIgnoreCase))
            {
                if (p.Computed.Width > 0 || p.Computed.Height > 0)
                    return (p.Computed.Width, p.Computed.Height);
            }
        }

        if (Parent is { Computed: { Width: > 0 } or { Height: > 0 } } parent)
            return (parent.Computed.Width, parent.Computed.Height);
        return (Context.ViewportWidth, Context.ViewportHeight);
    }

    internal Values.StyleLengthContext BuildLengthContext(float percentRef = 0f)
    {
        var (cw, ch) = GetContainerSize();
        return new Values.StyleLengthContext(percentRef, Context.ViewportWidth, Context.ViewportHeight, cw, ch);
    }

    /// <summary>Re-styles if the viewport changed media matches or viewport-relative units. Called by the context on a resize.</summary>
    internal void RefreshMedia()
    {
        if (_usesViewportUnits || MediaKey() != _mediaKey) Restyle();
    }

    /// <summary>Re-styles when an ancestor <c>container-type</c> element changes size.</summary>
    internal void RefreshContainerUnits()
    {
        if (_usesContainerUnits) Restyle();
    }

    /// <summary>Which of this element's media blocks hold now, one bit each (the first 64).</summary>
    internal long MediaKey()
    {
        if (StoredStyleSheet is not { } sheet) return 0;
        var width = Context.ViewportWidth;
        var height = Context.ViewportHeight;
        long key = 0;
        var bit = 0;

        Add(Tag);
        foreach (var cls in Classes) Add(cls);
        Add(ID);
        return key;

        void Add(string name)
        {
            foreach (var rule in sheet.GetMediaRulesForTag(name))
            {
                if (rule.Condition.Holds(width, height, Context.ReducedMotion, Context.CoarsePointer) && bit < 64) key |= 1L << bit;
                bit++;
            }
        }
    }

    /// <summary>Marks the element as watching the viewport when the sheet gives its tag, a class or its id a media block.</summary>
    private void WatchesMedia(StyleSheet sheet)
    {
        var any = sheet.GetMediaRulesForTag(Tag).Length > 0 || sheet.GetMediaRulesForTag(ID).Length > 0;
        foreach (var cls in Classes) any |= sheet.GetMediaRulesForTag(cls).Length > 0;
        if (!any) return;
        _usesMedia = true;
        _mediaKey = MediaKey();
    }

    /// <summary>Whether a media block of <paramref name="name" /> that holds now sets <paramref name="setting" />.</summary>
    private bool MediaSets(StyleSheet sheet, string name, string setting)
    {
        foreach (var rule in sheet.GetMediaRulesForTag(name))
            if (rule.Properties.ContainsKey(setting) && rule.Condition.Holds(Context.ViewportWidth, Context.ViewportHeight, Context.ReducedMotion, Context.CoarsePointer))
                return true;
        return false;
    }

    private bool ApplyMedia(StyleSheet sheet, string name, PropertyInfo property, string setting)
    {
        var rules = sheet.GetMediaRulesForTag(name);
        if (rules.Length == 0) return false;
        _usesMedia = true;
        _mediaKey = MediaKey();

        var matched = false;
        foreach (var rule in rules)
        {
            if (!rule.Condition.Holds(Context.ViewportWidth, Context.ViewportHeight, Context.ReducedMotion, Context.CoarsePointer)) continue;
            if (!rule.Properties.TryGetValue(setting, out var value)) continue;
            ApplyStyleValue(sheet, value, property);
            matched = true;
        }

        return matched;
    }
}
