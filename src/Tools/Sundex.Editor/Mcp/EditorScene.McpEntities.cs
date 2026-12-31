using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using OpenTK.Mathematics;
using Sundex.Editor.Gizmos;
using Sundex.ECS;
using Sundex.Editor.Mcp;
using Sundex.Editor.Terrain;
using Sundex.Render3D;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

public sealed partial class EditorScene
{
    internal sealed partial class McpTools
    {
        [McpServerTool(ReadOnly = true), Description("The kinds of entities there are, or with 'kind' all fields of one: their types, choices and defaults. Also describes 'environment', 'material', 'road' and 'junction'.")]
        public Task<string> describe(string? kind = null) => Do(() =>
        {
            if (kind is null)
                return new { kinds = EntityKind.Everything.Select(k => new { k.Name, k.What }), others = "environment, material, road, junction" };
            var (type, sample) = kind.Trim().ToLowerInvariant() switch
            {
                "environment" => (typeof(LevelEnvironment), new LevelEnvironment(Season: 2f)),
                "material" => (typeof(SurfaceMaterial), new SurfaceMaterial { Name = "Material" }),
                "road" => (typeof(RoadProfile), RoadProfile.Street),
                "junction" => (typeof(LevelJunction), (object)new LevelJunction()),
                _ => (null, null)
            };
            if (type is not null) return new { schema = McpJson.Schema(type), defaults = McpJson.ToNode(sample!) };
            var entity = EntityKind.Named(kind);
            return new { entity.Name, entity.What, schema = McpJson.Schema(entity.Type), defaults = McpJson.ToNode(entity.New()) };
        });

        [McpServerTool(ReadOnly = true), Description("Finds entities of a kind. Filters combine. Gives a short line for each, or all fields with full.")]
        public Task<string> find_entities(
            [Description("object, light, volume, audio_emitter, water_body, decal, probe, spline, bookmark, off_mesh_link or spawn")] string kind,
            [Description("Only those whose name contains this")] string? name = null,
            string? tag = null,
            [Description("Only objects whose mesh path contains this")] string? mesh = null,
            [Description("[x, z] to look around, nearest first")] float[]? near = null,
            float radius = 1e6f,
            string? parentId = null,
            int limit = 50, int offset = 0, bool full = false) => Do(() =>
        {
            var of = EntityKind.Named(kind);
            var found = Matching(of, new EntityFilter { Name = name, Tag = tag, Mesh = mesh, Near = near, Radius = radius, ParentId = parentId });
            return new
            {
                total = found.Count,
                items = found.Skip(offset).Take(Math.Clamp(limit, 1, 1000)).Select(f => full ? McpJson.ToNode(f.Item) : Brief(of, f.Item))
            };
        });

        /// <summary>Which entities of a kind to take. Everything that's given has to fit.</summary>
        internal sealed class EntityFilter
        {
            [Description("Only those whose name contains this")] public string? Name { get; set; }
            public string? Tag { get; set; }
            [Description("Only objects whose mesh path contains this")] public string? Mesh { get; set; }
            [Description("[x, z] to look around")] public float[]? Near { get; set; }
            public float Radius { get; set; } = 1e6f;
            public string? ParentId { get; set; }

            public bool IsEmpty => Name is null && Tag is null && Mesh is null && Near is null && ParentId is null;
        }

        private List<(object Item, float Distance)> Matching(EntityKind of, EntityFilter filter)
        {
            var found = new List<(object Item, float Distance)>();
            Vector2? center = filter.Near is null ? null : ToVector2(filter.Near, "near");
            foreach (var item in of.All(Level))
            {
                if (filter.Name is not null && !NameOf(item).Contains(filter.Name, StringComparison.OrdinalIgnoreCase)) continue;
                if (filter.Tag is not null && !TagsOf(item).Contains(filter.Tag, StringComparer.OrdinalIgnoreCase)) continue;
                if (filter.Mesh is not null && item is LevelObject o && !o.Mesh.Contains(filter.Mesh, StringComparison.OrdinalIgnoreCase)) continue;
                if (filter.ParentId is not null && (item as LevelObject)?.ParentId?.ToString() != filter.ParentId) continue;
                var distance = center is { } at ? DistanceTo(item, at) : 0f;
                if (distance <= filter.Radius) found.Add((item, distance));
            }
            if (center is not null) found.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            return found;
        }

        [McpServerTool(ReadOnly = true), Description("All fields of entities by id, of any kind.")]
        public Task<string> get_entities(string[] ids) => Do(() => ids.Select(id =>
        {
            var (kind, item) = Find(id);
            var node = McpJson.ToNode(item);
            node["kind"] = kind.Name;
            if (item is LevelObject obj && scene._runtime.FindObject(obj.Id) is { } live)
            {
                if (live.LoadError is { } error) node["loadError"] = error;
                if (live.Asset is { } asset)
                    node["meshBounds"] = new JsonObject { ["min"] = ToArray(asset.BoundsMin), ["max"] = ToArray(asset.BoundsMax) };
            }
            return node;
        }));

        [McpServerTool, Description("Creates entities of one kind, as many as you like in one call (hundreds are fine). Leave out fields to keep their defaults; describe(kind) lists them. Example for objects: [{\"name\":\"Crate\",\"mesh\":\"Assets/crate_1a2b3c4d.snx.mesh\",\"position\":[12,-4],\"rotation\":[0,30,0],\"collider\":\"Box\",\"tags\":[\"market\"]}]. A model placed with [x, z] stands on the ground. Returns the ids in order.")]
        public Task<string> create_entities(string kind, Dictionary<string, JsonElement>[] items,
            [Description("Objects only: tilt them to the slope of the ground")] bool alignToSlope = false) => Do(() =>
        {
            var of = EntityKind.Named(kind);
            if (of.Name == EntityKind.SplineName) throw new ArgumentException("Use create_spline.");
            var ids = new HashSet<Guid>();
            var made = Items(items).Select((item, i) => Checked(of, i, () => Create(of, item, alignToSlope, ids))).ToArray();
            var command = new EntitiesCommand(scene._runtime, $"Add {of.Counted(made.Length)}", Stale);
            foreach (var item in made) command.Apply(of, null, item);
            var edit = Commit(command.Description, [command]);
            var errors = made.OfType<LevelObject>().Select(o => scene._runtime.FindObject(o.Id)?.LoadError).OfType<string>().Distinct().ToArray();
            return new
            {
                edit, ids = made.Select(of.IdOf),
                positions = made.Length <= 50 && of.Name == "object" ? made.OfType<LevelObject>().Select(o => ToArray(o.Position)) : null,
                loadErrors = errors.Length > 0 ? errors : null
            };
        });

        [McpServerTool, Description("Changes entities by id. Each item has the 'id' and the fields to change; null clears one. Children move along with an object. Works for all kinds, splines included (then 'points' is the whole list of {position, tangentIn, tangentOut}). To change many the same way give 'where' and 'set' instead of items: {\"where\":{\"mesh\":\"barrel_01\"},\"set\":{\"collider\":\"Convex\",\"static\":false}}.")]
        public Task<string> update_entities(Dictionary<string, JsonElement>[]? items = null,
            [Description("Instead of items: which ones to change. All that's given has to fit.")] EntityFilter? where = null,
            [Description("With 'where': the fields to change on each")] Dictionary<string, JsonElement>? set = null,
            [Description("With 'where': the kind of entity")] string kind = "object") => Do(() =>
        {
            if (where is null != set is null || where is null == items is null) throw new ArgumentException("Give 'items', or 'where' and 'set'.");
            if (where is not null)
            {
                if (where.IsEmpty) throw new ArgumentException("'where' needs a name, tag, mesh, near or parentId.");
                if (set!.Keys.Any(k => k.Equals("id", StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("'set' can't change ids.");
                var of = EntityKind.Named(kind);
                items = [.. Matching(of, where).Select(m => new Dictionary<string, JsonElement>(set) { ["id"] = JsonSerializer.SerializeToElement(of.IdOf(m.Item)) })];
                if (items.Length == 0) throw new ArgumentException($"No {of.Name} fits 'where'.");
            }

            // Everything is read before anything changes, so a mistake in one item changes nothing.
            var changes = new List<(EntityKind Kind, object Before, object After)>();
            foreach (var (item, i) in Items(items!).Select((item, i) => (item, i)))
            {
                var key = item.FirstOrDefault(p => p.Key.Equals("id", StringComparison.OrdinalIgnoreCase)).Key ?? throw new ArgumentException($"Item {i} has no 'id'.");
                var (its, before) = Find(item[key]!.ToString());
                item.Remove(key);
                changes.Add((its, before, Checked(its, i, () => McpJson.Patched(before, its.Type, Placed(item, before)))));
            }

            var steps = new List<IUndoCommand>();
            var command = new EntitiesCommand(scene._runtime, $"Edit {(changes.Count > 0 ? changes[0].Kind.Counted(changes.Count) : "")}", Stale);
            var listed = changes.Select(c => c.Kind.IdOf(c.Before)).ToHashSet();
            foreach (var (its, before, after) in changes)
            {
                if (its.Name == EntityKind.SplineName)
                {
                    EditSpline((LevelSpline)before, (LevelSpline)after, steps);
                    continue;
                }
                if (after is LevelObject moved) CheckObject(moved);
                command.Apply(its, before, after);
                RecordOverride(after);
                if (before is LevelObject from && after is LevelObject to) CarryChildren(command, from, to, listed);
            }
            if (command.Count > 0) steps.Insert(0, command);
            return new { edit = Commit(command.Description, steps), changed = changes.Count };
        });

        [McpServerTool, Description("Deletes entities by id, or all of one kind with a tag. An object takes its children with it, a spline the props, water and ground shape that belong to it.")]
        public Task<string> delete_entities(string[]? ids = null, string? kind = null, string? tag = null) => Do(() =>
        {
            var doomed = new Dictionary<string, (EntityKind Kind, object Item)>();
            foreach (var id in ids ?? []) doomed[id] = Find(id);
            if (tag is not null)
            {
                var of = EntityKind.Named(kind ?? "object");
                foreach (var item in of.All(Level))
                    if (TagsOf(item).Contains(tag, StringComparer.OrdinalIgnoreCase)) doomed[of.IdOf(item)] = (of, item);
            }
            else if (ids is null) throw new ArgumentException("Give ids, or a kind and a tag.");

            var objects = doomed.Values.Select(d => d.Item).OfType<LevelObject>().Select(o => o.Id).ToHashSet();
            foreach (var child in Descendants(objects)) doomed.TryAdd(child.Id.ToString(), (EntityKind.Named("object"), child));

            var steps = new List<IUndoCommand>();
            var command = new EntitiesCommand(scene._runtime, $"Delete {doomed.Count} entities", Stale);
            // From the back, so that taking them back puts each where it was.
            foreach (var (of, item) in doomed.Values.Reverse())
                if (item is LevelSpline spline) scene.RemoveSpline(spline, steps);
                else command.Apply(of, item, null);
            if (command.Count > 0) steps.Add(command);
            return new { edit = Commit(command.Description, steps), deleted = doomed.Count };
        });

        [McpServerTool, Description("Moves, turns and scales objects, lights, volumes or whole prefab instances together, as one rigid group around a pivot. Children come along.")]
        public Task<string> transform_entities(string[] ids,
            [Description("[x, y, z] metres to move by")] float[]? move = null,
            [Description("Degrees to turn by, about the vertical axis through the pivot")] float turn = 0f,
            float scale = 1f,
            [Description("[x, y, z] to turn and scale around. The middle of the things if left out.")] float[]? pivot = null,
            [Description("Leave these as they are and make copies there instead")] bool copy = false,
            [Description("Put each thing on the ground after moving")] bool dropToGround = false) => Do(() =>
        {
            var all = new Dictionary<string, (EntityKind Kind, object Item)>();
            var instances = new List<LevelPrefabInstance>();
            foreach (var id in ids)
                if (Level.PrefabInstances.Find(p => p.Id.ToString() == id) is { } instance)
                {
                    if (copy) throw new ArgumentException("Copy a prefab instance by placing its prefab again.");
                    instances.Add(instance);
                    foreach (var member in MembersOf(instance.Id)) all[member.Kind.IdOf(member.Item)] = member;
                }
                else all[id] = Find(id);
            foreach (var child in Descendants(all.Values.Select(d => d.Item).OfType<LevelObject>().Select(o => o.Id).ToHashSet()))
                all.TryAdd(child.Id.ToString(), (EntityKind.Named("object"), child));
            if (all.Count == 0) throw new ArgumentException("Nothing to move.");

            var places = all.Values.Select(d => PlaceOf(d.Item) ?? throw new ArgumentException($"A {d.Kind.Name} can't be moved this way. Use update_entities.")).ToArray();
            var center = pivot is null ? places.Aggregate(Vector3.Zero, (sum, p) => sum + p.Position) / places.Length : ToVector3(pivot, nameof(pivot));
            var from = new LevelPrefabInstance { Position = center };
            var to = new LevelPrefabInstance
            {
                Position = center + (move is null ? Vector3.Zero : ToVector3(move, nameof(move))), Rotation = new Vector3(0f, turn, 0f), Scale = new Vector3(scale)
            };

            var newIds = all.Values.Where(d => d.Item is LevelObject).ToDictionary(d => ((LevelObject)d.Item).Id, _ => Guid.NewGuid());
            var command = new EntitiesCommand(scene._runtime, $"{(copy ? "Copy" : "Move")} {all.Count} entities", Stale);
            var made = new List<string>();
            foreach (var (kind, item) in all.Values)
            {
                var place = PlaceOf(item)!.Value;
                var (position, rotation) = LevelPrefab.Carry(from, to, place.Position, place.Rotation);
                var after = MovedTo(item, position, rotation, scale);
                if (dropToGround && after is LevelObject { ParentId: null } dropped) after = OnGround(dropped);
                if (copy)
                {
                    after = after switch
                    {
                        LevelObject o => o with
                        {
                            Id = newIds[o.Id], ParentId = o.ParentId is { } parent ? newIds.GetValueOrDefault(parent, parent) : null,
                            PrefabInstanceId = null, PrefabMemberId = null, SplineLink = null
                        },
                        LevelLight l => l with { Id = Guid.NewGuid(), PrefabInstanceId = null, PrefabMemberId = null },
                        LevelVolume v => v with { Id = Guid.NewGuid(), PrefabInstanceId = null, PrefabMemberId = null },
                        LevelAudioEmitter a => a with { Id = Guid.NewGuid(), PrefabInstanceId = null, PrefabMemberId = null },
                        LevelDecal d => d with { Id = Guid.NewGuid() },
                        LevelProbe p => p with { Id = Guid.NewGuid() },
                        _ => after
                    };
                    made.Add(kind.IdOf(after));
                }
                command.Apply(kind, copy ? null : item, after);
            }

            var steps = new List<IUndoCommand> { command };
            foreach (var instance in instances)
            {
                var (position, rotation) = LevelPrefab.Carry(from, to, instance.Position, instance.Rotation);
                var changes = new PrefabChanges();
                changes.Add(instance, instance with { Position = position, Rotation = rotation, Scale = instance.Scale * scale });
                scene.ApplyPrefabs(changes, steps);
            }
            return new { edit = Commit(command.Description, steps), moved = all.Count, newIds = copy ? made : null };
        });

        [McpServerTool, Description("Puts objects under a parent object, or on their own with no parent. They stay where they are. With 'groupName' it makes a new empty parent in their middle.")]
        public Task<string> group_entities(string[] ids, string? parentId = null, string? groupName = null) => Do(() =>
        {
            var objects = ids.Select(id => Find(id).Item as LevelObject ?? throw new ArgumentException($"{id} isn't an object.")).ToArray();
            if (objects.Length == 0) throw new ArgumentException("Give the ids of objects.");
            var kind = EntityKind.Named("object");
            var command = new EntitiesCommand(scene._runtime, $"Group {ids.Length} objects", Stale);
            Guid? parent = parentId is null ? null : (Find(parentId).Item as LevelObject)?.Id ?? throw new ArgumentException($"{parentId} isn't an object.");
            foreach (var obj in objects)
                if (parent is { } p && scene.IsSelfOrAncestor(obj.Id, p)) throw new ArgumentException($"{obj.Id} can't go under itself.");
            if (groupName is not null)
            {
                var group = new LevelObject
                {
                    Name = groupName, ParentId = parent, Position = objects.Aggregate(Vector3.Zero, (sum, o) => sum + o.Position) / objects.Length
                };
                command.Apply(kind, null, group);
                parent = group.Id;
            }
            foreach (var obj in objects) command.Apply(kind, obj, obj with { ParentId = parent });
            return new { edit = Commit(command.Description, [command]), parentId = parent };
        });

        [McpServerTool, Description("Replaces a model by another on every object that uses it.")]
        public Task<string> replace_mesh(string oldMesh, string newMesh) => Do(() =>
        {
            scene._runtime.LoadMesh(newMesh);
            var command = new EntitiesCommand(scene._runtime, "Replace mesh", Stale);
            foreach (var obj in Level.Objects.FindAll(o => string.Equals(o.Mesh, oldMesh, StringComparison.OrdinalIgnoreCase)))
                command.Apply(EntityKind.Named("object"), obj, obj with { Mesh = newMesh });
            if (command.Count == 0) throw new ArgumentException($"No object uses {oldMesh}.");
            return new { edit = Commit(command.Description, [command]), replaced = command.Count };
        });

        // ---- ECS ----

        [McpServerTool(ReadOnly = true), Description("The ECS component types that objects can have, with their fields, ranges and defaults.")]
        public Task<string> list_component_types(string? typeId = null) => Do(() => scene._componentPlugins.Registry.GetSortedSchemas()
            .Where(s => typeId is null || s.TypeId == typeId)
            .Select(s => new
            {
                s.TypeId, s.DisplayName, s.Category, fields = s.Fields.Select(Describe),
                defaults = scene._componentPlugins.Registry.TryGet(s.TypeId, out var registration) ? registration.CreateDefaultJson() : default(JsonElement?)
            }));

        [McpServerTool, Description("Adds an ECS component to an object or changes fields of the one it has. 'data' holds the fields to set, by their JSON names; the others keep their values or defaults.")]
        public Task<string> set_component(string objectId, string typeId, Dictionary<string, JsonElement>? data = null) => Do(() =>
        {
            var before = Find(objectId).Item as LevelObject ?? throw new ArgumentException($"{objectId} isn't an object.");
            var registry = scene._componentPlugins.Registry;
            if (!registry.TryGet(typeId, out var registration))
                throw new ArgumentException($"There's no component '{typeId}'. Types: {string.Join(", ", registry.GetSortedSchemas().Select(s => s.TypeId))}.");
            var after = ComponentInspectorHelper.AddComponent(before, registry, typeId);
            foreach (var (field, value) in data ?? [])
            {
                if (!registration.Schema.Fields.Any(f => f.JsonName == field))
                    throw new ArgumentException($"'{typeId}' has no field '{field}'. Fields: {string.Join(", ", registration.Schema.Fields.Select(f => f.JsonName))}.");
                after = ComponentInspectorHelper.UpdateComponentField(after, registry, typeId, [field], value.Clone());
            }
            return new { edit = ChangeObject(before, after, $"Set {typeId}"), component = after.Components.First(c => c.Type == typeId).Data };
        });

        [McpServerTool, Description("Removes an ECS component from an object.")]
        public Task<string> remove_component(string objectId, string typeId) => Do(() =>
        {
            var before = Find(objectId).Item as LevelObject ?? throw new ArgumentException($"{objectId} isn't an object.");
            var after = ComponentInspectorHelper.RemoveComponent(before, typeId);
            if (ReferenceEquals(before, after)) throw new ArgumentException($"The object has no '{typeId}'.");
            return new { edit = ChangeObject(before, after, $"Remove {typeId}") };
        });

        [McpServerTool, Description("Loads a game's assembly (.dll) for the component types in it.")]
        public Task<string> load_game_assembly(string path) => Do(() =>
            scene.LoadGameAssembly(path) ? new { loaded = path } : throw new ArgumentException(scene._state.StatusMessage.Peek));

        // ---- Prefabs ----

        [McpServerTool, Description("Saves objects, lights and volumes as a prefab that can be placed many times. The originals become its first instance.")]
        public Task<string> create_prefab(string name, string[] ids) => Do(() =>
        {
            var items = ids.Select(id => Find(id).Item).ToList();
            var objects = items.OfType<LevelObject>().ToList();
            foreach (var child in Descendants(objects.Select(o => o.Id).ToHashSet()))
                if (!objects.Exists(o => o.Id == child.Id)) objects.Add(child);
            if (objects.Exists(o => o.PrefabInstanceId is not null)) throw new ArgumentException("Some of these belong to a prefab instance already. Unpack it first.");
            var placing = scene._state.ActivePlacePrefab.Peek;
            var depth = scene._undo.Count;
            scene._undo.EndGesture();
            scene.CreatePrefabFromSelection(name, objects, [.. items.OfType<LevelLight>()], [.. items.OfType<LevelVolume>()]);
            scene._state.ActivePlacePrefab.Value = placing;
            var instance = Level.PrefabInstances[^1];
            return new { edit = TakeOver(depth), prefab = instance.PrefabPath, instanceId = instance.Id, pivot = ToArray(instance.Position) };
        });

        [McpServerTool(ReadOnly = true), Description("The prefabs of the level and how many instances of them there are.")]
        public Task<string> list_prefabs([Description("Part of the name")] string? search = null,
            [Description("List every instance with its place too")] bool instances = false) => Do(() => scene._runtime.DiscoverPrefabs()
            .Where(path => search is null || path.Contains(search, StringComparison.OrdinalIgnoreCase)).Select(path => new
            {
                prefab = path,
                count = Level.PrefabInstances.Count(p => p.PrefabPath == path),
                instances = instances ? Level.PrefabInstances.Where(p => p.PrefabPath == path).Select(p => new { p.Id, p.Name, p.Position, p.Rotation, p.Scale }) : null
            }));

        [McpServerTool, Description("Places a prefab once for each item: {position, rotation, scale}. With [x, z] it stands on the ground.")]
        public Task<string> place_prefab(string prefab, Dictionary<string, JsonElement>[] items) => Do(() =>
        {
            CheckAssets(JsonValue.Create(prefab));
            var places = Items(items).Select((item, i) => Checked(EntityKind.Named("object"), i, () =>
                (LevelPrefabInstance)McpJson.Patched(new LevelPrefabInstance(), typeof(LevelPrefabInstance), Placed(item, new LevelPrefabInstance())))).ToArray();
            var steps = new List<IUndoCommand>();
            foreach (var at in places)
                steps.Add(new PrefabInstanceCommand(scene._runtime, scene._runtime.InstantiatePrefab(prefab, at.Position, at.Rotation, at.Scale), Stale));
            var ids = Level.PrefabInstances.TakeLast(places.Length).Select(p => p.Id).ToArray();
            return new { edit = Commit($"Place {places.Length} prefabs", steps), instanceIds = ids };
        });

        [McpServerTool, Description("Does something with a prefab instance: 'apply' saves its changes to the prefab and all instances, 'revert' drops them, 'unpack' makes its parts ordinary objects, 'delete' removes it.")]
        public Task<string> edit_prefab_instance(string instanceId, string action) => Do(() =>
        {
            var instance = Level.PrefabInstances.Find(p => p.Id.ToString() == instanceId) ?? throw new ArgumentException($"There's no prefab instance {instanceId}.");
            var depth = scene._undo.Count;
            scene._undo.EndGesture();
            switch (action)
            {
                case "apply": scene.ApplyInstanceToPrefab(instance.Id); break;
                case "revert": scene.RevertPrefabOverrides(instance.Id); break;
                case "unpack": scene.UnpackPrefab(instance.Id); break;
                case "delete":
                    var steps = new List<IUndoCommand>();
                    var command = new EntitiesCommand(scene._runtime, "Delete prefab instance", Stale);
                    foreach (var (kind, item) in MembersOf(instance.Id).Reverse()) command.Apply(kind, item, null);
                    steps.Add(command);
                    var changes = new PrefabChanges();
                    changes.Add(instance, null);
                    scene.ApplyPrefabs(changes, steps);
                    return new { edit = Commit("Delete prefab instance", steps) };
                default: throw new ArgumentException("'action' is apply, revert, unpack or delete.");
            }
            return scene._undo.Count > depth ? new { edit = TakeOver(depth) } : throw new InvalidOperationException(scene._state.StatusMessage.Peek);
        });

        // ---- Shared ----

        // The number of an edit that the editor itself recorded.
        private int TakeOver(int depth)
        {
            if (scene._undo.Last is not { } command || scene._undo.Count == depth && _edits.ContainsValue(command)) return 0;
            scene._undo.EndGesture();
            Stale();
            return Number(command);
        }

        private int ChangeObject(LevelObject before, LevelObject after, string description)
        {
            var command = new EntitiesCommand(scene._runtime, description, Stale);
            command.Apply(EntityKind.Named("object"), before, after);
            RecordOverride(after);
            return Commit(description, [command]);
        }

        private void RecordOverride(object after)
        {
            if (after is LevelObject obj) scene.RecordPrefabOverrideIfLinked(obj);
            else if (after is LevelLight light) scene.RecordPrefabOverrideIfLinked(light);
            else if (after is LevelVolume volume) scene.RecordPrefabOverrideIfLinked(volume);
        }

        private static T Checked<T>(EntityKind kind, int index, Func<T> make)
        {
            try
            {
                return make();
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException or FormatException)
            {
                throw new ArgumentException($"Item {index} ({kind.Name}): {ex.Message}");
            }
        }

        private (EntityKind Kind, object Item) Find(string id) => TryFind(id) ?? throw new ArgumentException($"There's no entity with id {id}.");

        private (EntityKind Kind, object Item)? TryFind(string id)
        {
            if (Guid.TryParse(id, out var guid) && scene._runtime.FindObject(guid) is { } live) return (EntityKind.Named("object"), live.Data);
            foreach (var kind in EntityKind.Everything)
                foreach (var item in kind.All(Level))
                    if (string.Equals(kind.IdOf(item), id, StringComparison.OrdinalIgnoreCase)) return (kind, item);
            return null;
        }

        private object Create(EntityKind kind, JsonObject item, bool alignToSlope, HashSet<Guid> madeWithIt)
        {
            var isOnGround = PositionKey(item) is { } key && item[key] is JsonArray { Count: 2 };
            var made = McpJson.Patched(kind.New(), kind.Type, Placed(item, kind.New()));
            if (made is not LevelObject obj) return made;
            if (Level.Objects.Exists(o => o.Id == obj.Id) || !madeWithIt.Add(obj.Id)) throw new ArgumentException($"There's an object {obj.Id} already.");
            CheckObject(obj, madeWithIt);
            if (alignToSlope) obj = obj with { Rotation = TransformMath.AlignUp(obj.Rotation, scene._runtime.World.NormalAt(obj.Position.X, obj.Position.Z)) };
            return isOnGround ? OnGround(obj) : obj;
        }

        private void CheckObject(LevelObject obj, HashSet<Guid>? madeWithIt = null)
        {
            if (obj.Mesh.Length > 0 && obj.Scale.X * obj.Scale.Y * obj.Scale.Z < 0f) throw new ArgumentException("A negative scale turns a model inside out.");
            if (obj.ParentId is not { } parent || parent != obj.Id && madeWithIt?.Contains(parent) == true) return;
            if (scene._runtime.FindObject(parent) is null) throw new ArgumentException($"There's no parent object {parent}.");
            if (scene.IsSelfOrAncestor(obj.Id, parent)) throw new ArgumentException($"{obj.Id} can't go under itself.");
        }

        /// <summary>
        ///     The object standing on the ground: with its origin there, or with its lowest point when the origin is well above that.
        ///     Models that reach a bit below their origin, as plants do, are meant to be sunk in.
        /// </summary>
        private LevelObject OnGround(LevelObject obj)
        {
            var ground = GroundAt(obj.Position.X, obj.Position.Z);
            obj = obj with { Position = obj.Position with { Y = ground } };
            if (obj.Mesh.Length == 0 || MeshOf(obj.Mesh) is not { } asset || asset.BoundsMin.Y >= -0.25f * (asset.BoundsMax.Y - asset.BoundsMin.Y)) return obj;
            return obj with { Position = obj.Position with { Y = ground + TransformMath.DropOffset(obj, asset.BoundsMin, asset.BoundsMax, ground) } };
        }

        private LoadedMeshAsset? MeshOf(string path)
        {
            if (path.StartsWith("Assets/", StringComparison.Ordinal) && !scene._runtime.AssetExists(path)) throw Missing(path);
            try
            {
                return scene._runtime.LoadMesh(path);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
            {
                throw new ArgumentException($"Can't load the mesh '{path}': {ex.Message}");
            }
        }

        private static string? PositionKey(JsonObject item) =>
            item.FirstOrDefault(p => p.Key.Equals("position", StringComparison.OrdinalIgnoreCase)).Key;

        /// <summary>Fills in the height of a position that's given as [x, z] or [x, "+2.5", z].</summary>
        private ArgumentException Missing(string path)
        {
            var folder = Path.Combine(scene._objects.GetAssetsRoot(Level), Path.GetDirectoryName(path) ?? "");
            // Names end in a hash, which is easily mistaken.
            var name = Path.GetFileName(path).Split('.')[0];
            var start = name.LastIndexOf('_') is > 0 and var cut ? name[..cut] : name;
            var close = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, $"{start.Replace("*", "").Replace("?", "")}*", new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive })
                .OrderByDescending(f => Path.GetFileName(f).ToLowerInvariant().AsSpan().CommonPrefixLength(Path.GetFileName(path).ToLowerInvariant())).Take(5).Select(f => Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileName(f)).Replace('\\', '/')).ToArray() : [];
            return new ArgumentException($"There's no {path}. {(close.Length > 0 ? $"Is it one of {string.Join(", ", close)}?" : "See list_assets.")}");
        }

        // One that's missing would only show as a white decal or as nothing at all.
        private void CheckAssets(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject fields:
                    foreach (var (_, value) in fields) CheckAssets(value);
                    break;
                case JsonArray list:
                    foreach (var value in list) CheckAssets(value);
                    break;
                case JsonValue value when value.TryGetValue<string>(out var path) && (path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Prefabs/", StringComparison.Ordinal)):
                    if (!scene._runtime.AssetExists(path)) throw Missing(path);
                    break;
            }
        }

        private JsonObject Placed(JsonObject item, object of)
        {
            CheckAssets(item);
            PlaceOnGround(item, of);
            // Agents know what a view shows, not its angles.
            if (of is LevelBookmark bookmark && item.Remove("target", out var target))
            {
                var from = PositionKey(item) is { } key ? Point(item[key]) : bookmark.Position;
                var to = Vector3.Normalize(Point(target) - from);
                item["yaw"] = MathHelper.RadiansToDegrees(MathF.Atan2(to.Z, to.X));
                item["pitch"] = MathHelper.RadiansToDegrees(MathF.Asin(to.Y));
            }
            return item;

            static Vector3 Point(JsonNode? node) => node is JsonArray { Count: 3 } p
                ? new Vector3((float)p[0]!, (float)p[1]!, (float)p[2]!) : throw new ArgumentException("A bookmark's 'position' and 'target' are [x, y, z].");
        }

        private void PlaceOnGround(JsonObject item, object of)
        {
            if (of is LevelSpawn || PositionKey(item) is not { } key || item[key] is not JsonArray position) return;
            if (position.Count == 2)
                item[key] = new JsonArray((float)position[0]!, GroundAt((float)position[0]!, (float)position[1]!), (float)position[1]!);
            else if (position.Count == 3 && position[1] is JsonValue height && height.TryGetValue<string>(out var above))
                item[key] = new JsonArray((float)position[0]!, GroundAt((float)position[0]!, (float)position[2]!) + (float.TryParse(above, CultureInfo.InvariantCulture, out var up) ? up : throw new ArgumentException($"'{above}' isn't a height above the ground like \"+2.5\".")), (float)position[2]!);
        }

        private List<LevelObject> Descendants(HashSet<Guid> of)
        {
            var found = new List<LevelObject>();
            if (of.Count == 0) return found;
            var known = new HashSet<Guid>(of);
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var obj in Level.Objects)
                    if (obj.ParentId is { } parent && known.Contains(parent) && known.Add(obj.Id))
                    {
                        found.Add(obj);
                        grew = true;
                    }
            }
            return found;
        }

        private void CarryChildren(EntitiesCommand command, LevelObject from, LevelObject to, HashSet<string> except)
        {
            if (from.Position == to.Position && from.Rotation == to.Rotation) return;
            var (before, after) = (new LevelPrefabInstance { Position = from.Position, Rotation = from.Rotation }, new LevelPrefabInstance { Position = to.Position, Rotation = to.Rotation });
            foreach (var child in Descendants([from.Id]))
            {
                if (except.Contains(child.Id.ToString())) continue;
                var (position, rotation) = LevelPrefab.Carry(before, after, child.Position, child.Rotation);
                command.Apply(EntityKind.Named("object"), child, child with { Position = position, Rotation = rotation });
            }
        }

        private (EntityKind Kind, object Item)[] MembersOf(Guid instance) =>
        [
            .. Level.Objects.Where(o => o.PrefabInstanceId == instance).Select(o => (EntityKind.Named("object"), (object)o)),
            .. Level.Lights.Where(l => l.PrefabInstanceId == instance).Select(l => (EntityKind.Named("light"), (object)l)),
            .. Level.Volumes.Where(v => v.PrefabInstanceId == instance).Select(v => (EntityKind.Named("volume"), (object)v))
        ];

        private static (Vector3 Position, Vector3 Rotation)? PlaceOf(object item) => item switch
        {
            LevelObject o => (o.Position, o.Rotation),
            LevelLight l => (l.Position, l.Rotation),
            LevelVolume v => (v.Position, v.Rotation),
            LevelAudioEmitter a => (a.Position, Vector3.Zero),
            LevelDecal d => (d.Position, d.Rotation),
            LevelProbe p => (p.Position, p.Rotation),
            _ => null
        };

        private static object MovedTo(object item, Vector3 position, Vector3 rotation, float scale) => item switch
        {
            LevelObject o => o with { Position = position, Rotation = rotation, Scale = o.Scale * scale },
            LevelLight l => l with { Position = position, Rotation = rotation, Radius = l.Radius * scale },
            LevelVolume v => v with { Position = position, Rotation = rotation, Extents = v.Extents * scale },
            LevelAudioEmitter a => a with { Position = position },
            LevelDecal d => d with { Position = position, Rotation = rotation, Scale = d.Scale * scale },
            LevelProbe p => p with { Position = position, Rotation = rotation, HalfExtents = p.HalfExtents * scale },
            _ => item
        };

        private static float DistanceTo(object item, Vector2 at) => item switch
        {
            LevelSpline { Points.Count: > 0 } spline => spline.Points.Min(p => (p.Position.Xz - at).Length),
            LevelWaterBody water => (water.Center - at).Length,
            LevelSpawn spawn => (spawn.Position - at).Length,
            LevelBookmark bookmark => (bookmark.Position.Xz - at).Length,
            LevelOffMeshLink link => (link.Start.Xz - at).Length,
            _ => PlaceOf(item) is { } place ? (place.Position.Xz - at).Length : float.MaxValue
        };

        private static string NameOf(object item) => item.GetType().GetProperty("Name")?.GetValue(item) as string ?? "";
        private static IReadOnlyList<string> TagsOf(object item) => item.GetType().GetProperty("Tags")?.GetValue(item) as IReadOnlyList<string> ?? [];

        // What tells one from another at a glance.
        private static JsonObject Brief(EntityKind kind, object item)
        {
            if (item is LevelSpline spline)
                return new JsonObject
                {
                    ["id"] = spline.Id.ToString(), ["name"] = spline.Name, ["kind"] = spline.Kind.ToString(), ["width"] = spline.Width, ["points"] = spline.Points.Count,
                    ["paved"] = spline.Road is not null, ["from"] = spline.Points.Count > 0 ? ToArray(spline.Points[0].Position) : null,
                    ["to"] = spline.Points.Count > 0 ? ToArray(spline.Points[^1].Position) : null
                };
            var brief = new JsonObject { ["id"] = kind.IdOf(item) };
            var all = McpJson.ToNode(item);
            foreach (var field in (ReadOnlySpan<string>)["name", "kind", "type", "mesh", "position", "rotation", "scale", "center", "elevation", "start", "end", "parentId", "tags"])
                if (all[field] is { } value && !(value is JsonArray { Count: 0 }) && !(field == "rotation" && value is JsonArray r && r.All(v => (float)v! == 0f))
                    && !(field == "scale" && value is JsonArray s && s.All(v => (float)v! == 1f))) brief[field] = value.DeepClone();
            return brief;
        }

        private static object Describe(ComponentFieldSchema field) => new
        {
            name = field.JsonName, type = field.Kind.ToString(), min = field.HasMin ? field.Min : (double?)null, max = field.HasMax ? field.Max : (double?)null,
            choices = field.EnumNames, fields = field.NestedFields?.Select(Describe)
        };

        private static JsonArray ToArray(Vector3 v) => new(MathF.Round(v.X, 3), MathF.Round(v.Y, 3), MathF.Round(v.Z, 3));
        private static Vector2 ToVector2(float[] v, string name) => v.Length switch
        {
            2 => new Vector2(v[0], v[1]),
            3 => new Vector2(v[0], v[2]),
            _ => throw new ArgumentException($"'{name}' is [x, z].")
        };
        private static Vector3 ToVector3(float[] v, string name) => v.Length == 3 ? new Vector3(v[0], v[1], v[2]) : throw new ArgumentException($"'{name}' is [x, y, z].");
    }
}
