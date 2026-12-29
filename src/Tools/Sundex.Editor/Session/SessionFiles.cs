using System.Security.Cryptography;
using System.Text;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Session;

/// <summary>
///     The files that go with a shared level: its assets, prefabs and what agents built models from, and the libraries it
///     uses. Paths are as a guest has them. Can be used on any thread.
/// </summary>
internal sealed class SessionFiles
{
    public const string LibrariesDirName = "libraries";
    private const long MostBytes = 4L << 30;

    private static readonly string[] Folders = [LevelFile.AssetsDirName, LevelPrefab.PrefabsDirName, ObjectManager.ModelRecipesDirName];

    private static readonly string[] LevelFiles =
        [LevelFile.ManifestFileName, LevelFile.ChunksFileName, LevelFile.ChunksOnTopFileName, LevelFile.GroundFileName, LevelFile.PlotsFileName];

    // Nothing that a computer would run.
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mesh", ".ktx2", ".png", ".jpg", ".jpeg", ".hdr", ".exr", ".json", ".prefab", ".graph", ".mp3", ".ogg", ".wav", ".flac", ".lib"
    };

    private sealed record Entry(string FullPath, SessionFile File, DateTime Changed);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Where the path of an import leads for a guest, inside their copy of the level.</summary>
    public static string PathOf(LevelImport import)
    {
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(import.Path)))[..12];
        return $"{LibrariesDirName}/{name}{(import.Path.EndsWith(LevelAssetResolver.PackedLibraryExtension, StringComparison.OrdinalIgnoreCase) ? LevelAssetResolver.PackedLibraryExtension : "")}";
    }

    /// <summary>
    ///     Looks for files that are new or changed since the last time. Those that somebody is still writing wait for the
    ///     next time. Meshes come last, after the textures that they load.
    /// </summary>
    // ponytail: goes through all files each time, a few milliseconds for thousands. Watch the folders when levels have many more.
    public List<SessionFile> Scan(string root, IReadOnlyList<LevelImport> libraries)
    {
        var changed = new List<SessionFile>();
        foreach (var folder in Folders) ScanFolder(Path.Combine(root, folder), folder);
        foreach (var library in libraries)
        {
            var from = Path.GetFullPath(Path.Combine(root, library.Path));
            if (File.Exists(from)) ScanFile(new FileInfo(from), PathOf(library));
            else ScanFolder(from, PathOf(library));
        }
        return InOrder(changed);

        void ScanFolder(string folder, string path)
        {
            if (!Directory.Exists(folder)) return;
            // Hidden files and links are left out: a link can lead anywhere.
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
                ScanFile(file, $"{path}/{Path.GetRelativePath(folder, file.FullName).Replace('\\', '/')}");
        }

        void ScanFile(FileInfo file, string path)
        {
            if (!Extensions.Contains(file.Extension) || file.Length > MostBytes) return;
            Entry? known;
            lock (_lock) known = _entries.GetValueOrDefault(path);
            if (known is not null && known.File.Size == file.Length && known.Changed == file.LastWriteTimeUtc && known.FullPath == file.FullName) return;
            if (known is not null && DateTime.UtcNow - file.LastWriteTimeUtc is { TotalSeconds: >= 0 and < 1 }) return;
            try
            {
                var entry = new Entry(file.FullName, new SessionFile(path, file.Length, HashOf(file.FullName)), file.LastWriteTimeUtc);
                lock (_lock) _entries[path] = entry;
                if (known?.File != entry.File) changed.Add(entry.File);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Somebody is still writing it.
            }
        }
    }

    public static List<SessionFile> InOrder(IEnumerable<SessionFile> files) =>
        [.. files.OrderBy(f => f.Path.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase)).ThenBy(f => f.Path, StringComparer.Ordinal)];

    public SessionFile[] All
    {
        get
        {
            lock (_lock) return [.. _entries.Values.Select(e => e.File)];
        }
    }

    /// <summary>Where a file of the session is on this computer, or null when it isn't one.</summary>
    public string? Find(string path)
    {
        lock (_lock) return _entries.GetValueOrDefault(path)?.FullPath;
    }

    public bool Has(SessionFile file)
    {
        lock (_lock) return _entries.GetValueOrDefault(file.Path)?.File == file;
    }

    /// <summary>
    ///     Where a file from another computer may go under <paramref name="root" />. Throws
    ///     <see cref="InvalidDataException" /> when it may not go anywhere.
    /// </summary>
    /// <param name="isWholeLevel">Whether the level's own files and its libraries may come too, as they do to a guest.</param>
    public static string Place(string root, SessionFile file, bool isWholeLevel)
    {
        var full = LevelFile.ResolveAssetPath(root, file.Path);
        var path = Path.GetRelativePath(root, full).Replace('\\', '/');
        var top = path.Split('/')[0];
        var isLevelFile = isWholeLevel && LevelFiles.Contains(path);
        if (path != file.Path || file.Size is < 0 or > MostBytes || path.Split('/').Any(part => part.StartsWith('.')) ||
            !isLevelFile && (!Extensions.Contains(Path.GetExtension(path)) ||
                             !(Folders.Contains(top) || isWholeLevel && top is (LibrariesDirName or LevelFile.GraphsDirName)) || top == path))
            throw new InvalidDataException($"'{SessionProtocol.Clean(file.Path, "?", 200)}' isn't a file of a level.");
        // A link on the way could lead out of the folder.
        for (var at = new FileInfo(full).Directory; at is not null && at.FullName.Length > Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).Length; at = at.Parent)
            if (at is { Exists: true, LinkTarget: not null }) throw new InvalidDataException($"'{path}' is behind a link.");
        return full;
    }

    /// <summary>Writes a file from another computer once all of it is there and is what it should be.</summary>
    public async Task WriteAsync(string root, SessionFile file, Stream from, bool isWholeLevel, Action<int>? wrote = null, CancellationToken cancelled = default)
    {
        var full = Place(root, file, isWholeLevel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var part = $"{full}.{Guid.NewGuid():N}.part";
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var to = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[128 << 10];
                long total = 0;
                while (await from.ReadAsync(buffer, cancelled) is > 0 and var read)
                {
                    if ((total += read) > file.Size) throw new InvalidDataException($"'{file.Path}' is bigger than it should be.");
                    hash.AppendData(buffer, 0, read);
                    await to.WriteAsync(buffer.AsMemory(0, read), cancelled);
                    wrote?.Invoke(read);
                }
                if (total != file.Size) throw new IOException($"'{file.Path}' didn't come whole.");
            }
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != file.Hash) throw new InvalidDataException($"'{file.Path}' isn't what it should be.");
            // Known before it's there, so that it doesn't count as changed here.
            lock (_lock) _entries[file.Path] = new Entry(full, file, File.GetLastWriteTimeUtc(part));
            File.Move(part, full, overwrite: true);
        }
        finally
        {
            File.Delete(part);
        }
    }

    /// <summary>Whether a path is one of the level's own files, which say what is in it.</summary>
    public static bool IsOfLevel(string path) => LevelFiles.Contains(path) || path.StartsWith(LevelFile.GraphsDirName + '/', StringComparison.Ordinal);

    /// <summary>Keeps a file that's on this computer already, if it's the same one.</summary>
    public bool TryKeep(string root, SessionFile file)
    {
        var info = new FileInfo(Place(root, file, isWholeLevel: true));
        if (!info.Exists || info.LinkTarget is not null || info.Length != file.Size || HashOf(info.FullName) != file.Hash) return false;
        lock (_lock) _entries[file.Path] = new Entry(info.FullName, file, info.LastWriteTimeUtc);
        return true;
    }

    /// <summary>Adds a file that's kept somewhere else, such as the level itself as it was when a guest came.</summary>
    public static SessionFile Describe(string fullPath, string path) => new(path, new FileInfo(fullPath).Length, HashOf(fullPath));

    private static string HashOf(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
