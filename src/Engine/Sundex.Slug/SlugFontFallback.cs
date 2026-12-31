using System.Runtime.Versioning;
using System.Text;
using SixLabors.Fonts;
using SixLabors.Fonts.Unicode;
using Sundex.Slug.Geometry;

namespace Sundex.Slug;

/// <summary>
///     On-demand fallback chain of explicit <see cref="SlugFont" />s and/or installed system fonts
///     (via <see cref="SystemFonts" />). On a glyph miss the OS is asked which installed font covers the
///     codepoint, so only fonts that supply a glyph are parsed, and only the single requested codepoint
///     is outlined—never a whole system font.
/// </summary>
public sealed class SlugFontFallback
{
    /// <summary>
    ///     Families to ask the OS for, in order; null takes its own pick. The later ones matter when
    ///     that pick is a bitmap emoji font, which has no outlines to draw.
    /// </summary>
    private static readonly string?[] Families = ["Noto Sans", null, "Segoe UI Symbol", "Apple Symbols", "Symbola"];

    private static readonly string?[] CjkFamilies = ["Noto Sans CJK JP", .. Families];

    /// <summary>Android goes through its own fallback list, whichever family it is asked for.</summary>
    private static readonly string?[] AndroidFamilies = [null];

    private readonly Lock _lock = new();
    private readonly List<Entry> _explicit = [];
    private readonly bool _useSystemFonts;

    /// <summary>The system fonts parsed so far, by family or, on Android, by file; null for one that wouldn't load.</summary>
    private readonly Dictionary<(string Family, FontStyle Style), Entry?> _systemEntries = [];

    /// <summary>What each of <see cref="Families" /> last matched, tried again before asking the OS.</summary>
    private readonly Dictionary<string, Entry> _lastMatches = [];

    /// <summary>Shared system-font fallback chain backed by the OS's installed fonts.</summary>
    public static SlugFontFallback System { get; } = new(useSystemFonts: true);

    public SlugFontFallback(bool useSystemFonts = true, params IEnumerable<SlugFont> fonts)
    {
        _useSystemFonts = useSystemFonts;
        foreach (var font in fonts) Add(font);
    }

    /// <summary>How many system fonts have been parsed.</summary>
    internal int SystemFontCount
    {
        get { lock (_lock) return _systemEntries.Count; }
    }

    /// <summary>Appends an explicit fallback font probed before system fonts.</summary>
    public void Add(SlugFont font)
    {
        ArgumentNullException.ThrowIfNull(font);
        lock (_lock) _explicit.Add(Entry.Create(font));
    }

    internal bool TryBuildShape(int codePoint, Shape shape, out double advance)
    {
        shape.Clear();
        advance = 0;

        if (!Rune.TryCreate(codePoint, out var rune)) return false;
        var isWhiteSpace = Rune.IsWhiteSpace(rune);

        // Zero-width spaces, joiners and the like draw nothing in any font: an empty glyph with no advance.
        if (IsDefaultIgnorable(codePoint)) return true;

        lock (_lock)
        {
            foreach (var entry in _explicit)
                if (TryEntry(entry, codePoint, isWhiteSpace, shape, out advance))
                    return true;

            // Never pull random glyphs for private-use icon codepoints from arbitrary system fonts.
            if (!_useSystemFonts || IsPrivateUse(codePoint)) return false;

            var families = OperatingSystem.IsAndroid() ? AndroidFamilies : IsCjk(codePoint) ? CjkFamilies : Families;
            foreach (var family in families)
            {
                var key = family ?? "";
                if (_lastMatches.TryGetValue(key, out var last) && TryEntry(last, codePoint, isWhiteSpace, shape, out advance))
                    return true;

                // The face that loads can lack the codepoint the OS matched its family for, so TryEntry checks.
                if (MatchSystemFont(codePoint, family) is not { } entry || entry == last ||
                    !TryEntry(entry, codePoint, isWhiteSpace, shape, out advance)) continue;

                _lastMatches[key] = entry;
                return true;
            }
        }

        return false;
    }

    /// <summary>The installed font the OS picks for <paramref name="codePoint" />, parsed on its first match.</summary>
    private Entry? MatchSystemFont(int codePoint, string? family)
    {
        try
        {
            if (OperatingSystem.IsAndroid()) return MatchAndroidFont(codePoint);
            if (!SystemFonts.TryMatchCharacter(new CodePoint(codePoint), FontStyle.Regular, family, null, out var match))
                return null;

            var key = (match.Family.Name, match.Style);
            if (_systemEntries.TryGetValue(key, out var entry)) return entry;

            _systemEntries[key] = null;
            return _systemEntries[key] = Entry.Create(SlugFont.FromFamily(match.Family, match.Style));
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("android")]
    private Entry? MatchAndroidFont(int codePoint)
    {
        if (AndroidFontMatcher.Match(char.ConvertFromUtf32(codePoint), IsCjk(codePoint) ? "ja" : null) is not var (path, face)) return null;

        var key = ($"{path}#{face}", FontStyle.Regular);
        if (_systemEntries.TryGetValue(key, out var entry)) return entry;

        _systemEntries[key] = null;
        var fonts = new FontCollection();
        var family = Path.GetExtension(path) is ".ttc" or ".otc" ? fonts.AddCollection(path).Span[face] : fonts.Add(path);
        return _systemEntries[key] = Entry.Create(SlugFont.FromFamily(family, family.GetAvailableStyles().Span[0]));
    }

    private static bool TryEntry(Entry entry, int codePoint, bool isWhiteSpace, Shape shape, out double advance)
    {
        advance = 0;
        if (!entry.CodePoints.Contains(codePoint)) return false;

        try
        {
            if (!entry.Font.TryBuildShape(codePoint, shape, out advance)) return false;
        }
        catch
        {
            return false;
        }

        // Bitmap-only fonts (e.g. Noto Color Emoji) map codepoints in cmap but produce zero vector
        // outlines; reject empty shapes for visible characters so the next vector font can answer.
        if (!isWhiteSpace && shape.EdgeCount == 0)
        {
            shape.Clear();
            return false;
        }

        return true;
    }

    private static bool IsPrivateUse(int codePoint) =>
        codePoint is (>= 0xE000 and <= 0xF8FF) or (>= 0xF0000 and <= 0xFFFFD) or (>= 0x100000 and <= 0x10FFFD);

    private static bool IsCjk(int codePoint) =>
        codePoint is (>= 0x2E80 and <= 0x9FFF) or (>= 0xAC00 and <= 0xD7AF) or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFF00 and <= 0xFFEF) or (>= 0x20000 and <= 0x3FFFF);

    /// <summary>Unicode's <c>Default_Ignorable_Code_Point</c> property.</summary>
    private static bool IsDefaultIgnorable(int codePoint) =>
        codePoint is 0x00AD or 0x034F or 0x061C or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x3164 or 0xFEFF or 0xFFA0
            or (>= 0x180B and <= 0x180F) or (>= 0x200B and <= 0x200F) or (>= 0x202A and <= 0x202E)
            or (>= 0x2060 and <= 0x206F) or (>= 0xFE00 and <= 0xFE0F) or (>= 0xFFF0 and <= 0xFFF8)
            or (>= 0x1BCA0 and <= 0x1BCA3) or (>= 0x1D173 and <= 0x1D17A) or (>= 0xE0000 and <= 0xE0FFF);

    private sealed record Entry(SlugFont Font, HashSet<int> CodePoints)
    {
        public static Entry Create(SlugFont font)
        {
            var set = new HashSet<int>();
            foreach (var cp in font.GetAvailableCodePoints().Span) set.Add(cp.Value);
            return new Entry(font, set);
        }
    }
}
