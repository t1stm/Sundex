using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Scene;
using Sundex.Render3D.Landscape.Audio;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>What a running game changed about a light, over what the level has for it.</summary>
/// <param name="On">Whether it's lit whatever its schedule says, or null to follow that.</param>
public readonly record struct LightOverride(bool? On, float? Intensity, Vector3? Color);

// What changes while the level runs and isn't saved: moved, hidden and spawned objects, lights, component values, the time
// and the weather. ResetOverrides takes all of it back.
public sealed partial class LevelRuntime
{
    // A level edited by hand can have objects that are each other's parents.
    private const int MaxDepth = 32;

    /// <summary>What the running level changed about one object.</summary>
    internal sealed class ObjectOverride
    {
        /// <summary>Where it's moved, relative to its parent.</summary>
        public Pose? Local;
        public LevelPhysics.DrivenBody? Driven;
        public bool Hidden;
        public bool NoCollider;
        public IReadOnlyList<LevelComponentData>? Components;
        public Vector3? Glow;
        // The materials it glows with, by the ones they're copies of.
        public readonly Dictionary<uint, (uint First, int Count)> GlowMaterials = [];
    }

    private readonly record struct SavedEnvironment(float TimeOfDay, float MoonAge, int Year, float Season, WeatherMode Weather);

    private readonly List<LevelObjectRuntime> _spawned = [];
    private readonly List<LevelObjectRuntime> _overridden = [];
    private readonly Dictionary<Guid, LightOverride> _lightOverrides = [];
    private readonly Dictionary<Guid, List<LevelObjectRuntime>> _children = [];
    private readonly List<(LevelPhysics.DrivenBody Body, Pose Before)> _movedBodies = [];
    private readonly Dictionary<int, Stack<uint>> _spareMaterials = []; // runs of materials, by how many
    private bool _childrenDirty = true;
    private int _movedObjects;
    private SavedEnvironment? _savedEnvironment;

    /// <summary>Objects that were added while the level runs. They aren't in <see cref="Level" /> or <see cref="Objects" />.</summary>
    public IReadOnlyList<LevelObjectRuntime> Spawned => _spawned;

    /// <summary>Goes up when objects are added, changed or removed, and when the level is replaced.</summary>
    public int ObjectsVersion { get; private set; }

    /// <summary>Whether the time, season or weather are ones <see cref="OverrideEnvironment" /> was called for.</summary>
    public bool EnvironmentOverridden => _savedEnvironment is not null;

    /// <summary>Call it before changing the time, season or weather of a running level, so they can be put back.</summary>
    public void OverrideEnvironment() =>
        _savedEnvironment ??= new SavedEnvironment(DayNight.TimeOfDay, DayNight.MoonAge, DayNight.Year, World.Season, World.Weather);

    /// <summary>Where the object is now, or null when there's none with that ID.</summary>
    public Pose? PoseOf(Guid id) => FindObject(id) is { } live ? PoseOf(live) : null;

    /// <summary>Where the object would be if it hadn't been moved itself, next to its parent as that is now.</summary>
    public Pose? RestPoseOf(Guid id)
    {
        if (FindObject(id) is not { } live) return null;
        var placed = Pose.Of(live.Data);
        return ParentOf(live) is { } parent ? placed.Against(Pose.Of(parent.Data)).In(PoseOf(parent)) : placed;
    }

    private Pose PoseOf(LevelObjectRuntime live, int depth = 0)
    {
        if (_movedObjects == 0 && !MoveObjects) return Pose.Of(live.Data);
        if (Physics?.FindMoving(live.Id) is { } moving)
        {
            var (position, rotation) = Physics.PoseOf(moving);
            return new Pose(position, rotation);
        }
        var placed = Pose.Of(live.Data);
        var local = live.Override?.Local;
        if (depth >= MaxDepth || ParentOf(live) is not { } parent) return local ?? placed;
        var parentPlaced = Pose.Of(parent.Data);
        var parentNow = PoseOf(parent, depth + 1);
        if (local is { } moved) return moved.In(parentNow);
        return parentNow == parentPlaced ? placed : placed.Against(parentPlaced).In(parentNow);
    }

    private LevelObjectRuntime? ParentOf(LevelObjectRuntime live) => live.Data.ParentId is { } id ? FindObject(id) : null;

    /// <summary>The objects right under the one with <paramref name="id" />.</summary>
    public IReadOnlyList<LevelObjectRuntime> ChildrenOf(Guid id)
    {
        if (_childrenDirty)
        {
            _childrenDirty = false;
            _children.Clear();
            foreach (var live in _objects) Add(live);
            foreach (var live in _spawned) Add(live);
        }
        return _children.TryGetValue(id, out var children) ? children : [];

        void Add(LevelObjectRuntime live)
        {
            if (live.Data.ParentId is not { } parent) return;
            if (!_children.TryGetValue(parent, out var siblings)) _children[parent] = siblings = [];
            siblings.Add(live);
        }
    }

    /// <summary>Whether <paramref name="id" /> is <paramref name="ancestor" /> or somewhere under it.</summary>
    public bool IsUnder(Guid? id, Guid ancestor)
    {
        for (var depth = 0; id is { } at && depth < MaxDepth; depth++)
        {
            if (at == ancestor) return true;
            id = FindObject(at)?.Data.ParentId;
        }
        return false;
    }

    private ObjectOverride OverrideOf(LevelObjectRuntime live)
    {
        if (live.Override is { } existing) return existing;
        _overridden.Add(live);
        return live.Override = new ObjectOverride();
    }

    /// <summary>
    ///     Moves an object and everything under it, without changing where the level has them. Its collider pushes what it
    ///     touches. Returns false and leaves it where it is when a character in the way can't step aside.
    /// </summary>
    public bool TryMoveObject(Guid id, in Pose pose)
    {
        if (FindObject(id) is not { } live) return false;
        if (Physics?.FindMoving(id) is { } falling)
        {
            Physics.Teleport(falling, pose);
            return true;
        }

        var change = OverrideOf(live);
        var before = change.Local;
        change.Local = ParentOf(live) is { } parent ? pose.Against(PoseOf(parent)) : pose;
        if (before is null) _movedObjects++;
        if (Physics is not null)
        {
            if (change.Driven is null) RebuildDriven(live, before is null ? RestPoseOf(id)!.Value : PoseOf(live));
            _movedBodies.Clear();
            if (!TryMoveBodies(live, 0))
            {
                foreach (var (body, was) in _movedBodies) Physics.Place(body, was);
                change.Local = before ?? Pose.Of(live.Data).Against(ParentOf(live) is { } owner ? Pose.Of(owner.Data) : Pose.Identity);
                return false;
            }
        }
        DrawMoved(live, 0);
        _lightsDirty = true;
        _renderer.RtCache?.RequestRefresh();
        return true;
    }

    private bool TryMoveBodies(LevelObjectRuntime live, int depth)
    {
        if (live.Override?.Driven is { } driven)
        {
            var before = new Pose((Vector3)driven.Position, driven.Rotation);
            if (!Physics!.TryMove(driven, PoseOf(live))) return false;
            _movedBodies.Add((driven, before));
        }
        if (depth >= MaxDepth) return true;
        foreach (var child in ChildrenOf(live.Id))
            if (!TryMoveBodies(child, depth + 1))
                return false;
        return true;
    }

    // Draws the object and those under it where they are now, except ones that physics moves.
    private void DrawMoved(LevelObjectRuntime live, int depth)
    {
        if (Physics?.FindMoving(live.Id) is not null) return;
        var pose = PoseOf(live);
        MoveInstances(live, pose == Pose.Of(live.Data) ? live.Data.BuildWorldMatrix() : Matrix4.CreateScale(live.Data.Scale) * pose.Matrix);
        if (Physics is not null)
            foreach (var volume in Level.Volumes)
                if (volume.ParentId == live.Id)
                    Physics.PlaceVolume(volume.Id, new Pose(volume.Position, Pose.RotationOf(volume.Rotation)).Against(Pose.Of(live.Data)).In(pose));
        if (depth >= MaxDepth) return;
        foreach (var child in ChildrenOf(live.Id)) DrawMoved(child, depth + 1);
    }

    private static bool Collides(LevelObjectRuntime live) =>
        live is { Hidden: false, Asset: not null } && live.Override is not { NoCollider: true };

    // The object that moves the collider of this one: itself, or the closest one above it that was moved.
    private LevelObjectRuntime? DriverOf(LevelObjectRuntime live)
    {
        LevelObjectRuntime? at = live;
        for (var depth = 0; at is not null && depth < MaxDepth; depth++, at = ParentOf(at))
        {
            if (at.Override?.Local is not null) return at;
            if (Physics!.FindMoving(at.Id) is not null) return null;
        }
        return null;
    }

    // Makes one body of the object and those under it that don't move by themselves.
    private void RebuildDriven(LevelObjectRuntime live, in Pose at)
    {
        var change = OverrideOf(live);
        Collide(live.Data, () => change.Driven = Physics!.Drive(live.Data, Collides(live)));
        if (change.Driven is not { } driven) return;
        AttachUnder(live, 0);
        Physics!.Place(driven, at);

        void AttachUnder(LevelObjectRuntime parent, int depth)
        {
            if (depth >= MaxDepth) return;
            foreach (var child in ChildrenOf(parent.Id))
            {
                if (child.Override?.Local is not null || Physics!.FindMoving(child.Id) is not null) continue;
                if (Collides(child)) Collide(child.Data, () => Physics.Attach(driven, live.Data, child.Data));
                else Physics.RemoveObject(child.Id);
                AttachUnder(child, depth + 1);
            }
        }
    }

    // Gives the object the collider it's to have now.
    private void RefreshCollider(LevelObjectRuntime live)
    {
        if (Physics is null) return;
        if (DriverOf(live) is { } driver)
        {
            RebuildDriven(driver, PoseOf(driver));
            return;
        }
        var falling = Physics.FindMoving(live.Id) is not null ? PoseOf(live) : (Pose?)null;
        Physics.RemoveObject(live.Id);
        if (!Collides(live)) return;
        AddCollider(live.Data);
        if (falling is { } pose && Physics.FindMoving(live.Id) is { } moving) Physics.Teleport(moving, pose);
    }

    // Puts an object that was edited or taken back, and those under it, where they belong.
    private void Resettle(LevelObjectRuntime live, int depth = 0)
    {
        if (Physics is not null)
        {
            if (DriverOf(live) is not { } driver) RefreshCollider(live);
            else if (depth == 0 || driver == live) RebuildDriven(driver, PoseOf(driver));
        }
        if (depth < MaxDepth)
            foreach (var child in ChildrenOf(live.Id))
                Resettle(child, depth + 1);
        if (depth == 0) DrawMoved(live, 0);
    }

    private void ForgetMove(LevelObjectRuntime live)
    {
        if (live.Override is not { Local: not null } change) return;
        change.Local = null;
        change.Driven = null;
        _movedObjects--;
    }

    /// <summary>Whether the object is drawn, as far as the running level goes.</summary>
    public bool IsObjectVisible(Guid id) => FindObject(id) is { Hidden: false };

    /// <summary>Shows or hides an object and everything under it while the level runs. What's hidden doesn't collide or give light.</summary>
    public void SetObjectVisible(Guid id, bool visible)
    {
        if (FindObject(id) is not { } live || live.Override is null && visible) return;
        var change = OverrideOf(live);
        if (change.Hidden == !visible) return;
        change.Hidden = !visible;
        RefreshHidden(live, 0);
        _lightsDirty = true;
        _renderer.RtCache?.RequestRefresh();
    }

    private void RefreshHidden(LevelObjectRuntime live, int depth)
    {
        SetHidden(live, live.HiddenInEditor || IsHiddenAtRuntime(live));
        if (depth >= MaxDepth) return;
        foreach (var child in ChildrenOf(live.Id)) RefreshHidden(child, depth + 1);
    }

    private bool IsHiddenAtRuntime(LevelObjectRuntime live)
    {
        if (_overridden.Count == 0) return false;
        LevelObjectRuntime? at = live;
        for (var depth = 0; at is not null && depth < MaxDepth; depth++, at = ParentOf(at))
            if (at.Override is { Hidden: true })
                return true;
        return false;
    }

    /// <summary>Turns the collider of an object off or on again while the level runs.</summary>
    public void SetObjectCollides(Guid id, bool collides)
    {
        if (FindObject(id) is not { } live || live.Override is null && collides) return;
        var change = OverrideOf(live);
        if (change.NoCollider == !collides) return;
        change.NoCollider = !collides;
        RefreshCollider(live);
    }

    /// <summary>Gives an object other component values while the level runs.</summary>
    public void SetObjectComponents(Guid id, IReadOnlyList<LevelComponentData> components)
    {
        if (FindObject(id) is not { } live) return;
        OverrideOf(live).Components = components;
        _grownTreesDirty = true;
        _lightsDirty = true;
        _renderer.RtCache?.RequestRefresh();
    }

    // How far around a glowing object its light can be seen, in meters.
    private const float GlowReach = 12f;

    /// <summary>
    ///     Makes every material of an object give off <paramref name="glow" /> while the level runs, or its own again when
    ///     null. Others with its mesh stay as they are.
    /// </summary>
    public void SetObjectGlow(Guid id, Vector3? glow)
    {
        if (FindObject(id) is not { } live || live.Override is null && glow is null) return;
        var change = OverrideOf(live);
        // What the material gives off by itself isn't looked up, so that counts as a change of everything.
        var amount = change.Glow is { } before && glow is { } now
            ? (now - before).Length / MathF.Max(MathF.Max(now.Length, before.Length), 1e-6f)
            : 1f;
        change.Glow = glow;
        if (glow is null) TakeBackGlow(live, change);
        else ApplyGlow(live);
        if (amount > 0f) Scene.Lights.NoteChange(PoseOf(live).Position, GlowReach, amount);
        _renderer.RtCache?.RequestRefresh();
    }

    private void ApplyGlow(LevelObjectRuntime live)
    {
        if (live.Override is not { Glow: { } glow } change) return;
        for (var h = 0; h < live.Handles.Count; h++)
        {
            var (transparent, instance) = live.Handles[h];
            var scene = transparent ? Scene.TransparentScene : Scene.OpaqueScene;
            var material = scene.MaterialIndices[instance];
            if (change.GlowMaterials.Values.Any(own => own.First == material)) continue;
            // Joined submeshes have several materials in a row.
            var count = live.Asset?.Submeshes[h].MaterialCount ?? 1;
            if (!change.GlowMaterials.TryGetValue(material, out var copies))
            {
                copies = (CopyMaterials(material, count), count);
                change.GlowMaterials[material] = copies;
            }
            scene.UpdateMaterial(instance, copies.First);
        }
        foreach (var (first, count) in change.GlowMaterials.Values)
            for (var m = 0; m < count; m++) SetGlow(first + (uint)m, glow);
    }

    private uint CopyMaterials(uint first, int count)
    {
        var spare = _spareMaterials.TryGetValue(count, out var runs) && runs.TryPop(out var run) ? run : (uint?)null;
        var copy = spare ?? (uint)Scene.Materials.Count;
        for (var m = 0u; m < count; m++)
        {
            var record = Scene.Materials[(int)(first + m)];
            if (spare is null) Scene.Materials.Add(record);
            else Scene.Materials.Set(copy + m, record);
        }
        return copy;
    }

    private void TakeBackGlow(LevelObjectRuntime live, ObjectOverride change)
    {
        if (change.GlowMaterials.Count == 0) return;
        foreach (var (transparent, instance) in live.Handles)
        {
            var scene = transparent ? Scene.TransparentScene : Scene.OpaqueScene;
            foreach (var (original, own) in change.GlowMaterials)
                if (scene.MaterialIndices[instance] == own.First)
                {
                    scene.UpdateMaterial(instance, original);
                    break;
                }
        }
        foreach (var (first, count) in change.GlowMaterials.Values)
        {
            if (!_spareMaterials.TryGetValue(count, out var runs)) _spareMaterials[count] = runs = [];
            runs.Push(first);
        }
        change.GlowMaterials.Clear();
    }

    /// <summary>What was changed about the light with <paramref name="id" />, which is a level light or an object with a light component.</summary>
    public LightOverride LightOverrideOf(Guid id) => _lightOverrides.GetValueOrDefault(id);

    /// <summary>Changes a light while the level runs.</summary>
    public void OverrideLight(Guid id, in LightOverride change)
    {
        if (_lightOverrides.TryGetValue(id, out var before) && before == change) return;
        _lightOverrides[id] = change;
        _lightsDirty = true;
        _renderer.RtCache?.RequestRefresh();
    }

    /// <summary>
    ///     How bright a light is with what the running level changed about it. <paramref name="scheduled" /> is the share of
    ///     its intensity that it has by its own settings at this time.
    /// </summary>
    public (float Intensity, Vector3 Color) LightNow(Guid id, float intensity, Vector3 color, float scheduled)
    {
        if (_lightOverrides.Count == 0 || !_lightOverrides.TryGetValue(id, out var change)) return (intensity * scheduled, color);
        var share = change.On is { } on ? on ? 1f : 0f : scheduled;
        return ((change.Intensity ?? intensity) * share, change.Color ?? color);
    }

    private (Vector3 Position, Vector3 Direction) PlaceLight(LevelLight light)
    {
        if (_movedObjects == 0 || light.ParentId is not { } id || FindObject(id) is not { } parent) return (light.Position, light.Direction);
        var (placed, now) = (Pose.Of(parent.Data), PoseOf(parent));
        var turn = now.Rotation * Quaternion.Invert(placed.Rotation);
        return (now.Position + Vector3.Transform(light.Position - placed.Position, turn), Vector3.Transform(light.Direction, turn));
    }

    /// <summary>Draws <paramref name="obj" /> and gives it its collider until <see cref="ResetOverrides" />, without adding it to the level.</summary>
    public LevelObjectRuntime SpawnObject(LevelObject obj)
    {
        if (_byId.ContainsKey(obj.Id)) throw new InvalidOperationException($"The level already has an object with ID {obj.Id}.");
        var live = Create(obj);
        _spawned.Add(live);
        ObjectsVersion++;
        _lightsDirty = true;
        _renderer.RtCache?.RequestRefresh();
        return live;
    }

    /// <summary>Takes away a <see cref="Spawned" /> object and those under it. An object of the level is hidden instead.</summary>
    public void DestroyObject(Guid id)
    {
        if (FindObject(id) is not { } live) return;
        if (!_spawned.Contains(live))
        {
            SetObjectVisible(id, false);
            return;
        }
        foreach (var child in ChildrenOf(id).ToArray()) DestroyObject(child.Id);
        Unspawn(live);
        _spawned.Remove(live);
        ObjectsVersion++;
        _lightsDirty = true;
        _renderer.RtCache?.RequestRefresh();
    }

    private void Unspawn(LevelObjectRuntime live)
    {
        if (live.Override is { } change)
        {
            TakeBackGlow(live, change);
            ForgetMove(live);
            _overridden.Remove(live);
            live.Override = null;
        }
        _lightOverrides.Remove(live.Id);
        Despawn(live);
        _byId.Remove(live.Id);
    }

    /// <summary>Puts everything back as <see cref="Level" /> has it, after a run.</summary>
    public void ResetOverrides()
    {
        for (var i = _spawned.Count - 1; i >= 0; i--) Unspawn(_spawned[i]);
        var changed = _spawned.Count + _overridden.Count + _lightOverrides.Count > 0;
        _spawned.Clear();

        var back = _overridden.ToArray();
        foreach (var live in back)
        {
            TakeBackGlow(live, live.Override!);
            if (live.Override!.Components is not null) _grownTreesDirty = true;
        }
        var resettle = back.Where(live => live.Override!.Local is not null || live.Override.NoCollider).ToArray();
        var hidden = back.Where(live => live.Override!.Hidden).ToArray();
        foreach (var live in back)
        {
            if (live.Override!.Driven is not null) Physics?.RemoveObject(live.Id);
            live.Override = null;
        }
        _overridden.Clear();
        _movedObjects = 0;
        foreach (var live in hidden) RefreshHidden(live, 0);
        foreach (var live in resettle) Resettle(live);
        _lightOverrides.Clear();
        if (changed)
        {
            ObjectsVersion++;
            _lightsDirty = true;
            _renderer.RtCache?.RequestClear();
        }

        if (_savedEnvironment is not { } saved) return;
        _savedEnvironment = null;
        (DayNight.TimeOfDay, DayNight.MoonAge, DayNight.Year) = (saved.TimeOfDay, saved.MoonAge, saved.Year);
        (World.Season, World.Weather) = (saved.Season, saved.Weather);
        _lightsDirty = true;
        Update(0f);
    }
}
