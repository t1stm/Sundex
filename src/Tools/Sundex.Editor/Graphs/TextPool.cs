using OpenTK.Mathematics;
using Sundex.Engine.Text;

namespace Sundex.Editor.Graphs;

/// <summary>Many texts of one font in one draw, filled again without allocating.</summary>
internal sealed class TextPool(ITextProvider provider)
{
    private readonly List<TextSlice> _slices = [];
    private int _used;

    public readonly TextBuffer Buffer = new(provider);

    public void Clear()
    {
        Buffer.Reset();
        _used = 0;
    }

    public void Add(string text, Vector2 at, float size, Vector4 color)
    {
        if (text.Length == 0) return;
        TextSlice slice;
        if (_used < _slices.Count)
        {
            slice = _slices[_used];
            Buffer.Reuse(slice, text);
        }
        else
        {
            slice = Buffer.GetTextSlice(text, (value, buffer, range) => new TextSlice(buffer, range) { UpdateManually = true, Value = value });
            _slices.Add(slice);
        }
        _used++;
        slice.FontSize = size;
        slice.Color = color;
        slice.Position = new Vector3(at.X, at.Y, 0f);
        slice.UpdateCharacters();
    }

    /// <summary>How wide a text is at size 1.</summary>
    public static float Measure(ITextProvider provider, ReadOnlySpan<char> text)
    {
        var width = 0f;
        for (var i = 0; i < text.Length; i++)
        {
            var length = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
            width += (float)provider.GetGlyph(text.Slice(i, length)).Advance;
            i += length - 1;
        }
        return width;
    }
}
