using System.Text;
using OpenTK.Mathematics;
using Sundex.Editor;
using Sundex.Editor.Session;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Render3D.Landscape.Tests;

/// <summary>Several people editing one level, without a network: their messages wait in queues for a random time.</summary>
public sealed class SharedLevelTests
{
    private sealed class Guest(Level level)
    {
        public Level Level { get; } = level;
        public SharedLevel Copy { get; } = new(level, null, decides: false);
        public Queue<(long Id, byte[] Patch)> ToHost { get; } = [];
        public Queue<(long Answers, byte[] Patch)> FromHost { get; } = [];
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void RandomEdits_ByThree_EndWithTheSameLevel(int seed)
    {
        var random = new Random(seed);
        var host = Start();
        var decider = new SharedLevel(host, null, decides: true);
        Guest[] guests = [new(Start()), new(Start())];

        for (var step = 0; step < 1500; step++)
        {
            switch (random.Next(6))
            {
                case 0:
                    Tell(null, 0, decider.Read(Edit(host, random)).Patch);
                    break;
                case 1 or 2:
                    var editor = guests[random.Next(2)];
                    var (id, patch) = editor.Copy.Read(Edit(editor.Level, random));
                    editor.ToHost.Enqueue((id, patch.ToBytes()));
                    break;
                case 3 or 4:
                    HostHears(guests[random.Next(2)]);
                    break;
                default:
                    GuestHears(guests[random.Next(2)]);
                    break;
            }
        }
        foreach (var guest in guests)
            while (guest.ToHost.Count > 0) HostHears(guest);
        foreach (var guest in guests)
            while (guest.FromHost.Count > 0) GuestHears(guest);

        var expected = Describe(host);
        foreach (var guest in guests)
        {
            Assert.Equal(0, guest.Copy.Waiting);
            Assert.Equal(expected, Describe(guest.Level));
        }

        // What came of it is a level that can be saved and opened.
        var folder = Directory.CreateTempSubdirectory("sundex-shared-").FullName;
        try
        {
            LevelFile.Save(host, folder);
            Assert.Equal(expected, Describe(LevelFile.Load(folder)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        void HostHears(Guest guest)
        {
            if (!guest.ToHost.TryDequeue(out var message)) return;
            Tell(guest, message.Id, decider.Take(LevelPatch.FromBytes(message.Patch), out _));
        }

        void GuestHears(Guest guest)
        {
            if (guest.FromHost.TryDequeue(out var message)) guest.Copy.Follow(LevelPatch.FromBytes(message.Patch), message.Answers);
        }

        void Tell(Guest? from, long id, LevelPatch patch)
        {
            foreach (var guest in guests) guest.FromHost.Enqueue((guest == from ? id : 0, patch.ToBytes()));
        }
    }

    [Fact]
    public void TwoStrokes_InOneChunk_BothStay()
    {
        var (host, one, two) = (new Level(), new Level(), new Level());
        var decider = new SharedLevel(host, null, decides: true);
        var (a, b) = (new SharedLevel(one, null, false), new SharedLevel(two, null, false));
        Paint(one, Vector2i.Zero, 3, 1f, 0);
        Paint(two, Vector2i.Zero, 900, 2f, 0);
        var first = decider.Take(Wire(a.Read([Vector2i.Zero]).Patch), out _);
        var second = decider.Take(Wire(b.Read([Vector2i.Zero]).Patch), out _);
        a.Follow(Wire(first), 1);
        a.Follow(Wire(second), 0);
        b.Follow(Wire(first), 0);
        b.Follow(Wire(second), 1);
        foreach (var level in (Level[])[host, one, two])
        {
            Assert.Equal(1f, level.TryGetChunk(Vector2i.Zero)!.HeightDelta[3]);
            Assert.Equal(2f, level.TryGetChunk(Vector2i.Zero)!.HeightDelta[900]);
        }
    }

    [Fact]
    public void ARefusedChange_ComesBackAsTheHostHasIt()
    {
        var (host, copy) = (new Level(), new Level());
        var light = new LevelLight { Name = "Lamp", Radius = 5f };
        host.Lights.Add(light);
        copy.Lights.Add(light with { Radius = -1f });
        var guest = new SharedLevel(copy, null, false);
        var answer = new SharedLevel(host, null, true).Take(Wire(guest.Read([light.Id]).Patch), out var refused);
        Assert.NotNull(refused);
        Assert.Equal(5f, host.Lights[0].Radius);
        guest.Follow(Wire(answer), 1);
        Assert.Equal(5f, copy.Lights[0].Radius);
    }

    [Fact]
    public void DamagedPatches_AreRefused()
    {
        var level = new Level();
        level.Objects.Add(new LevelObject { Name = "Bench" });
        var bytes = LevelPatch.Read(level, [level.Objects[0].Id, Vector2i.Zero, "environment"]).ToBytes();
        var random = new Random(5);
        for (var i = 0; i < 500; i++)
        {
            var broken = bytes.ToArray();
            if (i % 2 == 0) broken[random.Next(broken.Length)] ^= (byte)(1 << random.Next(8));
            else broken = broken[..random.Next(broken.Length)];
            try
            {
                LevelPatch.FromBytes(broken).Apply(new Level(), null, decides: true);
            }
            catch (InvalidDataException)
            {
                // The only thing it may throw.
            }
        }
    }

    [Fact]
    public void Undo_LeavesWhatOthersChangedSince()
    {
        var level = new Level();
        var undo = new UndoStack();
        var told = new List<object>();
        undo.Changed += keys => told.AddRange(keys!);
        var (before, after) = (new LevelBookmark { Name = "Gate" }, new LevelBookmark { Name = "Mill" });
        level.Bookmarks.AddRange([before, after]);
        undo.Push(new BookmarkEditCommand(level, null, before, () => { }));
        undo.Push(new BookmarkEditCommand(level, null, after, () => { }));
        Assert.Equal([before.Id, after.Id], told);

        undo.MarkSaved();
        undo.NoteOthers([after.Id], "Mira");
        Assert.True(undo.IsDirty);
        Assert.Equal("Mira", undo.DropChangedByOthers());
        Assert.Null(undo.DropChangedByOthers());
        Assert.True(undo.Undo());
        Assert.Equal([after], level.Bookmarks);
        Assert.False(undo.CanUndo);
    }

    private static LevelPatch Wire(LevelPatch patch) => LevelPatch.FromBytes(patch.ToBytes());

    private static Level Start()
    {
        var level = new Level { Id = new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11) };
        for (byte i = 0; i < 4; i++)
            level.Objects.Add(new LevelObject { Id = new Guid(i, 0, 0, new byte[8]), Name = $"House {i}" });
        return level;
    }

    private static void Paint(Level level, Vector2i coord, int sample, float height, uint surface)
    {
        var (heights, surfaces) = level.TryGetChunkUnder(coord)?.CloneBuffers() ?? LevelChunk.CreateEmptyBuffers();
        heights[sample] = height;
        surfaces[sample] = surface;
        level.TrySetChunkUnder(coord, new LevelChunk(coord, heights, surfaces, 0));
    }

    // Does one thing that a person could, and names what it touched as the editor's undo commands do.
    private static List<object> Edit(Level level, Random random)
    {
        var at = new Vector3(random.Next(-60, 60), random.Next(20), random.Next(-60, 60));
        var customs = level.Materials.CustomMaterials.ToArray();
        var some = level.Objects.Count > 0 ? level.Objects[random.Next(level.Objects.Count)] : null;
        switch (random.Next(14))
        {
            case 0:
                var added = new LevelObject { Name = $"Object {random.Next(100)}", Position = at, ParentId = some?.Id };
                level.Objects.Add(added);
                return [added.Id];
            case 1 or 2 when some is not null:
                level.Objects[level.Objects.IndexOf(some)] = some with { Position = at };
                return [some.Id];
            case 3 when some is not null:
                level.Objects.RemoveAll(o => o.Id == some.Id);
                var keys = new List<object> { some.Id };
                for (var i = 0; i < level.Objects.Count; i++)
                {
                    if (level.Objects[i].ParentId != some.Id) continue;
                    level.Objects[i] = level.Objects[i] with { ParentId = null };
                    keys.Add(level.Objects[i].Id);
                }
                return keys;
            case 4 when some is not null:
                // Under another one, unless that's below it.
                var parent = level.Objects[random.Next(level.Objects.Count)];
                var steps = 0;
                for (var up = parent; up is not null; up = up.ParentId is { } id ? level.FindObject(id) : null)
                    if (up.Id == some.Id || ++steps > level.Objects.Count) return [];
                level.Objects[level.Objects.IndexOf(some)] = some with { ParentId = parent.Id };
                return [some.Id];
            case 5:
                var light = new LevelLight { Position = at, Radius = 4f, Tags = ["lamp"] };
                level.Lights.Add(light);
                return [light.Id];
            case 6 when level.Lights.Count > 0:
                var gone = level.Lights[random.Next(level.Lights.Count)];
                level.Lights.Remove(gone);
                return [gone.Id];
            case 7 or 8:
                var coord = new Vector2i(random.Next(-2, 2), random.Next(-2, 2));
                var material = customs.Length > 0 && random.Next(2) == 0 ? customs[random.Next(customs.Length)].Id : (byte)1;
                Paint(level, coord, random.Next(LevelChunk.SampleCount), random.Next(1, 9), LevelChunk.PackSurface(material, 0, 0, 200));
                return [coord];
            case 9 when level.Materials.TryAllocateId(out var free) && customs.Length < 5:
                level.Materials.Set(level.Materials[1]! with { Id = free, Name = $"Gravel {random.Next(100)}" });
                return [LevelPatch.MaterialKey(free)];
            case 10 when customs.Length > 0:
                // As the editor does it: what used the material gets another first.
                var removed = customs[random.Next(customs.Length)].Id;
                List<object> touched = [LevelPatch.MaterialKey(removed), .. level.RemapMaterialInChunks(removed, 1).Select(c => (object)c.Coord)];
                for (var i = 0; i < level.Splines.Count; i++)
                {
                    if (level.Splines[i].MaterialId != removed) continue;
                    level.Splines[i] = level.Splines[i] with { MaterialId = 1 };
                    touched.Add(level.Splines[i].Id);
                }
                level.Materials.RemoveCustom(removed);
                return touched;
            case 11:
                var spline = new LevelSpline { MaterialId = customs.Length > 0 ? customs[0].Id : (byte)1, Points = [new(at), new(at + new Vector3(30f, 0f, 12f))], Even = true, Stamp = random.Next(3) };
                level.Splines.Add(spline);
                level.SyncSplines();
                return [spline.Id];
            case 12 when level.Splines.Count > 3:
                var old = level.Splines[random.Next(level.Splines.Count)];
                level.Splines.Remove(old);
                level.SyncSplines();
                return [old.Id];
            default:
                level.Environment = level.Environment with { Time = random.Next(24) };
                level.Spawns[0] = level.Spawns[0] with { Position = at.Xz };
                return ["environment", level.Spawns[0].Id];
        }
    }

    // All that a level file would hold, with lists in one order: that isn't part of what's shared.
    private static string Describe(Level level)
    {
        var text = new StringBuilder();
        var chunks = level.Chunks.Concat(level.ChunksOnTop).Select(c => c.Coord).Distinct().OrderBy(c => c.X).ThenBy(c => c.Y).ToArray();
        foreach (var coord in chunks)
        {
            var (under, onTop) = ChunkGround.Of(level, coord);
            foreach (var chunk in (LevelChunk?[])[under, onTop])
                if (chunk is { IsEmpty: false })
                    text.AppendLine($"{coord} {string.Join(' ', chunk.HeightDelta.ToArray().Select((h, i) => (h, i)).Where(s => s.h != 0f))} {string.Join(' ', chunk.Surface.ToArray().Select((h, i) => (h, i)).Where(s => s.h != 0u))}");
        }
        var copy = new Level();
        level.CopyContentTo(copy);
        copy.Objects.Sort((a, b) => a.Id.CompareTo(b.Id));
        copy.Lights.Sort((a, b) => a.Id.CompareTo(b.Id));
        copy.Splines.Sort((a, b) => a.Id.CompareTo(b.Id));
        return text.Append(Encoding.UTF8.GetString(LevelFile.Capture(copy).SerializeManifestBytes())).ToString();
    }
}
