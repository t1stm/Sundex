using System.Collections.Immutable;
using System.Text.Json;
using Arch.Core;
using Forest.Components;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using OpenTK.Mathematics;
using Sundex.ECS;
using Sundex.ECS.Generator;

namespace Sundex.ECS.Tests;

public sealed class GeneratorTests
{
    [Fact]
    public void ForestComponents_AnalyzerEmitsProviderAndRoundtripsAllFields()
    {
        var registry = new ComponentRegistry();
        var registered = registry.RegisterAssembly(typeof(Campfire).Assembly);
        Assert.Equal(3, registered);

        Assert.True(registry.TryGet("forest.campfire", out var campfireReg));
        Assert.Equal("Campfire", campfireReg.Schema.DisplayName);
        Assert.Equal("Gameplay", campfireReg.Schema.Category);
        Assert.Equal(ComponentGizmo.Sphere, campfireReg.Schema.Gizmo);
        Assert.Equal(5, campfireReg.Schema.Fields.Count);

        var warmthField = Assert.Single(campfireReg.Schema.Fields, f => f.JsonName == "warmthRadius");
        Assert.True(warmthField.DrivesGizmoRadius);
        Assert.Equal(1.0, warmthField.Min);
        Assert.Equal(25.0, warmthField.Max);
        Assert.Equal(0.5, warmthField.Step);

        var colorField = Assert.Single(campfireReg.Schema.Fields, f => f.JsonName == "flameColor");
        Assert.Equal(FieldWidget.Color, colorField.Widget);

        var clipField = Assert.Single(campfireReg.Schema.Fields, f => f.JsonName == "crackleClip");
        Assert.Equal(FieldWidget.AssetPath, clipField.Widget);
        Assert.Equal(".ogg;.wav", clipField.AssetFilter);

        using var world = World.Create();
        var entity = world.Create();

        using var jsonDoc = JsonDocument.Parse("""
        {
          "fuelSeconds": 920.5,
          "warmthRadius": 9.25,
          "isLit": false,
          "flameColor": [0.9, 0.4, 0.1],
          "crackleClip": "$shared/audio/fire.ogg"
        }
        """);

        Assert.True(registry.AttachFromJson(world, entity, "forest.campfire", jsonDoc.RootElement));
        Assert.True(world.Has<Campfire>(entity));
        ref var attached = ref world.Get<Campfire>(entity);
        Assert.Equal(920.5f, attached.FuelSeconds, 3);
        Assert.Equal(9.25f, attached.WarmthRadius, 3);
        Assert.False(attached.IsLit);
        Assert.Equal(new Vector3(0.9f, 0.4f, 0.1f), attached.FlameColor);
        Assert.Equal("$shared/audio/fire.ogg", attached.CrackleClip);

        // Mutate in ECS and serialize back without reflection
        attached.FuelSeconds = 123.5f;
        attached.IsLit = true;
        var serialized = registry.SerializeFromEntity(world, entity, "forest.campfire");
        Assert.NotNull(serialized);
        Assert.Equal(123.5f, serialized.Value.GetProperty("fuelSeconds").GetSingle(), 3);
        Assert.True(serialized.Value.GetProperty("isLit").GetBoolean());

        // Test LootChest with enum, Guid, and nested struct
        var keyGuid = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
        using var chestDoc = JsonDocument.Parse($$"""
        {
          "lootTableId": "ancient_ruins",
          "tier": "Relic",
          "locked": true,
          "keyId": "{{keyGuid}}",
          "interactRadius": 2.5,
          "gold": { "minGold": 250, "maxGold": 900 }
        }
        """);
        Assert.True(registry.AttachFromJson(world, entity, "forest.loot_chest", chestDoc.RootElement));
        var chest = world.Get<LootChest>(entity);
        Assert.Equal("ancient_ruins", chest.LootTableId);
        Assert.Equal(LootTier.Relic, chest.Tier);
        Assert.True(chest.Locked);
        Assert.Equal(keyGuid, chest.KeyId);
        Assert.Equal(2.5f, chest.InteractRadius, 3);
        Assert.Equal(250, chest.Gold.MinGold);
        Assert.Equal(900, chest.Gold.MaxGold);

        var chestOut = registry.SerializeFromEntity(world, entity, "forest.loot_chest");
        Assert.NotNull(chestOut);
        Assert.Equal("Relic", chestOut.Value.GetProperty("tier").GetString());
        Assert.Equal(keyGuid.ToString("D"), chestOut.Value.GetProperty("keyId").GetString());
        Assert.Equal(900, chestOut.Value.GetProperty("gold").GetProperty("maxGold").GetInt32());

        // Remove component cleanly
        Assert.True(registry.RemoveFromEntity(world, entity, "forest.campfire"));
        Assert.False(world.Has<Campfire>(entity));
    }

    [Fact]
    public void Generator_CompilesAllSupportedFieldTypesWithoutErrors()
    {
        const string source = """
            using System;
            using OpenTK.Mathematics;
            using Sundex.ECS;

            namespace SampleGame;

            public enum BehaviorMode { Idle, Patrol, Hunt }

            public struct DamageRange
            {
                public float Min;
                public float Max;
            }

            [SundexComponent("sample.kitchen_sink", DisplayName = "Kitchen Sink", Category = "Test", Gizmo = ComponentGizmo.Sphere)]
            public struct KitchenSink
            {
                [EditorField(Label = "Flag")]
                public bool Flag;

                [EditorField(Min = 0, Max = 100)]
                public int Count;

                [EditorField(DrivesGizmoRadius = true)]
                public float Radius;

                [EditorField]
                public double Precise;

                [EditorField]
                public string Label { get; set; }

                [EditorField]
                public Vector2 Size2;

                [EditorField(Widget = FieldWidget.Color)]
                public Vector3 Color3;

                [EditorField]
                public Vector4 Tint4;

                [EditorField]
                public Guid LinkId;

                [EditorField]
                public BehaviorMode Mode;

                [EditorField]
                public DamageRange Damage;
            }
            """;

        var (genDiagnostics, compDiagnostics, generatedText) = RunGenerator(source);
        Assert.Empty(genDiagnostics);
        Assert.Empty(compDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains("SundexComponentProviderAttribute", generatedText);
        Assert.Contains("\"sample.kitchen_sink\"", generatedText);
        Assert.Contains("WriteTo_SampleGame_KitchenSink", generatedText);
        Assert.Contains("Read_SampleGame_KitchenSink", generatedText);
        Assert.Contains("\"damage\"", generatedText);
    }

    [Fact]
    public void Generator_ReportsSNXECS001_ForClassAndRefStruct()
    {
        const string source = """
            using Sundex.ECS;

            namespace Bad;

            [SundexComponent("bad.class")]
            public class BadClass { public int X; }

            [SundexComponent("bad.refstruct")]
            public ref struct BadRefStruct { public int X; }
            """;

        var (genDiagnostics, _, _) = RunGenerator(source);
        Assert.Equal(2, genDiagnostics.Count(d => d.Id == "SNXECS001"));
    }

    [Fact]
    public void Generator_ReportsSNXECS002_ForDuplicateTypeId()
    {
        const string source = """
            using Sundex.ECS;

            namespace Dup;

            [SundexComponent("dup.id")]
            public struct First { public int A; }

            [SundexComponent("dup.id")]
            public struct Second { public int B; }
            """;

        var (genDiagnostics, _, _) = RunGenerator(source);
        Assert.Contains(genDiagnostics, d => d.Id == "SNXECS002");
    }

    [Fact]
    public void Generator_ReportsSNXECS003_ForUnsupportedEditorFieldType()
    {
        const string source = """
            using System.Collections.Generic;
            using Sundex.ECS;

            namespace BadField;

            [SundexComponent("bad.field")]
            public struct BadComp
            {
                [EditorField]
                public List<int> Items;
            }
            """;

        var (genDiagnostics, _, _) = RunGenerator(source);
        Assert.Contains(genDiagnostics, d => d.Id == "SNXECS003");
    }

    [Fact]
    public void Generator_ReportsSNXECS004_ForNonPublicOrReadOnlyEditorField()
    {
        const string source = """
            using Sundex.ECS;

            namespace BadAccess;

            [SundexComponent("bad.access")]
            public struct BadAccessComp
            {
                [EditorField]
                private float _hidden;

                [EditorField]
                public float ReadOnlyProp { get; }
            }
            """;

        var (genDiagnostics, _, _) = RunGenerator(source);
        Assert.Equal(2, genDiagnostics.Count(d => d.Id == "SNXECS004"));
    }

    [Fact]
    public void Generator_ReportsSNXECS005_And_SNXECS006()
    {
        const string source = """
            using Sundex.ECS;

            namespace BadMeta;

            [SundexComponent("   ")]
            public struct EmptyIdComp { public int X; }

            [SundexComponent("bad.generic")]
            public struct GenericComp<T> { public int X; }
            """;

        var (genDiagnostics, _, _) = RunGenerator(source);
        Assert.Contains(genDiagnostics, d => d.Id == "SNXECS005");
        Assert.Contains(genDiagnostics, d => d.Id == "SNXECS006");
    }

    internal static (ImmutableArray<Diagnostic> GeneratorDiagnostics, ImmutableArray<Diagnostic> CompileDiagnostics, string GeneratedSource)
        RunGenerator(string source, string assemblyName = "TestComponentsAssembly")
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [syntaxTree],
            GetMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new ComponentMetadataGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()], parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var genDiagnostics);
        var result = driver.GetRunResult();
        var generated = string.Join("\n", result.GeneratedTrees.Select(t => t.GetText().ToString()));
        return (genDiagnostics, outputCompilation.GetDiagnostics(), generated);
    }

    internal static List<MetadataReference> GetMetadataReferences()
    {
        var refs = new List<MetadataReference>();
        var trusted = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in trusted)
        {
            if (added.Add(path) && File.Exists(path))
                refs.Add(MetadataReference.CreateFromFile(path));
        }

        foreach (var asm in new[]
        {
            typeof(SundexComponentAttribute).Assembly,
            typeof(World).Assembly,
            typeof(Vector3).Assembly
        })
        {
            if (!string.IsNullOrEmpty(asm.Location) && added.Add(asm.Location))
                refs.Add(MetadataReference.CreateFromFile(asm.Location));
        }

        return refs;
    }
}
