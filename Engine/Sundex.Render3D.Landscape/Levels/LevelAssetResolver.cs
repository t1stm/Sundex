using Sundex.Engine.Renderer.Assets;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>
///     Turns a level's asset references into file paths or open streams. Supports level-local folders, packed
///     <c>.snx.lvl</c> level archives, folder imports, and packed <c>.snx.lib</c> shared asset libraries.
///     <c>$alias/path</c> resolves inside the import with that alias; plain relative paths resolve in the level first,
///     then in each unaliased import in declaration order. A resolved path never leaves its root or archive.
/// </summary>
public sealed class LevelAssetResolver : IDisposable
{
    public const string PackedLibraryExtension = SnxArchive.LibraryExtension;

    private sealed class ImportSource(string fullPath, string? alias, SnxArchive? archive)
    {
        public string FullPath { get; } = fullPath;
        public string? Alias { get; } = alias;
        public SnxArchive? Archive { get; } = archive;
        public bool IsPacked => FullPath.EndsWith(PackedLibraryExtension, StringComparison.OrdinalIgnoreCase);
        public bool Exists => Archive is not null || (IsPacked ? File.Exists(FullPath) : Directory.Exists(FullPath));
    }

    private readonly string _levelFolder;
    private readonly SnxArchive? _levelArchive;
    private readonly bool _ownsLevelArchive;
    private readonly List<ImportSource> _imports = [];

    /// <param name="levelFolder">The level folder, staging folder, or directory containing a <c>.snx.lvl</c> bundle.</param>
    /// <param name="imports">The level's imports.</param>
    /// <param name="searchRoots">Folders an import path is looked up in when it isn't inside the level folder.</param>
    /// <param name="levelArchive">Optional open <c>.snx.lvl</c> archive supplying the level's own embedded assets.</param>
    /// <param name="ownsLevelArchive">Whether disposing this resolver also disposes <paramref name="levelArchive" />.</param>
    public LevelAssetResolver(
        string levelFolder,
        IReadOnlyList<LevelImport> imports,
        IReadOnlyList<string>? searchRoots = null,
        SnxArchive? levelArchive = null,
        bool ownsLevelArchive = false)
    {
        Validate(imports);
        _levelFolder = Path.GetFullPath(levelFolder);
        _levelArchive = levelArchive;
        _ownsLevelArchive = ownsLevelArchive;
        foreach (var import in imports)
        {
            var resolved = FindImportLocation(import.Path, searchRoots ?? []);
            SnxArchive? archive = null;
            if (resolved.EndsWith(PackedLibraryExtension, StringComparison.OrdinalIgnoreCase) && File.Exists(resolved))
                archive = SnxArchive.Open(resolved);
            _imports.Add(new ImportSource(resolved, import.Alias, archive));
        }
    }

    public string LevelFolder => _levelFolder;
    public SnxArchive? LevelArchive => _levelArchive;

    /// <summary>The full path of <paramref name="assetPath" /> on disk. Throws if the target lives inside a packed archive.</summary>
    public string Resolve(string assetPath)
    {
        if (TrySplitAlias(assetPath, out var alias, out var rest))
        {
            foreach (var src in _imports)
            {
                if (!string.Equals(src.Alias, alias, StringComparison.Ordinal)) continue;
                if (src.IsPacked)
                    return $"{src.FullPath}!/{SnxArchive.NormalizePath(rest)}";
                return LevelFile.ResolveAssetPath(src.FullPath, rest);
            }
            throw new InvalidDataException($"Asset '{assetPath}' names import '${alias}', which the level doesn't declare.");
        }

        if (_levelArchive is not null && _levelArchive.Contains(assetPath))
            return $"{_levelArchive.FilePath}!/{SnxArchive.NormalizePath(assetPath)}";

        var local = LevelFile.ResolveAssetPath(_levelFolder, assetPath);
        if (File.Exists(local)) return local;
        foreach (var src in _imports)
        {
            if (src.Alias is not null) continue;
            if (src.Archive is not null && src.Archive.Contains(assetPath))
                return $"{src.FullPath}!/{SnxArchive.NormalizePath(assetPath)}";
            if (!src.IsPacked)
            {
                var candidate = LevelFile.ResolveAssetPath(src.FullPath, assetPath);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return local;
    }

    /// <summary>True when <paramref name="assetPath" /> resolves to an existing file or archive entry.</summary>
    public bool Exists(string assetPath)
    {
        try
        {
            if (TrySplitAlias(assetPath, out var alias, out var rest))
            {
                foreach (var src in _imports)
                {
                    if (!string.Equals(src.Alias, alias, StringComparison.Ordinal)) continue;
                    return src.Archive is not null
                        ? src.Archive.Contains(rest)
                        : !src.IsPacked && File.Exists(LevelFile.ResolveAssetPath(src.FullPath, rest));
                }
                return false;
            }

            if (_levelArchive is not null && _levelArchive.Contains(assetPath))
                return true;

            if (File.Exists(LevelFile.ResolveAssetPath(_levelFolder, assetPath)))
                return true;

            foreach (var src in _imports)
            {
                if (src.Alias is not null) continue;
                if (src.Archive is not null && src.Archive.Contains(assetPath)) return true;
                if (!src.IsPacked && File.Exists(LevelFile.ResolveAssetPath(src.FullPath, assetPath))) return true;
            }
            return false;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>Opens a seekable read stream for <paramref name="assetPath" /> from disk or a packed <c>.snx.lib</c>/<c>.snx.lvl</c>.</summary>
    public Stream OpenRead(string assetPath)
    {
        if (TrySplitAlias(assetPath, out var alias, out var rest))
        {
            foreach (var src in _imports)
            {
                if (!string.Equals(src.Alias, alias, StringComparison.Ordinal)) continue;
                if (src.Archive is not null) return src.Archive.OpenRead(rest);
                if (src.IsPacked) throw new FileNotFoundException($"Imported library '{src.FullPath}' was not found.", src.FullPath);
                return File.OpenRead(LevelFile.ResolveAssetPath(src.FullPath, rest));
            }
            throw new InvalidDataException($"Asset '{assetPath}' names import '${alias}', which the level doesn't declare.");
        }

        if (_levelArchive is not null && _levelArchive.Contains(assetPath))
            return _levelArchive.OpenRead(assetPath);

        var local = LevelFile.ResolveAssetPath(_levelFolder, assetPath);
        if (File.Exists(local)) return File.OpenRead(local);

        foreach (var src in _imports)
        {
            if (src.Alias is not null) continue;
            if (src.Archive is not null && src.Archive.Contains(assetPath))
                return src.Archive.OpenRead(assetPath);
            if (!src.IsPacked)
            {
                var candidate = LevelFile.ResolveAssetPath(src.FullPath, assetPath);
                if (File.Exists(candidate)) return File.OpenRead(candidate);
            }
        }
        throw new FileNotFoundException($"Asset '{assetPath}' not found.", local);
    }

    /// <summary>Reads all bytes of <paramref name="assetPath" />.</summary>
    public byte[] ReadBytes(string assetPath)
    {
        using var s = OpenRead(assetPath);
        if (s is MemoryStream ms) return ms.ToArray();
        using var copy = new MemoryStream();
        s.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>Resolves a sibling asset (such as a texture referenced inside a mesh) relative to <paramref name="ownerAssetPath" />.</summary>
    public string ResolveRelativeTo(string ownerAssetPath, string siblingRelativePath)
    {
        var normalizedSibling = siblingRelativePath.Replace('\\', '/').TrimStart('/');
        if (TrySplitAlias(ownerAssetPath, out var alias, out var rest))
        {
            var dir = Path.GetDirectoryName(rest)?.Replace('\\', '/') ?? "";
            var combined = string.IsNullOrEmpty(dir) ? normalizedSibling : $"{dir}/{normalizedSibling}";
            return $"${alias}/{combined}";
        }
        var localDir = Path.GetDirectoryName(ownerAssetPath.Replace('\\', '/'))?.Replace('\\', '/') ?? "";
        return string.IsNullOrEmpty(localDir) ? normalizedSibling : $"{localDir}/{normalizedSibling}";
    }

    /// <summary>True when the import declaration at <paramref name="importIndex" /> points to an existing folder or <c>.snx.lib</c>.</summary>
    public bool ImportExists(int importIndex) =>
        importIndex >= 0 && importIndex < _imports.Count && _imports[importIndex].Exists;

    /// <summary>Enumerates all assets matching <paramref name="extensions" /> in the level and all imported libraries.</summary>
    public List<string> EnumerateAssets(params string[] extensions)
    {
        var results = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        bool Matches(string path)
        {
            if (extensions.Length == 0) return true;
            foreach (var ext in extensions)
                if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Level-local archive entries
        if (_levelArchive is not null)
        {
            foreach (var e in _levelArchive.Entries)
                if (Matches(e.Path)) results.Add(e.Path);
        }

        // Level-local Assets/ and Prefabs/
        EnumerateDir(_levelFolder, LevelFile.AssetsDirName, null);
        EnumerateDir(_levelFolder, LevelPrefab.PrefabsDirName, null);

        // Imported libraries
        foreach (var src in _imports)
        {
            if (src.Archive is not null)
            {
                foreach (var e in src.Archive.Entries)
                {
                    if (!Matches(e.Path)) continue;
                    results.Add(src.Alias is not null ? $"${src.Alias}/{e.Path}" : e.Path);
                }
            }
            else if (!src.IsPacked && Directory.Exists(src.FullPath))
            {
                foreach (var file in Directory.EnumerateFiles(src.FullPath, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(src.FullPath, file).Replace('\\', '/');
                    if (rel.StartsWith('.') || rel.Contains("/.")) continue;
                    if (!Matches(rel)) continue;
                    results.Add(src.Alias is not null ? $"${src.Alias}/{rel}" : rel);
                }
            }
        }

        return [.. results];

        void EnumerateDir(string root, string sub, string? alias)
        {
            var dir = Path.Combine(root, sub);
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (rel.StartsWith('.') || rel.Contains("/.")) continue;
                if (!Matches(rel)) continue;
                results.Add(alias is not null ? $"${alias}/{rel}" : rel);
            }
        }
    }

    public void Dispose()
    {
        foreach (var src in _imports)
            src.Archive?.Dispose();
        if (_ownsLevelArchive)
            _levelArchive?.Dispose();
    }

    /// <summary>
    ///     Checks <paramref name="assetPath" /> without touching the disk: it is relative, stays inside its folder,
    ///     and any alias it names is declared in <paramref name="imports" />.
    /// </summary>
    public static void ValidateReference(string assetPath, IReadOnlyList<LevelImport> imports)
    {
        var path = assetPath;
        if (TrySplitAlias(assetPath, out var alias, out var rest))
        {
            path = rest;
            var declared = false;
            foreach (var import in imports)
                declared |= string.Equals(import.Alias, alias, StringComparison.Ordinal);
            if (!declared)
                throw new InvalidDataException($"Asset '{assetPath}' names import '${alias}', which the level doesn't declare.");
        }
        LevelFile.ResolveAssetPath(Path.Combine(Path.GetTempPath(), "sundex-level-check"), path);
    }

    /// <summary>Rejects empty import paths and malformed or duplicate aliases.</summary>
    public static void Validate(IReadOnlyList<LevelImport> imports)
    {
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var import in imports)
        {
            if (string.IsNullOrWhiteSpace(import.Path) || import.Path.Contains('\0'))
                throw new InvalidDataException("Import path cannot be empty.");
            if (import.Alias is null) continue;
            if (import.Alias.Length == 0 || !IsAliasText(import.Alias))
                throw new InvalidDataException($"Import alias '{import.Alias}' must be letters, digits, '_' or '-'.");
            if (!aliases.Add(import.Alias))
                throw new InvalidDataException($"Import alias '{import.Alias}' is declared twice.");
        }
    }

    public static bool TrySplitAlias(string assetPath, out string alias, out string rest)
    {
        alias = rest = "";
        if (!assetPath.StartsWith('$')) return false;
        var slash = assetPath.IndexOfAny(['/', '\\']);
        if (slash <= 1 || !IsAliasText(assetPath.AsSpan(1, slash - 1)))
            throw new InvalidDataException($"Asset '{assetPath}' must be written $alias/path.");
        alias = assetPath[1..slash];
        rest = assetPath[(slash + 1)..];
        return true;
    }

    private string FindImportLocation(string importPath, IReadOnlyList<string> searchRoots)
    {
        var normalized = importPath.Replace('\\', '/');
        var isPacked = normalized.EndsWith(PackedLibraryExtension, StringComparison.OrdinalIgnoreCase);
        bool ExistsAt(string p) => isPacked ? File.Exists(p) : Directory.Exists(p);

        var inLevel = Path.GetFullPath(Path.Combine(_levelFolder, normalized));
        if (Path.IsPathRooted(normalized) || ExistsAt(inLevel)) return inLevel;
        foreach (var root in searchRoots)
        {
            var candidate = Path.GetFullPath(Path.Combine(root, normalized));
            if (ExistsAt(candidate)) return candidate;
        }
        return inLevel;
    }

    private static bool IsAliasText(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))
                return false;
        return true;
    }
}
