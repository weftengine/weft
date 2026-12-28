using System;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Rendering.Animation;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>Poses with their left and right changed.</summary>
public class PoseMirrorTests
{
    private static readonly string[] s_names = ["Hips", "Spine", "LeftArm", "LeftHand", "RightArm", "RightHand", "Tail"];
    private static readonly int[] s_parents = [-1, 0, 1, 2, 1, 4, 0];
    private static readonly int[] s_pairs = [0, 1, 4, 5, 2, 3, 6];
    private static readonly Vector3[] s_places = [new(0, 1, 0), new(0, 1.4f, 0.05f), new(0.2f, 1.5f, 0), new(0.7f, 1.5f, 0.1f), new(-0.2f, 1.5f, 0), new(-0.7f, 1.5f, 0.1f), new(0, 1, -0.4f)];

    internal static Quaternion Turn(Random random) => Quaternion.Normalize(new Quaternion(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f));

    // A body that is the same on both sides, whose joints have axes of any direction, as they come from the tools; under an armature that is turned and scaled when asked.
    internal static SkinData Body(Random random, bool armature)
    {
        Matrix4x4 above = armature ? Matrix4x4.CreateScale(0.01f) * Matrix4x4.CreateRotationX(-MathF.PI / 2) : Matrix4x4.Identity;
        var world = new Matrix4x4[s_names.Length];
        var joints = new SkeletonJoint[s_names.Length];
        for (int i = 0; i < joints.Length; i++)
        {
            float scale = armature ? 0.01f : 1f;
            world[i] = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(Turn(random)) * Matrix4x4.CreateTranslation(s_places[i]);
            Matrix4x4.Invert(s_parents[i] < 0 ? above : world[s_parents[i]], out Matrix4x4 toParent);
            JointPlace local = JointPlace.Of(world[i] * toParent);
            joints[i] = new SkeletonJoint(s_names[i], s_parents[i], Matrix4x4.Identity, local.Position, local.Rotation, local.Scale) { ParentTransform = s_parents[i] < 0 ? above : Matrix4x4.Identity };
        }

        return new SkinData("body", joints);
    }

    internal static Matrix4x4[] World(AnimationPose pose, SkinData skin)
    {
        var world = new Matrix4x4[skin.Joints.Length];
        pose.ComputeWorldMatrices(skin, world);
        return world;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryJointIsWhereItsPairWasOnTheOtherSide(bool armature)
    {
        var random = new Random(armature ? 1 : 2);
        for (int body = 0; body < 20; body++)
        {
            SkinData skin = Body(random, armature);
            AnimationPose pose = AnimationPose.FromRestPose(skin);
            for (int i = 0; i < pose.JointCount; i++)
            {
                pose.Rotations[i] = Turn(random);
            }

            pose.Translations[0] += new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()) * (armature ? 100 : 1);
            pose.RootTravel = new Vector3(0.1f, 0.2f, 0.3f);
            AnimationPose mirrored = AnimationPose.FromRestPose(skin);
            PoseMirror.For(skin).Apply(pose, mirrored, 0);

            Matrix4x4[] was = World(pose, skin);
            Matrix4x4[] now = World(mirrored, skin);
            for (int i = 0; i < now.Length; i++)
            {
                Vector3 expected = was[s_pairs[i]].Translation * new Vector3(-1, 1, 1);
                Assert.True(Vector3.Distance(expected, now[i].Translation) < 1e-3f, $"{s_names[i]}: {expected} and {now[i].Translation}");
            }

            // Twice is as it was.
            AnimationPose again = AnimationPose.FromRestPose(skin);
            PoseMirror.For(skin).Apply(mirrored, again, 0);
            Assert.True(Vector3.Distance(pose.RootTravel, again.RootTravel) < 1e-5f);
            for (int i = 0; i < now.Length; i++)
            {
                Assert.True(Vector3.Distance(pose.Translations[i], again.Translations[i]) < 1e-3f * (armature ? 100 : 1));
                Assert.Equal(1f, MathF.Abs(Quaternion.Dot(Quaternion.Normalize(pose.Rotations[i]), again.Rotations[i])), 4);
            }
        }
    }

    [Fact]
    public void TheRestPoseIsItsOwnMirror()
    {
        SkinData skin = Body(new Random(9), armature: true);
        AnimationPose rest = AnimationPose.FromRestPose(skin);
        AnimationPose mirrored = AnimationPose.FromRestPose(skin);
        PoseMirror.For(skin).Apply(rest, mirrored, 0);
        for (int i = 0; i < rest.JointCount; i++)
        {
            Assert.Equal(rest.Translations[i], mirrored.Translations[i]);
            Assert.Equal(1f, MathF.Abs(Quaternion.Dot(rest.Rotations[i], mirrored.Rotations[i])), 4);
        }
    }

    [Fact]
    public void AStateIsPlayedMirroredAndWalksToTheOtherSide()
    {
        var skin = new SkinData("rig", [new SkeletonJoint("root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One)]);
        AnimationClipData[] clips = [new("Strafe", 1f, [new AnimationChannelData(0, "root", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [0f, 1f, 0f, 2f, 1f, 1f], 3)])];
        const string Xml = """
            <AnimationGraph version="2">
              <Node id="m" type="state.machine"><Pin name="out" direction="out"/><Graph><Node id="a" type="state"><Property name="clip" value="Strafe"/><Property name="mirror" value="true"/></Node></Graph></Node>
              <Node id="o" type="output.pose"><Pin name="in" direction="in"/></Node>
              <Link from="m" fromPin="out" to="o" toPin="in"/>
            </AnimationGraph>
            """;
        CompiledAnimationGraph compiled = AnimationGraphCompiler.Compile(GraphDocument.Parse(Xml, "test.wagh", AssetFormats.AnimationGraph)).Graph!;
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        new AnimationGraphInstance(compiled).Evaluate(skin, clips, 0.5f, pose);
        Assert.Equal(new Vector3(-1, 1, 0.5f), pose.Translations[0]);

        var walking = new AnimationGraphInstance(compiled) { RootMotion = true };
        walking.Evaluate(skin, clips, 0.5f, pose);
        Assert.Equal(new Vector3(-1, 0, 0.5f), walking.LastRootMotionDelta);
        Assert.Equal(new Vector3(0, 1, 0), pose.Translations[0]);
    }
}
