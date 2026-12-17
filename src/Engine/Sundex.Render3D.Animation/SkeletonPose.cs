using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Scene;
using Sundex.Render3D;

namespace Sundex.Render3D.Animation;

/// <summary>
///     Pre-allocated TRS + forward-kinematics + skin-matrix pose buffer for a <see cref="CookedSkeleton" />.
///     Evaluates joint hierarchies in topological order with zero per-frame heap allocations.
/// </summary>
public sealed class SkeletonPose
{
    private readonly int[] _evalOrder;

    public CookedSkeleton Skeleton { get; }
    public int JointCount { get; }
    public int SkinJointCount { get; }

    public Vector3[] Translations { get; }
    public Quaternion[] Rotations { get; }
    public Vector3[] Scales { get; }
    public Matrix4[] ModelMatrices { get; }
    public SkinMatrix3x4[] SkinMatrices { get; }

    public ReadOnlySpan<int> EvaluationOrder => _evalOrder;

    public SkeletonPose(CookedSkeleton skeleton)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        Skeleton = skeleton;
        JointCount = skeleton.JointCount;
        SkinJointCount = skeleton.SkinJointCount > 0 ? Math.Min(skeleton.SkinJointCount, JointCount) : JointCount;

        Translations = new Vector3[JointCount];
        Rotations = new Quaternion[JointCount];
        Scales = new Vector3[JointCount];
        ModelMatrices = new Matrix4[JointCount];
        SkinMatrices = new SkinMatrix3x4[SkinJointCount];
        _evalOrder = BuildEvaluationOrder(skeleton.ParentIndices);

        ResetToBindPose();
        ComputeModelMatrices();
        ComputeSkinMatrices();
    }

    public void ResetToBindPose()
    {
        Skeleton.BindLocalTranslations.AsSpan(0, JointCount).CopyTo(Translations);
        Skeleton.BindLocalRotations.AsSpan(0, JointCount).CopyTo(Rotations);
        Skeleton.BindLocalScales.AsSpan(0, JointCount).CopyTo(Scales);
    }

    public void CopyFrom(SkeletonPose source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!ReferenceEquals(source.Skeleton, Skeleton) && source.JointCount != JointCount)
            throw new ArgumentException("Source pose joint count does not match.", nameof(source));
        source.Translations.AsSpan(0, JointCount).CopyTo(Translations);
        source.Rotations.AsSpan(0, JointCount).CopyTo(Rotations);
        source.Scales.AsSpan(0, JointCount).CopyTo(Scales);
    }

    /// <summary>Computes hierarchical model-space transforms for every joint in topological parent-first order.</summary>
    public void ComputeModelMatrices()
    {
        var parents = Skeleton.ParentIndices;
        for (var i = 0; i < _evalOrder.Length; i++)
        {
            var j = _evalOrder[i];
            var local = Matrix4.CreateScale(Scales[j])
                      * Matrix4.CreateFromQuaternion(Rotations[j])
                      * Matrix4.CreateTranslation(Translations[j]);
            var p = parents[j];
            ModelMatrices[j] = p >= 0 ? local * ModelMatrices[p] : local;
        }
    }

    /// <summary>Computes compact 3x4 GPU skin matrices (<c>InverseBindMatrix * ModelMatrix</c> in row-vector form).</summary>
    public void ComputeSkinMatrices()
    {
        var ibms = Skeleton.InverseBindMatrices;
        for (var j = 0; j < SkinJointCount; j++)
        {
            var skin = ibms[j] * ModelMatrices[j];
            SkinMatrices[j] = SkinMatrix3x4.FromMatrix4(in skin);
        }
    }

    /// <summary>
    ///     Recomputes model + skin matrices, uploads the 3x4 palette into <paramref name="instance" />, and
    ///     optionally refits its <see cref="GpuScene" /> culling bounds.
    /// </summary>
    public void ApplyTo(SkinnedInstanceEntry instance, GpuScene? opaqueScene = null, float boundsPadding = 0.5f)
    {
        ComputeModelMatrices();
        ComputeSkinMatrices();
        instance.SetJointPalette(SkinMatrices);
        if (opaqueScene is not null)
            instance.UpdateBoundsFromModelMatrices(opaqueScene, ModelMatrices, boundsPadding);
    }

    private static int[] BuildEvaluationOrder(short[] parents)
    {
        var n = parents.Length;
        var order = new int[n];
        var visited = new byte[n]; // 0 = unvisited, 1 = visiting, 2 = done
        var cursor = 0;

        void Visit(int j)
        {
            if (visited[j] != 0) return;
            visited[j] = 1;
            var p = parents[j];
            if (p >= 0 && p < n) Visit(p);
            visited[j] = 2;
            order[cursor++] = j;
        }

        for (var j = 0; j < n; j++)
            Visit(j);

        return order;
    }
}
