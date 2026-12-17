using System.Text;

namespace Sundex.Engine.Renderer.Shaders;

public enum ShaderStage : byte
{
    Vertex = 0,
    Fragment = 1,
    Compute = 2,
    Task = 3,
    Mesh = 4
}

public enum ShaderBindingType : byte
{
    UniformBuffer = 0,
    Texture = 1,
    StorageBuffer = 2,
    StorageImage = 3,
    Sampler = 4,
    AccelerationStructure = 5
}

[Flags]
public enum ShaderStageFlags : byte
{
    None = 0,
    Vertex = 1,
    Fragment = 2,
    Compute = 4,
    Task = 8,
    Mesh = 16
}

public enum ShaderScalarType : byte
{
    Float = 0,
    Int = 1,
    UInt = 2,
    Half = 3,
    Bool = 4
}

public sealed record ShaderBindingInfo(
    string Name,
    string GlslName,
    int Set,
    int Binding,
    ShaderBindingType Type,
    ShaderStageFlags Stages,
    int BlockSize);

public sealed record ShaderVertexInputInfo(
    string Name,
    int Location,
    ShaderScalarType ScalarType,
    byte Components,
    byte Columns);

public sealed record ShaderConstantInfo(
    string Name,
    int ConstantId,
    ShaderScalarType ScalarType,
    string GlslMacroName);

public sealed class ShaderReflection(
    IReadOnlyList<ShaderBindingInfo> bindings,
    IReadOnlyList<ShaderVertexInputInfo> vertexInputs,
    string vertexInputStructName,
    IReadOnlyList<ShaderConstantInfo> constants)
{
    public static ShaderReflection Empty { get; } = new([], [], string.Empty, []);

    public IReadOnlyList<ShaderBindingInfo> Bindings { get; } = bindings;
    public IReadOnlyList<ShaderVertexInputInfo> VertexInputs { get; } = vertexInputs;
    public string VertexInputStructName { get; } = vertexInputStructName;
    public IReadOnlyList<ShaderConstantInfo> Constants { get; } = constants;

    public bool TryGetBinding(int binding, out ShaderBindingInfo info) =>
        TryGetBinding(0, binding, out info);

    public bool TryGetBinding(int set, int binding, out ShaderBindingInfo info)
    {
        foreach (var entry in Bindings)
        {
            if (entry.Set != set || entry.Binding != binding) continue;
            info = entry;
            return true;
        }

        info = null!;
        return false;
    }
}

public sealed record ShaderEntryPoint(
    string Name,
    ShaderStage Stage,
    byte[] Spirv,
    byte[] PulledSpirv,
    string GlslDesktop,
    string GlslEs);

public sealed class ShaderBundle(
    string toolFingerprint,
    ShaderReflection reflection,
    IReadOnlyList<ShaderEntryPoint> entryPoints)
{
    private const uint Magic = 0x48535853; // "SXSH" little-endian
    private const int FormatVersion = 1;

    public static ShaderBundle Empty { get; } = new(string.Empty, ShaderReflection.Empty, []);

    public string ToolFingerprint { get; } = toolFingerprint;
    public ShaderReflection Reflection { get; } = reflection;
    public IReadOnlyList<ShaderEntryPoint> EntryPoints { get; } = entryPoints;

    public ShaderEntryPoint? FindEntryPoint(ShaderStage stage)
    {
        foreach (var entry in EntryPoints)
            if (entry.Stage == stage)
                return entry;
        return null;
    }

    public void Write(Stream stream)
    {
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write(ToolFingerprint);

        writer.Write(Reflection.VertexInputStructName);
        writer.Write(Reflection.Bindings.Count);
        foreach (var binding in Reflection.Bindings)
        {
            writer.Write(binding.Name);
            writer.Write(binding.GlslName);
            writer.Write(binding.Set);
            writer.Write(binding.Binding);
            writer.Write((byte)binding.Type);
            writer.Write((byte)binding.Stages);
            writer.Write(binding.BlockSize);
        }

        writer.Write(Reflection.VertexInputs.Count);
        foreach (var input in Reflection.VertexInputs)
        {
            writer.Write(input.Name);
            writer.Write(input.Location);
            writer.Write((byte)input.ScalarType);
            writer.Write(input.Components);
            writer.Write(input.Columns);
        }

        writer.Write(Reflection.Constants.Count);
        foreach (var constant in Reflection.Constants)
        {
            writer.Write(constant.Name);
            writer.Write(constant.ConstantId);
            writer.Write((byte)constant.ScalarType);
            writer.Write(constant.GlslMacroName);
        }

        writer.Write(EntryPoints.Count);
        foreach (var entry in EntryPoints)
        {
            writer.Write(entry.Name);
            writer.Write((byte)entry.Stage);
            WriteBytes(writer, entry.Spirv);
            WriteBytes(writer, entry.PulledSpirv);
            writer.Write(entry.GlslDesktop);
            writer.Write(entry.GlslEs);
        }
    }

    public static ShaderBundle Read(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt32() != Magic)
            throw new InvalidDataException("Invalid shader bundle magic.");
        var version = reader.ReadInt32();
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported shader bundle version {version}.");

        var fingerprint = reader.ReadString();
        var inputStructName = reader.ReadString();

        var bindingCount = reader.ReadInt32();
        var bindings = new ShaderBindingInfo[bindingCount];
        for (var i = 0; i < bindingCount; i++)
        {
            bindings[i] = new ShaderBindingInfo(
                reader.ReadString(),
                reader.ReadString(),
                reader.ReadInt32(),
                reader.ReadInt32(),
                (ShaderBindingType)reader.ReadByte(),
                (ShaderStageFlags)reader.ReadByte(),
                reader.ReadInt32());
        }

        var inputCount = reader.ReadInt32();
        var inputs = new ShaderVertexInputInfo[inputCount];
        for (var i = 0; i < inputCount; i++)
        {
            inputs[i] = new ShaderVertexInputInfo(
                reader.ReadString(),
                reader.ReadInt32(),
                (ShaderScalarType)reader.ReadByte(),
                reader.ReadByte(),
                reader.ReadByte());
        }

        var constantCount = reader.ReadInt32();
        var constants = new ShaderConstantInfo[constantCount];
        for (var i = 0; i < constantCount; i++)
        {
            constants[i] = new ShaderConstantInfo(
                reader.ReadString(),
                reader.ReadInt32(),
                (ShaderScalarType)reader.ReadByte(),
                reader.ReadString());
        }

        var entryCount = reader.ReadInt32();
        var entries = new ShaderEntryPoint[entryCount];
        for (var i = 0; i < entryCount; i++)
        {
            entries[i] = new ShaderEntryPoint(
                reader.ReadString(),
                (ShaderStage)reader.ReadByte(),
                ReadBytes(reader),
                ReadBytes(reader),
                reader.ReadString(),
                reader.ReadString());
        }

        return new ShaderBundle(fingerprint, new ShaderReflection(bindings, inputs, inputStructName, constants), entries);
    }

    public static string? TryReadToolFingerprint(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            if (reader.ReadUInt32() != Magic) return null;
            return reader.ReadInt32() != FormatVersion ? null : reader.ReadString();
        }
        catch
        {
            return null;
        }
    }

    private static void WriteBytes(BinaryWriter writer, byte[] bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static byte[] ReadBytes(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        return length == 0 ? [] : reader.ReadBytes(length);
    }
}
