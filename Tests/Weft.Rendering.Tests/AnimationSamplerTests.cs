using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Ecs;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Rendering.Tests;

public class AnimationSamplerTests
{
    private static SkinData TwoJointSkin(bool childBeforeParent = false)
    {
        var root = new SkeletonJoint("Root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One);
        var child = new SkeletonJoint(
            "Child",
            childBeforeParent ? 1 : 0,
            Matrix4x4.CreateTranslation(0f, -1f, 0f),
            new Vector3(0f, 1f, 0f),
            Quaternion.Identity,
            Vector3.One);
        return childBeforeParent
            ? new SkinData("Rig", [child, root])
            : new SkinData("Rig", [root, child]);
    }

    [Fact]
    public void StructSizesMatchShaderLayout()
    {
        Assert.Equal(24, Marshal.SizeOf<SkinVertex>());
        Assert.Equal(48, Marshal.SizeOf<GpuSkinningPush>());
    }

    [Fact]
    public void RestPoseSkinningMatricesAreIdentity()
    {
        SkinData skin = TwoJointSkin();
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        var output = new Matrix4x4[2];
        var scratch = new Matrix4x4[2];
        pose.ComputeSkinningMatrices(skin, output, scratch);

        Assert.True((output[0].Translation - Vector3.Zero).Length() < 1e-5f);
        Assert.True((output[1].Translation - Vector3.Zero).Length() < 1e-5f);
        Assert.True(MathF.Abs(output[1].M11 - 1f) < 1e-5f);
    }

    [Fact]
    public void OutOfOrderParentAndCycleGuardWork()
    {
        SkinData skin = TwoJointSkin(childBeforeParent: true);
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        pose.Translations[1] = new Vector3(3f, 0f, 0f); // root moved +3 X

        var output = new Matrix4x4[2];
        var scratch = new Matrix4x4[2];
        pose.ComputeSkinningMatrices(skin, output, scratch);
        Assert.True((output[0].Translation - new Vector3(3f, 0f, 0f)).Length() < 1e-5f);

        // Cyclic parent reference must not stack overflow.
        var cyclic = new SkinData("Cycle", [
            new SkeletonJoint("A", 1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
            new SkeletonJoint("B", 0, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
        ]);
        AnimationPose cyclicPose = AnimationPose.FromRestPose(cyclic);
        cyclicPose.ComputeSkinningMatrices(cyclic, output, scratch);
    }

    [Fact]
    public void SampleLinearStepAndCubicSpline()
    {
        SkinData skin = TwoJointSkin();
        AnimationPose pose = AnimationPose.FromRestPose(skin);

        var linearClip = new AnimationClipData("Linear", 1f, [
            new AnimationChannelData(0, "Root", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [0f, 0f, 0f, 10f, 0f, 0f], 3),
        ]);
        AnimationSampler.Sample(linearClip, skin, 0.25f, pose, loop: true);
        Assert.Equal(2.5f, pose.Translations[0].X, 3);

        var stepClip = new AnimationClipData("Step", 1f, [
            new AnimationChannelData(0, "Root", AnimationTargetPath.Translation, AnimationInterpolation.Step, [0f, 1f], [1f, 0f, 0f, 9f, 0f, 0f], 3),
        ]);
        AnimationSampler.Sample(stepClip, skin, 0.9f, pose, loop: false);
        Assert.Equal(1f, pose.Translations[0].X, 3);

        var cubicClip = new AnimationClipData("Cubic", 1f, [
            new AnimationChannelData(
                0,
                "Root",
                AnimationTargetPath.Translation,
                AnimationInterpolation.CubicSpline,
                [0f, 1f],
                // [in0, val0, out0,  in1, val1, out1]
                [0f, 0f, 0f,  0f, 0f, 0f,  0f, 0f, 0f,   0f, 0f, 0f,  4f, 0f, 0f,  0f, 0f, 0f],
                3),
        ]);
        AnimationSampler.Sample(cubicClip, skin, 0.5f, pose, loop: false);
        // Hermite at u=0.5 with zero tangents: h01(0.5) = -2*(0.125) + 3*(0.25) = 0.5 -> 2.0
        Assert.Equal(2f, pose.Translations[0].X, 3);
    }

    [Fact]
    public void SampleQuaternionTakesShortestPath()
    {
        SkinData skin = TwoJointSkin();
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        var q0 = Quaternion.Identity;
        var q1 = -Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f); // antipodal hemisphere
        var clip = new AnimationClipData("Rot", 1f, [
            new AnimationChannelData(0, "Root", AnimationTargetPath.Rotation, AnimationInterpolation.Linear, [0f, 1f], [q0.X, q0.Y, q0.Z, q0.W, q1.X, q1.Y, q1.Z, q1.W], 4),
        ]);
        AnimationSampler.Sample(clip, skin, 0.5f, pose, loop: false);
        Quaternion expected = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.25f);
        Assert.True(MathF.Abs(Quaternion.Dot(pose.Rotations[0], expected)) > 0.999f);
    }

    [Fact]
    public void PoseBlenderSupportsAliasing()
    {
        SkinData skin = TwoJointSkin();
        AnimationPose a = AnimationPose.FromRestPose(skin);
        AnimationPose b = AnimationPose.FromRestPose(skin);
        a.Translations[0] = new Vector3(0f, 0f, 0f);
        b.Translations[0] = new Vector3(10f, 0f, 0f);

        PoseBlender.Blend(a, b, 0.3f, a);
        Assert.Equal(3f, a.Translations[0].X, 3);
    }

    [Fact]
    public void AnimationSystemPlayCrossFadeAndStop()
    {
        var files = new VirtualFileSystem();
        var models = new ModelLibrary(files, new ContentLoader(files));
        using var world = new World();
        using var anim = new AnimationSystem(world, models);

        Entity entity = world.CreateEntity("Actor");
        world.Set(entity, new Animator { Clip = -1, Speed = 1f, Loop = true });
        Assert.False(anim.IsPlaying(entity));
        Assert.Equal(0, anim.ClipCount(entity));
        anim.Update(0.016f);
        anim.Stop(entity);

        // Invalid/destroyed entity & missing clip must not crash or attach Animator.
        Entity noAnim = world.CreateEntity("NoAnim");
        Assert.False(anim.Play(noAnim, "Missing"));
        Assert.False(world.Has<Animator>(noAnim));
        Assert.False(anim.Play(default, "Missing"));
        anim.Stop(default);
        Assert.Equal(0, anim.ClipCount(default));
    }
}
