using System.Diagnostics;
using OpenTK.Mathematics;
using Sundex.Physics;
using Sundex.Render3D.Landscape;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Mcp;

/// <summary>
///     Lets objects fall in a physics world of their own until they rest, a few milliseconds at a time. The level itself
///     stays as it is.
/// </summary>
internal sealed class Settling : IDisposable
{
    /// <summary>Where an object ended up. <see cref="Turned" /> is in degrees.</summary>
    public readonly record struct Rest(LevelObject Object, Vector3 Position, Quaternion Rotation, float Moved, float Turned, bool IsLost, bool StillMoves);

    private readonly LevelPhysics _physics;
    private readonly List<(LevelObject Placed, LevelObject Collider)> _left = [];
    private readonly List<(LevelObject Object, BodyId Body, Vector3d Position, Quaternion Rotation)> _movers = [];
    private readonly List<Vector3> _places = [];
    private int _added;
    private int _steps;

    /// <param name="open">Opens a mesh by its path in the level.</param>
    /// <param name="movers">The objects that fall. Those without a collider use their convex hull.</param>
    /// <param name="others">What they can land on or against, which stays in place.</param>
    public Settling(World world, Func<string, Stream> open, IEnumerable<LevelObject> movers, IEnumerable<LevelObject> others, float seconds)
    {
        _physics = new LevelPhysics(world, open, path => path, Math.Clamp(Environment.ProcessorCount / 2, 1, 8)) { MoveObjects = true };
        _steps = (int)MathF.Round(seconds / LevelPhysics.TimeStep);
        // A moving mesh collides as its hull in the game, so it does here.
        foreach (var other in others)
            _left.Add((other, other.Static ? other : other with { Static = true, Collider = other.Collider == ColliderMode.TriMesh ? ColliderMode.Convex : other.Collider }));
        foreach (var mover in movers)
            _left.Add((mover, mover with { Static = false, Collider = mover.Collider == ColliderMode.None ? ColliderMode.Convex : mover.Collider }));
    }

    /// <summary>Objects whose collider couldn't be made, and why.</summary>
    public List<(LevelObject Object, string Error)> Failed { get; } = [];

    /// <summary>Goes on for about so long, and says whether it's done.</summary>
    public bool Advance(double milliseconds)
    {
        var started = Stopwatch.GetTimestamp();
        var isAdding = _added < _left.Count;
        while (_added < _left.Count && Stopwatch.GetElapsedTime(started).TotalMilliseconds < milliseconds)
        {
            var (placed, collider) = _left[_added++];
            try
            {
                _physics.AddObject(collider);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException)
            {
                Failed.Add((placed, ex.Message));
                continue;
            }
            if (collider.Static) continue;
            var body = _physics.GetObjectBody(placed.Id);
            _physics.Physics.GetTransform(body, out var position, out var rotation);
            _movers.Add((placed, body, position, rotation));
            _places.Add(placed.Position);
        }
        if (isAdding)
        {
            // The ground comes along with them, rather than all of it in the first step.
            _physics.Landscape.Update([.. _places]);
            return false;
        }
        while (_steps > 0 && _movers.Count > 0 && Stopwatch.GetElapsedTime(started).TotalMilliseconds < milliseconds)
        {
            _physics.Update(LevelPhysics.TimeStep, []);
            _steps--;
        }
        return _steps == 0 || _movers.Count == 0;
    }

    public List<Rest> Result()
    {
        var rests = new List<Rest>(_movers.Count);
        foreach (var (obj, body, from, turned) in _movers)
        {
            // What falls out of the world is taken away.
            if (_physics.GetObjectBody(obj.Id) != body)
            {
                rests.Add(new Rest(obj, obj.Position, turned, float.PositiveInfinity, 0f, true, false));
                continue;
            }
            _physics.Physics.GetTransform(body, out var position, out var rotation);
            var dot = MathF.Abs(turned.X * rotation.X + turned.Y * rotation.Y + turned.Z * rotation.Z + turned.W * rotation.W);
            rests.Add(new Rest(obj, (Vector3)position, rotation, (float)(position - from).Length, MathHelper.RadiansToDegrees(2f * MathF.Acos(MathF.Min(1f, dot))), false,
                _physics.Physics.IsAwake(body) && _physics.Physics.GetLinearVelocity(body).Length > 0.02f));
        }
        return rests;
    }

    public void Dispose() => _physics.Dispose();
}
