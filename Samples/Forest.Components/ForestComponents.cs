using OpenTK.Mathematics;
using Sundex.ECS;

namespace Forest.Components;

/// <summary>Rarity tier for a <see cref="LootChest" />.</summary>
public enum LootTier
{
    Common,
    Uncommon,
    Rare,
    Relic
}

/// <summary>Nested value struct holding minimum and maximum gold drops.</summary>
public struct LootGoldRange
{
    [EditorField(Label = "Min Gold", Min = 0, Max = 10000, Step = 5)]
    public int MinGold;

    [EditorField(Label = "Max Gold", Min = 0, Max = 10000, Step = 5)]
    public int MaxGold;
}

/// <summary>Interactable forest campfire with warmth radius gizmo, flame color, and crackle audio.</summary>
[SundexComponent("forest.campfire", DisplayName = "Campfire", Category = "Gameplay", Gizmo = ComponentGizmo.Sphere)]
public struct Campfire
{
    [EditorField(Label = "Fuel (sec)", Min = 0, Max = 3600, Step = 10, Group = "Burn")]
    public float FuelSeconds;

    [EditorField(Label = "Warmth Radius", Min = 1, Max = 25, Step = 0.5, Group = "Burn", DrivesGizmoRadius = true)]
    public float WarmthRadius;

    [EditorField(Label = "Lit On Start", Group = "State")]
    public bool IsLit;

    [EditorField(Label = "Flame Color", Widget = FieldWidget.Color, Group = "Visual")]
    public Vector3 FlameColor;

    [EditorField(Label = "Sound Clip", Widget = FieldWidget.AssetPath, AssetFilter = ".ogg;.wav", Group = "Audio")]
    public string CrackleClip;

    public Campfire()
    {
        FuelSeconds = 600f;
        WarmthRadius = 6.5f;
        IsLit = true;
        FlameColor = new Vector3(1.0f, 0.55f, 0.15f);
        CrackleClip = "$shared/audio/campfire.ogg";
    }
}

/// <summary>Placeable loot container exercising enums, nested structs, and Guid fields.</summary>
[SundexComponent("forest.loot_chest", DisplayName = "Loot Chest", Category = "Gameplay", Gizmo = ComponentGizmo.Box)]
public struct LootChest
{
    [EditorField(Label = "Loot Table", Group = "Loot")]
    public string LootTableId;

    [EditorField(Label = "Tier", Group = "Loot")]
    public LootTier Tier;

    [EditorField(Label = "Locked", Group = "Access")]
    public bool Locked;

    [EditorField(Label = "Key ID", Group = "Access")]
    public Guid KeyId;

    [EditorField(Label = "Interact Range", Min = 0.5, Max = 10, Step = 0.25, Group = "Access", DrivesGizmoRadius = true)]
    public float InteractRadius;

    [EditorField(Label = "Gold Drop", Group = "Loot")]
    public LootGoldRange Gold;

    public LootChest()
    {
        LootTableId = "forest_common";
        Tier = LootTier.Common;
        Locked = false;
        KeyId = Guid.Empty;
        InteractRadius = 1.75f;
        Gold = new LootGoldRange { MinGold = 10, MaxGold = 50 };
    }
}

/// <summary>Directional NPC spawn marker with arrow gizmo and vector settings.</summary>
[SundexComponent("forest.npc_spawner", DisplayName = "NPC Spawner", Category = "AI", Gizmo = ComponentGizmo.Arrow)]
public struct NpcSpawner
{
    [EditorField(Label = "Archetype", Group = "Spawn")]
    public string Archetype;

    [EditorField(Label = "Max Active", Min = 1, Max = 32, Step = 1, Group = "Spawn")]
    public int MaxActive;

    [EditorField(Label = "Patrol Range", Min = 1, Max = 60, Step = 1, Group = "Behavior", DrivesGizmoRadius = true)]
    public float PatrolRange;

    [EditorField(Label = "Spawn Offset", Group = "Spawn")]
    public Vector3 SpawnOffset;

    [EditorField(Label = "Vision Range", Group = "Behavior")]
    public Vector2 VisionNearFar;

    public NpcSpawner()
    {
        Archetype = "forest_wolf";
        MaxActive = 3;
        PatrolRange = 12f;
        SpawnOffset = Vector3.Zero;
        VisionNearFar = new Vector2(1f, 24f);
    }
}
