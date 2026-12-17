using Sundex.Components.Inputs;
using Sundex.Editor;
using Sundex.Testing;

namespace Sundex.Render3D.Landscape.Tests;

// Shares the UI's frame loop with the tests that run an editor.
[Collection("VulkanGpu")]
public sealed class ScrubFieldTests
{
    [Fact]
    public void DraggingAFiniteRange_SetsTheValueUnderThePointer_OnTheStepGrid()
    {
        var ui = new TestUIContext();
        var field = new ScrubField(ui) { Min = 0, Max = 10, Step = 0.1, Value = 5, Width = 200, Height = 24 };
        field.Layout();
        double? reported = null;
        field.OnValueChanged = f => reported = ((NumericInput)f).Value;

        // Pressed left of where 5 sits: the value jumps to the pointer, not by how far it moved.
        Assert.True(field.HandlePress(20, 5));
        ui.Focus(field); // UIContext focuses what was pressed, after the press
        field.HandlePointerDrag(22, 5);
        Assert.Equal(5, field.Value);

        // 140 px into a 200 px field is 70% of the range.
        field.HandlePointerDrag(140, 5);
        Assert.Equal(7, field.Value!.Value, 9);
        Assert.Equal(7, reported!.Value, 9);
        Assert.False(field.IsFocused, "a drag isn't typing");

        field.HandlePointerDrag(1000, 5);
        Assert.Equal(10, field.Value);
        field.HandlePointerDrag(-50, 5);
        Assert.Equal(0, field.Value);
        Assert.True(field.HandlePointerRelease(-50, 5), "a drag isn't also a click");
    }

    [Fact]
    public void DraggingAnOpenRange_MovesOneStepEvery4Px()
    {
        var field = new ScrubField(new TestUIContext()) { Step = 0.5, Value = 1 };
        field.HandlePress(0, 0);
        // 21 px left is 5.25 steps, which snaps to 5: 1 - 2.5.
        field.HandlePointerDrag(-21, 0);
        Assert.Equal(-1.5, field.Value!.Value, 9);
    }

    [Fact]
    public void AClickWithoutADrag_SelectsTheNumberToTypeOverIt()
    {
        var field = new ScrubField(new TestUIContext()) { Step = 1, Value = 42 };
        field.HandlePress(10, 5);
        field.HandlePointerRelease(10, 5);
        Assert.Equal(42, field.Value);
        Assert.Equal("42", field.SelectedText);
    }
}
