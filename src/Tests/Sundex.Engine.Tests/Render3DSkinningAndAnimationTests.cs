using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Sundex.Cook;
using Sundex.Engine.Backends.Vulkan;
using Sundex.Engine.Renderer;
using Sundex.Engine.Renderer.Assets;
using Sundex.Engine.Renderer.Cameras;
using Sundex.Engine.Renderer.Scene;
using Sundex.Reactive;
using Sundex.Render3D;
using Sundex.Render3D.Animation;

namespace Sundex.Engine.Tests;

[Collection("VulkanGpu")]
public class Render3DSkinningAndAnimationTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static void AssertNoValidationErrors(CaptureSink sink)
    {
        var problems = sink.Events
            .Where(e => e.Level >= LogEventLevel.Warning ||
                        (e.MessageTemplate.Text.Contains("[VK", StringComparison.Ordinal) &&
                         e.RenderMessage().Contains("Validation Error", StringComparison.OrdinalIgnoreCase)))
            .Select(e => $"[{e.Level}] {e.RenderMessage()}")
            .ToList();
        Assert.True(problems.Count == 0, "Unexpected Vulkan sync/validation logs:\n" + string.Join('\n', problems));
    }

    [Fact]
    public void GltfCooker_SkinnedGlb_CooksFormatV3_RemapsJointsAndRoundTrips()
    {
        var tempGlb = Path.Combine(Path.GetTempPath(), $"sundex_skin_{Guid.NewGuid():N}.glb");
        try
        {
            WriteSkinnedArmGlb(tempGlb);
            var cooked = GltfCooker.Cook(tempGlb, quantizePositions: true);

            Assert.True(cooked.IsSkinned);
            Assert.NotNull(cooked.Skeleton);
            Assert.Equal(cooked.VertexCount, cooked.Joints.Length);
            Assert.Equal(cooked.VertexCount, cooked.Weights.Length);
            Assert.Equal(3, cooked.Skeleton!.SkinJointCount);
            Assert.Single(cooked.AnimationClips);
            Assert.Equal("Swing", cooked.AnimationClips[0].Name);
            Assert.True(cooked.AnimationClips[0].DurationSeconds > 0.9f);

            // Every vertex's weights must sum to exact 255, and upper vertices (y > 1.0) must be bound to joint 1 or 2.
            var foundUpperJoint = false;
            for (var v = 0; v < cooked.VertexCount; v++)
            {
                var w = cooked.Weights[v];
                Assert.Equal(255, w.W0 + w.W1 + w.W2 + w.W3);
                var p = cooked.DequantizePosition(v);
                if (p.Y > 1.5f && cooked.Joints[v].J0 == 2)
                    foundUpperJoint = true;
            }
            Assert.True(foundUpperJoint, "Expected MeshOptimizer.OptimizeVertexFetch to keep upper-limb vertices bound to joint 2.");

            // Round-trip format v3 binary serialization.
            using var ms = new MemoryStream();
            cooked.Write(ms);
            ms.Position = 0;
            var reloaded = CookedMesh.Read(ms);

            Assert.True(reloaded.IsSkinned);
            Assert.Equal(cooked.VertexCount, reloaded.VertexCount);
            Assert.Equal(cooked.Joints.Length, reloaded.Joints.Length);
            Assert.Equal(cooked.Weights.Length, reloaded.Weights.Length);
            Assert.Equal(cooked.Skeleton!.JointCount, reloaded.Skeleton!.JointCount);
            Assert.Equal(cooked.Skeleton.SkinJointCount, reloaded.Skeleton.SkinJointCount);
            Assert.Equal(cooked.AnimationClips.Length, reloaded.AnimationClips.Length);
            Assert.Equal(cooked.AnimationClips[0].Channels.Length, reloaded.AnimationClips[0].Channels.Length);
        }
        finally
        {
            if (File.Exists(tempGlb)) File.Delete(tempGlb);
        }
    }

    [Fact]
    public void AnimationRuntime_SamplerEvents_CrossFade_BoneMask_BlendSpaces_And_RootMotion()
    {
        var skeleton = BuildBipedSkeleton();
        var clipA = BuildRotationClip("Walk", jointIndex: 2, duration: 1.0f,
            Quaternion.Identity, Quaternion.FromAxisAngle(Vector3.UnitX, 0.8f), rootTranslateZ: 2.0f);
        var clipB = BuildRotationClip("Run", jointIndex: 2, duration: 0.6f,
            Quaternion.Identity, Quaternion.FromAxisAngle(Vector3.UnitX, 1.4f), rootTranslateZ: 4.0f);
        var clipWave = BuildRotationClip("Wave", jointIndex: 7, duration: 0.8f,
            Quaternion.Identity, Quaternion.FromAxisAngle(Vector3.UnitZ, 1.2f));

        var sm = new AnimationStateMachine(skeleton)
        {
            RootMotion = new RootMotionExtractor(rootJointIndex: 0)
        };
        var fired = new List<string>();
        sm.OnEvent += e => fired.Add(e.Name);

        sm.AddClipState("Walk", clipA, loop: true, [
            new AnimationEvent(0.25f, "footstep_left"),
            new AnimationEvent(0.75f, "footstep_right")
        ]);
        sm.AddClipState("Run", clipB, loop: true);

        var upperMask = BoneMask.FromSubtree(skeleton, rootJoint: 7);
        sm.SetOverlayLayer(clipWave, upperMask, weight: 1.0f, loop: true);

        var pose = new SkeletonPose(skeleton);
        // Advance through one full Walk cycle in 0.1s steps.
        var totalRootZ = 0f;
        for (var i = 0; i < 10; i++)
        {
            sm.Update(0.1f, pose);
            totalRootZ += sm.LastRootMotion.DeltaTranslation.Z;
        }
        Assert.Contains("footstep_left", fired);
        Assert.Contains("footstep_right", fired);
        Assert.True(totalRootZ > 1.0f, $"Expected positive extracted root motion Z, got {totalRootZ}.");
        // Root joint X/Z must be zeroed in the pose so the mesh stays on the capsule.
        Assert.InRange(MathF.Abs(pose.Translations[0].Z), 0f, 1e-4f);

        // Upper-body masked arm (joint 7) must have non-identity rotation from the overlay clip.
        sm.Update(0.2f, pose);
        Assert.True(MathF.Abs(pose.Rotations[7].Z) > 0.1f, "Expected masked overlay layer to animate upper-body arm joint.");

        // CrossFade from Walk to Run.
        sm.CrossFade("Run", durationSeconds: 0.25f);
        Assert.True(sm.IsTransitioning);
        sm.Update(0.125f, pose);
        Assert.True(sm.IsTransitioning);
        sm.Update(0.2f, pose);
        Assert.False(sm.IsTransitioning);
        Assert.Equal("Run", sm.CurrentState?.Name);

        // 1D & 2D blend spaces evaluate smoothly without throwing or NaN.
        var bs1 = new BlendSpace1D(skeleton, [(0f, clipA), (5f, clipB)]) { Parameter = 2.5f };
        bs1.Update(0.15f, pose);
        pose.ComputeModelMatrices();
        Assert.False(float.IsNaN(pose.ModelMatrices[2].M41));

        var bs2 = new BlendSpace2D(skeleton, [(new Vector2(0, 1), clipA), (new Vector2(1, 0), clipB)]) { Parameter = new Vector2(0.5f, 0.5f) };
        bs2.Update(0.15f, pose);
        pose.ComputeModelMatrices();
        Assert.False(float.IsNaN(pose.ModelMatrices[2].M41));
    }

    [Fact]
    public void FootIkSolver_GroundsBothFeetCleanlyOnSlopedTerrain()
    {
        var skeleton = BuildBipedSkeleton();
        var pose = new SkeletonPose(skeleton);
        pose.ComputeModelMatrices();

        var rig = new FootIkRig
        {
            PelvisJoint = 0,
            LeftHip = 1,
            LeftKnee = 2,
            LeftAnkle = 3,
            RightHip = 4,
            RightKnee = 5,
            RightAnkle = 6,
            FootHeightOffset = 0.08f,
            MaxPelvisDrop = 0.5f,
            LeftKneePoleModel = Vector3.UnitZ,
            RightKneePoleModel = Vector3.UnitZ
        };

        var origPelvisY = pose.ModelMatrices[0].Row3.Y;
        var origUpperLen = (pose.ModelMatrices[2].Row3.Xyz - pose.ModelMatrices[1].Row3.Xyz).Length;
        var origLowerLen = (pose.ModelMatrices[3].Row3.Xyz - pose.ModelMatrices[2].Row3.Xyz).Length;

        // Sloped plane: height(x, z) = 0.45 * x (left foot at x = -0.2 is at y = -0.09, right foot at x = +0.2 is at y = +0.09).
        const float slope = 0.45f;
        var slopeNormal = Vector3.Normalize(new Vector3(-slope, 1f, 0f));
        bool QuerySlope(Vector3 origin, float maxDist, out Vector3 hitPoint, out Vector3 hitNormal)
        {
            var groundY = slope * origin.X;
            if (origin.Y - groundY > maxDist)
            {
                hitPoint = default;
                hitNormal = Vector3.UnitY;
                return false;
            }
            hitPoint = new Vector3(origin.X, groundY, origin.Z);
            hitNormal = slopeNormal;
            return true;
        }

        FootIkSolver.Solve(pose, rig, Matrix4.Identity, QuerySlope, weight: 1f);

        var pelvisY = pose.ModelMatrices[0].Row3.Y;
        var leftAnkle = pose.ModelMatrices[3].Row3.Xyz;
        var rightAnkle = pose.ModelMatrices[6].Row3.Xyz;

        // Pelvis dropped to reach the downhill left foot.
        Assert.True(pelvisY < origPelvisY - 0.05f, $"Expected pelvis to drop on slope: orig={origPelvisY:F3}, after={pelvisY:F3}");

        // Both ankles planted cleanly at slope(x) + FootHeightOffset.
        var expectedLeftY = slope * leftAnkle.X + rig.FootHeightOffset;
        var expectedRightY = slope * rightAnkle.X + rig.FootHeightOffset;
        Assert.InRange(MathF.Abs(leftAnkle.Y - expectedLeftY), 0f, 0.015f);
        Assert.InRange(MathF.Abs(rightAnkle.Y - expectedRightY), 0f, 0.015f);

        // Bone lengths strictly preserved.
        var newUpperLen = (pose.ModelMatrices[2].Row3.Xyz - pose.ModelMatrices[1].Row3.Xyz).Length;
        var newLowerLen = (pose.ModelMatrices[3].Row3.Xyz - pose.ModelMatrices[2].Row3.Xyz).Length;
        Assert.InRange(MathF.Abs(newUpperLen - origUpperLen), 0f, 1e-3f);
        Assert.InRange(MathF.Abs(newLowerLen - origLowerLen), 0f, 1e-3f);

        // Foot up-axis aligned to terrain normal.
        var footUp = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, pose.ModelMatrices[3]));
        Assert.True(Vector3.Dot(footUp, slopeNormal) > 0.99f, $"Expected foot up {footUp} aligned to slope normal {slopeNormal}.");
    }

    [Fact]
    public void ComputeSkinning_AnimatesOnBothMeshShaderAndIndirectVertexPaths_WithShadowsAndRtBlasRefit_SyncValidationClean()
    {
        var hasDisplay = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Assert.SkipUnless(hasDisplay, "No display server available for Vulkan GPU test.");

        var tempGlb = Path.Combine(Path.GetTempPath(), $"sundex_gpu_skin_{Guid.NewGuid():N}.glb");
        try
        {
            WriteSkinnedArmGlb(tempGlb);
            var cooked = GltfCooker.Cook(tempGlb, quantizePositions: true);

            // Run on BOTH geometry paths: mesh-shader path (when supported) and indirect-vertex fallback path.
            var meshPathPixels = RenderAnimatedCharacter(cooked, disableMeshShaders: false);
            var vertexPathPixels = RenderAnimatedCharacter(cooked, disableMeshShaders: true);

            // Both paths must show clear skeletal motion + shadow movement between pose A and pose B.
            Assert.True(meshPathPixels.ChangedPixels > 400,
                $"Mesh-shader path: expected >400 changed pixels between pose A and pose B, got {meshPathPixels.ChangedPixels}.");
            Assert.True(vertexPathPixels.ChangedPixels > 400,
                $"Indirect-vertex path: expected >400 changed pixels between pose A and pose B, got {vertexPathPixels.ChangedPixels}.");

            // Pose B rendered on mesh-shader path and indirect-vertex path must match closely.
            var diffSum = 0L;
            for (var i = 0; i < meshPathPixels.PoseB.Length; i += 4)
            {
                diffSum += Math.Abs(meshPathPixels.PoseB[i] - vertexPathPixels.PoseB[i])
                         + Math.Abs(meshPathPixels.PoseB[i + 1] - vertexPathPixels.PoseB[i + 1])
                         + Math.Abs(meshPathPixels.PoseB[i + 2] - vertexPathPixels.PoseB[i + 2]);
            }
            var meanChannelDiff = diffSum / (double)(256 * 256 * 3);
            Assert.True(meanChannelDiff < 8.0,
                $"Expected mesh-shader and indirect-vertex skinned frames to match closely, mean channel diff = {meanChannelDiff:F2}.");
        }
        finally
        {
            if (File.Exists(tempGlb)) File.Delete(tempGlb);
        }
    }

    private static (byte[] PoseA, byte[] PoseB, int ChangedPixels) RenderAnimatedCharacter(CookedMesh cooked, bool disableMeshShaders)
    {
        GLFWProvider.CheckForMainThread = false;
        var prevVal = SundexEnvironment.VulkanValidation;
        var prevDisabled = SundexEnvironment.DisabledFeatures;
        SundexEnvironment.VulkanValidation = new HashSet<string> { "sync" };
        if (disableMeshShaders)
            SundexEnvironment.DisabledFeatures = new HashSet<string>(prevDisabled) { "mesh-shader" };

        try
        {
            var backend = new VulkanBackend(DeviceRequirements.Renderer3D);
            Assert.SkipUnless(backend.Probe(out var probeReason), probeReason ?? "Vulkan device unavailable.");

            var sink = new CaptureSink();
            var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
            var nws = new NativeWindowSettings { ClientSize = new Vector2i(256, 256), Title = "SkinningGpuTest", StartVisible = false };
            backend.ConfigureWindow(nws);

            using var window = new NativeWindow(nws);
            using var device = backend.CreateDevice(window, logger);
            if (disableMeshShaders)
                Assert.False(device.Capabilities.SupportsMeshShaders);

            var pool = new MeshPool();
            var opaque = new GpuScene(64);
            var materials = new MaterialTable();
            var matFloor = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.75f, 0.75f, 0.72f, 1f),
                EmissiveAndRoughness = new Vector4(0f, 0f, 0f, 0.85f)
            });
            var matChar = materials.Add(new MaterialRecord
            {
                BaseColorFactor = new Vector4(0.9f, 0.25f, 0.15f, 1f),
                EmissiveAndRoughness = new Vector4(0.15f, 0.04f, 0.02f, 0.45f)
            });

            var floor = pool.Add(ProceduralSceneBuilder.CreateBoxMesh(12f, 0.4f, 12f));
            opaque.AddInstance(Matrix4.CreateTranslation(0f, -0.2f, 0f), floor, matFloor);

            using var scene = new Scene3DData
            {
                MeshPool = pool,
                OpaqueScene = opaque,
                TransparentScene = new GpuScene(16),
                Materials = materials,
                Lights = new LightTable
                {
                    SunDirection = Vector3.Normalize(new Vector3(-0.5f, -0.8f, -0.3f)),
                    SunIntensity = 4.5f,
                    AmbientIntensity = 0.25f
                },
                Textures = []
            };

            var skinnedAsset = new SkinnedAssetBuffers(cooked);
            var skinnedEntry = scene.AddSkinnedInstance(skinnedAsset, Matrix4.Identity, [matChar]);
            var pose = new SkeletonPose(cooked.Skeleton!);
            var sampler = new ClipSampler(cooked.AnimationClips[0], loop: true);

            using var renderer = new ReferenceRenderer3D(device);
            if (renderer.SupportsRayTracing)
                renderer.RtGiQuality = RtGiQuality.CacheOnly;

            var camera = new PerspectiveCamera(new Vector3(0f, 2.2f, 6.0f), new Vector2i(256, 256))
            {
                FieldOfViewY = MathHelper.DegreesToRadians(50f),
                NearPlane = 0.1f
            };
            camera.LookAt(new Vector3(0.4f, 1.0f, 0f));

            var poseA = new byte[256 * 256 * 4];
            var poseB = new byte[256 * 256 * 4];

            // Frames 0..2: bind/initial pose (t = 0.0, limb upright).
            sampler.SampleAt(0.0f, pose);
            pose.ApplyTo(skinnedEntry, scene.OpaqueScene);
            for (var f = 0; f < 3; f++)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 256, 256);
                if (f == 2) device.ReadPixels(new Box2i(0, 0, 256, 256), poseA);
                device.EndFrame();
            }

            // Frames 3..5: animated pose (t = 0.5, limb swung 90 degrees to the side -> mesh + shadow + RT BLAS refit move!).
            sampler.SampleAt(0.5f, pose);
            pose.ApplyTo(skinnedEntry, scene.OpaqueScene);
            for (var f = 0; f < 3; f++)
            {
                var cmd = device.BeginFrame();
                renderer.RenderFrame(cmd, scene, camera, 256, 256);
                if (f == 2) device.ReadPixels(new Box2i(0, 0, 256, 256), poseB);
                device.EndFrame();
            }

            var changed = 0;
            for (var i = 0; i < poseA.Length; i += 4)
            {
                var diff = Math.Abs(poseA[i] - poseB[i]) + Math.Abs(poseA[i + 1] - poseB[i + 1]) + Math.Abs(poseA[i + 2] - poseB[i + 2]);
                if (diff > 30) changed++;
            }

            AssertNoValidationErrors(sink);
            return (poseA, poseB, changed);
        }
        finally
        {
            SundexEnvironment.VulkanValidation = prevVal;
            SundexEnvironment.DisabledFeatures = prevDisabled;
        }
    }

    private static CookedSkeleton BuildBipedSkeleton()
    {
        // 0: Pelvis (0, 1.0, 0)
        // 1: L_Hip (-0.2, 0.0, 0) -> 2: L_Knee (0, -0.45, 0) -> 3: L_Ankle (0, -0.45, 0)
        // 4: R_Hip (+0.2, 0.0, 0) -> 5: R_Knee (0, -0.45, 0) -> 6: R_Ankle (0, -0.45, 0)
        // 7: UpperArm (0, 0.4, 0) -> 8: Hand (0, 0.3, 0)
        const int n = 9;
        var names = new[] { "Pelvis", "L_Hip", "L_Knee", "L_Ankle", "R_Hip", "R_Knee", "R_Ankle", "UpperArm", "Hand" };
        var parents = new short[] { -1, 0, 1, 2, 0, 4, 5, 0, 7 };
        var bindT = new Vector3[]
        {
            new(0f, 1.0f, 0f),
            new(-0.2f, 0f, 0f), new(0f, -0.45f, 0f), new(0f, -0.45f, 0f),
            new( 0.2f, 0f, 0f), new(0f, -0.45f, 0f), new(0f, -0.45f, 0f),
            new(0f, 0.4f, 0f), new(0f, 0.3f, 0f)
        };
        var bindR = Enumerable.Repeat(Quaternion.Identity, n).ToArray();
        var bindS = Enumerable.Repeat(Vector3.One, n).ToArray();
        var ibms = new Matrix4[n];
        var model = new Matrix4[n];
        for (var i = 0; i < n; i++)
        {
            var local = Matrix4.CreateTranslation(bindT[i]);
            model[i] = parents[i] >= 0 ? local * model[parents[i]] : local;
            ibms[i] = model[i].Inverted();
        }
        return new CookedSkeleton
        {
            JointNames = names,
            ParentIndices = parents,
            InverseBindMatrices = ibms,
            BindLocalTranslations = bindT,
            BindLocalRotations = bindR,
            BindLocalScales = bindS,
            SkinJointCount = n
        };
    }

    private static CookedAnimationClip BuildRotationClip(
        string name, int jointIndex, float duration, Quaternion qStart, Quaternion qEnd, float rootTranslateZ = 0f)
    {
        var channels = new List<CookedAnimationChannel>
        {
            new()
            {
                JointIndex = jointIndex,
                Target = CookedAnimationTarget.Rotation,
                Interpolation = CookedAnimationInterpolation.Linear,
                Times = [0f, duration * 0.5f, duration],
                Values =
                [
                    qStart.X, qStart.Y, qStart.Z, qStart.W,
                    qEnd.X, qEnd.Y, qEnd.Z, qEnd.W,
                    qStart.X, qStart.Y, qStart.Z, qStart.W
                ]
            }
        };
        if (MathF.Abs(rootTranslateZ) > 1e-5f)
        {
            channels.Add(new CookedAnimationChannel
            {
                JointIndex = 0,
                Target = CookedAnimationTarget.Translation,
                Interpolation = CookedAnimationInterpolation.Linear,
                Times = [0f, duration],
                Values = [0f, 1.0f, 0f, 0f, 1.0f, rootTranslateZ]
            });
        }
        return new CookedAnimationClip { Name = name, DurationSeconds = duration, Channels = [.. channels] };
    }

    /// <summary>Writes a valid binary glTF 2.0 (.glb) 3-joint skinned pillar/arm with Swing animation clip.</summary>
    internal static void WriteSkinnedArmGlb(string path)
    {
        // Build a 3-segment vertical column (y in 0..2.4) bound to 3 joints at y=0, y=0.8, y=1.6.
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var joints = new List<byte>();
        var weights = new List<Vector4>();
        var indices = new List<ushort>();

        const int rings = 7;
        const int sides = 8;
        const float radius = 0.25f;
        for (var r = 0; r < rings; r++)
        {
            var y = r * 0.4f; // 0.0 .. 2.4
            byte j0, j1;
            float w0, w1;
            if (y <= 0.8f) { j0 = 0; j1 = 1; w1 = y / 0.8f; w0 = 1f - w1; }
            else if (y <= 1.6f) { j0 = 1; j1 = 2; w1 = (y - 0.8f) / 0.8f; w0 = 1f - w1; }
            else { j0 = 2; j1 = 2; w0 = 1f; w1 = 0f; }

            for (var s = 0; s < sides; s++)
            {
                var ang = s / (float)sides * MathF.Tau;
                var nx = MathF.Cos(ang);
                var nz = MathF.Sin(ang);
                positions.Add(new Vector3(nx * radius, y, nz * radius));
                normals.Add(new Vector3(nx, 0f, nz));
                uvs.Add(new Vector2(s / (float)sides, y / 2.4f));
                joints.Add(j0); joints.Add(j1); joints.Add(0); joints.Add(0);
                weights.Add(new Vector4(w0, w1, 0f, 0f));
            }
        }
        for (var r = 0; r < rings - 1; r++)
        {
            for (var s = 0; s < sides; s++)
            {
                var sNext = (s + 1) % sides;
                var a = (ushort)(r * sides + s);
                var b = (ushort)(r * sides + sNext);
                var c = (ushort)((r + 1) * sides + s);
                var d = (ushort)((r + 1) * sides + sNext);
                indices.Add(a); indices.Add(c); indices.Add(b);
                indices.Add(b); indices.Add(c); indices.Add(d);
            }
        }

        // Inverse bind matrices for 3 joints at (0,0,0), (0,0.8,0), (0,1.6,0).
        var ibms = new[]
        {
            Matrix4.CreateTranslation(0f, 0f, 0f),
            Matrix4.CreateTranslation(0f, -0.8f, 0f),
            Matrix4.CreateTranslation(0f, -1.6f, 0f)
        };

        var animTimes = new[] { 0f, 0.5f, 1.0f };
        var q0 = Quaternion.Identity;
        var qMid = Quaternion.FromAxisAngle(Vector3.UnitZ, -MathHelper.DegreesToRadians(75f));
        var animRots = new[]
        {
            new Vector4(q0.X, q0.Y, q0.Z, q0.W),
            new Vector4(qMid.X, qMid.Y, qMid.Z, qMid.W),
            new Vector4(q0.X, q0.Y, q0.Z, q0.W)
        };

        using var bin = new MemoryStream();
        int Append<T>(ReadOnlySpan<T> data, out int byteLen) where T : unmanaged
        {
            while ((bin.Length & 3) != 0) bin.WriteByte(0);
            var offset = (int)bin.Length;
            var bytes = MemoryMarshal.AsBytes(data);
            bin.Write(bytes);
            byteLen = bytes.Length;
            return offset;
        }

        var posOff = Append(CollectionsMarshal.AsSpan(positions), out var posLen);
        var normOff = Append(CollectionsMarshal.AsSpan(normals), out var normLen);
        var uvOff = Append(CollectionsMarshal.AsSpan(uvs), out var uvLen);
        var jntOff = Append(CollectionsMarshal.AsSpan(joints), out var jntLen);
        var wgtOff = Append(CollectionsMarshal.AsSpan(weights), out var wgtLen);
        var idxOff = Append(CollectionsMarshal.AsSpan(indices), out var idxLen);
        var ibmOff = Append<Matrix4>(ibms, out var ibmLen);
        var tOff = Append<float>(animTimes, out var tLen);
        var rOff = Append<Vector4>(animRots, out var rLen);
        while ((bin.Length & 3) != 0) bin.WriteByte(0);
        var binBytes = bin.ToArray();

        var gltf = new
        {
            asset = new { version = "2.0" },
            scene = 0,
            scenes = new[] { new { nodes = new[] { 0, 1 } } },
            nodes = new object[]
            {
                new { name = "ArmMesh", mesh = 0, skin = 0 },
                new { name = "Joint0", translation = new[] { 0f, 0f, 0f }, children = new[] { 2 } },
                new { name = "Joint1", translation = new[] { 0f, 0.8f, 0f }, children = new[] { 3 } },
                new { name = "Joint2", translation = new[] { 0f, 0.8f, 0f } }
            },
            skins = new[]
            {
                new { inverseBindMatrices = 6, joints = new[] { 1, 2, 3 } }
            },
            meshes = new[]
            {
                new
                {
                    primitives = new[]
                    {
                        new
                        {
                            attributes = new { POSITION = 0, NORMAL = 1, TEXCOORD_0 = 2, JOINTS_0 = 3, WEIGHTS_0 = 4 },
                            indices = 5,
                            mode = 4
                        }
                    }
                }
            },
            animations = new[]
            {
                new
                {
                    name = "Swing",
                    samplers = new[] { new { input = 7, output = 8, interpolation = "LINEAR" } },
                    channels = new[]
                    {
                        new { sampler = 0, target = new { node = 2, path = "rotation" } }
                    }
                }
            },
            buffers = new[] { new { byteLength = binBytes.Length } },
            bufferViews = new[]
            {
                new { buffer = 0, byteOffset = posOff, byteLength = posLen },
                new { buffer = 0, byteOffset = normOff, byteLength = normLen },
                new { buffer = 0, byteOffset = uvOff, byteLength = uvLen },
                new { buffer = 0, byteOffset = jntOff, byteLength = jntLen },
                new { buffer = 0, byteOffset = wgtOff, byteLength = wgtLen },
                new { buffer = 0, byteOffset = idxOff, byteLength = idxLen },
                new { buffer = 0, byteOffset = ibmOff, byteLength = ibmLen },
                new { buffer = 0, byteOffset = tOff, byteLength = tLen },
                new { buffer = 0, byteOffset = rOff, byteLength = rLen }
            },
            accessors = new object[]
            {
                new { bufferView = 0, componentType = 5126, count = positions.Count, type = "VEC3" },
                new { bufferView = 1, componentType = 5126, count = normals.Count, type = "VEC3" },
                new { bufferView = 2, componentType = 5126, count = uvs.Count, type = "VEC2" },
                new { bufferView = 3, componentType = 5121, count = positions.Count, type = "VEC4" },
                new { bufferView = 4, componentType = 5126, count = weights.Count, type = "VEC4" },
                new { bufferView = 5, componentType = 5123, count = indices.Count, type = "SCALAR" },
                new { bufferView = 6, componentType = 5126, count = ibms.Length, type = "MAT4" },
                new { bufferView = 7, componentType = 5126, count = animTimes.Length, type = "SCALAR" },
                new { bufferView = 8, componentType = 5126, count = animRots.Length, type = "VEC4" }
            }
        };

        var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(gltf));
        var paddedJsonLen = (jsonBytes.Length + 3) & ~3;
        var totalLen = 12 + 8 + paddedJsonLen + 8 + binBytes.Length;

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write(0x46546C67u); // "glTF"
        bw.Write(2u);
        bw.Write((uint)totalLen);

        bw.Write((uint)paddedJsonLen);
        bw.Write(0x4E4F534Au); // "JSON"
        bw.Write(jsonBytes);
        for (var p = jsonBytes.Length; p < paddedJsonLen; p++) bw.Write((byte)' ');

        bw.Write((uint)binBytes.Length);
        bw.Write(0x004E4942u); // "BIN\0"
        bw.Write(binBytes);
    }
}
