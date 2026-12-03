using System.Text;
using System.Text.RegularExpressions;

namespace Sundex.Engine.Renderer.Shaders;

public sealed record SxStreamField(string SlangType, string Name, string FormatName, int Count, int ByteSize);

public sealed record SxStreamDefinition(
    string Name,
    string ArrangementName,
    int ArrangementCode,
    int BlockSize,
    IReadOnlyList<SxStreamField> Fields)
{
    public int RecordSize
    {
        get
        {
            var sum = 0;
            foreach (var f in Fields) sum += f.ByteSize;
            return sum;
        }
    }
}

public static partial class SxStreamGenerator
{
    [GeneratedRegex(@"\[SxStream\s*\(\s*Arrangement\.(AoS|SoA|AoSoA)(?:\s*,\s*(\d+))?\s*\)\]\s*(?:public\s+)?struct\s+(\w+)\s*\{([^}]*)\}", RegexOptions.Singleline)]
    private static partial Regex StreamStructRegex();

    [GeneratedRegex(@"^\s*(?:public\s+)?(\w+)\s+(\w+)\s*;\s*$")]
    private static partial Regex FieldRegex();

    public static IReadOnlyList<SxStreamDefinition> Parse(string slangSource)
    {
        var list = new List<SxStreamDefinition>();
        foreach (Match match in StreamStructRegex().Matches(slangSource))
        {
            var arrName = match.Groups[1].Value;
            var arrCode = arrName switch { "AoS" => 0, "SoA" => 1, _ => 2 };
            var blockSize = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : arrName == "AoSoA" ? 64 : 1;
            var name = match.Groups[3].Value;
            var body = match.Groups[4].Value;

            var fields = new List<SxStreamField>();
            foreach (var rawLine in body.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                var commentIdx = line.IndexOf("//", StringComparison.Ordinal);
                if (commentIdx >= 0) line = line[..commentIdx].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                var fm = FieldRegex().Match(line);
                if (!fm.Success) continue;
                var slangType = fm.Groups[1].Value;
                var fieldName = fm.Groups[2].Value;
                var (fmt, count, byteSize) = MapType(slangType);
                fields.Add(new SxStreamField(slangType, fieldName, fmt, count, byteSize));
            }

            if (fields.Count > 0)
                list.Add(new SxStreamDefinition(name, arrName, arrCode, blockSize, fields));
        }
        return list;
    }

    public static string GenerateSlang(SxStreamDefinition def)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"module sundex_streams_{def.Name};");
        sb.AppendLine("import sundex;");
        sb.AppendLine();
        sb.AppendLine($"public struct {def.Name}Stream");
        sb.AppendLine("{");
        sb.AppendLine("    public uint64_t Address;");
        sb.AppendLine("    public uint Capacity;");
        sb.AppendLine("};");
        sb.AppendLine();
        sb.AppendLine($"public struct {def.Name}");
        sb.AppendLine("{");

        var recSize = def.RecordSize;
        var prefix = 0;
        foreach (var f in def.Fields)
        {
            var pascal = char.ToUpperInvariant(f.Name[0]) + f.Name[1..];
            var off = prefix;
            prefix += f.ByteSize;
            var arrCode = (uint)def.ArrangementCode;
            var blk = Math.Max(1, def.BlockSize);

            // Getter
            sb.AppendLine($"    public static {f.SlangType} get{pascal}({def.Name}Stream s, uint i)");
            sb.AppendLine("    {");
            sb.AppendLine($"        uint b = sxComputeAddress({arrCode}u, {recSize}u, {blk}u, {f.ByteSize}u, {off}u, s.Capacity, i);");
            sb.AppendLine("        uint* p = (uint*)s.Address;");
            sb.AppendLine("        uint w = b >> 2u;");
            var words = f.ByteSize / 4;
            if (f.SlangType.StartsWith("float", StringComparison.Ordinal))
            {
                sb.AppendLine(words switch
                {
                    1 => "        return asfloat(p[w]);",
                    2 => "        return float2(asfloat(p[w]), asfloat(p[w + 1u]));",
                    3 => "        return float3(asfloat(p[w]), asfloat(p[w + 1u]), asfloat(p[w + 2u]));",
                    _ => "        return float4(asfloat(p[w]), asfloat(p[w + 1u]), asfloat(p[w + 2u]), asfloat(p[w + 3u]));"
                });
            }
            else if (f.SlangType.StartsWith("uint", StringComparison.Ordinal))
            {
                sb.AppendLine(words switch
                {
                    1 => "        return p[w];",
                    2 => "        return uint2(p[w], p[w + 1u]);",
                    3 => "        return uint3(p[w], p[w + 1u], p[w + 2u]);",
                    _ => "        return uint4(p[w], p[w + 1u], p[w + 2u], p[w + 3u]);"
                });
            }
            else
            {
                sb.AppendLine(words switch
                {
                    1 => "        return int(p[w]);",
                    2 => "        return int2(int(p[w]), int(p[w + 1u]));",
                    3 => "        return int3(int(p[w]), int(p[w + 1u]), int(p[w + 2u]));",
                    _ => "        return int4(int(p[w]), int(p[w + 1u]), int(p[w + 2u]), int(p[w + 3u]));"
                });
            }
            sb.AppendLine("    }");
            sb.AppendLine();

            // Setter
            sb.AppendLine($"    public static void set{pascal}({def.Name}Stream s, uint i, {f.SlangType} v)");
            sb.AppendLine("    {");
            sb.AppendLine($"        uint b = sxComputeAddress({arrCode}u, {recSize}u, {blk}u, {f.ByteSize}u, {off}u, s.Capacity, i);");
            sb.AppendLine("        uint* p = (uint*)s.Address;");
            sb.AppendLine("        uint w = b >> 2u;");
            if (f.SlangType.StartsWith("float", StringComparison.Ordinal))
            {
                if (words == 1) sb.AppendLine("        p[w] = asuint(v);");
                else
                {
                    string[] comps = ["x", "y", "z", "w"];
                    for (var c = 0; c < words; c++)
                        sb.AppendLine($"        p[w + {(uint)c}u] = asuint(v.{comps[c]});");
                }
            }
            else
            {
                if (words == 1) sb.AppendLine("        p[w] = uint(v);");
                else
                {
                    string[] comps = ["x", "y", "z", "w"];
                    for (var c = 0; c < words; c++)
                        sb.AppendLine($"        p[w + {(uint)c}u] = uint(v.{comps[c]});");
                }
            }
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        sb.AppendLine("};");
        return sb.ToString();
    }

    public static string GenerateCSharp(SxStreamDefinition def, string @namespace = "Sundex.Generated.Streams")
    {
        var sb = new StringBuilder();
        sb.AppendLine("using System.Runtime.InteropServices;");
        sb.AppendLine("using OpenTK.Mathematics;");
        sb.AppendLine("using Sundex.Engine.Renderer;");
        sb.AppendLine("using Sundex.Engine.Renderer.Abstract;");
        sb.AppendLine();
        sb.AppendLine($"namespace {@namespace};");
        sb.AppendLine();
        sb.AppendLine("[StructLayout(LayoutKind.Sequential)]");
        sb.AppendLine($"public struct {def.Name} : IVertexData");
        sb.AppendLine("{");
        foreach (var f in def.Fields)
            sb.AppendLine($"    public {MapCSharpType(f.SlangType)} {char.ToUpperInvariant(f.Name[0]) + f.Name[1..]};");
        sb.AppendLine();
        sb.AppendLine($"    public static VertexArrangement Arrangement => VertexArrangement.{def.ArrangementName};");
        sb.AppendLine($"    public static int BlockSize => {def.BlockSize};");
        sb.AppendLine();
        sb.AppendLine("    public static void DescribeLayout(VertexBufferLayout layout)");
        sb.AppendLine("    {");
        foreach (var f in def.Fields)
            sb.AppendLine($"        layout.Push(VertexFormat.{f.FormatName}, {f.Count}, name: \"{f.Name}\");");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static (string FormatName, int Count, int ByteSize) MapType(string slangType) => slangType switch
    {
        "float" => ("Float", 1, 4),
        "float2" => ("Float", 2, 8),
        "float3" => ("Float", 3, 12),
        "float4" => ("Float", 4, 16),
        "uint" => ("UInt", 1, 4),
        "uint2" => ("UInt", 2, 8),
        "uint3" => ("UInt", 3, 12),
        "uint4" => ("UInt", 4, 16),
        "int" => ("UInt", 1, 4),
        "int2" => ("UInt", 2, 8),
        "int3" => ("UInt", 3, 12),
        "int4" => ("UInt", 4, 16),
        _ => throw new NotSupportedException($"Unsupported [SxStream] field type '{slangType}'.")
    };

    private static string MapCSharpType(string slangType) => slangType switch
    {
        "float" => "float",
        "float2" => "Vector2",
        "float3" => "Vector3",
        "float4" => "Vector4",
        "uint" => "uint",
        "uint2" => "Vector2i",
        "uint3" => "Vector3i",
        "uint4" => "Vector4i",
        "int" => "int",
        "int2" => "Vector2i",
        "int3" => "Vector3i",
        "int4" => "Vector4i",
        _ => throw new NotSupportedException($"Unsupported [SxStream] field type '{slangType}'.")
    };
}
