using OpenTK.Mathematics;

namespace Sundex.Render3D.Animation;

/// <summary>Ground height &amp; surface normal raycast callback for <see cref="FootIkSolver" /> (wraps <c>LevelPhysics</c> or <c>World.HeightAt</c>).</summary>
public delegate bool GroundSurfaceQuery(
    Vector3 rayOriginWorld,
    float maxDistance,
    out Vector3 hitPointWorld,
    out Vector3 hitNormalWorld);

/// <summary>Exact analytic two-bone (hip-knee-ankle / shoulder-elbow-wrist) law-of-cosines IK solver.</summary>
public static class TwoBoneIkSolver
{
    /// <summary>
    ///     Solves exact 2-bone IK in skeleton model space so <paramref name="endJoint" /> reaches
    ///     <paramref name="targetModelPos" />, bending the middle joint toward <paramref name="poleVectorModel" />.
    ///     Requires <see cref="SkeletonPose.ComputeModelMatrices" /> to be up-to-date before calling.
    /// </summary>
    public static void Solve(
        SkeletonPose pose,
        int upperJoint,
        int midJoint,
        int endJoint,
        Vector3 targetModelPos,
        Vector3 poleVectorModel,
        float weight = 1f)
    {
        var w = Math.Clamp(weight, 0f, 1f);
        if (w <= 1e-4f) return;

        var a = pose.ModelMatrices[upperJoint].Row3.Xyz;
        var b = pose.ModelMatrices[midJoint].Row3.Xyz;
        var c = pose.ModelMatrices[endJoint].Row3.Xyz;

        var ab = b - a;
        var bc = c - b;
        var len1 = ab.Length;
        var len2 = bc.Length;
        if (len1 < 1e-5f || len2 < 1e-5f) return;

        var toTarget = targetModelPos - a;
        var rawDist = toTarget.Length;
        if (rawDist < 1e-5f) return;

        var minDist = MathF.Abs(len1 - len2) + 1e-4f;
        var maxDist = len1 + len2 - 1e-4f;
        var d = Math.Clamp(rawDist, minDist, maxDist);
        var targetDir = toTarget / rawDist;

        // Law of cosines for the exact upper-joint angle alpha between (target - A) and (B_new - A).
        var cosAlpha = Math.Clamp((len1 * len1 + d * d - len2 * len2) / (2f * len1 * d), -1f, 1f);
        var sinAlpha = MathF.Sqrt(MathF.Max(0f, 1f - cosAlpha * cosAlpha));

        // Orthonormal bend direction lying in the plane defined by targetDir and poleVectorModel.
        var poleProj = poleVectorModel - targetDir * Vector3.Dot(poleVectorModel, targetDir);
        if (poleProj.LengthSquared < 1e-6f)
        {
            var curBend = ab - targetDir * Vector3.Dot(ab, targetDir);
            poleProj = curBend.LengthSquared > 1e-6f ? curBend : Vector3.Cross(targetDir, Vector3.UnitX);
            if (poleProj.LengthSquared < 1e-6f) poleProj = Vector3.Cross(targetDir, Vector3.UnitZ);
        }
        var bendDir = Vector3.Normalize(poleProj);

        var desiredUpperDir = Vector3.Normalize(targetDir * cosAlpha + bendDir * sinAlpha);
        var desiredMidPos = a + desiredUpperDir * len1;
        var desiredLowerDir = Vector3.Normalize((a + targetDir * d) - desiredMidPos);

        // Apply upper-joint delta rotation in model space, then refresh mid/end model matrices.
        var curUpperDir = ab / len1;
        var deltaUpperModel = FromToRotation(curUpperDir, desiredUpperDir);
        if (w < 1f) deltaUpperModel = ClipSampler.SlerpShortest(Quaternion.Identity, deltaUpperModel, w);
        ApplyModelSpaceDeltaRotation(pose, upperJoint, deltaUpperModel);
        pose.ComputeModelMatrices();

        // Now apply mid-joint delta rotation to align current (end - mid) to desiredLowerDir.
        var bAfter = pose.ModelMatrices[midJoint].Row3.Xyz;
        var cAfter = pose.ModelMatrices[endJoint].Row3.Xyz;
        var curLower = cAfter - bAfter;
        if (curLower.LengthSquared > 1e-8f)
        {
            var deltaMidModel = FromToRotation(Vector3.Normalize(curLower), desiredLowerDir);
            if (w < 1f) deltaMidModel = ClipSampler.SlerpShortest(Quaternion.Identity, deltaMidModel, w);
            ApplyModelSpaceDeltaRotation(pose, midJoint, deltaMidModel);
            pose.ComputeModelMatrices();
        }
    }

    internal static void ApplyModelSpaceDeltaRotation(SkeletonPose pose, int joint, Quaternion deltaModel)
    {
        var parentIdx = pose.Skeleton.ParentIndices[joint];
        var parentRot = parentIdx >= 0 ? ExtractRotation(pose.ModelMatrices[parentIdx]) : Quaternion.Identity;
        var curModelRot = ExtractRotation(pose.ModelMatrices[joint]);
        var targetModelRot = Quaternion.Normalize(deltaModel * curModelRot);
        // Row-vector hierarchy: modelRot = localRot * parentRot => localRot = targetModelRot * inv(parentRot).
        pose.Rotations[joint] = Quaternion.Normalize(targetModelRot * Quaternion.Invert(parentRot));
    }

    internal static Quaternion ExtractRotation(in Matrix4 m)
    {
        var r0 = m.Row0.Xyz;
        var r1 = m.Row1.Xyz;
        var r2 = m.Row2.Xyz;
        if (r0.LengthSquared > 1e-10f) r0.Normalize(); else r0 = Vector3.UnitX;
        if (r1.LengthSquared > 1e-10f) r1.Normalize(); else r1 = Vector3.UnitY;
        if (r2.LengthSquared > 1e-10f) r2.Normalize(); else r2 = Vector3.UnitZ;
        var q = Quaternion.FromMatrix(new Matrix3(r0, r1, r2));
        return q.LengthSquared > 1e-12f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }

    internal static Quaternion FromToRotation(Vector3 from, Vector3 to)
    {
        var dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.99999f) return Quaternion.Identity;
        if (dot < -0.99999f)
        {
            var axis = Vector3.Cross(Vector3.UnitX, from);
            if (axis.LengthSquared < 1e-6f) axis = Vector3.Cross(Vector3.UnitY, from);
            return Quaternion.FromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        var c = Vector3.Cross(from, to);
        var q = new Quaternion(c.X, c.Y, c.Z, 1f + dot);
        return Quaternion.Normalize(q);
    }
}

/// <summary>Joint indices and tuning parameters for biped grounded foot IK.</summary>
public sealed class FootIkRig
{
    public int PelvisJoint { get; init; } = -1;
    public int LeftHip { get; init; } = -1;
    public int LeftKnee { get; init; } = -1;
    public int LeftAnkle { get; init; } = -1;
    public int RightHip { get; init; } = -1;
    public int RightKnee { get; init; } = -1;
    public int RightAnkle { get; init; } = -1;

    /// <summary>Height of the ankle joint above the sole of the foot (meters).</summary>
    public float FootHeightOffset { get; set; } = 0.08f;

    /// <summary>Maximum downward pelvis adjustment (meters) to reach the lower foot on slopes.</summary>
    public float MaxPelvisDrop { get; set; } = 0.55f;

    /// <summary>Height above the ankle from which the ground raycast starts.</summary>
    public float RaycastUpOffset { get; set; } = 0.6f;

    /// <summary>Maximum raycast travel distance downward.</summary>
    public float RaycastDownDistance { get; set; } = 1.6f;

    /// <summary>Knee bend hint direction in character model space (typically +Z forward).</summary>
    public Vector3 LeftKneePoleModel { get; set; } = Vector3.UnitZ;
    public Vector3 RightKneePoleModel { get; set; } = Vector3.UnitZ;
}

/// <summary>
///     Grounded biped foot IK: raycasts down from each foot, drops pelvis to reach the lower foot on sloped
///     terrain, solves exact 2-bone hip-knee-ankle IK, and aligns foot pitch/roll to the terrain normal.
/// </summary>
public static class FootIkSolver
{
    public static void Solve(
        SkeletonPose pose,
        FootIkRig rig,
        in Matrix4 characterWorld,
        GroundSurfaceQuery queryGround,
        float weight = 1f)
    {
        var w = Math.Clamp(weight, 0f, 1f);
        if (w <= 1e-4f) return;

        pose.ComputeModelMatrices();
        var invWorld = characterWorld.Inverted();

        var leftHit = SampleFoot(pose, rig.LeftAnkle, in characterWorld, in invWorld, rig, queryGround,
            out var leftTargetModel, out var leftNormalModel, out var leftDeltaY);
        var rightHit = SampleFoot(pose, rig.RightAnkle, in characterWorld, in invWorld, rig, queryGround,
            out var rightTargetModel, out var rightNormalModel, out var rightDeltaY);

        if (!leftHit && !rightHit) return;

        // Drop pelvis downward so the lower foot on a slope remains comfortably reachable without hyperextension.
        var pelvisOffset = 0f;
        if (leftHit && rightHit) pelvisOffset = MathF.Min(leftDeltaY, rightDeltaY);
        else if (leftHit) pelvisOffset = leftDeltaY;
        else if (rightHit) pelvisOffset = rightDeltaY;

        if (pelvisOffset < 0f && (uint)rig.PelvisJoint < (uint)pose.JointCount)
        {
            var drop = MathF.Max(pelvisOffset, -rig.MaxPelvisDrop) * w;
            pose.Translations[rig.PelvisJoint] += new Vector3(0f, drop, 0f);
            pose.ComputeModelMatrices();
        }

        if (leftHit && IsValidChain(pose, rig.LeftHip, rig.LeftKnee, rig.LeftAnkle))
        {
            TwoBoneIkSolver.Solve(pose, rig.LeftHip, rig.LeftKnee, rig.LeftAnkle, leftTargetModel, rig.LeftKneePoleModel, w);
            AlignFootToNormal(pose, rig.LeftAnkle, leftNormalModel, w);
        }

        if (rightHit && IsValidChain(pose, rig.RightHip, rig.RightKnee, rig.RightAnkle))
        {
            TwoBoneIkSolver.Solve(pose, rig.RightHip, rig.RightKnee, rig.RightAnkle, rightTargetModel, rig.RightKneePoleModel, w);
            AlignFootToNormal(pose, rig.RightAnkle, rightNormalModel, w);
        }

        pose.ComputeModelMatrices();
    }

    private static bool SampleFoot(
        SkeletonPose pose,
        int ankleJoint,
        in Matrix4 characterWorld,
        in Matrix4 invWorld,
        FootIkRig rig,
        GroundSurfaceQuery queryGround,
        out Vector3 targetModelPos,
        out Vector3 groundNormalModel,
        out float deltaYModel)
    {
        targetModelPos = Vector3.Zero;
        groundNormalModel = Vector3.UnitY;
        deltaYModel = 0f;
        if ((uint)ankleJoint >= (uint)pose.JointCount) return false;

        var ankleModel = pose.ModelMatrices[ankleJoint].Row3.Xyz;
        var ankleWorld = Vector3.TransformPosition(ankleModel, characterWorld);
        var rayOrigin = ankleWorld + Vector3.UnitY * rig.RaycastUpOffset;

        if (!queryGround(rayOrigin, rig.RaycastDownDistance, out var hitWorld, out var hitNormalWorld))
            return false;

        var targetWorld = hitWorld + Vector3.UnitY * rig.FootHeightOffset;
        targetModelPos = Vector3.TransformPosition(targetWorld, invWorld);
        groundNormalModel = Vector3.Normalize(Vector3.TransformNormal(hitNormalWorld, invWorld));
        deltaYModel = targetModelPos.Y - ankleModel.Y;
        return true;
    }

    private static void AlignFootToNormal(SkeletonPose pose, int ankleJoint, Vector3 groundNormalModel, float weight)
    {
        var tilt = TwoBoneIkSolver.FromToRotation(Vector3.UnitY, groundNormalModel);
        if (weight < 1f) tilt = ClipSampler.SlerpShortest(Quaternion.Identity, tilt, weight);
        TwoBoneIkSolver.ApplyModelSpaceDeltaRotation(pose, ankleJoint, tilt);
    }

    private static bool IsValidChain(SkeletonPose pose, int upper, int mid, int end) =>
        (uint)upper < (uint)pose.JointCount &&
        (uint)mid < (uint)pose.JointCount &&
        (uint)end < (uint)pose.JointCount;
}
