using OpenTK.Mathematics;
using Sundex.Physics;

namespace Sundex.Render3D.Landscape.Water;

/// <summary>
///     Buoyancy configuration for a dynamic rigid body registered in <see cref="BuoyancySystem" />.
///     <see cref="Center" /> is the middle of its box, from the body's origin.
/// </summary>
public readonly record struct BuoyancyBodyConfig(
    Vector3 HalfExtents,
    float FluidDensity = 1000f,
    float LinearDrag = 2.2f,
    float AngularDrag = 2.8f,
    float CurrentStrength = 1.0f,
    float VolumeOverride = 0f,
    Vector3 Center = default)
{
    public float EffectiveVolume =>
        VolumeOverride > 0f
            ? VolumeOverride
            : MathF.Max(1e-4f, 8f * MathF.Abs(HalfExtents.X) * MathF.Abs(HalfExtents.Y) * MathF.Abs(HalfExtents.Z));
}

/// <summary>
///     Multi-point Archimedes buoyancy, hydrodynamic drag, and river-current force solver for dynamic
///     <see cref="PhysicsWorld" /> bodies. Ticked inside <see cref="Levels.LevelPhysics.Update" />'s fixed 1/60 s step.
/// </summary>
public sealed class BuoyancySystem(PhysicsWorld physics, World world, float gravity = 9.81f)
{
    private sealed class Entry(BodyId body, BuoyancyBodyConfig config, Vector3[] samplePoints, float sliceHeight)
    {
        public readonly BodyId Body = body;
        public readonly BuoyancyBodyConfig Config = config;
        public readonly Vector3[] SamplePoints = samplePoints;
        public readonly float SliceHeight = sliceHeight;
        public float LastSubmergedFraction;
    }

    private readonly Dictionary<BodyId, Entry> _bodies = [];
    private readonly List<BodyId> _toRemove = [];

    public int BodyCount => _bodies.Count;

    /// <summary>Registers a dynamic rigid body for multi-point buoyancy simulation.</summary>
    public void Register(BodyId body, in BuoyancyBodyConfig config)
    {
        if (body.IsNull) return;
        var hx = MathF.Max(0.05f, MathF.Abs(config.HalfExtents.X));
        var hy = MathF.Max(0.05f, MathF.Abs(config.HalfExtents.Y));
        var hz = MathF.Max(0.05f, MathF.Abs(config.HalfExtents.Z));

        // 8 sub-prism centroids (4 bottom at -hy/2, 4 top at +hy/2), each spanning vertical slice height hy.
        // At exact 50% submergence (pos.Y == waterY), bottom 4 are 100% submerged and top 4 are 0% submerged.
        var px = hx * 0.72f;
        var py = hy * 0.50f;
        var pz = hz * 0.72f;
        Vector3[] samples =
        [
            new(-px, -py, -pz),
            new( px, -py, -pz),
            new(-px, -py,  pz),
            new( px, -py,  pz),
            new(-px,  py, -pz),
            new( px,  py, -pz),
            new(-px,  py,  pz),
            new( px,  py,  pz)
        ];
        _bodies[body] = new Entry(body, config, samples, hy);
    }

    /// <summary>Unregisters <paramref name="body" /> from buoyancy updates.</summary>
    public bool Unregister(BodyId body) => _bodies.Remove(body);

    /// <summary>Returns the body's submerged fraction [0..1] computed during the last <see cref="Step" />.</summary>
    public float GetSubmergedFraction(BodyId body) =>
        _bodies.TryGetValue(body, out var entry) ? entry.LastSubmergedFraction : 0f;

    public void Clear() => _bodies.Clear();

    /// <summary>Evaluates water queries and applies Archimedes buoyancy, drag, and river flow forces for one fixed step.</summary>
    public void Step(float dt)
    {
        if (_bodies.Count == 0 || dt <= 0f) return;

        foreach (var entry in _bodies.Values)
        {
            var body = entry.Body;
            var mass = physics.GetMass(body);
            if (mass <= 1e-5f)
            {
                entry.LastSubmergedFraction = 0f;
                continue;
            }

            physics.GetTransform(body, out var pos, out var rot);
            pos += (Vector3d)Vector3.Transform(entry.Config.Center, rot);
            var linVel = physics.GetLinearVelocity(body);
            var angVel = physics.GetAngularVelocity(body);

            var cfg = entry.Config;
            var samples = entry.SamplePoints;
            var n = samples.Length;
            var pointVol = cfg.EffectiveVolume / n;
            var pointMass = mass / n;
            var halfSlice = entry.SliceHeight * 0.5f;
            var invSlice = 1f / MathF.Max(entry.SliceHeight, 1e-4f);

            var submergedSum = 0f;
            for (var i = 0; i < n; i++)
            {
                var worldOffset = Vector3.Transform(samples[i], rot);
                var worldPt = pos + new Vector3d(worldOffset.X, worldOffset.Y, worldOffset.Z);
                var water = world.QueryWater((float)worldPt.X, (float)worldPt.Z);
                if (!water.InWater) continue;

                var frac = Math.Clamp((water.SurfaceY - ((float)worldPt.Y - halfSlice)) * invSlice, 0f, 1f);
                if (frac <= 0f) continue;

                submergedSum += frac;

                // 1. Archimedes upward buoyant force at this sub-prism centroid.
                var buoyForceY = cfg.FluidDensity * pointVol * frac * gravity;

                // 2. Relative velocity vs river current for hydrodynamic drag.
                var ptVel = linVel + Vector3.Cross(angVel, worldOffset);
                var flowVel = new Vector3(water.FlowVelocity.X, 0f, water.FlowVelocity.Y) * cfg.CurrentStrength;
                var relVel = ptVel - flowVel;
                var speed = relVel.Length;

                // Linear + quadratic water drag, clamped to prevent explicit-step overshoot.
                var dragCoeff = (cfg.LinearDrag + 0.45f * speed) * pointMass * frac;
                var maxDrag = pointMass / MathF.Max(dt, 1e-3f) * 0.45f;
                dragCoeff = MathF.Min(dragCoeff, maxDrag);
                var dragForce = -relVel * dragCoeff;

                var totalForce = new Vector3(dragForce.X, buoyForceY + dragForce.Y, dragForce.Z);
                physics.ApplyForce(body, totalForce, worldPt, wake: true);
            }

            var avgSubmerged = submergedSum / n;
            entry.LastSubmergedFraction = avgSubmerged;

            if (avgSubmerged > 0f)
            {
                // Apply smooth hydrodynamic angular damping while submerged so floating hulls settle cleanly.
                var angDecay = MathF.Exp(-cfg.AngularDrag * avgSubmerged * dt);
                if (angVel.LengthSquared > 1e-8f)
                    physics.SetAngularVelocity(body, angVel * angDecay);
            }
        }

        if (_toRemove.Count > 0)
        {
            foreach (var id in _toRemove) _bodies.Remove(id);
            _toRemove.Clear();
        }
    }
}
