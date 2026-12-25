using OpenTK.Mathematics;
using Sundex.Physics;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Scripting;

internal static class ObjectNodes
{
    private const string World = "world";
    private const string Placed = "placed";
    private const string Smooth = "smooth";
    private const string ObjectSocket = "The object, or this one when it's left empty.";
    private const string SpaceOption = "world for the level's axes, or placed for the object's own, from how it's placed under its parent.";
    private const string EasingOption = "smooth starts and ends slowly, linear keeps one speed.";
    private const string Blocked = "False when someone was in the way and couldn't step aside.";

    [SundexNode("object/getPosition", DisplayName = "Get position", Description = "Where an object is.", Pure = true)]
    [return: Socket(Name = "position")]
    public static Vector3 GetPosition(NodeContext c, [Socket(ObjectSocket)] Guid @object) => c.Runtime.PoseOf(@object)?.Position ?? default;

    [SundexNode("object/setPosition", DisplayName = "Set position", Description = "Puts an object somewhere at once, with everything under it.")]
    [return: Socket(Blocked, Name = "moved")]
    public static bool SetPosition(NodeContext c, [Socket(ObjectSocket)] Guid @object, Vector3 position)
    {
        c.Host.Claim(@object, Channel.Position);
        return c.Runtime.PoseOf(@object) is { } pose && c.Runtime.TryMoveObject(@object, pose with { Position = position });
    }

    [SundexNode("object/getRotation", DisplayName = "Get rotation", Description = "How an object is turned.", Pure = true)]
    public static void GetRotation(NodeContext c, [Socket(ObjectSocket)] Guid @object,
        [Socket("Degrees around x, then y, then z.")] out Vector3 rotation,
        [Socket("How many degrees it's turned from how it was placed, whatever the axis.")] out float angle,
        [NodeChoice(SpaceOption, Choices = [World, Placed])] string space = World)
    {
        (rotation, angle) = (default, 0f);
        if (c.Runtime.PoseOf(@object) is not { } pose || c.Runtime.RestPoseOf(@object) is not { } rest) return;
        var turn = Quaternion.Invert(rest.Rotation) * pose.Rotation;
        angle = Degrees(turn);
        rotation = EulerAngles.FromMatrix(Matrix3.CreateFromQuaternion(space == Placed ? turn : pose.Rotation));
    }

    [SundexNode("object/setRotation", DisplayName = "Set rotation", Description = "Turns an object at once, with everything under it.")]
    [return: Socket(Blocked, Name = "moved")]
    public static bool SetRotation(NodeContext c, [Socket(ObjectSocket)] Guid @object,
        [Socket("Degrees around x, then y, then z.")] Vector3 rotation,
        [NodeChoice(SpaceOption, Choices = [World, Placed])] string space = World)
    {
        c.Host.Claim(@object, Channel.Rotation);
        return c.Runtime.PoseOf(@object) is { } pose
               && c.Runtime.TryMoveObject(@object, pose with { Rotation = Target(c, @object, rotation, space) });
    }

    [SundexNode("object/moveTo", DisplayName = "Move to", Description =
        "Moves an object somewhere over some seconds, with everything under it. It pushes what it touches, and waits while someone in the way can't step aside.")]
    public static IEnumerator<float> MoveTo(NodeContext c, [Socket(ObjectSocket)] Guid @object, Vector3 position, float seconds = 1f,
        [NodeChoice(EasingOption, Choices = [Smooth, "linear"])] string easing = Smooth)
    {
        var claim = c.Host.Claim(@object, Channel.Position);
        if (c.Runtime.PoseOf(@object) is not { } from) yield break;
        for (var t = 0f; t < 1f;)
        {
            yield return 0f;
            if (!c.Host.Owns(@object, Channel.Position, claim)) yield return NodeContext.Cancelled;
            if (c.Runtime.PoseOf(@object) is not { } now) yield break;
            var next = Advance(t, seconds, c.DeltaTime);
            if (c.Runtime.TryMoveObject(@object, now with { Position = Vector3.Lerp(from.Position, position, Ease(next, easing)) })) t = next;
        }
    }

    [SundexNode("object/rotateTo", DisplayName = "Rotate to", Description =
        "Turns an object over some seconds the short way round, with everything under it. It pushes what it touches, and waits while someone in the way can't step aside.")]
    public static IEnumerator<float> RotateTo(NodeContext c, [Socket(ObjectSocket)] Guid @object,
        [Socket("Degrees around x, then y, then z.")] Vector3 rotation, float seconds = 1f,
        [NodeChoice(SpaceOption, Choices = [World, Placed])] string space = World,
        [NodeChoice(EasingOption, Choices = [Smooth, "linear"])] string easing = Smooth)
    {
        var claim = c.Host.Claim(@object, Channel.Rotation);
        if (c.Runtime.PoseOf(@object) is not { } from) yield break;
        for (var t = 0f; t < 1f;)
        {
            yield return 0f;
            if (!c.Host.Owns(@object, Channel.Rotation, claim)) yield return NodeContext.Cancelled;
            if (c.Runtime.PoseOf(@object) is not { } now) yield break;
            var next = Advance(t, seconds, c.DeltaTime);
            var turned = Quaternion.Slerp(from.Rotation, Target(c, @object, rotation, space), Ease(next, easing));
            if (c.Runtime.TryMoveObject(@object, now with { Rotation = turned })) t = next;
        }
    }

    [SundexNode("object/setVisible", DisplayName = "Set visible", Description = "Shows or hides an object and everything under it. What's hidden doesn't collide or give light.")]
    public static void SetVisible(NodeContext c, [Socket(ObjectSocket)] Guid @object, bool visible = true) => c.Runtime.SetObjectVisible(@object, visible);

    [SundexNode("object/isVisible", DisplayName = "Is visible", Description = "Whether an object is shown.", Pure = true)]
    [return: Socket(Name = "visible")]
    public static bool IsVisible(NodeContext c, [Socket(ObjectSocket)] Guid @object) => c.Runtime.IsObjectVisible(@object);

    [SundexNode("object/setCollider", DisplayName = "Set collider", Description = "Turns the collider of an object on or off.")]
    public static void SetCollider(NodeContext c, [Socket(ObjectSocket)] Guid @object, bool enabled = true) => c.Runtime.SetObjectCollides(@object, enabled);

    [SundexNode("object/setHint", DisplayName = "Set hint", Description = "Changes what the screen says next to the key for On interact of this graph.")]
    public static void SetHint(NodeContext c, string hint = "Use") => c.SetHint(hint);

    [SundexNode("object/spawn", Description = "Places the objects of a prefab, or a mesh, until the level stops. Lights and volumes that the prefab keeps outside of its objects are left out.")]
    [return: Socket("The new object, the first one of a prefab.", Name = "object")]
    public static Guid Spawn(NodeContext c, [Socket("A prefab or mesh of the level.")] string asset, Vector3 position,
        [Socket("Degrees around x, then y, then z.")] Vector3 rotation) => c.Host.Spawn(asset, position, rotation);

    [SundexNode("object/destroy", Description = "Takes an object and everything under it out of the level until it stops, and ends its graphs.")]
    public static void Destroy(NodeContext c, [Socket(ObjectSocket)] Guid @object) => c.Host.Destroy(@object);

    [SundexNode("object/findByName", DisplayName = "Find by name", Description = "The object with a name that is closest to this one.", Pure = true)]
    public static void FindByName(NodeContext c, string name, [Socket("Empty when there's none.")] out Guid @object, out bool found)
    {
        @object = c.Host.FindNearest(c.Self, name, static (obj, wanted) => obj.Name == wanted);
        found = @object != Guid.Empty;
    }

    [SundexNode("object/findByTag", DisplayName = "Find by tag", Description = "The object with a tag that is closest to this one.", Pure = true)]
    public static void FindByTag(NodeContext c, string tag, [Socket("Empty when there's none.")] out Guid @object, out bool found)
    {
        @object = c.Host.FindNearest(c.Self, tag, static (obj, wanted) => obj.Tags.Contains(wanted));
        found = @object != Guid.Empty;
    }

    [SundexNode("object/parent", Description = "The object that an object is under.", Pure = true)]
    public static void Parent(NodeContext c, [Socket(ObjectSocket)] Guid @object, [Socket("Empty when it's under none.")] out Guid parent, out bool found)
    {
        parent = c.Runtime.FindObject(@object)?.Data.ParentId ?? Guid.Empty;
        found = parent != Guid.Empty;
    }

    [SundexNode("object/distance", Description = "How many metres two objects are apart.", Pure = true)]
    [return: Socket(Name = "distance")]
    public static float Distance(NodeContext c, [Socket(ObjectSocket)] Guid a, [Socket(ObjectSocket)] Guid b) =>
        c.Runtime.PoseOf(a) is { } from && c.Runtime.PoseOf(b) is { } to ? (to.Position - from.Position).Length : 0f;

    [SundexNode("physics/addImpulse", DisplayName = "Add impulse", Description = "Shoves an object that physics moves.")]
    public static void AddImpulse(NodeContext c, [Socket(ObjectSocket)] Guid @object, [Socket("Direction and strength, in kilograms times metres per second.")] Vector3 impulse)
    {
        if (c.Host.FallingBody(@object, out var physics) is { } body) physics.ApplyImpulse(body, impulse, physics.GetPosition(body));
    }

    [SundexNode("physics/setVelocity", DisplayName = "Set velocity", Description = "Changes the speed of an object that physics moves.")]
    public static void SetVelocity(NodeContext c, [Socket(ObjectSocket)] Guid @object, [Socket("Metres per second.")] Vector3 velocity)
    {
        if (c.Host.FallingBody(@object, out var physics) is { } body) physics.SetLinearVelocity(body, velocity);
    }

    [SundexNode("physics/getVelocity", DisplayName = "Get velocity", Description = "The speed of an object that physics moves.", Pure = true)]
    [return: Socket("Metres per second.", Name = "velocity")]
    public static Vector3 GetVelocity(NodeContext c, [Socket(ObjectSocket)] Guid @object) =>
        c.Host.FallingBody(@object, out var physics) is { } body ? physics.GetLinearVelocity(body) : default;

    [SundexNode("physics/castRay", DisplayName = "Cast ray", Description = "Finds the first thing with a collider in a direction. Players aren't found.")]
    public static void CastRay(NodeContext c, Vector3 origin, [Socket("It needn't be 1 long.", Default = "[0,-1,0]")] Vector3 direction,
        [Socket("How far to look, in metres.", Default = "10")] float reach,
        out bool hit, out Vector3 point, [Socket("The direction the surface faces.")] out Vector3 normal,
        [Socket("Empty when it's the ground or a tree.")] out Guid @object, [Socket("In metres.")] out float distance)
    {
        (hit, point, normal, @object, distance) = (false, origin, default, Guid.Empty, reach);
        if (c.Runtime.Physics is not { } physics || direction.LengthSquared < 1e-12f || reach <= 0f) return;
        if (!physics.Physics.CastRay((Vector3d)origin, direction.Normalized() * reach, out var found, CollisionLayers.Solid & ~CollisionLayers.Character)) return;
        (hit, point, normal, distance) = (true, (Vector3)found.Point, found.Normal, found.Fraction * reach);
        @object = physics.FindObject(found.Shape) ?? Guid.Empty;
    }

    private static Quaternion Target(NodeContext c, Guid id, Vector3 rotation, string space)
    {
        var turn = Pose.RotationOf(rotation);
        return space == Placed && c.Runtime.RestPoseOf(id) is { } rest ? rest.Rotation * turn : turn;
    }

    private static float Degrees(Quaternion turn) =>
        MathHelper.RadiansToDegrees(2f * MathF.Atan2(turn.Xyz.Length, MathF.Abs(turn.W)));

    internal static float Advance(float t, float seconds, float dt) => seconds <= 0f ? 1f : MathF.Min(1f, t + dt / seconds);

    private static float Ease(float t, string easing) => easing == Smooth ? MathNodes.Smooth(t) : t;
}
