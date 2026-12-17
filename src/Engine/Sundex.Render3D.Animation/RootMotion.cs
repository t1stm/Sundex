using OpenTK.Mathematics;

namespace Sundex.Render3D.Animation;

/// <summary>Root motion extracted from an animated skeleton for one frame (XZ translation + yaw).</summary>
public readonly record struct RootMotionDelta(Vector3 DeltaTranslation, float DeltaYawRadians);

/// <summary>
///     Extracts XZ root translation and yaw delta from a designated root joint between frames and removes the
///     extracted displacement from the pose so characters drive <c>KinematicCharacterController.Move</c> without foot sliding.
/// </summary>
public sealed class RootMotionExtractor
{
    private Vector3 _prevRootPos;
    private float _prevRootYaw;
    private bool _hasPrev;

    public int RootJointIndex { get; set; }
    public bool ExtractVertical { get; set; }
    public bool ExtractYaw { get; set; } = true;

    public RootMotionExtractor(int rootJointIndex = 0)
    {
        RootJointIndex = rootJointIndex;
    }

    public void Reset() => _hasPrev = false;

    public RootMotionDelta Extract(SkeletonPose pose, bool clipLooped = false)
    {
        if ((uint)RootJointIndex >= (uint)pose.JointCount)
            return default;

        var currPos = pose.Translations[RootJointIndex];
        var currRot = pose.Rotations[RootJointIndex];
        var currYaw = ExtractYawRadians(currRot);

        RootMotionDelta delta = default;
        if (_hasPrev && !clipLooped)
        {
            var dp = currPos - _prevRootPos;
            if (!ExtractVertical) dp.Y = 0f;
            var dyaw = ExtractYaw ? WrapAngle(currYaw - _prevRootYaw) : 0f;
            delta = new RootMotionDelta(dp, dyaw);
        }

        _prevRootPos = currPos;
        _prevRootYaw = currYaw;
        _hasPrev = true;

        // Zero extracted root displacement in the pose so the mesh remains centered on the physics capsule.
        var bindT = pose.Skeleton.BindLocalTranslations[RootJointIndex];
        pose.Translations[RootJointIndex] = new Vector3(
            bindT.X,
            ExtractVertical ? bindT.Y : currPos.Y,
            bindT.Z);

        if (ExtractYaw)
        {
            var invYaw = Quaternion.FromAxisAngle(Vector3.UnitY, -currYaw);
            pose.Rotations[RootJointIndex] = Quaternion.Normalize(invYaw * currRot);
        }

        return delta;
    }

    private static float ExtractYawRadians(Quaternion q)
    {
        var fwd = Vector3.Transform(Vector3.UnitZ, q);
        return MathF.Atan2(fwd.X, fwd.Z);
    }

    private static float WrapAngle(float rad)
    {
        while (rad > MathF.PI) rad -= MathF.Tau;
        while (rad < -MathF.PI) rad += MathF.Tau;
        return rad;
    }
}
