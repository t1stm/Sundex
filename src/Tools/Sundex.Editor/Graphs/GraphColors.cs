using OpenTK.Mathematics;
using Sundex.Scripting;

namespace Sundex.Editor.Graphs;

/// <summary>The canvas's colours: those of the editor's stylesheet, opaque where shapes overlap.</summary>
internal static class GraphColors
{
    public static readonly Vector4 Ink = Hex(0xeef3ef);
    public static readonly Vector4 Dim = Hex(0xa9b8b0);
    public static readonly Vector4 Mute = Hex(0x7f8f87);
    public static readonly Vector4 Accent = Hex(0xff5c8a);
    public static readonly Vector4 AccentTint = Accent with { W = 0.16f };
    public static readonly Vector4 Lit = Hex(0xffd27a);
    public static readonly Vector4 Danger = Hex(0xf0716a);
    public static readonly Vector4 Node = Hex(0x1a2521);
    public static readonly Vector4 NodeEdge = Hex(0x35443d);
    public static readonly Vector4 Field = Hex(0x0f1714);
    public static readonly Vector4 FieldHover = Hex(0x2a3832);
    public static readonly Vector4 Dot = new(1f, 1f, 1f, 0.07f);

    /// <summary>The same families as the tool dock: things, ground, growth, light, sound and water.</summary>
    public static Vector4 OfCategory(string type) => type[..Math.Max(0, type.IndexOf('/'))] switch
    {
        "event" => Hex(0xe58a5a),
        "variable" => Hex(0xa2cb6b),
        "object" => Hex(0x63b6e4),
        "light" or "material" => Hex(0xedc95e),
        "audio" => Hex(0xbf9ff2),
        "environment" => Hex(0x6fcdb8),
        "component" => Hex(0xd6a46c),
        "physics" => Hex(0xdd8a8a),
        _ => Hex(0x9fb0a7)
    };

    public static Vector4 OfType(GraphValueType type) => type switch
    {
        GraphValueType.Bool => Hex(0xe58a5a),
        GraphValueType.Int => Hex(0x6fcdb8),
        GraphValueType.Float => Hex(0xa2cb6b),
        GraphValueType.String => Hex(0xbf9ff2),
        GraphValueType.Object => Hex(0x63b6e4),
        _ => Hex(0xedc95e)
    };

    public static Vector4 Mix(Vector4 from, Vector4 to, float share) => Vector4.Lerp(from, to, share);

    private static Vector4 Hex(uint rgb) => new((rgb >> 16 & 255) / 255f, (rgb >> 8 & 255) / 255f, (rgb & 255) / 255f, 1f);
}
