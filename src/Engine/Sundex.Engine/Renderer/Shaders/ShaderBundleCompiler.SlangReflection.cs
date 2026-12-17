using System.Text.Json;

namespace Sundex.Engine.Renderer.Shaders;

public static partial class ShaderBundleCompiler
{
    private sealed class MutableBinding(string name, string glslName, int set, int binding, ShaderBindingType type)
    {
        public string Name { get; } = name;
        public string GlslName { get; set; } = glslName;
        public int Set { get; } = set;
        public int Binding { get; } = binding;
        public ShaderBindingType Type { get; } = type;
        public ShaderStageFlags Stages { get; set; }
        public int BlockSize { get; set; }
    }

    private sealed record ParsedSlangReflection(
        List<(string Name, ShaderStage Stage)> EntryPoints,
        List<MutableBinding> Bindings,
        List<ShaderVertexInputInfo> VertexInputs,
        string VertexInputStructName,
        string VertexReturnTypeName,
        bool HasUserPushConstants,
        List<ShaderConstantInfo> Constants);

    private static ParsedSlangReflection ParseSlangReflection(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var entryPoints = new List<(string Name, ShaderStage Stage)>();
        var vertexInputs = new List<ShaderVertexInputInfo>();
        var inputStructName = string.Empty;
        var returnTypeName = string.Empty;

        if (root.TryGetProperty("entryPoints", out var eps))
        {
            foreach (var ep in eps.EnumerateArray())
            {
                var name = ep.GetProperty("name").GetString() ?? "";
                var stageStr = ep.GetProperty("stage").GetString() ?? "";
                var stage = stageStr switch
                {
                    "vertex" => ShaderStage.Vertex,
                    "fragment" => ShaderStage.Fragment,
                    "compute" => ShaderStage.Compute,
                    "amplification" => ShaderStage.Task,
                    "mesh" => ShaderStage.Mesh,
                    _ => throw new ShaderCompileException($"Unsupported shader stage '{stageStr}' on {name}.")
                };
                entryPoints.Add((name, stage));

                if (stage == ShaderStage.Vertex)
                    ParseVertexSignature(ep, vertexInputs, ref inputStructName, ref returnTypeName);
            }
        }

        var bindings = new List<MutableBinding>();
        var constants = new List<ShaderConstantInfo>();
        var hasUserPushConstants = root.TryGetProperty("parameters", out var parameters) &&
                                   ParseParameters(parameters, bindings, constants);

        return new ParsedSlangReflection(entryPoints, bindings, vertexInputs, inputStructName, returnTypeName, hasUserPushConstants, constants);
    }

    /// <summary>Reads a vertex entry point's return struct name and its varying inputs.</summary>
    private static void ParseVertexSignature(
        JsonElement entryPoint,
        List<ShaderVertexInputInfo> vertexInputs,
        ref string inputStructName,
        ref string returnTypeName)
    {
        if (entryPoint.TryGetProperty("result", out var res) &&
            res.TryGetProperty("type", out var resType) &&
            resType.TryGetProperty("kind", out var rk) &&
            rk.GetString() == "struct")
        {
            returnTypeName = resType.TryGetProperty("name", out var rn) ? rn.GetString() ?? "" : "";
        }

        if (!entryPoint.TryGetProperty("parameters", out var epParams)) return;
        foreach (var p in epParams.EnumerateArray())
        {
            if (!p.TryGetProperty("type", out var pType)) continue;
            var kind = pType.TryGetProperty("kind", out var k) ? k.GetString() : null;
            if (kind != "struct")
            {
                if (!TryGetLocation(p, out var location)) continue;
                var pName = p.GetProperty("name").GetString() ?? "";
                var (scalar, comps, cols) = ParseTypeShape(pType);
                vertexInputs.Add(new ShaderVertexInputInfo(pName, location, scalar, comps, cols));
                continue;
            }

            inputStructName = pType.TryGetProperty("name", out var sn) ? sn.GetString() ?? "" : "";
            if (!pType.TryGetProperty("fields", out var fields)) continue;
            foreach (var field in fields.EnumerateArray())
            {
                if (!TryGetLocation(field, out var location)) continue;
                var fieldName = field.GetProperty("name").GetString() ?? "";
                var (scalar, comps, cols) = ParseTypeShape(field.GetProperty("type"));
                vertexInputs.Add(new ShaderVertexInputInfo(fieldName, location, scalar, comps, cols));
            }
        }
    }

    /// <summary>Collects descriptor bindings and specialization constants. Returns whether the shader declares push constants.</summary>
    private static bool ParseParameters(
        JsonElement parameters,
        List<MutableBinding> bindings,
        List<ShaderConstantInfo> constants)
    {
        var hasUserPushConstants = false;
        foreach (var param in parameters.EnumerateArray())
        {
            var name = param.GetProperty("name").GetString() ?? "";
            if (!param.TryGetProperty("binding", out var binding)) continue;

            switch (binding.GetProperty("kind").GetString())
            {
                case "pushConstantBuffer":
                    hasUserPushConstants = true;
                    break;
                case "descriptorTableSlot":
                {
                    var index = binding.GetProperty("index").GetInt32();
                    var space = binding.TryGetProperty("space", out var sp) ? sp.GetInt32() : 0;
                    var pType = param.GetProperty("type");
                    var bType = pType.GetProperty("kind").GetString() switch
                    {
                        "constantBuffer" => ShaderBindingType.UniformBuffer,
                        "resource" => ClassifyResourceType(pType),
                        "samplerState" => ShaderBindingType.Sampler,
                        "accelerationStructure" => ShaderBindingType.AccelerationStructure,
                        _ => ShaderBindingType.UniformBuffer
                    };
                    bindings.Add(new MutableBinding(name, name, space, index, bType));
                    break;
                }
                case "specializationConstant":
                {
                    var id = binding.TryGetProperty("index", out var idxProp)
                        ? idxProp.GetInt32()
                        : binding.GetProperty("id").GetInt32();
                    var (scalar, _, _) = ParseTypeShape(param.GetProperty("type"));
                    constants.Add(new ShaderConstantInfo(name, id, scalar, $"SPIRV_CROSS_CONSTANT_ID_{id}"));
                    break;
                }
            }
        }

        return hasUserPushConstants;
    }

    private static ShaderBindingType ClassifyResourceType(JsonElement type)
    {
        var access = type.TryGetProperty("access", out var acc) ? acc.GetString() : null;
        var baseShape = type.TryGetProperty("baseShape", out var shape) ? shape.GetString() : null;
        if (baseShape == "accelerationStructure")
            return ShaderBindingType.AccelerationStructure;
        if (baseShape is "structuredBuffer" or "byteAddressBuffer")
            return ShaderBindingType.StorageBuffer;
        return access is "readWrite" or "write" ? ShaderBindingType.StorageImage : ShaderBindingType.Texture;
    }

    private static bool TryGetLocation(JsonElement element, out int location)
    {
        location = -1;
        if (!element.TryGetProperty("binding", out var b)) return false;
        if (!b.TryGetProperty("kind", out var k) || k.GetString() != "varyingInput" ||
            !b.TryGetProperty("index", out var idx))
            return false;

        location = idx.GetInt32();
        return true;
    }

    private static (ShaderScalarType Scalar, byte Components, byte Columns) ParseTypeShape(JsonElement type)
    {
        var kind = type.TryGetProperty("kind", out var k) ? k.GetString() : null;
        return kind switch
        {
            "scalar" => (ParseScalar(type.GetProperty("scalarType").GetString()), 1, 1),
            "vector" => (ParseScalar(type.GetProperty("elementType").GetProperty("scalarType").GetString()),
                (byte)type.GetProperty("elementCount").GetInt32(), 1),
            "matrix" => (ParseScalar(type.GetProperty("elementType").GetProperty("scalarType").GetString()),
                (byte)type.GetProperty("columnCount").GetInt32(),
                (byte)type.GetProperty("rowCount").GetInt32()),
            _ => (ShaderScalarType.Float, 1, 1)
        };
    }

    private static ShaderScalarType ParseScalar(string? s) => s switch
    {
        "float32" => ShaderScalarType.Float,
        "float16" => ShaderScalarType.Half,
        "int32" => ShaderScalarType.Int,
        "uint32" => ShaderScalarType.UInt,
        "bool" => ShaderScalarType.Bool,
        _ => ShaderScalarType.Float
    };
}
