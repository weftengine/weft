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
