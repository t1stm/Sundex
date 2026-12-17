# Sundex.ECS

Opt-in archetype ECS for Sundex built on [Arch](https://github.com/genaray/Arch), with standard engine components, level bridging, system scheduling, and collectible component plugin loading.

```sh
dotnet add package Sundex.ECS --prerelease
```

Decorate value-type structs with `[SundexComponent]` and `[EditorField]` to generate schemas and reflection-free JSON serializers through [Sundex.ECS.Generator](../Sundex.ECS.Generator/README.md).

## Files

- `Components/` holds the standard engine struct components.
- `Metadata/` holds authoring attributes, schema descriptors, and `ComponentRegistry`.
- `Bridge/` holds `LevelEcsBridge`, `RenderMeshHandleTable`, sync systems, and `SystemScheduler`.
- `Plugins/` holds `ComponentPluginHost` for shadow-copied, collectible hot-reloadable game component assemblies.
