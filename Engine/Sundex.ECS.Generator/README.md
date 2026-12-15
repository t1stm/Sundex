# Sundex.ECS.Generator

A Roslyn incremental source generator that emits component schemas, reflection-free JSON serializers, and Arch world bindings for structs marked with `[SundexComponent]`.

[Sundex.ECS](../Sundex.ECS/README.md) defines the attributes, metadata types, and runtime registry.

## Files

- `ComponentMetadataGenerator.cs` discovers `[SundexComponent]` structs and emits `SundexComponentRegistry.g.cs`.
- `Diagnostics.cs` declares the `SNXECS001`–`SNXECS006` analyzer diagnostics.
- `ComponentEmitter.cs` writes the schema descriptors, JSON readers/writers, and assembly provider attribute.
- `buildTransitive/` exposes MSBuild properties to the generator.
