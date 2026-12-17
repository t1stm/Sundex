using System.Runtime.CompilerServices;
using System.Text.Json;
using Arch.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sundex.ECS;
using Sundex.ECS.Generator;
using Sundex.Editor;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.ECS.Tests;

public sealed class PluginHostAndInspectorEndToEndTests
{
    private const string PluginSourceV1 = """
        using OpenTK.Mathematics;
        using Sundex.ECS;

        namespace DynamicGame;

        [SundexComponent("dyn.trap", DisplayName = "Bear Trap", Category = "Traps", Gizmo = ComponentGizmo.Sphere)]
        public struct BearTrap
        {
            [EditorField(Label = "Damage", Min = 1, Max = 100, Step = 1, Group = "Combat")]
            public float Damage;

            [EditorField(Label = "Trigger Radius", Min = 0.5, Max = 10, Step = 0.25, Group = "Combat", DrivesGizmoRadius = true)]
            public float TriggerRadius;

            [EditorField(Label = "Armed", Group = "State")]
            public bool Armed;

            public BearTrap()
            {
                Damage = 25f;
                TriggerRadius = 2.0f;
                Armed = true;
            }
        }
        """;

    private const string PluginSourceV2 = """
        using OpenTK.Mathematics;
        using Sundex.ECS;

        namespace DynamicGame;

        [SundexComponent("dyn.trap", DisplayName = "Bear Trap", Category = "Traps", Gizmo = ComponentGizmo.Sphere)]
        public struct BearTrap
        {
            [EditorField(Label = "Damage", Min = 1, Max = 100, Step = 1, Group = "Combat")]
            public float Damage;

            [EditorField(Label = "Trigger Radius", Min = 0.5, Max = 10, Step = 0.25, Group = "Combat", DrivesGizmoRadius = true)]
            public float TriggerRadius;

            [EditorField(Label = "Armed", Group = "State")]
            public bool Armed;

            [EditorField(Label = "Bleed Seconds", Min = 0, Max = 30, Step = 0.5, Group = "Combat")]
            public float BleedSeconds;

            public BearTrap()
            {
                Damage = 35f;
                TriggerRadius = 2.5f;
                Armed = true;
                BleedSeconds = 6.0f;
            }
        }
        """;

    [Fact]
    public void EndToEnd_CompileLoadEditUndoRecompileLiveReloadAndUnloadWithoutLeak()
    {
        var workDir = Path.Combine(Path.GetTempPath(), "sundex-ecs-plugin-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var dllPath = Path.Combine(workDir, "DynamicGame.Components.dll");

        try
        {
            // 1. Compile v1 component DLL to disk with Roslyn + ComponentMetadataGenerator
            CompilePluginDll(PluginSourceV1, dllPath, "DynamicGame.Components");
            Assert.True(File.Exists(dllPath));

            using var host = new ComponentPluginHost(registerBuiltIns: true);
            var currentObj = ExerciseV1LoadEditAndUndo(host, dllPath);

            // 3. Recompile v2 DLL directly over the EXACT same dllPath (proving zero file lock!)
            CompilePluginDll(PluginSourceV2, dllPath, "DynamicGame.Components");

            // 4. Reload plugin and verify old collectible AssemblyLoadContext is garbage-collected (no leak!)
            var oldAlcRef = ReloadAndDropLocalRefs(host, dllPath);
            Assert.NotNull(oldAlcRef);

            for (var attempt = 0; attempt < 20 && oldAlcRef.IsAlive; attempt++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            }
            Assert.False(oldAlcRef.IsAlive);

            // 5. Verify new field from v2 is live in ComponentRegistry and attaches to Arch World!
            Assert.True(host.Registry.TryGet("dyn.trap", out var v2Reg));
            Assert.Equal(4, v2Reg.Schema.Fields.Count);
            Assert.Contains(v2Reg.Schema.Fields, f => f.JsonName == "bleedSeconds");

            using var ecsWorld = World.Create();
            var entity = ecsWorld.Create();
            Assert.True(host.Registry.AttachFromJson(ecsWorld, entity, "dyn.trap", currentObj.Components[0].Data));
            var serialized = host.Registry.SerializeFromEntity(ecsWorld, entity, "dyn.trap");
            Assert.NotNull(serialized);
            // Previous edited field preserved, new field gets its v2 default!
            Assert.Equal(4.75f, serialized.Value.GetProperty("triggerRadius").GetSingle(), 3);
            Assert.Equal(6.0f, serialized.Value.GetProperty("bleedSeconds").GetSingle(), 3);
        }
        finally
        {
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static LevelObject ExerciseV1LoadEditAndUndo(ComponentPluginHost host, string dllPath)
    {
        var loaded = host.LoadAssembly(dllPath, watchForChanges: true);
        Assert.Equal(1, loaded.ComponentCount);
        Assert.True(host.Registry.TryGet("dyn.trap", out var v1Reg));
        Assert.Equal(3, v1Reg.Schema.Fields.Count);
        Assert.DoesNotContain(v1Reg.Schema.Fields, f => f.JsonName == "bleedSeconds");

        // 2. Attach component to a LevelObject, edit fields, verify gizmo radius & Undo/Redo
        var currentObj = new LevelObject { Name = "Trap_01" };
        var undo = new UndoStack();

        void ApplyObjEdit(LevelObject next, string desc)
        {
            var before = currentObj;
            currentObj = next;
            undo.Push(new TestObjectUndoCommand(desc, before, next, o => currentObj = o));
        }

        ApplyObjEdit(ComponentInspectorHelper.AddComponent(currentObj, host.Registry, "dyn.trap"), "Add Bear Trap");
        Assert.Single(currentObj.Components);
        Assert.Equal(2.0f, ComponentInspectorHelper.ResolveGizmoRadius(v1Reg.Schema, currentObj.Components[0].Data));

        var edited = ComponentInspectorHelper.UpdateComponentField(
            currentObj, host.Registry, "dyn.trap", ["triggerRadius"], JsonSerializer.SerializeToElement(4.75f));
        ApplyObjEdit(edited, "Edit Trigger Radius");
        Assert.Equal(4.75f, ComponentInspectorHelper.ResolveGizmoRadius(v1Reg.Schema, currentObj.Components[0].Data));

        // Undo reverts field edit; Redo reapplies it
        Assert.True(undo.Undo());
        Assert.Equal(2.0f, ComponentInspectorHelper.ResolveGizmoRadius(v1Reg.Schema, currentObj.Components[0].Data));
        Assert.True(undo.Redo());
        Assert.Equal(4.75f, ComponentInspectorHelper.ResolveGizmoRadius(v1Reg.Schema, currentObj.Components[0].Data));

        return currentObj;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference? ReloadAndDropLocalRefs(ComponentPluginHost host, string dllPath) =>
        host.ReloadAssembly(dllPath);

    private static void CompilePluginDll(string source, string outputDllPath, string assemblyName)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [syntaxTree],
            GeneratorTests.GetMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new ComponentMetadataGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()], parseOptions: parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var genDiags);
        Assert.Empty(genDiags.Where(d => d.Severity == DiagnosticSeverity.Error));

        var pdbPath = Path.ChangeExtension(outputDllPath, ".pdb");
        using var dllStream = File.Create(outputDllPath);
        using var pdbStream = File.Create(pdbPath);
        var emitResult = outputCompilation.Emit(dllStream, pdbStream);
        Assert.True(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics.Select(d => d.ToString())));
    }

    private sealed class TestObjectUndoCommand(
        string description,
        LevelObject before,
        LevelObject after,
        Action<LevelObject> apply) : IUndoCommand
    {
        public string Description { get; } = description;
        public void Undo() => apply(before);
        public void Redo() => apply(after);
    }
}
