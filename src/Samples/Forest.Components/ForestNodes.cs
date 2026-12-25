using Sundex.Scripting;

namespace Forest.Components;

/// <summary>Nodes that graphs of the forest can use.</summary>
public static class ForestNodes
{
    [SundexNode("forest/warmth", Description = "How warm it is this far from a campfire: 1 at the fire and 0 past its reach.", Pure = true)]
    [return: Socket(Name = "warmth")]
    public static float Warmth([Socket("Metres to the fire.")] float distance, [Socket("The warmth radius of the campfire.")] float radius = 6.5f) =>
        radius <= 0f ? 0f : Math.Clamp(1f - distance / radius, 0f, 1f);
}
