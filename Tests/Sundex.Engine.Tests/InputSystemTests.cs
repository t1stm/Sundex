using OpenTK.Mathematics;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Sundex.Engine.Input;

namespace Sundex.Engine.Tests;

public class InputSystemTests
{
    private static KeyboardInput MakeKeyboard(Keys[]? held = null, Keys[]? pressed = null, Keys[]? released = null)
    {
        KeySet h = default, p = default, r = default;
        if (held is not null) foreach (var k in held) h.Add(k);
        if (pressed is not null) foreach (var k in pressed) p.Add(k);
        if (released is not null) foreach (var k in released) r.Add(k);
        return new KeyboardInput(h, p, r);
    }

    private static GamepadInput MakeGamepad(
        uint buttons = 0,
        uint prevButtons = 0,
        Vector2? leftStick = null,
        Vector2? rightStick = null,
        float lt = 0f,
        float rt = 0f)
    {
        var slot = new GamepadSlot(
            isConnected: true,
            buttons: buttons,
            previousButtons: prevButtons,
            leftStick: leftStick ?? Vector2.Zero,
            rightStick: rightStick ?? Vector2.Zero,
            leftTrigger: lt,
            rightTrigger: rt);
        return new GamepadInput(slot);
    }

    [Fact]
    public void KeyboardInput_TracksHeldPressedReleased()
    {
        var kb = MakeKeyboard(held: [Keys.W], pressed: [Keys.W], released: [Keys.S]);
        Assert.True(kb.IsKeyDown(Keys.W));
        Assert.True(kb.IsKeyPressed(Keys.W));
        Assert.False(kb.IsKeyReleased(Keys.W));
        Assert.True(kb.IsKeyReleased(Keys.S));
        Assert.True(kb.IsAnyKeyReleased);
    }

    [Fact]
    public void GamepadInput_RadialDeadzoneAndResponseCurve()
    {
        // Inside deadzone -> zero
        Assert.Equal(Vector2.Zero, GamepadInput.ApplyRadialDeadzone(new Vector2(0.10f, 0.08f), 0.15f));

        // Halfway between deadzone (0.2) and 1.0 is 0.6 -> rescaled 0.5 linear, 0.25 quadratic
        var linear = GamepadInput.ApplyRadialDeadzone(new Vector2(0.6f, 0f), 0.2f, 1f);
        Assert.InRange(linear.X, 0.499f, 0.501f);
        Assert.InRange(linear.Y, -1e-5f, 1e-5f);

        var quad = GamepadInput.ApplyRadialDeadzone(new Vector2(0.6f, 0f), 0.2f, 2f);
        Assert.InRange(quad.X, 0.249f, 0.251f);

        // Magnitude > 1 clamped to unit circle
        var over = GamepadInput.ApplyRadialDeadzone(new Vector2(1f, 1f), 0.15f, 1f);
        Assert.InRange(over.Length, 0.999f, 1.001f);

        // Trigger deadzone
        Assert.Equal(0f, GamepadInput.ApplyTriggerDeadzone(0.04f, 0.05f));
        Assert.InRange(GamepadInput.ApplyTriggerDeadzone(0.525f, 0.05f), 0.499f, 0.501f);
    }

    [Fact]
    public void GamepadInput_BrowserInteropAndFourSlots()
    {
        var raw = new BrowserGamepadState
        {
            Connected = 1,
            Buttons = GamepadSlot.Bit(GamepadButton.A) | GamepadSlot.Bit(GamepadButton.RightBumper),
            LeftX = 0.5f,
            LeftY = -1f, // browser up is -1 -> normalized +1
            LeftTrigger = 0.25f,
            RightTrigger = 0.9f
        };
        var slot = GamepadSlot.FromBrowser(in raw, previousButtons: GamepadSlot.Bit(GamepadButton.B));
        var input = new GamepadInput(default, slot);

        Assert.Equal(1, input.ConnectedCount);
        Assert.Equal(1, input.PrimaryIndex);
        Assert.True(input.IsButtonPressed(GamepadButton.A));
        Assert.True(input.IsButtonReleased(GamepadButton.B));
        Assert.InRange(input.LeftStick.Y, 0.999f, 1.001f);
        Assert.InRange(input.RightTrigger, 0.899f, 0.901f);
    }

    [Fact]
    public void Composite2D_NormalizesDiagonalsAndCombinesWithGamepadStick()
    {
        var sys = new InputSystem();
        var map = new InputActionMap().AddVector2(
            "Move",
            InputBinding.Composite2D(Keys.W, Keys.S, Keys.A, Keys.D),
            InputBinding.FromGamepadStick(rightStick: false, deadzone: 0.15f));
        sys.PushContext("Gameplay", 0, map);

        // Diagonal W + D should be normalized to length 1
        sys.Update(MakeKeyboard(held: [Keys.W, Keys.D]), default);
        var move = sys.GetVector2("Move");
        Assert.InRange(move.Length, 0.999f, 1.001f);
        Assert.True(move.X > 0.7f && move.Y > 0.7f);

        // Opposing W + S cancels
        sys.Update(MakeKeyboard(held: [Keys.W, Keys.S]), default);
        Assert.Equal(Vector2.Zero, sys.GetVector2("Move"));

        // Gamepad stick drives same Move action
        sys.Update(default, default, MakeGamepad(leftStick: new Vector2(0f, 1f)));
        move = sys.GetVector2("Move");
        Assert.InRange(move.Y, 0.999f, 1.001f);
        Assert.Equal(InputDeviceKind.Gamepad, sys.ActiveDeviceKind);
    }

    [Fact]
    public void ContextStack_HigherPriorityConsumesMatchedBindings()
    {
        var sys = new InputSystem();
        var gameplay = new InputActionMap()
            .AddDigital("Jump", InputBinding.FromKey(Keys.Space), InputBinding.FromGamepadButton(GamepadButton.A))
            .AddDigital("Interact", InputBinding.FromKey(Keys.E), InputBinding.FromGamepadButton(GamepadButton.X));
        var ui = new InputActionMap()
            .AddDigital("Confirm", InputBinding.FromKey(Keys.Space))
            .AddDigital("Cancel", InputBinding.FromKey(Keys.Escape));

        sys.PushContext("Gameplay", priority: 0, gameplay);
        sys.PushContext("UI", priority: 100, ui);

        // Space is bound in UI, so UI gets Confirm and Gameplay does NOT jump.
        // E is NOT bound in UI, so Gameplay still receives Interact.
        sys.Update(MakeKeyboard(held: [Keys.Space, Keys.E], pressed: [Keys.Space, Keys.E]), default);
        Assert.True(sys.IsPressed("Confirm", "UI"));
        Assert.False(sys.IsPressed("Jump", "Gameplay"));
        Assert.False(sys.IsHeld("Jump", "Gameplay"));
        Assert.True(sys.IsPressed("Interact", "Gameplay"));

        // Pop UI -> Gameplay now receives Space.
        sys.PopContext("UI");
        sys.Update(MakeKeyboard(held: [Keys.Space], pressed: [Keys.Space]), default);
        Assert.True(sys.IsPressed("Jump", "Gameplay"));
    }

    [Fact]
    public void ChordModifiers_OnlyConsumeWhenModifierActive()
    {
        var sys = new InputSystem();
        var editor = new InputActionMap().AddDigital("Save", InputBinding.FromKey(Keys.S, InputModifiers.Control));
        var camera = new InputActionMap().AddVector2("Move", InputBinding.Composite2D(Keys.W, Keys.S, Keys.A, Keys.D));

        sys.PushContext("Camera", priority: 0, camera);
        sys.PushContext("Editor", priority: 50, editor);

        // Plain S without Ctrl -> Camera moves backward, Save does not fire
        sys.Update(MakeKeyboard(held: [Keys.S], pressed: [Keys.S]), default);
        Assert.False(sys.IsPressed("Save", "Editor"));
        Assert.InRange(sys.GetVector2("Move", "Camera").Y, -1.01f, -0.99f);

        // Ctrl+S -> Editor Save fires and consumes S from Camera
        sys.Update(MakeKeyboard(held: [Keys.LeftControl, Keys.S], pressed: [Keys.S]), default);
        Assert.True(sys.IsPressed("Save", "Editor"));
        Assert.Equal(Vector2.Zero, sys.GetVector2("Move", "Camera"));
    }

    [Fact]
    public void ActiveDeviceTracking_AndDisplayLabelsSwitch()
    {
        var sys = new InputSystem();
        var map = new InputActionMap()
            .AddDigital("Interact", InputBinding.FromKey(Keys.E), InputBinding.FromGamepadButton(GamepadButton.A));
        sys.PushContext("Gameplay", 0, map);

        var changes = new List<InputDeviceKind>();
        sys.ActiveDeviceChanged += d => changes.Add(d);

        Assert.Equal("E", sys.GetDisplayLabel("Interact"));

        sys.Update(default, default, MakeGamepad(buttons: GamepadSlot.Bit(GamepadButton.A)));
        Assert.Equal(InputDeviceKind.Gamepad, sys.ActiveDeviceKind);
        Assert.Equal("A", sys.GetDisplayLabel("Interact"));

        sys.Update(MakeKeyboard(held: [Keys.W], pressed: [Keys.W]), default, default);
        Assert.Equal(InputDeviceKind.KeyboardMouse, sys.ActiveDeviceKind);
        Assert.Equal("E", sys.GetDisplayLabel("Interact"));

        Assert.Equal([InputDeviceKind.Gamepad, InputDeviceKind.KeyboardMouse], changes);
    }

    [Fact]
    public void RebindingAndJsonRoundtrip_PreservesCustomBindings()
    {
        var sys = new InputSystem();
        var map = new InputActionMap()
            .AddDigital("Jump", InputBinding.FromKey(Keys.Space), InputBinding.FromGamepadButton(GamepadButton.A))
            .AddAxis("Throttle", InputBinding.FromGamepadAxis(GamepadAxis.RightTrigger));
        sys.PushContext("Gameplay", 0, map);

        InputBinding? rebound = null;
        sys.BeginRebind("Gameplay", "Jump", slotIndex: 0, onComplete: b => rebound = b);
        Assert.True(sys.IsRebinding);

        // Pressing modifier alone does not complete rebind
        sys.Update(MakeKeyboard(held: [Keys.LeftShift], pressed: [Keys.LeftShift]), default);
        Assert.True(sys.IsRebinding);

        // Pressing J with Shift held captures Shift+J
        sys.Update(MakeKeyboard(held: [Keys.LeftShift, Keys.J], pressed: [Keys.J]), default);
        Assert.False(sys.IsRebinding);
        Assert.NotNull(rebound);
        Assert.Equal(Keys.J, rebound!.Key);
        Assert.Equal(InputModifiers.Shift, rebound.Modifiers);

        var tmpPath = Path.Combine(Path.GetTempPath(), $"sundex-bindings-{Guid.NewGuid():N}.snx.json");
        try
        {
            sys.SaveBindingsToFile(tmpPath);

            var restored = new InputSystem();
            var defaultMap = new InputActionMap()
                .AddDigital("Jump", InputBinding.FromKey(Keys.Space), InputBinding.FromGamepadButton(GamepadButton.A))
                .AddAxis("Throttle", InputBinding.FromGamepadAxis(GamepadAxis.RightTrigger));
            restored.PushContext("Gameplay", 0, defaultMap);

            Assert.True(restored.LoadBindingsFromFile(tmpPath));
            Assert.Equal("Shift+J", restored.GetDisplayLabel("Jump", InputDeviceKind.KeyboardMouse));
            Assert.Equal("A", restored.GetDisplayLabel("Jump", InputDeviceKind.Gamepad));

            // Shift+J now triggers Jump, Space no longer does
            restored.Update(MakeKeyboard(held: [Keys.Space], pressed: [Keys.Space]), default);
            Assert.False(restored.IsPressed("Jump"));

            restored.Update(MakeKeyboard(held: [Keys.LeftShift, Keys.J], pressed: [Keys.J]), default);
            Assert.True(restored.IsPressed("Jump"));
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }
    }
}
