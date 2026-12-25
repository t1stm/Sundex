namespace Sundex.Scripting;

internal static class FlowNodes
{
    [SundexNode("flow/branch", Description = "Goes on with one of two ways.", Flows = ["true", "false"])]
    public static int Branch([Socket("Which way to go on.")] bool condition) => condition ? 0 : 1;

    [SundexNode("flow/sequence", Description = "Goes on with one way after the other.", Flows = ["1", "2"])]
    [NodeOption("outputs", "2", "How many ways there are, up to 16.")]
    public static void Sequence(NodeContext c)
    {
        for (var i = 0; i < c.FlowCount; i++) c.Run(i);
    }

    [SundexNode("flow/doOnce", DisplayName = "Do once", Description = "Goes on only the first time, until it's reset.",
        FlowInputs = ["in", "reset"], Flows = ["out"])]
    public static int DoOnce(NodeContext c)
    {
        if (c.FlowInput == 1)
        {
            c.State = 0;
            return -1;
        }
        return c.State++ == 0 ? 0 : -1;
    }

    [SundexNode("flow/flipFlop", DisplayName = "Flip flop", Description = "Goes on with a and b in turn.", Flows = ["a", "b"])]
    public static int FlipFlop(NodeContext c, [Socket("Whether it's the turn of a.")] out bool isA)
    {
        c.State ^= 1;
        isA = c.State == 1;
        return isA ? 0 : 1;
    }

    [SundexNode("flow/forLoop", DisplayName = "For loop", Description = "Runs the body for each whole number from start up to, but not including, end.",
        Flows = ["body", "done"])]
    [NodeOutput("index", GraphValueType.Int, "The number it's at.")]
    public static int ForLoop(NodeContext c, int start = 0, int end = 10)
    {
        for (var i = start; i < end; i++)
        {
            c.Out(0, i);
            c.Run(0);
        }
        return 1;
    }

    [SundexNode("flow/whileLoop", DisplayName = "While loop", Description = "Runs the body for as long as the condition is true.", Flows = ["body", "done"])]
    public static int WhileLoop(NodeContext c, bool condition)
    {
        for (var more = condition; more; more = c.Reread(0).Bool) c.Run(0);
        return 1;
    }

    [SundexNode("flow/switchInt", DisplayName = "Switch", Description = "Goes on with the way that has the value's name, or with default.", Flows = ["0", "1", "default"])]
    public static int SwitchInt(NodeContext c, int value, [NodeChoice("Whole numbers with commas between them.")] string cases = "0,1")
    {
        // The definition has one flow for each case, in the same order.
        var at = 0;
        foreach (var part in cases.AsSpan().Split(','))
        {
            if (int.TryParse(cases.AsSpan(part), out var number) && number == value) return at;
            at++;
        }
        return c.FlowCount - 1;
    }

    internal static IEnumerable<string> Cases(string cases) => cases.Split(',', StringSplitOptions.TrimEntries).Distinct().Take(16);

    [SundexNode("flow/delay", Description = "Goes on with done after some seconds. Reaching it again while it waits starts it over.")]
    [NodeOutput("id", GraphValueType.Int, "What cancel delay takes to stop this one.")]
    public static IEnumerator<float> Delay(NodeContext c, float seconds = 1f)
    {
        c.Out(0, c.Node + 1);
        yield return seconds;
    }

    [SundexNode("flow/cancelDelay", DisplayName = "Cancel delay", Description = "Stops a delay of this graph, or any other node that goes on over time.")]
    public static void CancelDelay(NodeContext c, [Socket("The id of the delay, or 0 for all of them.")] int id = 0) =>
        c.Cancel(id > 0 ? id - 1 : null);

    [SundexNode("event/send", DisplayName = "Send event", Category = "Events",
        Description = "Runs the custom events with this name, in the next frame.")]
    [NodeOption("type", "\"float\"", "The type of the value.",
        Choices = ["bool", "int", "float", "float2", "float3", "float4", "string", "object"])]
    public static void Send(NodeContext c,
        [NodeChoice("The name of the event.")] string name = "",
        [NodeChoice("Which graphs get it: those of an object, those of all objects with a tag, or only this one.", Choices = ["object", "tag", "self"])] string to = "object",
        [Socket("The object, when it goes to one.")] Guid @object = default,
        [Socket("The tag, when it goes to objects with one.")] string tag = "",
        [Socket("What to send with it.")] GraphValue value = default) =>
        c.SendEvent(name, to, @object, tag, value);

    [SundexNode("variable/get", DisplayName = "Get variable", Category = "Variables", Description = "The value of a variable.", Pure = true)]
    [return: Socket]
    public static GraphValue GetVariable(NodeContext c, [NodeChoice("The variable.")] string variable = "") => c.Variable(variable);

    [SundexNode("variable/set", DisplayName = "Set variable", Category = "Variables", Description = "Changes a variable.")]
    [return: Socket]
    public static GraphValue SetVariable(NodeContext c, GraphValue value, [NodeChoice("The variable.")] string variable = "")
    {
        c.SetVariable(variable, value);
        return value;
    }

    [SundexNode("debug/log", Description = "Writes text to the log.")]
    public static void Log(NodeContext c, string text = "") => c.Host.Log(c.Self, text);

    [SundexNode("debug/showText", DisplayName = "Show text", Description = "Shows text on the screen for a moment.")]
    public static void ShowText(NodeContext c, string text = "", float seconds = 3f) => c.Host.ShowText(text, seconds);
}
