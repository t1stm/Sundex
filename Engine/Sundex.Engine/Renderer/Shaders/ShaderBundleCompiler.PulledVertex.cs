namespace Sundex.Engine.Renderer.Shaders;

public static partial class ShaderBundleCompiler
{
    private static string BuildPulledShaderSource(string fullSource, string entryName, ParsedSlangReflection parsed)
    {
        var sb = new System.Text.StringBuilder();
        var escaped = fullSource.Replace('\\', '/');
        sb.AppendLine($"#include \"{escaped}\"");
        sb.AppendLine("import sundex;");
        sb.AppendLine();
        sb.AppendLine("struct SxPullPushConstants { SxPullStream Streams[8]; };");
        sb.AppendLine("[[vk::push_constant]] ConstantBuffer<SxPullPushConstants> SxPull;");
        sb.AppendLine();

        var locs = new SortedSet<int>();
        foreach (var vi in parsed.VertexInputs)
        {
            for (var c = 0; c < Math.Max((byte)1, vi.Columns); c++)
                locs.Add(vi.Location + c);
        }

        foreach (var loc in locs)
        {
            var baseId = 1000 + loc * 4;
            sb.AppendLine($"[vk::constant_id({baseId + 0})] const uint sxStream_{loc} = 0;");
            sb.AppendLine($"[vk::constant_id({baseId + 1})] const uint sxFmt_{loc} = 0;");
            sb.AppendLine($"[vk::constant_id({baseId + 2})] const uint sxOff_{loc} = 0;");
            sb.AppendLine($"[vk::constant_id({baseId + 3})] const uint sxAttrSz_{loc} = 0;");
        }

        for (var s = 0; s < 8; s++)
        {
            var baseId = 1100 + s * 5;
            sb.AppendLine($"[vk::constant_id({baseId + 0})] const uint sxArr_{s} = 0;");
            sb.AppendLine($"[vk::constant_id({baseId + 1})] const uint sxStride_{s} = 0;");
            sb.AppendLine($"[vk::constant_id({baseId + 2})] const uint sxBlock_{s} = 1;");
            sb.AppendLine($"[vk::constant_id({baseId + 3})] const uint sxInst_{s} = 0;");
            sb.AppendLine($"[vk::constant_id({baseId + 4})] const uint sxDiv_{s} = 1;");
        }

        EmitStreamGetter(sb, "sxArrAt", "sxArr", 0);
        EmitStreamGetter(sb, "sxStrideAt", "sxStride", 0);
        EmitStreamGetter(sb, "sxBlockAt", "sxBlock", 1);
        EmitStreamGetter(sb, "sxInstAt", "sxInst", 0);
        EmitStreamGetter(sb, "sxDivAt", "sxDiv", 1);

        sb.AppendLine();
        sb.AppendLine("[shader(\"vertex\")]");
        sb.AppendLine($"{parsed.VertexReturnTypeName} {entryName}Pulled(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID)");
        sb.AppendLine("{");
        sb.AppendLine($"    {parsed.VertexInputStructName} input;");
        foreach (var (name, location, scalarType, components, columns) in parsed.VertexInputs)
        {
            var fn = LoadFuncName(scalarType, components);
            if (columns <= 1)
            {
                sb.AppendLine($"    input.{name} = {fn}({LoadArgs(location)});");
                continue;
            }

            var cols = new List<string>(columns);
            for (var c = 0; c < columns; c++)
                cols.Add($"{fn}({LoadArgs(location + c)})");
            var scalar = scalarType switch
            {
                ShaderScalarType.Int => "int",
                ShaderScalarType.UInt => "uint",
                _ => "float"
            };
            sb.AppendLine($"    input.{name} = {scalar}{columns}x{components}({string.Join(", ", cols)});");
        }
        sb.AppendLine($"    return {entryName}(input);");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void EmitStreamGetter(System.Text.StringBuilder sb, string fnName, string prefix, uint fallback)
    {
        sb.AppendLine($"uint {fnName}(uint s)");
        sb.AppendLine("{");
        for (var s = 0; s < 8; s++)
            sb.AppendLine($"    if (s == {s}u) return {prefix}_{s};");
        sb.AppendLine($"    return {fallback}u;");
        sb.AppendLine("}");
    }

    private static string LoadArgs(int loc) =>
        $"SxPull.Streams[sxStream_{loc}], sxFmt_{loc}, sxOff_{loc}, sxArrAt(sxStream_{loc}), sxStrideAt(sxStream_{loc}), sxBlockAt(sxStream_{loc}), sxAttrSz_{loc}, sxInstAt(sxStream_{loc}), sxDivAt(sxStream_{loc}), vertexId, instanceId";

    private static string LoadFuncName(ShaderScalarType scalar, byte components)
    {
        var prefix = scalar switch
        {
            ShaderScalarType.Int => "sxLoadInt",
            ShaderScalarType.UInt => "sxLoadUInt",
            _ => "sxLoadFloat"
        };
        return components <= 1 ? prefix : $"{prefix}{components}";
    }
}
