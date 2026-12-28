using System;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Rendering.Animation;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>What clips move and turn a character by: moved by it, the character is where the clip has it.</summary>
public class RootPathTests
{
    private const int Keys = 33;

    // Hips beside the origin that hang from an armature which lies on its side and is half as big, as converters write one.
    private static SkinData Skin(bool plain) => new("Rig",
    [
        new SkeletonJoint("Armature", -1, Matrix4x4.Identity, plain ? Vector3.Zero : new Vector3(0.3f, 0, 0), plain ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2), new Vector3(plain ? 1f : 0.5f)),
        new SkeletonJoint("Hips", 0, Matrix4x4.Identity, new Vector3(0.1f, 0.2f, 1f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.4f), Vector3.One),
    ]);

    // A clip whose hips have a place and a turn in the model for each share of it.
    private static AnimationClipData Clip(SkinData skin, Func<float, (Vector3 At, Quaternion Turn)> motion, RootMotionParts parts = RootMotionParts.All)
    {
        SkeletonJoint above = skin.Joints[0];
        Matrix4x4 toModel = Matrix4x4.CreateScale(above.RestScale) * Matrix4x4.CreateFromQuaternion(above.RestRotation) * Matrix4x4.CreateTranslation(above.RestTranslation);
        Assert.True(Matrix4x4.Invert(toModel, out Matrix4x4 fromModel));
        float[] times = [.. Enumerable.Range(0, Keys).Select(static i => 2f * i / (Keys - 1))];
        (Vector3 At, Quaternion Turn)[] keys = [.. times.Select(time => motion(time / 2f)).Select(key => (Vector3.Transform(key.At, fromModel), Quaternion.Conjugate(above.RestRotation) * key.Turn))];
        return new AnimationClipData("Go", 2f,
        [
            new AnimationChannelData(1, "", AnimationTargetPath.Translation, AnimationInterpolation.Linear, times, [.. keys.SelectMany(static key => new[] { key.At.X, key.At.Y, key.At.Z })], 3),
            new AnimationChannelData(1, "", AnimationTargetPath.Rotation, AnimationInterpolation.Linear, times, [.. keys.SelectMany(static key => new[] { key.Turn.X, key.Turn.Y, key.Turn.Z, key.Turn.W })], 4),
        ], parts);
    }

    // Round a bend to the left while bobbing and leaning.
    private static (Vector3 At, Quaternion Turn) Bend(float t)
    {
        float heading = 2.5f * t;
        return (new Vector3(0.2f + (3f * MathF.Sin(heading)), 1f + (0.1f * MathF.Sin(20f * t)), 3f * (1f - MathF.Cos(heading))), Quaternion.CreateFromAxisAngle(Vector3.UnitY, heading) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.3f * MathF.Sin(9f * t)));
    }

    private static Matrix4x4 HipsOf(SkinData skin, AnimationPose pose)
    {
        var world = new Matrix4x4[skin.Joints.Length];
        pose.ComputeWorldMatrices(skin, world);
        return world[1];
    }

    private static void Near(Matrix4x4 expected, Matrix4x4 actual)
    {
        for (int i = 0; i < 16; i++)
        {
            Assert.InRange(actual[i / 4, i % 4] - expected[i / 4, i % 4], -2e-3f, 2e-3f);
        }
    }

    // A character that is moved by the steps.
    private static Matrix4x4 Moved(Matrix4x4 at, AnimationPose pose) =>
        Matrix4x4.CreateFromAxisAngle(Vector3.UnitY, pose.RootTurn) * Matrix4x4.CreateTranslation(pose.RootTravel) * at;

    [Theory]
    [InlineData(true, true, 7)]
    [InlineData(false, true, 7)]
    [InlineData(false, true, 200)]
    [InlineData(false, false, 23)]
    [InlineData(true, false, 23)]
    public void MovedByItTheCharacterIsWhereTheClipHasIt(bool plain, bool heights, int steps)
    {
        SkinData skin = Skin(plain);
        AnimationClipData clip = Clip(skin, Bend);
        var path = new RootPath(skin, 1, heights ? RootMotionParts.All : RootMotionParts.Travel | RootMotionParts.Turn);
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        AnimationPose asMade = AnimationPose.FromRestPose(skin);
        Matrix4x4 at = Matrix4x4.Identity;
        for (int i = 0; i <= steps; i++)
        {
            double now = (double)i / steps;
            AnimationSampler.Sample(clip, skin, (float)now * 2f, asMade, loop: false);
            pose.CopyFrom(asMade);
            path.Take(clip, pose, Math.Max(0, i - 1) / (double)steps, now, loops: false);
            at = Moved(at, pose);
            Near(HipsOf(skin, asMade), HipsOf(skin, pose) * at);
            Assert.True(heights || at.Translation.Y == 0f);
        }

        Assert.Equal(2.5f, 2f * MathF.Atan2(Quaternion.CreateFromRotationMatrix(at).Y, Quaternion.CreateFromRotationMatrix(at).W), 2);
    }

    [Theory]
    [InlineData(RootMotionParts.Travel)]
    [InlineData(RootMotionParts.Height)]
    [InlineData(RootMotionParts.Turn)]
    [InlineData(RootMotionParts.Height | RootMotionParts.Turn)]
    [InlineData(RootMotionParts.None)]
    public void WhatAClipKeepsStaysInThePose(RootMotionParts parts)
    {
        SkinData skin = Skin(plain: false);
        AnimationClipData clip = Clip(skin, Bend, parts);
        var path = new RootPath(skin, 1, RootMotionParts.All);
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        AnimationPose asMade = AnimationPose.FromRestPose(skin);
        Matrix4x4 at = Matrix4x4.Identity;
        for (int i = 1; i <= 20; i++)
        {
            AnimationSampler.Sample(clip, skin, i / 10f, asMade, loop: false);
            pose.CopyFrom(asMade);
            path.Take(clip, pose, (i - 1) / 20.0, i / 20.0, loops: false);
            at = Moved(at, pose);
            Near(HipsOf(skin, asMade), HipsOf(skin, pose) * at); // whoever moves, the body is where the clip has it
            Assert.True((parts & RootMotionParts.Height) != 0 || at.Translation.Y == 0f);
            Assert.True((parts & RootMotionParts.Turn) != 0 || pose.RootTurn == 0f);
        }

        Assert.Equal((parts & RootMotionParts.Travel) != 0, new Vector2(at.Translation.X, at.Translation.Z).Length() > 1f);
    }

    [Theory]
    [InlineData(0.13)]
    [InlineData(-0.13)]
    [InlineData(2.6)] // more than two loops in a frame
    public void ALoopGoesOnFromWhereItEndedFacingAsItDid(double step)
    {
        SkinData skin = Skin(plain: false);
        AnimationClipData clip = Clip(skin, Bend);
        var path = new RootPath(skin, 1, RootMotionParts.All);
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        void Take(double from, double to)
        {
            AnimationSampler.Sample(clip, skin, (float)((to - Math.Floor(to)) * 2), pose, loop: false);
            path.Take(clip, pose, from, to, loops: true);
        }

        Take(0, 1 - 1e-7);
        Matrix4x4 loop = Moved(Matrix4x4.Identity, pose);
        Matrix4x4 at = Matrix4x4.Identity;
        for (int i = 0; i < 20; i++)
        {
            Take(step * i, step * (i + 1));
            at = Moved(at, pose);
        }

        double end = step * 20;
        Take(0, end - Math.Floor(end));
        Matrix4x4 expected = Moved(Matrix4x4.Identity, pose);
        Assert.True(Matrix4x4.Invert(loop, out Matrix4x4 back));
        for (int i = (int)Math.Floor(end); i != 0; i -= Math.Sign(i))
        {
            expected *= i > 0 ? loop : back;
        }

        for (int i = 0; i < 16; i++)
        {
            Assert.InRange(at[i / 4, i % 4] - expected[i / 4, i % 4], -0.02f, 0.02f);
        }
    }

    [Fact]
    public void WithoutTurnsTheyStayInThePose()
    {
        SkinData skin = Skin(plain: true);
        AnimationClipData clip = Clip(skin, Bend);
        var path = new RootPath(skin, 1, RootMotionParts.Travel | RootMotionParts.Height);
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        AnimationSampler.Sample(clip, skin, 2f, pose, loop: false);
        Quaternion turn = pose.Rotations[1];
        path.Take(clip, pose, 0, 1, loops: false);
        Assert.Equal((turn, 0f), (pose.Rotations[1], pose.RootTurn));
        Assert.True((pose.RootTravel - (Bend(1f).At - Bend(0f).At)).Length() < 1e-4f);
    }

    [Fact]
    public void AMirroredClipTurnsTheOtherWay()
    {
        SkinData skin = Skin(plain: true);
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        AnimationPose other = AnimationPose.FromRestPose(skin);
        (pose.RootTravel, pose.RootTurn) = (new Vector3(1, 2, 3), 0.5f);
        PoseMirror.For(skin).Apply(pose, other);
        Assert.Equal((new Vector3(-1, 2, 3), -0.5f), (other.RootTravel, other.RootTurn));
        other.ResetToRestPose(skin);
        Assert.Equal((Vector3.Zero, 0f), (other.RootTravel, other.RootTurn));
    }
}
