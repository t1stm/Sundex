using System.Text.RegularExpressions;

namespace Sundex.Engine.Renderer.Shaders;

public static partial class ShaderBundleCompiler
{
    [GeneratedRegex("""^\s*(?:import\s+(?<module>\w+)\s*;|#include\s+"(?<file>[^"]+)")""", RegexOptions.Multiline)]
    private static partial Regex ImportRegex();

    /// <summary>When a shader's source, or any file it imports or includes, was last written.</summary>
    internal static DateTime LastWriteUtc(string sourcePath, IReadOnlyList<string> includeDirectories)
    {
        var newest = DateTime.MinValue;
        var seen = new HashSet<string>();
        var pending = new Stack<string>([Path.GetFullPath(sourcePath)]);
        while (pending.TryPop(out var file))
        {
            if (!seen.Add(file)) continue;
            var written = File.GetLastWriteTimeUtc(file);
            if (written > newest) newest = written;

            foreach (Match match in ImportRegex().Matches(File.ReadAllText(file)))
            {
                var name = match.Groups["file"] is { Success: true } include
                    ? include.Value
                    : match.Groups["module"].Value + ".slang";
                foreach (var directory in (string[])[Path.GetDirectoryName(file)!, .. includeDirectories])
                {
                    var candidate = Path.GetFullPath(Path.Combine(directory, name));
                    if (!File.Exists(candidate)) continue;
                    pending.Push(candidate);
                    break;
                }
            }
        }

        return newest;
    }
}
