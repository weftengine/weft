using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Rendering.Animation;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>Layers of an animation graph that are added to the pose under them, and layers whose joints keep their direction in the character.</summary>
public class LayerBlenderTests
{
    private const int Spine = 1;
    private const int Tail = 6;

    // Of the body of PoseMirrorTests: the spine and what hangs from it, the hips and the tail are not in it.
    private static readonly float[] s_upper = [0, 1, 1, 1, 1, 1, 0];

    private static AnimationPose Turned(SkinData skin, Random random)
    {
        AnimationPose pose = AnimationPose.FromRestPose(skin);
        for (int i = 0; i < pose.JointCount; i++)
        {
            pose.Rotations[i] = PoseMirrorTests.Turn(random);
        }

        return pose;
    }

    private static Quaternion[] Turns(AnimationPose pose, SkinData skin) => [.. PoseMirrorTests.World(pose, skin).Select(static world => JointPlace.Of(world).Rotation)];

    private static void Same(Quaternion expected, Quaternion actual) => Assert.Equal(1f, MathF.Abs(Quaternion.Dot(Quaternion.Normalize(expected), Quaternion.Normalize(actual))), 3);

    private static AnimationPose Copy(AnimationPose pose, SkinData skin)
    {
        AnimationPose copy = AnimationPose.FromRestPose(skin);
        copy.CopyFrom(pose);
        return copy;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALayerInTheCharacterPointsWhereItDoesWhateverIsUnderIt(bool armature)
    {
        var random = new Random(5);
        for (int body = 0; body < 20; body++)
        {
            SkinData skin = PoseMirrorTests.Body(random, armature);
            AnimationPose under = Turned(skin, random);
            AnimationPose layer = Turned(skin, random);
            AnimationPose made = Copy(under, skin);
            var blender = new LayerBlender(skin);
            blender.BlendInCharacter(made, layer, 1f, s_upper, 0);
            Quaternion[] want = Turns(layer, skin);
            Quaternion[] have = Turns(made, skin);
            for (int i = 0; i < have.Length; i++)
            {
                if (s_upper[i] > 0f)
                {
                    Same(want[i], have[i]);
                }
                else
                {
                    Same(under.Rotations[i], made.Rotations[i]);
                }
            }

            // Half of it is half way between the two, in the character.
            made = Copy(under, skin);
            blender.BlendInCharacter(made, layer, 0.5f, s_upper, 0);
            Quaternion a = Turns(under, skin)[Spine];
            Quaternion b = want[Spine];
            Same(Quaternion.Slerp(a, Quaternion.Dot(a, b) < 0f ? -b : b, 0.5f), Turns(made, skin)[Spine]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatALayerDoesIsAdded(bool inCharacter)
    {
        var random = new Random(6);
        for (int body = 0; body < 20; body++)
        {
            SkinData skin = PoseMirrorTests.Body(random, armature: true);
            AnimationPose under = Turned(skin, random);
            AnimationPose from = Turned(skin, random);
            AnimationPose layer = Turned(skin, random);
            layer.Translations[Spine] += new Vector3(1, 2, 3);
            layer.Scales[Spine] *= 3f;
            under.Scales[Spine] *= 2f;
            AnimationPose made = Copy(under, skin);
            new LayerBlender(skin).Add(made, layer, from, 1f, s_upper, 0, inCharacter);

            Assert.True(Vector3.Distance(under.Translations[Spine] + new Vector3(1, 2, 3), made.Translations[Spine]) < 1e-3f);
            Assert.Equal(under.Scales[Spine].X * 3f, made.Scales[Spine].X, 4);
            Same(under.Rotations[Tail], made.Rotations[Tail]);
            Assert.Equal(under.Translations[Tail], made.Translations[Tail]);
            for (int i = 0; i < s_upper.Length; i++)
            {
                if (s_upper[i] > 0f && !inCharacter)
                {
                    Same(layer.Rotations[i] * Quaternion.Conjugate(from.Rotations[i]) * under.Rotations[i], made.Rotations[i]);
                }
                else if (s_upper[i] > 0f)
                {
                    Same(Turns(layer, skin)[i] * Quaternion.Conjugate(Turns(from, skin)[i]) * Turns(under, skin)[i], Turns(made, skin)[i]);
                }
            }

            // A layer that does nothing changes nothing, and neither does one that does not show.
            made = Copy(under, skin);
            new LayerBlender(skin).Add(made, from, from, 1f, null, 0, inCharacter);
            new LayerBlender(skin).Add(made, layer, from, 0f, null, 0, inCharacter);
            Assert.All(Enumerable.Range(0, made.JointCount), i => Same(under.Rotations[i], made.Rotations[i]));
        }
    }

    private static readonly SkinData s_skin = new("rig", [new SkeletonJoint("root", -1, Matrix4x4.Identity, new Vector3(0, 1, 0), Quaternion.Identity, Vector3.One)]);

    private static AnimationClipData Clip(string name, Vector3 from, Vector3 to) =>
        new(name, 1f, [new AnimationChannelData(0, "root", AnimationTargetPath.Translation, AnimationInterpolation.Linear, [0f, 1f], [from.X, from.Y, from.Z, to.X, to.Y, to.Z], 3)]);

    private static GraphDocument Graph(params (string Name, string Value)[] layer) => TestGraphs.Of(
        [TestGraphs.Node("a", "clip.sample", ("clip", "Walk")), TestGraphs.Node("b", "clip.sample", ("clip", "Breathe"), ("loop", "false")), TestGraphs.Node("l", "blend.layer", layer)],
        [new GraphLink("a", "out", "l", "base"), new GraphLink("b", "out", "l", "layer"), new GraphLink("l", "out", "o", "in")]);

    [Theory]
    [InlineData("start", "1", 0.5f)]
    [InlineData("start", "0.5", 0.25f)]
    [InlineData("rest", "1", 4.5f)]
    public void ALayerIsAddedAsWhatItsClipsDoAwayFromTheirStartOrFromTheRestPose(string from, string weight, float up)
    {
        IReadOnlyList<AnimationClipData> clips = [Clip("Walk", new Vector3(0, 1, 0), new Vector3(2, 1, 0)), Clip("Breathe", new Vector3(0, 5, 0), new Vector3(0, 6, 0))];
        var playing = new AnimationGraphInstance(AnimationGraphCompiler.Compile(Graph(("mode", "add"), ("from", from), ("weight", weight))).Graph!);
        AnimationPose pose = AnimationPose.FromRestPose(s_skin);
        playing.Evaluate(s_skin, clips, 0.5f, pose);
        Assert.Equal(new Vector3(1, 1 + up, 0), pose.Translations[0]);

        // With root motion the way of both is walked: the start of the layer adds none.
        playing = new AnimationGraphInstance(playing.Graph) { RootMotion = true };
        playing.Evaluate(s_skin, clips, 0.5f, pose);
        Assert.Equal(1f, playing.LastRootMotionDelta.X, 4);
        Assert.Equal(0.5f * float.Parse(weight, System.Globalization.CultureInfo.InvariantCulture), playing.LastRootMotionDelta.Y, 4);
    }

    [Theory]
    [InlineData("add", "joint")]
    [InlineData("add", "character")]
    [InlineData("replace", "character")]
    public void ALayerMakesNoGarbage(string mode, string space)
    {
        IReadOnlyList<AnimationClipData> clips = [Clip("Walk", new Vector3(0, 1, 0), new Vector3(2, 1, 0)), Clip("Breathe", new Vector3(0, 5, 0), new Vector3(0, 6, 0))];
        var playing = new AnimationGraphInstance(AnimationGraphCompiler.Compile(Graph(("mode", mode), ("space", space), ("mask", "root"))).Graph!);
        AnimationPose pose = AnimationPose.FromRestPose(s_skin);
        playing.Evaluate(s_skin, clips, 0.01f, pose);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            playing.Evaluate(s_skin, clips, 0.01f, pose);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void AWordThatALayerDoesNotKnowIsAProblem()
    {
        AnimationGraphCompileResult result = AnimationGraphCompiler.Compile(Graph(("mode", "additive")));
        Assert.Contains(result.Problems, problem => problem.Node == "l" && problem.Message == "The property 'mode' is 'additive': it is 'replace' or 'add'.");
        Assert.Empty(AnimationGraphCompiler.Compile(Graph(("space", "character"))).Problems);
    }
}
