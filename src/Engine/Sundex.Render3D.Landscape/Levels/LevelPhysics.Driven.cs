using OpenTK.Mathematics;
using Sundex.Physics;

namespace Sundex.Render3D.Landscape.Levels;

// Objects that go where the app moves them, such as doors that a graph turns.
public sealed partial class LevelPhysics
{
    /// <summary>The kinematic body of an object that the app moves.</summary>
    internal sealed class DrivenBody(Guid id, BodyId body, Vector3d position, Quaternion rotation)
    {
        public readonly Guid Id = id;
        public readonly BodyId Body = body;

        // Where it was after the last step, and where it's to be after the next ones.
        public Vector3d Stepped = position, Position = position;
        public Quaternion SteppedRotation = rotation, Rotation = rotation;
        public bool Resting = true;
    }

    private readonly List<DrivenBody> _driven = [];

    /// <summary>
    ///     The characters that walk through the level. Objects the app moves push them, and wait when they can't get out of
    ///     the way.
    /// </summary>
    public List<KinematicCharacterController> Characters { get; } = [];

    /// <summary>
    ///     Replaces the collider of <paramref name="obj" /> by one that moves. Like those of falling objects it's a box or
    ///     hull, since triangle meshes only collide where they're put.
    /// </summary>
    internal DrivenBody Drive(LevelObject obj, bool collides)
    {
        RemoveObject(obj.Id);
        var rotation = RotationOf(obj.Rotation);
        var userData = LandscapeColliders.UserData(ColliderKind.LevelObject);
        var body = Physics.CreateBody(BodyType.Kinematic, (Vector3d)obj.Position, rotation, userData);
        _bodies[obj.Id] = new ObjectEntry(body, obj.Collider, obj.Mesh, obj.Scale, Moves: false, Driven: true);
        _objects[body] = obj.Id;
        var driven = new DrivenBody(obj.Id, body, (Vector3d)obj.Position, rotation);
        _driven.Add(driven);
        if (collides && obj.Collider != ColliderMode.None)
            AddMovingShape(body, obj, LoadAsset(obj.Mesh), Vector3.Zero, Quaternion.Identity,
                new ShapeOptions { UserData = userData, Category = CollisionLayers.Moving });
        return driven;
    }

    /// <summary>Makes <paramref name="child" />'s collider part of the body of <paramref name="owner" />, which the app moves.</summary>
    internal void Attach(DrivenBody driven, LevelObject owner, LevelObject child)
    {
        RemoveObject(child.Id);
        if (child.Collider == ColliderMode.None) return;
        AttachShape(driven.Body, owner, child, CollisionLayers.Moving);
    }

    /// <summary>
    ///     Moves the body to a new place. When that puts it into a character that has no room to step aside, it stays where it
    ///     was and this returns false.
    /// </summary>
    internal bool TryMove(DrivenBody driven, in Pose pose)
    {
        var (position, rotation) = pose;
        if (driven.Position == (Vector3d)position && driven.Rotation == rotation) return true;
        Physics.SetTransform(driven.Body, (Vector3d)position, rotation);
        foreach (var character in Characters)
        {
            if (character.StepAside()) continue;
            Physics.SetTransform(driven.Body, driven.Position, driven.Rotation);
            Rest(driven);
            return false;
        }
        Physics.WakeTouching(driven.Body);
        driven.Position = (Vector3d)position;
        driven.Rotation = rotation;
        driven.Resting = false;
        return true;
    }

    /// <summary>Puts the body somewhere at once, whatever is there.</summary>
    internal void Place(DrivenBody driven, in Pose pose)
    {
        driven.Position = driven.Stepped = (Vector3d)pose.Position;
        driven.Rotation = driven.SteppedRotation = pose.Rotation;
        Physics.SetTransform(driven.Body, driven.Position, driven.Rotation);
        Rest(driven);
    }

    /// <summary>Whether physics moves the object by itself, as <see cref="MoveObjects" /> lets it.</summary>
    public bool IsFalling(Guid id) => FindMoving(id) is not null;

    /// <summary>Puts an object that falls by itself somewhere else, at rest.</summary>
    internal void Teleport(MovingObject moving, in Pose pose)
    {
        moving.From = moving.To = (Vector3d)pose.Position;
        moving.FromRotation = moving.ToRotation = pose.Rotation;
        Physics.SetTransform(moving.Body, moving.To, moving.ToRotation);
        Physics.SetLinearVelocity(moving.Body, Vector3.Zero);
        Physics.SetAngularVelocity(moving.Body, Vector3.Zero);
    }

    /// <summary>Moves a volume that's under a moving object along with it.</summary>
    internal void PlaceVolume(Guid id, in Pose pose)
    {
        if (_volumeBodies.TryGetValue(id, out var volume)) Physics.SetTransform(volume.Body, (Vector3d)pose.Position, pose.Rotation);
    }

    // Gives the bodies the speed that takes them to where they're moved in the steps left, so they push what they touch and
    // carry what stands on them.
    private void AimDriven(int stepsLeft)
    {
        foreach (var driven in _driven)
        {
            if (driven.Resting) continue;
            var share = 1.0 / stepsLeft;
            Physics.SetTransform(driven.Body, driven.Stepped, driven.SteppedRotation);
            var position = Vector3d.Lerp(driven.Stepped, driven.Position, share);
            var rotation = Quaternion.Slerp(driven.SteppedRotation, driven.Rotation, (float)share);
            Physics.SetLinearVelocity(driven.Body, (Vector3)(position - driven.Stepped) / TimeStep);
            (rotation * Quaternion.Invert(driven.SteppedRotation)).ToAxisAngle(out var axis, out var angle);
            if (angle > MathF.PI) angle -= MathF.Tau;
            Physics.SetAngularVelocity(driven.Body, axis * (angle / TimeStep));
            driven.Stepped = position;
            driven.SteppedRotation = rotation;
        }
    }

    // Puts the bodies exactly where they were moved, which is where characters run into them.
    private void SettleDriven()
    {
        foreach (var driven in _driven)
        {
            if (driven.Resting) continue;
            Physics.SetTransform(driven.Body, driven.Position, driven.Rotation);
            if (driven.Stepped == driven.Position && driven.SteppedRotation == driven.Rotation) Rest(driven);
        }
    }

    private void Rest(DrivenBody driven)
    {
        driven.Resting = true;
        Physics.SetLinearVelocity(driven.Body, Vector3.Zero);
        Physics.SetAngularVelocity(driven.Body, Vector3.Zero);
    }
}
