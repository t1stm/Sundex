using System.Text.Json;

namespace Sundex.Editor;

/// <summary>What a crashed session left to recover: where its autosave is, and the level folder or staging folder it belongs to.</summary>
public sealed record RecoveryInfo(string Autosave, string? LevelFolder, string? StagingFolder, string LevelName, DateTime SavedUtc);

/// <summary>The editor's state between sessions in <c>$LOCAL/SundexEditor</c>: recent levels, graphics and control settings and the crash-recovery marker.</summary>
public static class EditorSession
{
    private const int MaxRecent = 10;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>The folder the editor keeps its own files in; <c>SUNDEX_EDITOR_DATA</c> overrides it.</summary>
    public static string DataFolder =>
        Environment.GetEnvironmentVariable("SUNDEX_EDITOR_DATA") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SundexEditor");

    private static string RecentPath => Path.Combine(DataFolder, "recent.json");
    private static string RecoveryPath => Path.Combine(DataFolder, "recovery.json");
    private static string GraphicsPath => Path.Combine(DataFolder, "graphics.json");
    private static string ControlsPath => Path.Combine(DataFolder, "controls.json");
    private static string PersonPath => Path.Combine(DataFolder, "person.json");

    /// <summary>Recently opened or saved level folders, newest first, leaving out ones that no longer exist.</summary>
    public static List<string> LoadRecent()
    {
        var list = Read<List<string>>(RecentPath) ?? [];
        list.RemoveAll(path => !Directory.Exists(path));
        return list;
    }

    public static void AddRecent(string folder)
    {
        var full = Path.GetFullPath(folder);
        var list = Read<List<string>>(RecentPath) ?? [];
        list.RemoveAll(path => string.Equals(path, full, StringComparison.Ordinal));
        list.Insert(0, full);
        if (list.Count > MaxRecent) list.RemoveRange(MaxRecent, list.Count - MaxRecent);
        Write(RecentPath, list);
    }

    /// <summary>The graphics settings the user picked: the choice's name by <see cref="GraphicsOption.Id" />.</summary>
    public static Dictionary<string, string> LoadGraphics() => Read<Dictionary<string, string>>(GraphicsPath) ?? [];

    public static void SaveGraphics(Dictionary<string, string> picks) => Write(GraphicsPath, picks);

    /// <summary>The user's mouse and trackpad control settings.</summary>
    public static EditorControlsSettings LoadControls() => Read<EditorControlsSettings>(ControlsPath) ?? EditorControlsSettings.Default;

    public static void SaveControls(EditorControlsSettings settings) => Write(ControlsPath, settings);

    /// <summary>The name that others see in a shared session, which is the computer user's until it's changed.</summary>
    public static string LoadPersonName() => Read<PersonSettings>(PersonPath)?.Name is { Length: > 0 } name ? name : Environment.UserName;

    public static void SavePersonName(string name) => Write(PersonPath, new PersonSettings(name));

    private sealed record PersonSettings(string Name);

    /// <summary>Where the levels of other people's sessions are kept, each in a folder of its own.</summary>
    public static string SessionsFolder => Path.Combine(DataFolder, "sessions");

    public static RecoveryInfo? LoadRecovery() => Read<RecoveryInfo>(RecoveryPath);

    public static void SaveRecovery(RecoveryInfo info) => Write(RecoveryPath, info);

    public static void ClearRecovery()
    {
        try
        {
            File.Delete(RecoveryPath);
        }
        catch (IOException)
        {
        }
    }

    private static T? Read<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Json) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(value, Json));
        File.Move(tmp, path, overwrite: true);
    }
}
