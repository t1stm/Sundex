using System.Collections.Concurrent;
using Sundex.Engine.Renderer.Shaders;

string? manifestPath = null;
var includeDirs = new List<string>();
string? slangcPath = null;
string? spirvCrossPath = null;
string? spirvValPath = null;
string? streamsOutDir = null;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--manifest" when i + 1 < args.Length:
            manifestPath = args[++i];
            break;
        case "--include" when i + 1 < args.Length:
            includeDirs.Add(args[++i]);
            break;
        case "--slangc" when i + 1 < args.Length:
            slangcPath = args[++i];
            break;
        case "--spirv-cross" when i + 1 < args.Length:
            spirvCrossPath = args[++i];
            break;
        case "--spirv-val" when i + 1 < args.Length:
            spirvValPath = args[++i];
            break;
        case "--streams-out" when i + 1 < args.Length:
            streamsOutDir = args[++i];
            break;
        default:
            Console.Error.WriteLine($"Unknown or incomplete argument: {args[i]}");
            return 2;
    }
}

if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
{
    Console.Error.WriteLine("Missing or nonexistent --manifest file.");
    return 2;
}

var jobs = new List<(string Source, string Output)>();
foreach (var raw in File.ReadAllLines(manifestPath))
{
    var line = raw.Trim();
    if (string.IsNullOrEmpty(line)) continue;
    var sep = line.IndexOf('|');
    if (sep <= 0 || sep == line.Length - 1)
    {
        Console.Error.WriteLine($"Invalid manifest line: {line}");
        return 2;
    }
    jobs.Add((line[..sep], line[(sep + 1)..]));
}

if (jobs.Count == 0) return 0;

(string Slangc, string SpirvCross, string? SpirvVal, string Fingerprint) tools;
try
{
    tools = ShaderBundleCompiler.ResolveTools(new ShaderCompileOptions
    {
        IncludeDirectories = includeDirs,
        SlangcPath = slangcPath,
        SpirvCrossPath = spirvCrossPath,
        SpirvValPath = spirvValPath
    });
}
catch (ShaderCompileException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

var newestIncludeUtc = DateTime.MinValue;
foreach (var dir in includeDirs)
{
    if (!Directory.Exists(dir)) continue;
    foreach (var file in Directory.EnumerateFiles(dir, "*.slang", SearchOption.AllDirectories))
    {
        var t = File.GetLastWriteTimeUtc(file);
        if (t > newestIncludeUtc) newestIncludeUtc = t;
    }
}

var errors = new ConcurrentBag<string>();
Parallel.ForEach(jobs, job =>
{
    try
    {
        var outTime = File.Exists(job.Output) ? File.GetLastWriteTimeUtc(job.Output) : DateTime.MinValue;
        if (outTime != DateTime.MinValue &&
            outTime >= newestIncludeUtc &&
            outTime >= File.GetLastWriteTimeUtc(job.Source) &&
            NewestLocalSlangUtc(Path.GetDirectoryName(job.Source)) <= outTime &&
            ShaderBundle.TryReadToolFingerprint(job.Output) == tools.Fingerprint)
        {
            return;
        }

        var streamDefs = SxStreamGenerator.Parse(File.ReadAllText(job.Source));
        if (!string.IsNullOrWhiteSpace(streamsOutDir) && streamDefs.Count > 0)
        {
            Directory.CreateDirectory(streamsOutDir);
            foreach (var def in streamDefs)
            {
                File.WriteAllText(Path.Combine(streamsOutDir, $"{def.Name}.slang"), SxStreamGenerator.GenerateSlang(def));
                File.WriteAllText(Path.Combine(streamsOutDir, $"{def.Name}.g.cs"), SxStreamGenerator.GenerateCSharp(def));
            }
        }

        var bundle = ShaderBundleCompiler.Compile(
            job.Source,
            tools.Slangc,
            tools.SpirvCross,
            tools.SpirvVal,
            tools.Fingerprint,
            includeDirs);

        var outDir = Path.GetDirectoryName(job.Output);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        var tmp = job.Output + $".tmp.{Environment.CurrentManagedThreadId}";
        using (var fs = File.Create(tmp))
            bundle.Write(fs);
        File.Move(tmp, job.Output, overwrite: true);
    }
    catch (Exception ex)
    {
        errors.Add($"{job.Source}: {ex.Message}");
    }
});

if (errors.IsEmpty) return 0;
foreach (var err in errors) Console.Error.WriteLine(err);
return 1;

static DateTime NewestLocalSlangUtc(string? dir)
{
    if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return DateTime.MinValue;
    var newest = DateTime.MinValue;
    foreach (var file in Directory.EnumerateFiles(dir, "*.slang", SearchOption.TopDirectoryOnly))
    {
        var t = File.GetLastWriteTimeUtc(file);
        if (t > newest) newest = t;
    }
    return newest;
}
