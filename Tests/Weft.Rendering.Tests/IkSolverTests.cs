using System;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Ecs;
using Weft.Rendering.Animation;
using Xunit;

namespace Weft.Rendering.Tests;

public class IkSolverTests
{
    private static SkinData ArmSkin(bool withRotatedPelvis = false)
    {
        if (!withRotatedPelvis)
        {
            return new SkinData("Arm", [
                new SkeletonJoint("Upper", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
                new SkeletonJoint("Lower", 0, Matrix4x4.Identity, new Vector3(0f, 1f, 0f), Quaternion.Identity, Vector3.One),
                new SkeletonJoint("Hand", 1, Matrix4x4.Identity, new Vector3(0f, 1f, 0f), Quaternion.Identity, Vector3.One),
            ]);
        }

        return new SkinData("ArmWithPelvis", [
            new SkeletonJoint("Pelvis", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f), Vector3.One),
            new SkeletonJoint("Upper", 0, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
            new SkeletonJoint("Lower", 1, Matrix4x4.Identity, new Vector3(0f, 1f, 0f), Quaternion.Identity, Vector3.One),
            new SkeletonJoint("Hand", 2, Matrix4x4.Identity, new Vector3(0f, 1f, 0f), Quaternion.Identity, Vector3.One),
        ]);
    }

    [Fact]
    public void TwoBoneIkReachesTargetAndPreservesLengths()
    {
        SkinData skin = ArmSkin();
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        var target = new Vector3(1.2f, 0.8f, 0f);
        var pole = new Vector3(0f, 1f, 2f);

        Assert.True(IkSolver.SolveTwoBone(pose, skin, 0, 1, 2, target, pole, 1f));

        var world = new Matrix4x4[3];
        pose.ComputeWorldMatrices(skin, world);
        Vector3 a = world[0].Translation;
        Vector3 b = world[1].Translation;
        Vector3 c = world[2].Translation;

        Assert.True((c - target).Length() < 1e-3f, $"Tip at {c}, expected {target}");
        Assert.Equal(1f, (b - a).Length(), 3);
        Assert.Equal(1f, (c - b).Length(), 3);
        Assert.True(b.Z > 0f, $"Expected elbow to bend toward +Z pole, got {b}");
    }

    [Fact]
    public void TwoBoneIkWorksWithRotatedParent()
    {
        SkinData skin = ArmSkin(withRotatedPelvis: true);
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        var target = new Vector3(0f, 1.0f, 1.0f);
        var pole = new Vector3(2f, 1f, 0f);

        Assert.True(IkSolver.SolveTwoBone(pose, skin, 1, 2, 3, target, pole, 1f));

        var world = new Matrix4x4[4];
        pose.ComputeWorldMatrices(skin, world);
        Assert.True((world[3].Translation - target).Length() < 1e-3f, $"Tip at {world[3].Translation}, expected {target}");
    }

    // The arm under a node that is no joint and turns and scales it, with another one at the elbow.
    private static SkinData PlacedArm()
    {
        SkeletonJoint[] joints = ArmSkin().Joints;
        joints[0] = joints[0] with { ParentTransform = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateRotationX(-MathF.PI / 2) * Matrix4x4.CreateTranslation(0.25f, 0, 0) };
        joints[1] = joints[1] with { ParentTransform = Matrix4x4.CreateRotationZ(MathF.PI / 3) };
        return new SkinData("PlacedArm", joints);
    }

    [Fact]
    public void ThePoseAndTheIkGoThroughTheNodesThatAreNoJoints()
    {
        SkinData skin = PlacedArm();
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        var world = new Matrix4x4[3];
        pose.ComputeWorldMatrices(skin, world);
        Assert.True(Vector3.Distance(world[0].Translation, new Vector3(0.25f, 0, 0)) < 1e-4f);
        Assert.Equal(0.5f, Vector3.Distance(world[2].Translation, world[1].Translation), 1e-4f);

        var target = new Vector3(0.6f, 0.4f, -0.3f);
        Assert.True(IkSolver.SolveTwoBone(pose, skin, 0, 1, 2, target, new Vector3(0f, 1f, 2f), 1f));
        pose.ComputeWorldMatrices(skin, world);
        Assert.True(Vector3.Distance(world[2].Translation, target) < 1e-3f, $"Tip at {world[2].Translation}, expected {target}");

        Assert.True(IkSolver.SolveLookAt(pose, skin, 1, new Vector3(3, 2, 1), Vector3.UnitZ));
        pose.ComputeWorldMatrices(skin, world);
        Vector3 forward = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, world[1]));
        Assert.True(Vector3.Distance(forward, Vector3.Normalize(new Vector3(3, 2, 1) - world[1].Translation)) < 1e-3f);
    }

    [Fact]
    public void AnOverrideLandsWhereItSaysUnderNodesThatAreNoJoints()
    {
        SkinData skin = PlacedArm();
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        var world = new Matrix4x4[3];
        pose.ComputeWorldMatrices(skin, world);
        var at = new Vector3(1, 2, 3);
        Quaternion turned = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.7f);
        var final = new Matrix4x4[3];
        pose.ApplyWorldOverrides(skin, [new JointWorldOverride(0, Vector3.Zero, Quaternion.Identity), new JointWorldOverride(1, at, turned)], 1f, world, final);
        pose.ComputeWorldMatrices(skin, world);
        Assert.True(Vector3.Distance(at, world[1].Translation) < 1e-4f);
        Assert.True(Matrix4x4.Decompose(world[1], out Vector3 scale, out Quaternion rotation, out _));
        Assert.Equal(1f, MathF.Abs(Quaternion.Dot(rotation, turned)), 1e-4f);
        Assert.Equal(0.5f, scale.X, 1e-4f);
        Assert.True(Vector3.Distance(final[2].Translation, world[2].Translation) < 1e-4f);
    }

    [Fact]
    public void TwoBoneIkUnreachableTargetAndZeroWeight()
    {
        SkinData skin = ArmSkin();
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        Assert.False(IkSolver.SolveTwoBone(pose, skin, 0, 1, 2, new Vector3(1f, 1f, 0f), Vector3.UnitZ, 0f));

        Assert.True(IkSolver.SolveTwoBone(pose, skin, 0, 1, 2, new Vector3(10f, 0f, 0f), Vector3.UnitZ, 1f));
        var world = new Matrix4x4[3];
        pose.ComputeWorldMatrices(skin, world);
        Assert.True(float.IsFinite(world[2].Translation.X));
        Assert.True(world[2].Translation.X > 1.99f);
    }

    [Fact]
    public void LookAtIkAlignsForwardAndClampsMaxAngle()
    {
        SkinData skin = ArmSkin(withRotatedPelvis: true);
        AnimationPose pose = AnimationPose.FromRestPose(skin);

        // Aim joint 1's local +Z toward +X (90 deg away from its initial world +X? Pelvis is +90Y so local +Z is +X).
        // Aim toward +Z (90 deg), clamped to 30 deg.
        float maxAngle = MathF.PI / 6f;
        Assert.True(IkSolver.SolveLookAt(pose, skin, 1, new Vector3(0f, 0f, 5f), Vector3.UnitZ, maxAngle, 1f));

        var world = new Matrix4x4[4];
        pose.ComputeWorldMatrices(skin, world);
        Vector3 worldFwd = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, world[1]));
        float angleFromZ = MathF.Acos(Math.Clamp(Vector3.Dot(worldFwd, Vector3.UnitZ), -1f, 1f));
        // Initial was +X (90 deg from +Z), rotated 30 deg toward +Z -> 60 deg from +Z.
        Assert.InRange(angleFromZ, (MathF.PI / 3f) - 0.05f, (MathF.PI / 3f) + 0.05f);
    }

    [Fact]
    public void AnimationSystemIkGuardsInvalidEntities()
    {
        var files = new VirtualFileSystem();
        var models = new ModelLibrary(files, new ContentLoader(files));
        using var world = new World();
        using var anim = new AnimationSystem(world, models);

        Assert.False(anim.SetTwoBoneIk(default, "Upper", "Lower", "Hand", Vector3.One, Vector3.UnitZ));
        Assert.False(anim.SetLookAtIk(default, "Head", Vector3.One, Vector3.UnitZ));
        anim.ClearIk(default);
    }
}
