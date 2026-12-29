using Sundex.Cook;
using Sundex.Engine.Renderer.Assets;

if (args.Length >= 3 && args[0] == "pack-lib")
{
    var quantize = !args.Contains("--float3");
    LibraryPacker.PackLibrary(args[1], args[2], quantize, Console.WriteLine);
    return 0;
}

if (args.Length >= 2 && args[0] == "bake-hlod")
{
    var maxTris = 2500;
    var maxIdx = Array.IndexOf(args, "--max-tris");
    if (maxIdx >= 0 && maxIdx + 1 < args.Length && int.TryParse(args[maxIdx + 1], out var parsed))
        maxTris = parsed;
    var summary = HlodBaker.BakeLevel(args[1], new HlodBakeOptions { MaxTrianglesPerCell = maxTris }, Console.WriteLine);
    Console.WriteLine($"Baked {summary.CellsBaked} HLOD cells ({summary.TotalSourceTriangles} -> {summary.TotalHlodTriangles} tris, {summary.AtlasFilesWritten} atlases).");
    return 0;
}

if (args.Length >= 2 && args[0] == "lods")
{
    var files = Directory.GetFiles(args[1], "*.snx.mesh", SearchOption.AllDirectories);
    Parallel.ForEach(files, file =>
    {
        var mesh = CookedMesh.Load(file);
        MeshOptimizer.Optimize(mesh);
        mesh.Save(file);
    });
    Console.WriteLine($"Made the levels of detail of {files.Length} meshes again.");
    return 0;
}

if (args.Length >= 2 && args[0] == "remip")
{
    var files = Directory.GetFiles(args[1], "*.ktx2", SearchOption.AllDirectories);
    var updated = 0;
    var skipped = 0;
    Parallel.ForEach(files, file =>
    {
        var ktx = Ktx2Image.Load(file);
        var recooked = TextureCooker.Remip(ktx);
        if (recooked is null)
        {
            Interlocked.Increment(ref skipped);
            return;
        }
        var tmp = file + ".remip.tmp";
        recooked.Save(tmp);
        File.Move(tmp, file, overwrite: true);
        Interlocked.Increment(ref updated);
    });
    Console.WriteLine($"Recooked mips for {updated} of {files.Length} KTX2 textures ({skipped} skipped/unchanged).");
    return 0;
}

if (args.Length < 4 || args[0] != "cook")
{
    Console.Error.WriteLine("Usage:");
    Console.Error.WriteLine("  sundex-cook cook mesh <input.gltf|glb> <output.snx.mesh> [--float3]");
    Console.Error.WriteLine("  sundex-cook cook texture <input.png|jpg> <output.ktx2> [--linear] [--normal] [--uncompressed]");
    Console.Error.WriteLine("  sundex-cook cook scene <inputDir> <outputDir> [--float3]");
    Console.Error.WriteLine("  sundex-cook pack-lib <dir> <out.snx.lib> [--float3]");
    Console.Error.WriteLine("  sundex-cook bake-hlod <levelDir> [--max-tris 2500]");
    Console.Error.WriteLine("  sundex-cook remip <dir>");
    return 1;
}

var kind = args[1];
var input = args[2];
var output = args[3];

switch (kind)
{
    case "mesh":
    {
        var quantize = !args.Contains("--float3");
        var cooked = GltfCooker.Cook(input, quantize);
        cooked.Save(output);
        Console.WriteLine($"Cooked mesh: {input} -> {output} ({cooked.VertexCount} verts, {cooked.Indices.Length / 3} tris, {cooked.Meshlets.Length} meshlets, {cooked.Lods.Length} LODs, mode={cooked.PositionMode})");
        return 0;
    }
    case "texture":
    {
        var srgb = !args.Contains("--linear");
        var isNormal = args.Contains("--normal");
        var comp = args.Contains("--uncompressed") ? TextureCompression.None : TextureCompression.Auto;
        var cooked = TextureCooker.Cook(input, srgb, isNormalMap: isNormal, compression: comp);
        cooked.Save(output);
        Console.WriteLine($"Cooked texture: {input} -> {output} ({cooked.Width}x{cooked.Height}, {cooked.MipLevels.Length} mips, {cooked.Format})");
        return 0;
    }
    case "scene":
    {
        var quantize = !args.Contains("--float3");
        SceneCooker.CookScene(input, output, quantize, Console.WriteLine);
        return 0;
    }
    default:
        Console.Error.WriteLine($"Unknown cook kind: {kind}");
        return 1;
}
