using System.Text;
using SixLabors.Fonts;
using Sundex.Slug.Geometry;

namespace Sundex.Slug;

/// <summary>
///     On-demand fallback chain of explicit <see cref="SlugFont" />s and/or installed system fonts
///     (via <see cref="SystemFonts" />). System families are discovered and probed lazily on the first
///     glyph miss, and only the single requested codepoint is outlined—never a whole system font.
/// </summary>
public sealed class SlugFontFallback
{
    private static readonly string[] PreferredFamilies =
    [
        // Clean general-purpose sans-serif
        "Noto Sans", "Segoe UI", "SF Pro", "DejaVu Sans", "Liberation Sans", "FreeSans", "Arial",
        // Symbols & music (♪ ♫ ★ ♥ arrows, math)
        "Noto Sans Symbols", "Noto Sans Symbols 2", "Segoe UI Symbol", "Apple Symbols", "Symbola",
        "Cambria Math", "STIX Two Math",
        // CJK
        "Noto Sans CJK JP", "Noto Sans CJK SC", "Noto Sans CJK TC", "Noto Sans CJK KR",
        "Noto Sans JP", "Noto Sans KR", "Noto Sans SC", "Noto Sans TC",
        "Yu Gothic", "Meiryo", "Malgun Gothic", "Microsoft YaHei",
        "Hiragino Sans", "PingFang SC", "IPAPGothic", "IPAPMincho", "Droid Sans Fallback"
    ];

    private readonly Lock _lock = new();
    private readonly List<Entry> _explicit = [];
    private readonly bool _useSystemFonts;
    private FontFamily[]? _systemFamilies;
    private Entry?[]? _systemEntries;
    private bool[]? _systemFailed;

    /// <summary>Shared system-font fallback chain backed by the OS's installed fonts.</summary>
    public static SlugFontFallback System { get; } = new(useSystemFonts: true);

    public SlugFontFallback(bool useSystemFonts = true, params IEnumerable<SlugFont> fonts)
    {
        _useSystemFonts = useSystemFonts;
        foreach (var font in fonts) Add(font);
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

        lock (_lock)
        {
            foreach (var entry in _explicit)
                if (TryEntry(entry, codePoint, isWhiteSpace, shape, out advance))
                    return true;

            // Never pull random glyphs for private-use icon codepoints from arbitrary system fonts.
            if (!_useSystemFonts || IsPrivateUse(codePoint)) return false;

            EnsureSystemFamilies();
            for (var index = 0; index < _systemFamilies!.Length; index++)
            {
                if (_systemFailed![index]) continue;

                var entry = _systemEntries![index];
                if (entry is null)
                {
                    try
                    {
                        entry = Entry.Create(SlugFont.FromFamily(_systemFamilies[index]));
                        _systemEntries[index] = entry;
                    }
                    catch
                    {
                        _systemFailed[index] = true;
                        continue;
                    }
                }

                if (TryEntry(entry, codePoint, isWhiteSpace, shape, out advance))
                    return true;
            }
        }

        return false;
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

    private void EnsureSystemFamilies()
    {
        if (_systemFamilies is not null) return;

        try
        {
            var ordered = SystemFonts.Collection.Families
                .OrderBy(FamilyPriority)
                .ThenBy(family => family.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            _systemFamilies = ordered;
            _systemEntries = new Entry?[ordered.Length];
            _systemFailed = new bool[ordered.Length];
        }
        catch
        {
            _systemFamilies = [];
            _systemEntries = [];
            _systemFailed = [];
        }
    }

    private static int FamilyPriority(FontFamily family)
    {
        var name = family.Name;
        for (var index = 0; index < PreferredFamilies.Length; index++)
            if (name.Equals(PreferredFamilies[index], StringComparison.OrdinalIgnoreCase))
                return index;

        var isNerd = name.Contains("Nerd Font", StringComparison.OrdinalIgnoreCase);
        var isEmoji = name.Contains("Emoji", StringComparison.OrdinalIgnoreCase);
        if (isEmoji) return 10_000;
        if (isNerd) return 9_000;

        if (name.StartsWith("Noto Sans", StringComparison.OrdinalIgnoreCase)) return 1_000;
        if (name.StartsWith("DejaVu Sans", StringComparison.OrdinalIgnoreCase)) return 1_100;
        if (name.StartsWith("Noto ", StringComparison.OrdinalIgnoreCase)) return 2_000;
        return 5_000;
    }

    private static bool IsPrivateUse(int codePoint) =>
        codePoint is (>= 0xE000 and <= 0xF8FF) or (>= 0xF0000 and <= 0xFFFFD) or (>= 0x100000 and <= 0x10FFFD);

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
