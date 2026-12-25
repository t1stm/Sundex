namespace Sundex.Scripting;

/// <summary>The nodes that start a flow. <see cref="ScriptHost" /> raises them.</summary>
internal static class EventNodes
{
    public const string OnStart = "event/onStart";
    public const string OnTick = "event/onTick";
    public const string OnInteract = "event/onInteract";
    public const string OnTriggerEnter = "event/onTriggerEnter";
    public const string OnTriggerExit = "event/onTriggerExit";
    public const string OnSunset = "event/onSunset";
    public const string OnSunrise = "event/onSunrise";
    public const string OnTime = "event/onTime";
    public const string Custom = "event/custom";

    public static readonly NodeDefinition[] Definitions =
    [
        Event(OnStart, "On start", "Runs once when the level starts."),
        Event(OnTick, "On tick", "Runs every frame.",
            [
                new ValueSocket("deltaTime", GraphValueType.Float, Description: "Seconds since the last frame."),
                new ValueSocket("time", GraphValueType.Float, Description: "Seconds since the level started.")
            ]),
        Event(OnInteract, "On interact", "Runs when the player looks at the object from up close and presses E.",
            [new ValueSocket("playerPosition", GraphValueType.Float3, Description: "Where the player's feet are.")],
            [new NodeOption("hint", "\"Use\"", Description: "What the screen says next to the key.")]),
        Event(OnTriggerEnter, "On trigger enter", "Runs when something gets into a trigger volume.", TriggerOutputs, [TriggerVolume]),
        Event(OnTriggerExit, "On trigger exit", "Runs when something leaves a trigger volume.", TriggerOutputs, [TriggerVolume]),
        Event(OnSunset, "On sunset", "Runs when the sun goes down."),
        Event(OnSunrise, "On sunrise", "Runs when the sun comes up."),
        Event(OnTime, "On time", "Runs when the clock gets to an hour of the day.",
            options: [new NodeOption("hour", "8", Description: "The hour, from 0 to 24. 7.5 is half past seven.")]),
        Event(Custom, "Custom event", "Runs when a send node sends the event with this name.",
            [new ValueSocket("value", GraphValueType.Float, Description: "What was sent with it.", Generic: true)],
            [new NodeOption("name", "\"\"", Description: "The name of the event."), GenericType("The type of the value that comes with it.")])
    ];

    private static ValueSocket[] TriggerOutputs =>
    [
        new("volume", GraphValueType.Object, Description: "The volume."),
        new("visitor", GraphValueType.Object, Description: "The object that got in or out, or empty for the player."),
        new("isPlayer", GraphValueType.Bool, Description: "Whether it was the player.")
    ];

    private static NodeOption TriggerVolume => new("volume", "\"\"", Description: "The name of the volume, or empty for the volumes under the object.");

    private static NodeOption GenericType(string description) => new("type", "\"float\"", ValueTypes, description);

    /// <summary>The types an option can pick, as graphs save them.</summary>
    private static readonly string[] ValueTypes = ["bool", "int", "float", "float2", "float3", "float4", "string", "object"];

    private static NodeDefinition Event(string type, string name, string description, ValueSocket[]? outputs = null, NodeOption[]? options = null) =>
        new(type, name, "Events", NodeKind.Event, description, [], ["out"], [], outputs ?? [], options ?? []);
}
