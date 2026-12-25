using System.Globalization;
using System.Text.Json;
using OpenTK.Mathematics;
using Sundex.Components.Abstractions;
using Sundex.Components.Abstractions.Values;
using Sundex.Components.Inputs;
using Sundex.Components.Labels;
using Sundex.Components.Panels;
using Sundex.Core.Renderer.Planes;
using Sundex.ECS;
using Sundex.ECS.Components;
using Sundex.Editor.Gizmos;
using Sundex.Editor.Picking;
using Sundex.Render3D;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor;

// Dynamic ECS component plugin host, Inspector panel builder, undo-backed editing, and declarative component gizmos.
public sealed partial class EditorScene
{
    // The cards' look comes from the component-* classes in Editor.snx.ss; this is the 3D gizmo's colour.
    private static readonly Vector4 ComponentGizmoColor = new(0.98f, 0.68f, 0.22f, 0.90f);
    private const string LightEmitterType = ComponentLights.ComponentType;

    private readonly ComponentPluginHost _componentPlugins = new(registerBuiltIns: true);

    // The host the cards were last built into. The Object inspector is rebuilt whenever its tab or selection state
    // changes, and each build makes a new host, so Update compares and rebuilds the cards into the new one.
    private Panel? _componentsBuiltInto;

    public ComponentPluginHost ComponentPlugins => _componentPlugins;
    public ComponentRegistry ComponentRegistry => _componentPlugins.Registry;

    private void InitializeComponents(IReadOnlyList<string>? gameAssemblyPaths)
    {
        _componentPlugins.OnPluginReloaded += OnComponentPluginReloaded;
        if (gameAssemblyPaths is null) return;
        foreach (var path in gameAssemblyPaths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            LoadGameAssembly(path);
        }
    }

    /// <summary>Loads a game component assembly into the shadow-copied collectible plugin host and refreshes the inspector.</summary>
    public bool LoadGameAssembly(string dllPath)
    {
        try
        {
            var info = _componentPlugins.LoadAssembly(dllPath);
            Logger.Information("Loaded game component assembly '{Name}' ({Count} components) from {Path}",
                info.AssemblyName, info.ComponentCount, info.SourcePath);
            _state.StatusMessage.Value = $"Loaded {info.AssemblyName} ({info.ComponentCount} components)";
            RebuildComponentsInspector();
            return true;
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException or InvalidOperationException)
        {
            Logger.Error(ex, "Failed to load game component assembly '{Path}'", dllPath);
            _state.StatusMessage.Value = $"Failed to load plugin: {ex.Message}";
            return false;
        }
    }

    private void OnComponentPluginReloaded(PluginReloadEvent evt)
    {
        if (evt.Error is not null)
        {
            Logger.Warning("Component assembly reload retry for '{Name}': {Error}", evt.AssemblyName, evt.Error);
            return;
        }

        Logger.Information("Hot-reloaded game component assembly '{Name}' ({Count} components, reload #{Reload})",
            evt.AssemblyName, evt.ComponentCount, evt.ReloadCount);
        _state.StatusMessage.Value = $"Reloaded {evt.AssemblyName} ({evt.ComponentCount} components)";
        ShowToast($"Reloaded {evt.AssemblyName} ({evt.ComponentCount} components)", ToastSeverity.Success);
        RebuildComponentsInspector();
    }

    // The flashlight of Walk mode, and lights that objects carry as Light Emitter components, lit in the editor as the game's EcsToLightSystem lights
    // them. Hidden objects give no light.
    private void AppendComponentLights(LightTable lights, float sunAltitude)
    {
        _walk?.AddFlashlight(lights);
        ComponentLights.Append(_runtime, lights, sunAltitude);
    }

    // Whether the object draws nothing and is there for its light.
    private static bool IsLightOnly(LevelObject obj) => obj.Mesh.Length == 0 && FindLightEmitter(obj) is not null;

    private static LevelComponentData? FindLightEmitter(LevelObject obj) => ComponentLights.Find(obj.Components);

    /// <summary>
    ///     Adds an object that only gives light on top of the active object and under it, so it moves with it and goes
    ///     into its prefab. Without an active object it stands on its own.
    /// </summary>
    private void AddLightEmitter()
    {
        var parent = ActiveObject;
        // Adding another while the last one is still selected puts it beside that one.
        if (parent is not null && IsLightOnly(parent))
            parent = parent.ParentId is { } owner ? _runtime.FindObject(owner)?.Data : null;
        var position = parent?.Position ?? AddTarget(2.5f, 6f);
        if (parent is not null && _runtime.FindObject(parent.Id)?.Asset is { } asset)
        {
            var center = (asset.BoundsMin + asset.BoundsMax) * 0.5f;
            position = Vector3.TransformPosition(new Vector3(center.X, asset.BoundsMax.Y, center.Z), parent.BuildWorldMatrix());
        }
        var obj = ComponentInspectorHelper.AddComponent(
            new LevelObject { Name = "Light Emitter", Position = position, ParentId = parent?.Id },
            _componentPlugins.Registry, LightEmitterType);
        _runtime.AddObject(obj);
        SetSelection([obj.Id]);
        PushObjectChanges($"Add {obj.Name}", [new ObjectChange(obj.Id, null, obj, _runtime.IndexOf(obj.Id))]);
        _state.StatusMessage.Value = parent is null ? $"Placed {obj.Name}" : $"Added {obj.Name} to {parent.Name}";
    }

    private void DrawLightEmittersOverlay()
    {
        var sunAltitude = Ephemeris.Altitude(_runtime.DayNight.Sky.TowardSun);
        foreach (var live in _runtime.Objects)
        {
            if (live.Hidden || live.Data.Mesh.Length > 0 || FindLightEmitter(live.Data) is not { } comp) continue;
            var light = ComponentLights.Read(comp);
            var m = live.WorldMatrix;
            var (intensity, color) = _runtime.LightNow(live.Id, light.Intensity, light.Color, ComponentLights.IsScheduled(light, sunAltitude) ? 1f : 0f);
            DrawLightMarker(m.Row3.Xyz, Vector3.Normalize(-m.Row2.Xyz), light.Type, light.Radius, light.InnerCone, light.OuterCone,
                color, lit: intensity > 1e-3f, _selection.Contains(live.Id));
        }
    }

    private bool PickLightEmitter(Vector3 origin, Vector3 direction, out Guid id)
    {
        id = Guid.Empty;
        var nearest = float.MaxValue;
        var view = CurrentView();
        foreach (var live in _runtime.Objects)
        {
            if (!IsLightOnly(live.Data) || _hidden.Contains(live.Id) || _locked.Contains(live.Id)) continue;
            if (HitsLightMarker(live.WorldMatrix.Row3.Xyz, origin, direction, view, ref nearest)) id = live.Id;
        }
        return id != Guid.Empty;
    }

    // A box around a tree that an object plants, narrower than its crown so that there's room to click beside it.
    private static bool GrownTreeBox(LevelObject obj, out Vector3 min, out Vector3 max)
    {
        (min, max) = (default, default);
        if (obj.Mesh.Length > 0 || !LevelGrownTree.TryRead(obj, out var tree)) return false;
        var half = tree.Height * 0.16f;
        (min, max) = (tree.Position - new Vector3(half, 0f, half), tree.Position + new Vector3(half, tree.Height, half));
        return true;
    }

    private bool PickGrownTree(Vector3 origin, Vector3 direction, out Guid id)
    {
        id = Guid.Empty;
        var nearest = float.MaxValue;
        foreach (var live in _runtime.Objects)
        {
            if (!GrownTreeBox(live.Data, out var min, out var max) || _hidden.Contains(live.Id) || _locked.Contains(live.Id)) continue;
            var away = ((min + max) * 0.5f - origin).LengthSquared;
            if (away >= nearest || !MeshBvh.HitsBox(origin, new Vector3(1f / direction.X, 1f / direction.Y, 1f / direction.Z), min, max, 5000f)) continue;
            (nearest, id) = (away, live.Id);
        }
        return id != Guid.Empty;
    }

    private void DrawGrownTreesOverlay()
    {
        foreach (var id in _selection)
            if (_runtime.FindObject(id) is { } live && GrownTreeBox(live.Data, out var min, out var max))
                _debug.WireBox(Matrix4.Identity, min, max, ActiveColor);
    }

    private void WireComponentCallbacks()
    {
        _state.OnAddComponentMenu = anchor => OpenAddComponentMenu(anchor);
    }

    private void OpenAddComponentMenu(object anchorObj)
    {
        if (ActiveObject is not { } obj) return;
        var attached = new HashSet<string>(obj.Components.Select(c => c.Type), StringComparer.Ordinal);
        var schemas = _componentPlugins.Registry.GetSortedSchemas();

        var items = new List<MenuItemSpec>();
        string? lastCategory = null;
        foreach (var schema in schemas)
        {
            if (attached.Contains(schema.TypeId)) continue;
            if (lastCategory is not null && !string.Equals(lastCategory, schema.Category, StringComparison.OrdinalIgnoreCase))
                items.Add(MenuItemSpec.Separator);

            if (!string.Equals(lastCategory, schema.Category, StringComparison.OrdinalIgnoreCase))
            {
                items.Add(new MenuItemSpec($"— {schema.Category} —", Enabled: false));
                lastCategory = schema.Category;
            }

            var typeId = schema.TypeId;
            var displayName = schema.DisplayName;
            items.Add(new MenuItemSpec(displayName, () => AddComponentToActiveObject(typeId, displayName)));
        }

        if (items.Count == 0)
            items.Add(new MenuItemSpec("All registered components attached", Enabled: false));

        if (anchorObj is UIElement anchor)
            ContextMenu.ShowBelow(_ui, _overlay, anchor, items);
        else
            ContextMenu.ShowAt(_ui, _overlay, _lastPointer.X, _lastPointer.Y, items);
    }

    private void AddComponentToActiveObject(string typeId, string displayName)
    {
        if (ActiveObject is not { } current) return;
        var updated = ComponentInspectorHelper.AddComponent(current, _componentPlugins.Registry, typeId);
        if (ReferenceEquals(updated, current)) return;
        CommitComponentEdit(current, updated, $"Add {displayName}");
        RebuildComponentsInspector();
    }

    private void RemoveComponentFromActiveObject(string typeId, string displayName)
    {
        if (ActiveObject is not { } current) return;
        var updated = ComponentInspectorHelper.RemoveComponent(current, typeId);
        if (ReferenceEquals(updated, current)) return;
        CommitComponentEdit(current, updated, $"Remove {displayName}");
        RebuildComponentsInspector();
    }

    private void UpdateActiveComponentField(string typeId, string displayName, string[] jsonPath, JsonElement newValue, bool rebuildAfter = false)
    {
        if (ActiveObject is not { } current) return;
        var updated = ComponentInspectorHelper.UpdateComponentField(current, _componentPlugins.Registry, typeId, jsonPath, newValue);
        if (ReferenceEquals(updated, current)) return;
        CommitComponentEdit(current, updated, $"Edit {displayName}.{string.Join('.', jsonPath)}");
        if (rebuildAfter)
            RebuildComponentsInspector();
    }

    private void CommitComponentEdit(LevelObject before, LevelObject after, string description)
    {
        var idx = _runtime.IndexOf(before.Id);
        _runtime.UpdateObject(after);
        RecordPrefabOverrideIfLinked(after);
        PushObjectChanges(description, [new ObjectChange(before.Id, before, after, idx)]);
    }

    private void RebuildComponentsInspector()
    {
        var host = _componentsBuiltInto = _state.ComponentsHost;
        if (host is null) return;
        while (host.Children.Count > 0)
            host.RemoveChild(host.Children[^1]);

        if (ActiveObject is not { } obj || obj.Components.Count == 0)
        {
            host.InvalidateMeasure();
            return;
        }

        foreach (var comp in obj.Components)
        {
            var card = _componentPlugins.Registry.TryGet(comp.Type, out var reg)
                ? BuildKnownComponentCard(reg.Schema, comp)
                : BuildUnknownComponentCard(comp);
            host.AddChild(card);
        }

        host.DrawTo(_ui);
        host.InvalidateMeasure();
    }

    /// <summary>Fills a component list the inspector has just rebuilt.</summary>
    private void SyncComponentsHost()
    {
        if (!ReferenceEquals(_state.ComponentsHost, _componentsBuiltInto)) RebuildComponentsInspector();
    }

    private FlexPanel BuildKnownComponentCard(ComponentSchema schema, LevelComponentData comp)
    {
        var card = new FlexPanel(_ui) { Direction = LayoutDirection.Vertical, Classes = ["component-card"] };
        var titleLabel = new Label(_ui, schema.DisplayName) { Classes = ["component-title"] };
        var catLabel = new Label(_ui, schema.Category) { Classes = ["component-category"] };
        var removeBtn = new Button(_ui, "×")
        {
            Classes = ["component-remove"],
            OnClick = _ => RemoveComponentFromActiveObject(schema.TypeId, schema.DisplayName)
        };

        card.AddChild(new FlexPanel(_ui)
        {
            Direction = LayoutDirection.Horizontal,
            Classes = ["component-head"],
            Children = [titleLabel, catLabel, removeBtn]
        });

        string? currentGroup = null;
        foreach (var field in schema.Fields)
        {
            if (!string.IsNullOrWhiteSpace(field.Group) && !string.Equals(currentGroup, field.Group, StringComparison.Ordinal))
            {
                currentGroup = field.Group;
                card.AddChild(new Label(_ui, currentGroup) { Classes = ["component-group"] });
            }

            AddFieldControls(card, schema.TypeId, schema.DisplayName, field, comp.Data, [field.JsonName]);
        }

        return card;
    }

    private FlexPanel BuildUnknownComponentCard(LevelComponentData comp)
    {
        var card = new FlexPanel(_ui) { Direction = LayoutDirection.Vertical, Classes = ["component-card", "component-card-unloaded"] };
        var title = new Label(_ui, $"{comp.Type} (unloaded)") { Classes = ["component-category"] };
        var removeBtn = new Button(_ui, "×")
        {
            Classes = ["component-remove"],
            OnClick = _ => RemoveComponentFromActiveObject(comp.Type, comp.Type)
        };

        card.AddChild(new FlexPanel(_ui)
        {
            Direction = LayoutDirection.Horizontal,
            Classes = ["component-head"],
            Children = [title, removeBtn]
        });

        var rawText = comp.Data.ValueKind == JsonValueKind.Undefined ? "{}" : comp.Data.GetRawText();
        if (rawText.Length > 240) rawText = rawText[..240] + "…";
        card.AddChild(new Label(_ui, rawText) { Classes = ["component-raw"] });

        return card;
    }

    private void AddFieldControls(
        FlexPanel parent,
        string typeId,
        string displayName,
        ComponentFieldSchema field,
        JsonElement rootData,
        string[] jsonPath)
    {
        ComponentInspectorHelper.TryGetFieldValue(rootData, jsonPath, out var currentVal);

        switch (field.Kind)
        {
            case ComponentFieldKind.Bool:
            {
                var initial = currentVal.ValueKind == JsonValueKind.True;
                var sw = new Switch(_ui) { Value = initial };
                sw.OnValueChanged = s =>
                    UpdateActiveComponentField(typeId, displayName, jsonPath, JsonSerializer.SerializeToElement(s.Value));
                parent.AddChild(FieldRow(field.Label, sw));
                break;
            }

            case ComponentFieldKind.Int:
            case ComponentFieldKind.Float:
            case ComponentFieldKind.Double:
            {
                var isInt = field.Kind == ComponentFieldKind.Int;
                var initial = currentVal.ValueKind == JsonValueKind.Number && currentVal.TryGetDouble(out var d) ? d : 0.0;
                var step = field.HasStep ? field.Step : (isInt ? 1.0 : 0.1);

                var input = new ScrubField(_ui)
                {
                    Min = field.HasRange || field.HasMin ? field.Min : double.MinValue,
                    Max = field.HasRange || field.HasMax ? field.Max : double.MaxValue,
                    Step = step,
                    Value = initial,
                    Classes = ["prop-num"]
                };
                input.OnValueChanged = n =>
                {
                    if (n is not NumericInput ni || ni.Value is not { } val) return;
                    var el = isInt
                        ? JsonSerializer.SerializeToElement((int)Math.Round(val))
                        : field.Kind == ComponentFieldKind.Float
                            ? JsonSerializer.SerializeToElement((float)val)
                            : JsonSerializer.SerializeToElement(val);
                    UpdateActiveComponentField(typeId, displayName, jsonPath, el);
                };
                parent.AddChild(FieldRow(field.Label, input));
                break;
            }

            case ComponentFieldKind.Enum:
            {
                var names = field.EnumNames ?? [];
                var currentName = currentVal.ValueKind == JsonValueKind.String
                    ? currentVal.GetString() ?? (names.Count > 0 ? names[0] : "")
                    : (names.Count > 0 ? names[0] : "");
                Button? enumBtn = null;
                enumBtn = new Button(_ui, currentName)
                {
                    Classes = ["prop-choice"],
                    OnClick = b =>
                    {
                        var specs = new List<MenuItemSpec>(names.Count);
                        foreach (var name in names)
                        {
                            var chosen = name;
                            specs.Add(new MenuItemSpec(chosen, () =>
                            {
                                enumBtn!.Value = chosen;
                                UpdateActiveComponentField(typeId, displayName, jsonPath, JsonSerializer.SerializeToElement(chosen));
                            }));
                        }
                        ContextMenu.ShowBelow(_ui, _overlay, b, specs);
                    }
                };
                parent.AddChild(FieldRow(field.Label, enumBtn));
                break;
            }

            case ComponentFieldKind.Vector3 when field.Widget == FieldWidget.Color:
            {
                var vec = ReadVector3(currentVal, Vector3.One);
                parent.AddChild(new Label(_ui, field.Label) { Classes = ["prop-label"] });
                var picker = new ColorPicker(_ui) { Value = vec };
                picker.OnInput = p =>
                {
                    var c = p.Value;
                    UpdateActiveComponentField(typeId, displayName, jsonPath,
                        JsonSerializer.SerializeToElement(new[] { c.X, c.Y, c.Z }));
                };
                parent.AddChild(picker);
                break;
            }

            case ComponentFieldKind.Vector2:
            case ComponentFieldKind.Vector3:
            case ComponentFieldKind.Vector4:
            {
                var dims = field.Kind == ComponentFieldKind.Vector2 ? 2 : field.Kind == ComponentFieldKind.Vector3 ? 3 : 4;
                var vals = ReadVectorComponents(currentVal, dims);
                var row = new FlexPanel(_ui) { Direction = LayoutDirection.Horizontal, Classes = ["vec3"] };
                var step = field.HasStep ? field.Step : 0.1;
                for (var c = 0; c < dims; c++)
                {
                    var axis = c;
                    var num = new ScrubField(_ui) { Step = step, Value = vals[axis], Classes = [AxisClasses[axis]] };
                    num.OnValueChanged = n =>
                    {
                        if (n is not NumericInput ni || ni.Value is not { } v) return;
                        vals[axis] = (float)v;
                        UpdateActiveComponentField(typeId, displayName, jsonPath, JsonSerializer.SerializeToElement(vals));
                    };
                    row.AddChild(num);
                }
                parent.AddChild(FieldRow(field.Label, row));
                break;
            }

            case ComponentFieldKind.String when field.Widget == FieldWidget.AssetPath:
            {
                var initial = currentVal.ValueKind == JsonValueKind.String ? currentVal.GetString() ?? "" : "";
                var input = new TextInput(_ui)
                {
                    Value = initial,
                    Classes = ["prop-text"],
                    OnCommit = t => UpdateActiveComponentField(typeId, displayName, jsonPath, JsonSerializer.SerializeToElement(t.Value.Trim()))
                };
                var browseBtn = new Button(_ui, "…")
                {
                    Classes = ["component-browse"],
                    OnClick = b => OpenAssetFilterMenu(b, field.AssetFilter, chosen =>
                    {
                        input.Value = chosen;
                        UpdateActiveComponentField(typeId, displayName, jsonPath, JsonSerializer.SerializeToElement(chosen));
                    })
                };
                parent.AddChild(FieldRow(field.Label, input, browseBtn));
                break;
            }

            case ComponentFieldKind.String:
            case ComponentFieldKind.Guid:
            {
                var initial = currentVal.ValueKind == JsonValueKind.String ? currentVal.GetString() ?? "" : "";
                var input = new TextInput(_ui)
                {
                    Value = initial,
                    Classes = ["prop-text"],
                    OnCommit = t => UpdateActiveComponentField(typeId, displayName, jsonPath, JsonSerializer.SerializeToElement(t.Value))
                };
                parent.AddChild(FieldRow(field.Label, input));
                break;
            }

            case ComponentFieldKind.Struct when field.NestedFields is { Count: > 0 } nested:
            {
                parent.AddChild(new Label(_ui, field.Label) { Classes = ["component-group"] });
                var subPanel = new FlexPanel(_ui) { Direction = LayoutDirection.Vertical, Classes = ["component-nested"] };
                foreach (var childField in nested)
                {
                    var childPath = new string[jsonPath.Length + 1];
                    Array.Copy(jsonPath, childPath, jsonPath.Length);
                    childPath[^1] = childField.JsonName;
                    AddFieldControls(subPanel, typeId, displayName, childField, rootData, childPath);
                }
                parent.AddChild(subPanel);
                break;
            }
        }
    }

    private void OpenAssetFilterMenu(UIElement anchor, string? assetFilter, Action<string> onChosen)
    {
        var filters = string.IsNullOrWhiteSpace(assetFilter)
            ? []
            : assetFilter.Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var assets = filters.Length > 0 ? _runtime.EnumerateAssets(filters) : _runtime.EnumerateAssets();

        var items = new List<MenuItemSpec>();
        items.Add(new MenuItemSpec("(None)", () => onChosen("")));
        if (assets.Count > 0)
        {
            items.Add(MenuItemSpec.Separator);
            var limit = Math.Min(assets.Count, 30);
            for (var i = 0; i < limit; i++)
            {
                var path = assets[i];
                items.Add(new MenuItemSpec(path, () => onChosen(path)));
            }
        }
        else
        {
            items.Add(new MenuItemSpec("No matching level assets", Enabled: false));
        }

        ContextMenu.ShowBelow(_ui, _overlay, anchor, items);
    }

    private FlexPanel FieldRow(string labelText, params UIElement[] controls)
    {
        var row = new FlexPanel(_ui) { Direction = LayoutDirection.Horizontal, Classes = ["prop-row"] };
        row.AddChild(new Label(_ui, labelText) { Classes = ["prop-label"] });
        foreach (var ctrl in controls) row.AddChild(ctrl);
        return row;
    }

    private void DrawSelectedComponentGizmos(LevelObjectRuntime live)
    {
        var comps = live.Data.Components;
        if (comps.Count == 0) return;

        foreach (var comp in comps)
        {
            if (!_componentPlugins.Registry.TryGet(comp.Type, out var reg)) continue;
            var schema = reg.Schema;
            if (schema.Gizmo == ComponentGizmo.None) continue;

            var radius = ComponentInspectorHelper.ResolveGizmoRadius(schema, comp.Data);
            var pos = live.WorldMatrix.Row3.Xyz;
            switch (schema.Gizmo)
            {
                case ComponentGizmo.Sphere:
                    _debug.WireSphere(pos, radius, ComponentGizmoColor, width: 1.75f);
                    break;
                case ComponentGizmo.Box:
                {
                    var rot = Matrix4.CreateFromQuaternion(
                        LocalTransform.RotationFromEulerDegrees(live.Data.Rotation));
                    var boxWorld = rot * Matrix4.CreateTranslation(pos);
                    _debug.WireBox(boxWorld, new Vector3(-radius), new Vector3(radius), ComponentGizmoColor, width: 1.75f);
                    break;
                }
                case ComponentGizmo.Arrow:
                {
                    var rot = TransformMath.Rotation(live.Data.Rotation);
                    var forward = Vector3.Normalize(Vector3.TransformRow(-Vector3.UnitZ, rot));
                    var headLen = MathF.Min(0.45f, radius * 0.25f);
                    var headRad = MathF.Min(0.16f, radius * 0.1f);
                    _debug.Arrow(pos, pos + forward * radius, ComponentGizmoColor, headLen, headRad, width: 2f);
                    break;
                }
            }
        }
    }

    private static readonly string[] AxisClasses = ["axis-x", "axis-y", "axis-z", "axis-w"];

    private static Vector3 ReadVector3(JsonElement el, Vector3 fallback) =>
        el.ValueKind == JsonValueKind.Array && el.GetArrayLength() == 3
        && el[0].TryGetSingle(out var x) && el[1].TryGetSingle(out var y) && el[2].TryGetSingle(out var z)
            ? new Vector3(x, y, z)
            : fallback;

    private static float[] ReadVectorComponents(JsonElement el, int dims)
    {
        var arr = new float[dims];
        if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() == dims)
        {
            for (var i = 0; i < dims; i++)
                if (el[i].TryGetSingle(out var v)) arr[i] = v;
        }
        return arr;
    }
}
