using Sundex.Cook;

if (args.Length >= 3 && args[0] == "pack-lib")
{
    var quantize = !args.Contains("--float3");
    LibraryPacker.PackLibrary(args[1], args[2], quantize, Console.WriteLine);
    return 0;
}

if (args.Length < 4 || args[0] != "cook")
{
    Console.Error.WriteLine("Usage:");
    Console.Error.WriteLine("  sundex-cook cook mesh <input.gltf|glb> <output.snx.mesh> [--float3]");
    Console.Error.WriteLine("  sundex-cook cook texture <input.png|jpg> <output.ktx2> [--linear] [--normal] [--uncompressed]");
    Console.Error.WriteLine("  sundex-cook cook scene <inputDir> <outputDir> [--float3]");
    Console.Error.WriteLine("  sundex-cook pack-lib <dir> <out.snx.lib> [--float3]");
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
