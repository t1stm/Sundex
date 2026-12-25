# Sundex.Scripting

Node graphs that give the objects of a level behaviour, such as doors that open. An object can have any number of graphs, and objects can share one.

```sh
dotnet add package Sundex.Scripting --prerelease
```

## Running a level

```csharp
var nodes = new NodeRegistry(componentPlugins.Registry);
nodes.Attach(componentPlugins); // Nodes of game assemblies.

using var scripts = new ScriptHost(runtime, nodes, logger);

// Each frame, after the physics:
scripts.Update(dt);

if (scripts.FindInteractable(eyes, direction, out var id, out var hint) && pressedE)
    scripts.Interact(id, feet);
```

Disposing the host puts the level back as it was. Add the player's `KinematicCharacterController` to `LevelPhysics.Characters`, so that doors push it aside or wait for it. For lights that objects carry, call `ComponentLights.Append` from `LevelRuntime.AppendLights`.

## Adding a graph to an object

Graphs are `Graphs/*.snx.graph` files in the level folder. In `level.snx.json`:

```json
"graphs": [{ "graph": "Graphs/door.snx.graph", "variables": { "openAngle": 95 } }]
```

`LevelGraphs.AddBuiltIn` puts the graphs that come with the engine into a level:

- `door.snx.graph` turns the object about its origin with E. Put the origin at the bottom of the hinge and place the door closed. Its variables are `openAngle`, `seconds`, `openSound` and `closeSound`.
- `lantern.snx.graph` switches the lights on the object and under it with E.

## Writing a node

Reference `Sundex.ECS.Generator` as an analyzer and add the attribute to a static method:

```csharp
[SundexNode("forest/warmth", Description = "How warm it is.", Pure = true)]
public static float Warmth(float distance, float radius = 6.5f) => Math.Clamp(1f - distance / radius, 0f, 1f);
```

A method that returns `IEnumerator<float>` goes on over time, and yields how many seconds to wait.

## Files

- `ScriptGraph.cs` holds the saved form of a graph.
- `LevelGraphs.cs` reads and writes the graphs of a level.
- `NodeDefinition.cs` describes a type of node.
- `NodeAttributes.cs` has the attributes that make methods nodes.
- `NodeRegistry.cs` lists the types of nodes.
- `GraphValidator.cs` finds problems in a graph.
- `GraphValue.cs` is a value that travels between nodes.
- `GraphProgram.cs` is a graph made ready to run.
- `GraphInstance.cs` runs a graph for one object.
- `ScriptHost.cs` and `ScriptHost.World.cs` run the graphs of a level.
- `GraphWatch.cs` follows a running graph for an editor.
- `NodeContext.cs` is what a node can reach while it runs.
- `EventNodes.cs` defines the nodes that start a flow.
- `Nodes/` has the other built-in nodes.
- `Graphs/` has the graphs that come with the engine.
