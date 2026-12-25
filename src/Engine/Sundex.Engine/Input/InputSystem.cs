using System.Text.Json;
using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;

namespace Sundex.Engine.Input;

/// <summary>
///     Evaluates named input actions across a prioritized context stack with binding consumption,
///     automatic device tracking (<see cref="InputDeviceKind" />), interactive rebinding, and JSON persistence.
/// </summary>
public sealed class InputSystem
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly List<ContextEntry> _contexts = [];
    private readonly Dictionary<(string Context, string Action), ActionRuntimeState> _states = new();
    private long _pushCounter;
    private RebindRequest? _rebind;

    public InputDeviceKind ActiveDeviceKind { get; private set; } = InputDeviceKind.KeyboardMouse;
    public event Action<InputDeviceKind>? ActiveDeviceChanged;

    public bool IsRebinding => _rebind is not null;

    /// <summary>Active contexts ordered from highest priority to lowest.</summary>
    public IReadOnlyList<InputContext> ActiveContexts =>
        _contexts.Where(c => c.Context.Enabled).Select(c => c.Context).ToArray();

    public InputContext RegisterContext(InputContext context)
    {
        RemoveContext(context.Name);
        _contexts.Add(new ContextEntry(context, ++_pushCounter));
        SortContexts();
        return context;
    }

    public InputContext PushContext(string name, int priority, InputActionMap? map = null, bool consumeMatchedBindings = true) =>
        RegisterContext(new InputContext(name, priority, map, consumeMatchedBindings));

    public bool PopContext(string name) => RemoveContext(name);

    public bool RemoveContext(string name)
    {
        var idx = _contexts.FindIndex(c => string.Equals(c.Context.Name, name, StringComparison.Ordinal));
        if (idx < 0) return false;
        _contexts.RemoveAt(idx);
        return true;
    }

    public bool TryGetContext(string name, out InputContext context)
    {
        foreach (var entry in _contexts)
        {
            if (string.Equals(entry.Context.Name, name, StringComparison.Ordinal))
            {
                context = entry.Context;
                return true;
            }
        }

        context = null!;
        return false;
    }

    public void SetContextEnabled(string name, bool enabled)
    {
        if (TryGetContext(name, out var ctx)) ctx.Enabled = enabled;
    }

    public bool IsContextActive(string name) =>
        TryGetContext(name, out var ctx) && ctx.Enabled;

    /// <summary>
    ///     Starts capturing the next pressed key, mouse button, or gamepad button into the specified binding slot.
    /// </summary>
    public void BeginRebind(
        string contextName,
        string actionName,
        int slotIndex,
        Action<InputBinding?>? onComplete = null,
        Keys cancelKey = Keys.Escape)
    {
        _rebind = new RebindRequest(contextName, actionName, slotIndex, onComplete, cancelKey);
    }

    public void CancelRebind()
    {
        if (_rebind is null) return;
        var cb = _rebind.OnComplete;
        _rebind = null;
        cb?.Invoke(null);
    }

    /// <summary>Polls one frame of raw hardware input across all active contexts.</summary>
    public void Update(KeyboardInput keyboard, PointerInput pointer, GamepadInput gamepad = default)
    {
        UpdateActiveDevice(keyboard, pointer, gamepad);

        if (_rebind is not null)
        {
            ClearActionStates();
            ProcessRebind(keyboard, pointer, gamepad);
            return;
        }

        SortContexts();

        var consumed = new ConsumedMask();

        foreach (var entry in _contexts)
        {
            var ctx = entry.Context;
            if (!ctx.Enabled)
            {
                ResetContextStates(ctx);
                continue;
            }

            var contextConsumed = new ConsumedMask();

            foreach (var (actionName, action) in ctx.Map.Actions)
            {
                var key = (ctx.Name, actionName);
                _states.TryGetValue(key, out var prev);
                var next = EvaluateAction(action, keyboard, pointer, gamepad, in consumed, ref contextConsumed, prev.Held);
                _states[key] = next;
            }

            if (ctx.ConsumeMatchedBindings)
                consumed.MergeFrom(in contextConsumed);
        }
    }

    public bool IsPressed(string action, string? contextName = null) =>
        TryFindState(action, contextName, out var state) && state.Pressed;

    public bool IsHeld(string action, string? contextName = null) =>
        TryFindState(action, contextName, out var state) && state.Held;

    public bool IsReleased(string action, string? contextName = null) =>
        TryFindState(action, contextName, out var state) && state.Released;

    public float GetAxis(string action, string? contextName = null) =>
        TryFindState(action, contextName, out var state) ? state.Axis : 0f;

    public Vector2 GetVector2(string action, string? contextName = null) =>
        TryFindState(action, contextName, out var state) ? state.Vector : Vector2.Zero;

    /// <summary>
    ///     Returns a short UI prompt label (e.g. <c>"E"</c> or <c>"A"</c>) matching <see cref="ActiveDeviceKind" />
    ///     or an explicitly requested <paramref name="device" />.
    /// </summary>
    public string? GetDisplayLabel(string action, InputDeviceKind? device = null, string? contextName = null)
    {
        var preferred = device ?? ActiveDeviceKind;
        InputAction? found = null;

        if (contextName is not null)
        {
            if (TryGetContext(contextName, out var ctx))
                ctx.Map.TryGetAction(action, out found);
        }
        else
        {
            foreach (var entry in _contexts)
            {
                if (!entry.Context.Enabled) continue;
                if (entry.Context.Map.TryGetAction(action, out found)) break;
            }
        }

        if (found is null || found.Bindings.Count == 0) return null;

        foreach (var b in found.Bindings)
            if (b.DeviceKind == preferred)
                return b.FormatLabel();

        return found.Bindings[0].FormatLabel();
    }

    /// <summary>Returns the standard per-user bindings path <c>$LOCAL/&lt;appName&gt;/bindings.snx.json</c>.</summary>
    public static string GetBindingsPath(string appName)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            local = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(local, appName, "bindings.snx.json");
    }

    public void SaveBindings(string appName) => SaveBindingsToFile(GetBindingsPath(appName));

    public bool LoadBindings(string appName) => LoadBindingsFromFile(GetBindingsPath(appName));

    public void SaveBindingsToFile(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, ExportBindingsJson());
    }

    public bool LoadBindingsFromFile(string path)
    {
        if (!File.Exists(path)) return false;
        ImportBindingsJson(File.ReadAllText(path));
        return true;
    }

    public string ExportBindingsJson()
    {
        var dto = new BindingsFileDto();
        foreach (var entry in _contexts)
        {
            var actions = new Dictionary<string, List<InputBinding>>(StringComparer.Ordinal);
            foreach (var (name, action) in entry.Context.Map.Actions)
                actions[name] = action.Bindings.Select(b => b.Clone()).ToList();
            dto.Contexts[entry.Context.Name] = actions;
        }

        return JsonSerializer.Serialize(dto, JsonOptions);
    }

    public void ImportBindingsJson(string json)
    {
        var dto = JsonSerializer.Deserialize<BindingsFileDto>(json, JsonOptions);
        if (dto?.Contexts is null) return;

        foreach (var (contextName, actions) in dto.Contexts)
        {
            if (!TryGetContext(contextName, out var ctx)) continue;
            foreach (var (actionName, bindings) in actions)
            {
                if (!ctx.Map.TryGetAction(actionName, out var action)) continue;
                action.Bindings = bindings.Select(b => b.Clone()).ToList();
            }
        }
    }

    private bool TryFindState(string action, string? contextName, out ActionRuntimeState state)
    {
        if (contextName is not null)
            return _states.TryGetValue((contextName, action), out state);

        foreach (var entry in _contexts)
        {
            if (!entry.Context.Enabled) continue;
            if (entry.Context.Map.TryGetAction(action, out _) &&
                _states.TryGetValue((entry.Context.Name, action), out state))
                return true;
        }

        state = default;
        return false;
    }

    private void SortContexts()
    {
        _contexts.Sort(static (a, b) =>
        {
            var prio = b.Context.Priority.CompareTo(a.Context.Priority);
            return prio != 0 ? prio : b.Order.CompareTo(a.Order);
        });
    }

    private void ResetContextStates(InputContext ctx)
    {
        foreach (var actionName in ctx.Map.Actions.Keys)
            _states[(ctx.Name, actionName)] = default;
    }

    private void ClearActionStates()
    {
        foreach (var entry in _contexts)
            ResetContextStates(entry.Context);
    }

    private void UpdateActiveDevice(KeyboardInput keyboard, PointerInput pointer, GamepadInput gamepad)
    {
        var kbMouseActive =
            keyboard.IsAnyKeyDown || keyboard.IsAnyKeyPressed ||
            pointer.IsAnyButtonDown ||
            pointer.Delta.LengthSquared > 4f ||
            pointer.ScrollDelta.LengthSquared > 0f;

        var padActive = gamepad.HasAnyActivity();
        var touchActive = pointer.IsTouch && pointer.IsAnyButtonDown;

        InputDeviceKind next = ActiveDeviceKind;
        if (touchActive) next = InputDeviceKind.Touch;
        else if (padActive && !kbMouseActive) next = InputDeviceKind.Gamepad;
        else if (kbMouseActive && !padActive) next = InputDeviceKind.KeyboardMouse;

        if (next != ActiveDeviceKind)
        {
            ActiveDeviceKind = next;
            ActiveDeviceChanged?.Invoke(next);
        }
    }

    private void ProcessRebind(KeyboardInput keyboard, PointerInput pointer, GamepadInput gamepad)
    {
        var req = _rebind!;

        if (req.CancelKey != Keys.Unknown && keyboard.IsKeyPressed(req.CancelKey))
        {
            CancelRebind();
            return;
        }

        InputBinding? captured = null;

        // Keyboard capture (ignore standalone modifier keys so chords like Ctrl+S can be captured).
        if (keyboard.IsAnyKeyPressed)
        {
            var pressedWithoutMods = keyboard.Pressed;
            RemoveModifierKeys(ref pressedWithoutMods);
            if (pressedWithoutMods.TryGetFirst(out var key))
            {
                var mods = ReadModifiers(keyboard);
                captured = InputBinding.FromKey(key, mods);
            }
        }

        // Mouse button capture
        if (captured is null)
        {
            foreach (var btn in Enum.GetValues<MouseButton>())
            {
                if (pointer.IsButtonPressed(btn))
                {
                    captured = InputBinding.FromMouseButton(btn, ReadModifiers(keyboard));
                    break;
                }
            }
        }

        // Gamepad button capture
        if (captured is null)
        {
            for (var i = 0; i < GamepadInput.MaxGamepads; i++)
            {
                var pad = gamepad[i];
                if (pad.IsConnected && pad.TryGetFirstPressedButton(out var gbtn))
                {
                    captured = InputBinding.FromGamepadButton(gbtn, -1);
                    break;
                }
            }
        }

        if (captured is null) return;

        if (TryGetContext(req.ContextName, out var ctx) &&
            ctx.Map.TryGetAction(req.ActionName, out var action))
        {
            if (req.SlotIndex >= 0 && req.SlotIndex < action.Bindings.Count)
                action.Bindings[req.SlotIndex] = captured;
            else
                action.Bindings.Add(captured);
        }

        var cb = req.OnComplete;
        _rebind = null;
        cb?.Invoke(captured);
    }

    private static ActionRuntimeState EvaluateAction(
        InputAction action,
        KeyboardInput keyboard,
        PointerInput pointer,
        GamepadInput gamepad,
        in ConsumedMask alreadyConsumed,
        ref ConsumedMask contextConsumed,
        bool wasHeld)
    {
        var held = false;
        var pressedEdge = false;
        var releasedEdge = false;
        var axis = 0f;
        var boundedVec = Vector2.Zero;
        var unboundedVec = Vector2.Zero;

        var activeMods = ReadModifiers(keyboard);

        foreach (var b in action.Bindings)
        {
            switch (b.Kind)
            {
                case InputBindingKind.Key:
                {
                    var modMatch = ModifiersMatch(b.Modifiers, activeMods);
                    if (b.Modifiers == InputModifiers.None || modMatch)
                        contextConsumed.Keys.Add(b.Key);

                    if (alreadyConsumed.Keys.Contains(b.Key) || !modMatch) break;

                    var down = keyboard.IsKeyDown(b.Key);
                    var isPressed = keyboard.IsKeyPressed(b.Key);
                    var isReleased = keyboard.IsKeyReleased(b.Key);

                    held |= down;
                    pressedEdge |= isPressed;
                    releasedEdge |= isReleased;
                    if (down) axis = MathF.Max(axis, 1f * b.Scale);
                    break;
                }

                case InputBindingKind.MouseButton:
                {
                    var modMatch = ModifiersMatch(b.Modifiers, activeMods);
                    var bit = PointerInput.Bit(b.MouseButton);
                    if (b.Modifiers == InputModifiers.None || modMatch)
                        contextConsumed.MouseButtons |= bit;

                    if ((alreadyConsumed.MouseButtons & bit) != 0 || !modMatch) break;

                    var down = pointer.IsButtonDown(b.MouseButton);
                    var isPressed = pointer.IsButtonPressed(b.MouseButton);
                    var isReleased = pointer.IsButtonReleased(b.MouseButton);

                    held |= down;
                    pressedEdge |= isPressed;
                    releasedEdge |= isReleased;
                    if (down) axis = MathF.Max(axis, 1f * b.Scale);
                    break;
                }

                case InputBindingKind.MouseDelta:
                {
                    contextConsumed.MouseDelta = true;
                    if (alreadyConsumed.MouseDelta) break;

                    var delta = pointer.Delta * b.Scale;
                    if (b.InvertY) delta.Y = -delta.Y;
                    unboundedVec += delta;
                    axis += delta.X;
                    break;
                }

                case InputBindingKind.MouseScroll:
                {
                    contextConsumed.MouseScroll = true;
                    if (alreadyConsumed.MouseScroll) break;

                    var scroll = b.VerticalScroll ? pointer.ScrollDelta.Y : pointer.ScrollDelta.X;
                    axis += scroll * b.Scale;
                    unboundedVec += pointer.ScrollDelta * b.Scale;
                    break;
                }

                case InputBindingKind.GamepadButton:
                {
                    var padIdx = ResolvePadIndex(gamepad, b.PadIndex);
                    if (padIdx < 0) break;

                    var bit = GamepadSlot.Bit(b.GamepadButton);
                    contextConsumed.MarkGamepadButton(padIdx, bit);
                    if (alreadyConsumed.IsGamepadButtonConsumed(padIdx, bit)) break;

                    var pad = gamepad[padIdx];
                    var down = pad.IsButtonDown(b.GamepadButton);
                    held |= down;
                    pressedEdge |= pad.IsButtonPressed(b.GamepadButton);
                    releasedEdge |= pad.IsButtonReleased(b.GamepadButton);
                    if (down) axis = MathF.Max(axis, 1f * b.Scale);
                    break;
                }

                case InputBindingKind.GamepadAxis:
                {
                    var padIdx = ResolvePadIndex(gamepad, b.PadIndex);
                    if (padIdx < 0) break;

                    var bit = 1u << (int)b.GamepadAxis;
                    contextConsumed.MarkGamepadAxis(padIdx, bit);
                    if (alreadyConsumed.IsGamepadAxisConsumed(padIdx, bit)) break;

                    var val = gamepad[padIdx].GetAxis(b.GamepadAxis, b.Deadzone, b.ResponseExponent) * b.Scale;
                    if (MathF.Abs(val) > MathF.Abs(axis)) axis = val;
                    if (val > 0.5f) held = true;
                    break;
                }

                case InputBindingKind.GamepadStick:
                {
                    var padIdx = ResolvePadIndex(gamepad, b.PadIndex);
                    if (padIdx < 0) break;

                    var axisMask = b.RightStick
                        ? (1u << (int)GamepadAxis.RightX) | (1u << (int)GamepadAxis.RightY)
                        : (1u << (int)GamepadAxis.LeftX) | (1u << (int)GamepadAxis.LeftY);
                    contextConsumed.MarkGamepadAxis(padIdx, axisMask);
                    if (alreadyConsumed.IsGamepadAxisConsumed(padIdx, axisMask)) break;

                    var pad = gamepad[padIdx];
                    var stick = b.RightStick
                        ? pad.GetRightStick(b.Deadzone, b.ResponseExponent)
                        : pad.GetLeftStick(b.Deadzone, b.ResponseExponent);
                    if (b.InvertY) stick.Y = -stick.Y;
                    stick *= b.Scale;
                    boundedVec += stick;
                    if (MathF.Abs(stick.X) > MathF.Abs(axis)) axis = stick.X;
                    break;
                }

                case InputBindingKind.Composite1D:
                {
                    contextConsumed.Keys.Add(b.Left);
                    contextConsumed.Keys.Add(b.Right);

                    var val = 0f;
                    if (!alreadyConsumed.Keys.Contains(b.Left) && keyboard.IsKeyDown(b.Left)) val -= 1f;
                    if (!alreadyConsumed.Keys.Contains(b.Right) && keyboard.IsKeyDown(b.Right)) val += 1f;
                    val *= b.Scale;
                    if (MathF.Abs(val) > MathF.Abs(axis)) axis = val;
                    boundedVec.X += val;
                    if (val != 0f) held = true;
                    break;
                }

                case InputBindingKind.Composite2D:
                {
                    contextConsumed.Keys.Add(b.Up);
                    contextConsumed.Keys.Add(b.Down);
                    contextConsumed.Keys.Add(b.Left);
                    contextConsumed.Keys.Add(b.Right);

                    var v = Vector2.Zero;
                    if (!alreadyConsumed.Keys.Contains(b.Up) && keyboard.IsKeyDown(b.Up)) v.Y += 1f;
                    if (!alreadyConsumed.Keys.Contains(b.Down) && keyboard.IsKeyDown(b.Down)) v.Y -= 1f;
                    if (!alreadyConsumed.Keys.Contains(b.Right) && keyboard.IsKeyDown(b.Right)) v.X += 1f;
                    if (!alreadyConsumed.Keys.Contains(b.Left) && keyboard.IsKeyDown(b.Left)) v.X -= 1f;
                    if (v.LengthSquared > 1f) v = Vector2.Normalize(v);
                    if (b.InvertY) v.Y = -v.Y;
                    v *= b.Scale;
                    boundedVec += v;
                    if (v.LengthSquared > 0f) held = true;
                    break;
                }
            }
        }

        if (boundedVec.LengthSquared > 1f)
            boundedVec = Vector2.Normalize(boundedVec);

        var finalVec = boundedVec + unboundedVec;
        var pressed = pressedEdge || (held && !wasHeld);
        var released = releasedEdge || (!held && wasHeld);

        return new ActionRuntimeState(held, pressed, released, axis, finalVec);
    }

    private static int ResolvePadIndex(GamepadInput gamepad, int requestedIndex)
    {
        if (requestedIndex >= 0)
            return requestedIndex < GamepadInput.MaxGamepads && gamepad[requestedIndex].IsConnected
                ? requestedIndex
                : -1;
        return gamepad.PrimaryIndex;
    }

    private static InputModifiers ReadModifiers(KeyboardInput kb)
    {
        var mods = InputModifiers.None;
        if (kb.IsKeyDown(Keys.LeftControl) || kb.IsKeyDown(Keys.RightControl)) mods |= InputModifiers.Control;
        if (kb.IsKeyDown(Keys.LeftShift) || kb.IsKeyDown(Keys.RightShift)) mods |= InputModifiers.Shift;
        if (kb.IsKeyDown(Keys.LeftAlt) || kb.IsKeyDown(Keys.RightAlt)) mods |= InputModifiers.Alt;
        if (kb.IsKeyDown(Keys.LeftSuper) || kb.IsKeyDown(Keys.RightSuper)) mods |= InputModifiers.Super;
        return mods;
    }

    private static bool ModifiersMatch(InputModifiers required, InputModifiers active) =>
        required == InputModifiers.None || (active & required) == required;

    private static void RemoveModifierKeys(ref KeySet set)
    {
        set.Remove(Keys.LeftControl);
        set.Remove(Keys.RightControl);
        set.Remove(Keys.LeftShift);
        set.Remove(Keys.RightShift);
        set.Remove(Keys.LeftAlt);
        set.Remove(Keys.RightAlt);
        set.Remove(Keys.LeftSuper);
        set.Remove(Keys.RightSuper);
    }

    private sealed record ContextEntry(InputContext Context, long Order);

    private sealed record RebindRequest(
        string ContextName,
        string ActionName,
        int SlotIndex,
        Action<InputBinding?>? OnComplete,
        Keys CancelKey);

    private readonly record struct ActionRuntimeState(
        bool Held,
        bool Pressed,
        bool Released,
        float Axis,
        Vector2 Vector);

    private struct ConsumedMask
    {
        public KeySet Keys;
        public uint MouseButtons;
        public bool MouseDelta;
        public bool MouseScroll;
        private uint _gpBtn0, _gpBtn1, _gpBtn2, _gpBtn3;
        private uint _gpAxis0, _gpAxis1, _gpAxis2, _gpAxis3;

        public void MarkGamepadButton(int idx, uint bit)
        {
            switch (idx)
            {
                case 0: _gpBtn0 |= bit; break;
                case 1: _gpBtn1 |= bit; break;
                case 2: _gpBtn2 |= bit; break;
                case 3: _gpBtn3 |= bit; break;
            }
        }

        public readonly bool IsGamepadButtonConsumed(int idx, uint bit) => idx switch
        {
            0 => (_gpBtn0 & bit) != 0,
            1 => (_gpBtn1 & bit) != 0,
            2 => (_gpBtn2 & bit) != 0,
            3 => (_gpBtn3 & bit) != 0,
            _ => false
        };

        public void MarkGamepadAxis(int idx, uint bit)
        {
            switch (idx)
            {
                case 0: _gpAxis0 |= bit; break;
                case 1: _gpAxis1 |= bit; break;
                case 2: _gpAxis2 |= bit; break;
                case 3: _gpAxis3 |= bit; break;
            }
        }

        public readonly bool IsGamepadAxisConsumed(int idx, uint bit) => idx switch
        {
            0 => (_gpAxis0 & bit) != 0,
            1 => (_gpAxis1 & bit) != 0,
            2 => (_gpAxis2 & bit) != 0,
            3 => (_gpAxis3 & bit) != 0,
            _ => false
        };

        public void MergeFrom(in ConsumedMask other)
        {
            Keys = KeySet.Union(Keys, other.Keys);
            MouseButtons |= other.MouseButtons;
            MouseDelta |= other.MouseDelta;
            MouseScroll |= other.MouseScroll;
            _gpBtn0 |= other._gpBtn0;
            _gpBtn1 |= other._gpBtn1;
            _gpBtn2 |= other._gpBtn2;
            _gpBtn3 |= other._gpBtn3;
            _gpAxis0 |= other._gpAxis0;
            _gpAxis1 |= other._gpAxis1;
            _gpAxis2 |= other._gpAxis2;
            _gpAxis3 |= other._gpAxis3;
        }
    }

    private sealed class BindingsFileDto
    {
        public Dictionary<string, Dictionary<string, List<InputBinding>>> Contexts { get; set; } = new(StringComparer.Ordinal);
    }
}
