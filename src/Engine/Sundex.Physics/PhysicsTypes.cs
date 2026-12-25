using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace Sundex.Physics;

/// <summary>How a body moves: never, only where the app puts it, or under forces and collisions.</summary>
public enum BodyType
{
    Static,
    Kinematic,
    Dynamic
}

/// <summary>A body in a <see cref="PhysicsWorld" />. The default value is no body.</summary>
public readonly record struct BodyId(ulong Value)
{
    public bool IsNull => Value == 0;
}

/// <summary>A shape on a body in a <see cref="PhysicsWorld" />. The default value is no shape.</summary>
public readonly record struct ShapeId(ulong Value)
{
    public bool IsNull => Value == 0;
}

/// <summary>
///     Collision category bits. A shape collides with another, and a query sees a shape, when each one's category is in
///     the other's mask.
/// </summary>
public static class CollisionLayers
{
    public const ulong Default = 1;
    public const ulong Terrain = 1 << 1;
    public const ulong Trees = 1 << 2;
    public const ulong Character = 1 << 3;
    public const ulong Sensor = 1 << 4;
    public const ulong Water = 1UL << 5;

    /// <summary>Things that go where the app moves them, such as doors. Characters step aside for them.</summary>
    public const ulong Moving = 1UL << 6;
    public const ulong All = ulong.MaxValue;

    /// <summary>What a walking character runs into: everything but sensors and water volumes.</summary>
    public const ulong Solid = All & ~(Sensor | Water);
}

/// <summary>How a new shape collides and what it weighs.</summary>
public readonly record struct ShapeOptions
{
    public ShapeOptions()
    {
    }

    public float Friction { get; init; } = 0.6f;
    public float Restitution { get; init; }

    /// <summary>Kilograms per cubic metre; it sets a dynamic body's mass.</summary>
    public float Density { get; init; } = 1000f;

    public ulong Category { get; init; } = CollisionLayers.Default;
    public ulong Mask { get; init; } = CollisionLayers.All;

    /// <summary>Returned with hits on the shape, to tell the app which of its things it belongs to.</summary>
    public ulong UserData { get; init; }

    /// <summary>A sensor detects shapes entering and leaving it without colliding with them.</summary>
    public bool IsSensor { get; init; }

    /// <summary>Whether the shape shows up in sensors' events. Only spheres, capsules, boxes and hulls do.</summary>
    public bool SensorEvents { get; init; }

    internal Native.ShapeDesc ToNative() => new()
    {
        Category = Category,
        Mask = Mask,
        UserData = UserData,
        Friction = Friction,
        Restitution = Restitution,
        Density = Density,
        Flags = (IsSensor ? Native.ShapeSensor : 0) | (SensorEvents ? Native.ShapeSensorEvents : 0)
    };
}

/// <summary>Where a ray hit a shape. <see cref="Fraction" /> is how far along the ray, from 0 to 1.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct RayHit
{
    public readonly Vector3d Point;
    public readonly Vector3 Normal;
    public readonly float Fraction;
    public readonly ShapeId Shape;
    public readonly ulong UserData;
}

/// <summary>A shape that entered (<see cref="Began" />) or left a sensor during the last step.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct SensorEvent
{
    public readonly ShapeId Sensor;
    public readonly ShapeId Visitor;
    private readonly int _begin;
    private readonly int _padding;

    public bool Began => _begin != 0;
}
