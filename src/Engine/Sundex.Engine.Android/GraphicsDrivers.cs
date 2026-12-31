using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Android.Content;
using Android.Systems;
using Serilog;
using Sundex.Reactive;

namespace Sundex.Engine.Android;

/// <summary>
///     Vulkan drivers that the game can use in place of the phone's own: the archives in the APK's assets under
///     <c>Drivers</c>, in the format that emulators use. They are for Adreno GPUs, need no root, and only this app sees them.
/// </summary>
internal sealed partial class GraphicsDrivers
{
    public const string System = "System";

    private const string Assets = "Drivers";
    private const int NoLazyBinding = 2; // RTLD_NOW
    private const int CustomDriver = 1; // ADRENOTOOLS_DRIVER_CUSTOM

    // What libadrenotools loads next to the driver.
    private static readonly string[] Hooks = ["libhook_impl.so", "libmain_hook.so"];

    private readonly Context _context;
    private readonly string _folder, _picked, _starting, _default;

    public GraphicsDrivers(Context context)
    {
        _context = context;
        _folder = Path.Combine(context.FilesDir!.AbsolutePath, "drivers");
        _picked = Path.Combine(_folder, "picked");
        _starting = Path.Combine(_folder, "starting");
        var canLoad = OperatingSystem.IsAndroidVersionAtLeast(28) && RuntimeInformation.ProcessArchitecture == Architecture.Arm64 &&
                      File.Exists("/dev/kgsl-3d0");
        var others = canLoad ? context.Assets!.List(Assets) ?? [] : [];
        Names = others.Length == 0 ? [] : [System, .. others.Select(name => Path.GetFileNameWithoutExtension(name))];
        // With Qualcomm's driver, the GPU of an Adreno 840 hangs as soon as the system draws with it over the game, and that
        // ends Android's display server.
        _default = Names.Count > 1 && IsAdreno8() ? Names[1] : System;
    }

    /// <summary>The drivers to choose from, the phone's own first. Empty when there's no choice.</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>The driver that the next start uses.</summary>
    public string Picked
    {
        get => File.Exists(_picked) && File.ReadAllText(_picked) is var name && Names.Contains(name) ? name : _default;
        set
        {
            Directory.CreateDirectory(_folder);
            File.WriteAllText(_picked, value);
        }
    }

    /// <summary>Opens the Vulkan loader with the picked driver, or returns 0 for the phone's own.</summary>
    public nint Open(ILogger logger)
    {
        var forced = SundexEnvironment.GraphicsDriver is { } wanted && Names.Contains(wanted) ? wanted : null;
        var name = forced ?? Picked;
        if (name == System) return 0;
        if (forced is null && File.Exists(_starting))
        {
            logger.Warning("The game didn't get to run with the graphics driver {Driver}, so this run uses the phone's own", name);
            Works();
            return 0;
        }

        File.WriteAllText(Path.Combine(Directory.CreateDirectory(_folder).FullName, "starting"), name);
        try
        {
            var (folder, library) = Unpack(name);
            var vulkan = OpenVulkan(NoLazyBinding, CustomDriver, null, _folder, folder, library, null, 0);
            if (vulkan == 0) throw new DllNotFoundException($"libadrenotools can't load {library}");
            logger.Information("Graphics driver: {Driver}, TU_DEBUG={Flags}", name, Os.Getenv("TU_DEBUG"));
            return vulkan;
        }
        catch (Exception exception)
        {
            logger.Error(exception, "The graphics driver {Driver} can't be used", name);
            Works();
            return 0;
        }
    }

    /// <summary>Says that the driver got the game on the screen. Without that, the next start uses the phone's own.</summary>
    public void Works()
    {
        // Without a driver of its own, the app has no such folder, and to delete in it throws.
        if (File.Exists(_starting)) File.Delete(_starting);
    }

    /// <summary>Whether the phone has an Adreno 8xx.</summary>
    public static bool IsAdreno8()
    {
        try
        {
            return File.ReadAllText("/sys/class/kgsl/kgsl-3d0/gpu_model").StartsWith("Adreno8", StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Android loads libraries from the app's own files, but not from inside an archive.
    private (string Folder, string Library) Unpack(string name)
    {
        var folder = Path.Combine(_folder, name) + "/";
        Directory.CreateDirectory(folder);
        using var copy = new MemoryStream();
        using (var asset = _context.Assets!.Open($"{Assets}/{name}.zip")) asset.CopyTo(copy);
        using var archive = new ZipArchive(copy);
        using var meta = JsonDocument.Parse(archive.GetEntry("meta.json")!.Open());
        var library = Path.GetFileName(meta.RootElement.GetProperty("libraryName").GetString()!);
        Extract(archive.GetEntry(library)!, folder);

        using var package = ZipFile.OpenRead(_context.PackageCodePath!);
        foreach (var hook in Hooks) Extract(package.GetEntry($"lib/arm64-v8a/{hook}")!, _folder);
        return (folder, library);
    }

    private static void Extract(ZipArchiveEntry entry, string folder)
    {
        var path = Path.Combine(folder, entry.Name);
        if (File.Exists(path) && new FileInfo(path).Length == entry.Length && File.GetLastWriteTimeUtc(path) >= entry.LastWriteTime.UtcDateTime) return;
        entry.ExtractToFile(path, overwrite: true);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
    }

    [LibraryImport("adrenotools", EntryPoint = "adrenotools_open_libvulkan", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint OpenVulkan(int openFlags, int features, string? temporaryFolder, string hookFolder, string driverFolder,
        string driverName, string? redirectFolder, nint mapping);
}
