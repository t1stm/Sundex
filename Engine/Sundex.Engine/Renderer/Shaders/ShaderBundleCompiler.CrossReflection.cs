using System.Text.Json;

namespace Sundex.Engine.Renderer.Shaders;

public static partial class ShaderBundleCompiler
{
    private sealed record CrossBinding(string Name, int Set, int Binding, int BlockSize);

    private sealed record CrossReflection(
        List<CrossBinding> Ubos,
        List<CrossBinding> Textures,
        List<CrossBinding> Ssbos,
        List<CrossBinding> Images,
        List<CrossBinding> AccelerationStructures,
        List<int> InputLocations,
        List<int> OutputLocations);

    private static CrossReflection ParseCrossReflection(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var ubos = ReadCrossBindings(root, "ubos", hasSize: true);
        var textures = ReadCrossBindings(root, "textures", hasSize: false);
        var ssbos = ReadCrossBindings(root, "ssbos", hasSize: false);
        var images = ReadCrossBindings(root, "images", hasSize: false);
        var accelStructs = ReadCrossBindings(root, "acceleration_structures", hasSize: false);
        var inputs = ReadCrossLocations(root, "inputs");
        var outputs = ReadCrossLocations(root, "outputs");
        return new CrossReflection(ubos, textures, ssbos, images, accelStructs, inputs, outputs);
    }

    private static List<CrossBinding> ReadCrossBindings(JsonElement root, string prop, bool hasSize)
    {
        var list = new List<CrossBinding>();
        if (!root.TryGetProperty(prop, out var arr)) return list;
        foreach (var item in arr.EnumerateArray())
        {
            var name = item.GetProperty("name").GetString() ?? "";
            var set = item.TryGetProperty("set", out var s) ? s.GetInt32() : 0;
            var binding = item.GetProperty("binding").GetInt32();
            var size = hasSize && item.TryGetProperty("block_size", out var bs) ? bs.GetInt32() : 0;
            list.Add(new CrossBinding(name, set, binding, size));
        }
        return list;
    }

    private static void MergeCrossBindings(
        Dictionary<(int Set, int Binding), MutableBinding> bindingsByKey,
        List<CrossBinding> found,
        ShaderBindingType type,
        ShaderStageFlags stage)
    {
        foreach (var binding in found)
        {
            var key = (binding.Set, binding.Binding);
            if (!bindingsByKey.TryGetValue(key, out var mb))
            {
                mb = new MutableBinding(binding.Name, binding.Name, binding.Set, binding.Binding, type);
                bindingsByKey[key] = mb;
            }

            mb.GlslName = binding.Name;
            mb.Stages |= stage;
            if (binding.BlockSize > mb.BlockSize) mb.BlockSize = binding.BlockSize;
        }
    }

    private static List<int> ReadCrossLocations(JsonElement root, string prop)
    {
        var list = new List<int>();
        if (!root.TryGetProperty(prop, out var arr)) return list;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.TryGetProperty("location", out var loc))
                list.Add(loc.GetInt32());
        }
        return list;
    }
}
