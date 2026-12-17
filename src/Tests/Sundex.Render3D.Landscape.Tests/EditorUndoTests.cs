using OpenTK.Mathematics;
using Sundex.Editor;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

public sealed class EditorUndoTests
{
    [Fact]
    public void SliderDrag_IsOneUndoStep_AndReleasingStartsANewOne()
    {
        var level = new Level();
        var undo = new UndoStack();
        var original = level.Materials[SurfaceMaterialTable.BuiltInDirt]!;

        // One drag: 60 slider moves while the button is held.
        var current = original;
        for (var i = 1; i <= 60; i++)
            current = Edit(level, undo, current, current with { Roughness = 0.5f + i * 0.005f });
        Assert.Equal(1, undo.Count);

        undo.EndGesture();
        Edit(level, undo, current, current with { Grass = 0.3f });
        Assert.Equal(2, undo.Count);

        undo.Undo();
        Assert.Equal(current, level.Materials[original.Id]);
        undo.Undo();
        Assert.Equal(original, level.Materials[original.Id]);
        undo.Redo();
        Assert.Equal(0.8f, level.Materials[original.Id]!.Roughness, 4);
    }

    [Fact]
    public void DirtyState_FollowsSavesUndoAndMerges()
    {
        var level = new Level();
        var undo = new UndoStack(maxDepth: 3);
        var mat = level.Materials[SurfaceMaterialTable.BuiltInGrass]!;

        mat = Edit(level, undo, mat, mat with { Roughness = 0.4f });
        undo.MarkSaved();
        Assert.False(undo.IsDirty);

        // Saving ends the drag, so the next move is a step of its own that undo can take back to the saved state.
        mat = Edit(level, undo, mat, mat with { Roughness = 0.45f });
        Assert.Equal(2, undo.Count);
        Assert.True(undo.IsDirty);
        undo.Undo();
        Assert.False(undo.IsDirty);

        undo.Clear();
        undo.EndGesture();
        mat = Edit(level, undo, mat, mat with { Grass = 0.1f });
        undo.EndGesture();
        undo.MarkSaved();
        undo.Undo();
        Assert.True(undo.IsDirty);
        undo.Redo();
        Assert.False(undo.IsDirty);

        // Undoing past the save and editing again makes the saved state unreachable.
        undo.Undo();
        Edit(level, undo, mat, mat with { Trees = 0.9f });
        undo.EndGesture();
        Assert.True(undo.IsDirty);
        undo.Undo();
        Assert.True(undo.IsDirty);
    }

    [Fact]
    public void Trimming_OldestStep_ForgetsASaveThatOnlyItReached()
    {
        var level = new Level();
        var undo = new UndoStack(maxDepth: 2);
        undo.MarkSaved();
        for (var i = 0; i < 3; i++)
        {
            var mat = level.Materials[SurfaceMaterialTable.BuiltInStone]!;
            Edit(level, undo, mat, mat with { Roughness = 0.1f * (i + 1) });
            undo.EndGesture();
        }
        Assert.Equal(2, undo.Count);
        while (undo.Undo()) { }
        Assert.True(undo.IsDirty);
    }

    [Fact]
    public void EnvironmentEdits_MergeAcrossTimeAndSeason()
    {
        var level = new Level();
        var undo = new UndoStack();
        var before = level.Environment;
        // EnvironmentEditCommand needs a LevelRuntime only to apply; recording and merging don't touch it.
        undo.Push(new EnvironmentEditCommand(null!, before, before with { Time = 9f }, () => { }));
        undo.Push(new EnvironmentEditCommand(null!, before with { Time = 9f }, before with { Time = 9f, Season = 1f }, () => { }));
        Assert.Equal(1, undo.Count);
        undo.EndGesture();
        undo.Push(new EnvironmentEditCommand(null!, before, before with { Time = 3f }, () => { }));
        Assert.Equal(2, undo.Count);
    }

    private static SurfaceMaterial Edit(Level level, UndoStack undo, SurfaceMaterial before, SurfaceMaterial after)
    {
        level.Materials.Set(after);
        undo.Push(new MaterialEditCommand(level, before, after, () => { }));
        return after;
    }

    [Fact]
    public void ObjectChange_KeepsVectorScale()
    {
        var obj = new LevelObject { Scale = new Vector3(2f, 3f, 4f) };
        Assert.Equal(Matrix4.CreateScale(2f, 3f, 4f), obj.BuildWorldMatrix());
    }

    [Fact]
    public void SpawnEditCommand_UndoRedo_AndMerge_WorkCorrectly()
    {
        var level = new Level();
        var undo = new UndoStack();
        var orig = level.Spawns[0];
        var mid = orig with { Position = new Vector2(10f, 20f) };
        var end = orig with { Position = new Vector2(30f, 40f) };

        level.Spawns[0] = mid;
        undo.Push(new SpawnEditCommand(level, orig, mid, 0, () => { }));
        level.Spawns[0] = end;
        undo.Push(new SpawnEditCommand(level, mid, end, 0, () => { }));
        undo.EndGesture();

        Assert.Equal(1, undo.Count);
        Assert.True(undo.Undo());
        Assert.Equal(orig.Position, level.Spawns[0].Position);
        Assert.True(undo.Redo());
        Assert.Equal(end.Position, level.Spawns[0].Position);
    }
}
