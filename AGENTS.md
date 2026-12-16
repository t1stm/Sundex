# Sundex

## Writing docs

This applies to READMEs and BUILDING.md. Docs say what a thing is and how to run or use it. The code shows how it works.

- Open with one or two sentences on what the project is.
- Give the prerequisites and the commands that build or run it.
- List files and folders with one short clause each that names their role, such as "`GameState.cs` holds the game's state." Don't describe what the code inside does.
- Add a detail only when a reader needs it and can't find it in the code, such as an attribute that registers assets or a platform-specific build step.
- Leave out reasons and justifications, step-by-step API walkthroughs, edge cases and failure behavior, and build plumbing. Also leave out sizes, versions and settings that the code holds, and test results.
- Describe a feature as a capability, not as a demo. Write "Debug builds reload stylesheets automatically", not "save this file while the game runs and watch the overlay change".
- Use a short placeholder for a path rather than describing it in prose, such as `$LOCAL/FlyingMoai/best.txt`.
- Link to other docs instead of repeating them.

## C# syntax

This applies to all C# code, tests included.

- Import a namespace with `using` at the top of the file and refer to its types by their short name. Don't write a type's full namespace in the code. If the short name clashes with another type or with a member, add an alias, such as `using Image = SixLabors.ImageSharp.Image;`.

  ```csharp
  // Wrong
  var walker = new Sundex.Physics.KinematicCharacterController(physics, position);

  // Right
  using Sundex.Physics;

  var walker = new KinematicCharacterController(physics, position);
  ```


## Runnning the Editor headlessly under Linux

When you need to make a screenshot to verify something was implemented correctly, use the .agents/skills/sundex-headless/SKILL.md
