using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Sundex.Slug;

/// <summary>
///     Asks Android which installed font draws a character: SixLabors.Fonts can only ask Windows, macOS and fontconfig.
/// </summary>
[SupportedOSPlatform("android")]
internal static partial class AndroidFontMatcher
{
    private const string Library = "android";

    /// <summary>
    ///     The font file Android picks for <paramref name="text" />, and the face in it. Android always picks one, even if
    ///     no font has the character.
    /// </summary>
    public static (string Path, int Face)? Match(string text, string? language)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29)) return ("/system/fonts/Roboto-Regular.ttf", 0);

        var matcher = AFontMatcher_create();
        try
        {
            if (language != null) AFontMatcher_setLocales(matcher, language);
            var font = AFontMatcher_match(matcher, "sans-serif", text, (uint)text.Length, 0);
            try
            {
                return Marshal.PtrToStringUTF8(AFont_getFontFilePath(font)) is { } path ? (path, (int)AFont_getCollectionIndex(font)) : null;
            }
            finally
            {
                AFont_close(font);
            }
        }
        finally
        {
            AFontMatcher_destroy(matcher);
        }
    }

    [LibraryImport(Library)]
    private static partial nint AFontMatcher_create();

    [LibraryImport(Library)]
    private static partial void AFontMatcher_destroy(nint matcher);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial void AFontMatcher_setLocales(nint matcher, string languageTags);

    [LibraryImport(Library)]
    private static partial nint AFontMatcher_match(nint matcher, [MarshalAs(UnmanagedType.LPUTF8Str)] string family,
        [MarshalAs(UnmanagedType.LPWStr)] string text, uint length, nint runLength);

    [LibraryImport(Library)]
    private static partial nint AFont_getFontFilePath(nint font);

    [LibraryImport(Library)]
    private static partial nuint AFont_getCollectionIndex(nint font);

    [LibraryImport(Library)]
    private static partial void AFont_close(nint font);
}
