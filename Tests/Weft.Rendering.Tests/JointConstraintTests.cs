using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Tests;
using Weft.Ecs;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Rendering.Tests;

/// <summary>Joints that go by other joints of their skeleton: twist joints, helpers, pistons.</summary>
public sealed class JointConstraintTests : IDisposable
{
    private const float Degree = MathF.PI / 180;

    private readonly string _folder = Directory.CreateTempSubdirectory("weft-constraints").FullName;
    private readonly VirtualFileSystem _files = new();
    private readonly ContentLoader _content;
    private readonly ModelLibrary _models;
    private readonly World _world = new();
    private readonly AnimationSystem _animation;

    public JointConstraintTests()
    {
        _files.Mount("res://", new DirectorySource(_folder, writable: true));
        _content = new ContentLoader(_files);
        _models = new ModelLibrary(_files, _content);
        _animation = new AnimationSystem(_world, _models);
    }

    public void Dispose()
    {
        _animation.Dispose();
        _world.Dispose();
        _models.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    // ---- The joints alone ----------------------------------------------------------------------------------------------------------------

    private static Quaternion Turn(Random random, float most = MathF.PI) => Quaternion.CreateFromAxisAngle(Vector3.Normalize(Way(random) + new Vector3(1e-3f)), (float)random.NextDouble() * most);

    private static Vector3 Way(Random random) => new((float)(random.NextDouble() - 0.5), (float)(random.NextDouble() - 0.5), (float)(random.NextDouble() - 0.5));

    // Joints that hang from each other at random, turned, and in the units of some tool.
    private static SkinData Tree(Random random, int count)
    {
        float unit = random.Next(2) == 0 ? 1f : 100f;
        return new SkinData("tree", [.. Enumerable.Range(0, count).Select(i => new SkeletonJoint(
            $"J{i}", i == 0 ? -1 : random.Next(i), Matrix4x4.Identity, Way(random) * unit, Turn(random), i == 0 ? new Vector3(1f / unit) : Vector3.One))]);
    }

    private static AnimationPose Posed(SkinData skin, Random random, float most = MathF.PI)
    {
        var pose = AnimationPose.FromRestPose(skin);
        for (int i = 0; i < skin.Joints.Length; i++)
        {
            pose.Rotations[i] = Quaternion.Normalize(Turn(random, most) * pose.Rotations[i]);
        }

        return pose;
    }

    private static Matrix4x4[] WorldOf(AnimationPose pose, SkinData skin)
    {
        var world = new Matrix4x4[skin.Joints.Length];
        pose.ComputeWorldMatrices(skin, world);
        return world;
    }

    private static Matrix4x4[] Apply(AnimationPose pose, SkinData skin, params SkeletonConstraint[] constraints)
    {
        new JointConstraints(constraints, skin).Apply(pose, skin, new Matrix4x4[skin.Joints.Length]);
        return WorldOf(pose, skin);
    }

    private static float Between(Quaternion a, Quaternion b) => 2f * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0f, 1f)) / Degree;

    private static Quaternion TurnOf(Matrix4x4 matrix) => JointPlace.Of(matrix).Rotation;

    [Fact]
    public void InTheRestPoseNothingMoves()
    {
        var random = new Random(1);
        for (int round = 0; round < 200; round++)
        {
            SkinData skin = Tree(random, 12);
            SkeletonConstraint[] constraints = [.. Enumerable.Range(0, 6).Select(_ => new SkeletonConstraint($"J{random.Next(12)}", (SkeletonConstraintKind)random.Next(5), $"J{random.Next(12)}", (float)random.NextDouble()))];
            Matrix4x4[] world = Apply(AnimationPose.FromRestPose(skin), skin, constraints);
            for (int i = 0; i < world.Length; i++)
            {
                Assert.True(Vector3.Distance(world[i].Translation, skin.RestMatrices[i].Translation) < 1e-3f, $"round {round}: J{i}");
                Assert.True(Between(TurnOf(world[i]), TurnOf(skin.RestMatrices[i])) < 0.2f, $"round {round}: J{i} turned {Between(TurnOf(world[i]), TurnOf(skin.RestMatrices[i]))}");
            }
        }
    }

    [Fact]
    public void AJointThatFollowsIsToItsSourceAsInTheRestPose()
    {
        var random = new Random(2);
        int tried = 0;
        for (int round = 0; round < 300; round++)
        {
            SkinData skin = Tree(random, 10);
            (int joint, int source) = (random.Next(1, 10), random.Next(10));
            if (skin.IsInSubtree(source, joint))
            {
                continue;
            }

            tried++;
            var kind = (SkeletonConstraintKind)(1 + random.Next(4));
            AnimationPose pose = Posed(skin, random);
            Matrix4x4[] before = WorldOf(pose, skin);
            Matrix4x4[] world = Apply(pose, skin, new SkeletonConstraint($"J{joint}", kind, $"J{source}"));
            ReadOnlySpan<Matrix4x4> rest = skin.RestMatrices;
            Assert.True(Matrix4x4.Invert(rest[source], out Matrix4x4 inSource));
            bool moves = kind is SkeletonConstraintKind.Follow or SkeletonConstraintKind.FollowPosition;
            Vector3 place = moves ? Vector3.Transform(rest[joint].Translation, inSource * world[source]) : before[joint].Translation;
            Assert.True(Vector3.Distance(place, world[joint].Translation) < 2e-3f, $"round {round}, {kind}: {place}, was {world[joint].Translation}");
            if (kind == SkeletonConstraintKind.Aim)
            {
                Vector3 side = Vector3.Transform(Vector3.Normalize(rest[source].Translation - rest[joint].Translation), TurnOf(world[joint]) * Quaternion.Conjugate(TurnOf(rest[joint])));
                Assert.True(Vector3.Distance(side, Vector3.Normalize(world[source].Translation - world[joint].Translation)) < 5e-3f, $"round {round}: it points to {side}");
                continue;
            }

            Quaternion turned = kind == SkeletonConstraintKind.FollowPosition ? TurnOf(before[joint]) : TurnOf(world[source]) * Quaternion.Conjugate(TurnOf(rest[source])) * TurnOf(rest[joint]);
            Assert.True(Between(turned, TurnOf(world[joint])) < 0.2f, $"round {round}, {kind}: turned {Between(turned, TurnOf(world[joint]))} degrees off");
        }

        Assert.True(tried > 100);
    }

    // An upper arm, a lower arm and a hand along X, with a twist joint on each bone.
    private static SkinData Arm()
    {
        SkeletonJoint J(string name, int parent, float x, Quaternion? turn = null) => new(name, parent, Matrix4x4.Identity, new Vector3(x, 0, 0), turn ?? Quaternion.Identity, Vector3.One);
        var odd = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1, 2, 3)), 1f); // the axes of a tool are any
        SkeletonJoint hand = J("Hand", 1, 0.3f, odd);
        return new SkinData("arm", [J("Upper", -1, 0.2f), J("Lower", 0, 0.3f), hand, J("UpperTwist", 0, 0.05f), J("LowerTwist", 1, 0.2f, Quaternion.Conjugate(odd)), J("Finger", 2, 0.1f)]);
    }

    private static Quaternion About(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * Degree);

    [Theory]
    [InlineData(80f, 0f, 0.5f)]
    [InlineData(-170f, 0f, 0.5f)]
    [InlineData(80f, 60f, 0.5f)]
    [InlineData(-120f, -80f, 0.25f)]
    [InlineData(0f, 85f, 1f)]
    public void ATwistJointTakesAShareOfTheTurnOfTheHandAndNothingOfItsBending(float twist, float bend, float share)
    {
        SkinData skin = Arm();
        var pose = AnimationPose.FromRestPose(skin);
        pose.Rotations[4] = About(Vector3.UnitY, 40f); // a clip that has it too: it does not count twice
        pose.Rotations[2] = Quaternion.Normalize(About(Vector3.UnitZ, bend) * About(Vector3.UnitX, twist) * pose.Rotations[2]);
        _ = Apply(pose, skin, new SkeletonConstraint("LowerTwist", SkeletonConstraintKind.Twist, "Hand", share));
        Quaternion turned = pose.Rotations[4] * Quaternion.Conjugate(skin.Joints[4].RestRotation);
        Assert.True(Between(About(Vector3.UnitX, twist * share), turned) < 0.1f, $"turned {Between(Quaternion.Identity, turned)} degrees");
    }

    [Fact]
    public void ATwistJointBelowTheUpperArmTakesItsTurnBack()
    {
        SkinData skin = Arm();
        var pose = AnimationPose.FromRestPose(skin);
        pose.Rotations[0] = Quaternion.Normalize(About(Vector3.UnitZ, 50f) * About(Vector3.UnitX, 90f));
        Matrix4x4[] world = Apply(pose, skin, new SkeletonConstraint("UpperTwist", SkeletonConstraintKind.Twist, "Upper", -1f));
        Assert.True(Between(About(Vector3.UnitZ, 50f), TurnOf(world[3])) < 0.1f); // the bending is left
    }

    [Fact]
    public void AWeightGoesAPartOfTheWay()
    {
        SkinData skin = Arm();
        var pose = AnimationPose.FromRestPose(skin);
        pose.Rotations[1] = About(Vector3.UnitZ, 90f);
        Matrix4x4[] world = Apply(pose, skin, new SkeletonConstraint("UpperTwist", SkeletonConstraintKind.Follow, "Lower", 0.5f)); // as a helper of the elbow
        Assert.True(Between(About(Vector3.UnitZ, 45f), TurnOf(world[3])) < 0.1f);
        Assert.True(Vector3.Distance(new Vector3(0.375f, -0.125f, 0), world[3].Translation) < 1e-4f, $"{world[3].Translation}"); // half way between 0.25 and where it would hang from the elbow at 0.5

        pose = AnimationPose.FromRestPose(skin);
        pose.Rotations[1] = About(Vector3.UnitZ, 90f);
        world = Apply(pose, skin, new SkeletonConstraint("UpperTwist", SkeletonConstraintKind.Follow, "Lower", 0f));
        Assert.True(Vector3.Distance(new Vector3(0.25f, 0, 0), world[3].Translation) < 1e-4f);
    }

    [Fact]
    public void TheOrderInTheFileDoesNotMatter()
    {
        var random = new Random(3);
        for (int round = 0; round < 100; round++)
        {
            SkinData skin = Tree(random, 14);
            var constraints = new List<SkeletonConstraint>();
            foreach (int joint in Enumerable.Range(1, 13).OrderBy(_ => random.Next()).Take(6))
            {
                constraints.Add(new SkeletonConstraint($"J{joint}", (SkeletonConstraintKind)random.Next(5), $"J{random.Next(joint)}", 0.7f)); // by one that comes before it: there is no circle
            }

            int seed = random.Next();
            Matrix4x4[] one = Apply(Posed(skin, new Random(seed), 1f), skin, [.. constraints]);
            Matrix4x4[] other = Apply(Posed(skin, new Random(seed), 1f), skin, [.. constraints.OrderBy(_ => random.Next())]);
            for (int i = 0; i < one.Length; i++)
            {
                Assert.True(Vector3.Distance(one[i].Translation, other[i].Translation) < 1e-4f, $"round {round}: J{i}");
            }
        }
    }

    [Fact]
    public void WhatTheModelHasNotIsLeftOutAndACircleEnds()
    {
        SkinData skin = Arm();
        SkeletonConstraint[] constraints =
        [
            new("Cape", SkeletonConstraintKind.Follow, "Upper"), new("Hand", SkeletonConstraintKind.Follow, "Cape"), new("Lower", SkeletonConstraintKind.Aim, "Hand"),
            new("UpperTwist", SkeletonConstraintKind.Follow, "LowerTwist"), new("LowerTwist", SkeletonConstraintKind.Follow, "UpperTwist"),
        ];
        Assert.Equal(2, new JointConstraints(constraints, skin).Count);
        Assert.All(Apply(Posed(skin, new Random(4)), skin, constraints), matrix => Assert.True(float.IsFinite(matrix.Translation.Length())));

        // A great many are put in order in no time.
        var many = new SkinData("many", [.. Enumerable.Range(0, 1025).Select(i => new SkeletonJoint($"J{i}", i == 0 ? -1 : 0, Matrix4x4.Identity, new Vector3(i, 0, 0), Quaternion.Identity, Vector3.One))]);
        Assert.Equal(1023, new JointConstraints([.. Enumerable.Range(1, 1023).Select(i => new SkeletonConstraint($"J{i}", SkeletonConstraintKind.Follow, $"J{i + 1}"))], many).Count);
    }

    // ---- On a character ------------------------------------------------------------------------------------------------------------------

    private Entity Hero(string constraints)
    {
        File.WriteAllBytes(Path.Combine(_folder, "hero.gltf"), PersonRig.Make(new("LeftForeArmTwist", 6, new Vector3(0.145f, 0, 0.0384f)), new("Lid", 0, new Vector3(0, 0, 0.1f))).ToBytes());
        File.WriteAllText(Path.Combine(_folder, "hero.gltf.wimp"), "<Import skeleton=\"person.wskl\"/>");
        Skeleton(constraints);
        Assert.Empty(new AssetImporter(_files).Run().Failed);
        _content.Refresh();
        Entity hero = _world.CreateEntity();
        _world.Set(hero, Transform.Identity);
        _world.Set(hero, new ModelRenderer { Model = _models.Load("res://hero.gltf") });
        _world.Set(hero, new Animator { Clip = -1 });
        return hero;
    }

    private void Skeleton(string constraints)
    {
        SkinData skin = new ContentLoader(_files).LoadAnimations("res://hero.gltf").Skins[0];
        string text = (SkeletonAsset.FromSkin(skin) with { Uid = Weft.Core.Assets.AssetUid.Parse("uid://7c8k4x27vxwd6") }).ToXml();
        File.WriteAllText(Path.Combine(_folder, "person.wskl"), text.Replace("</Skeleton>", constraints + "</Skeleton>", StringComparison.Ordinal));
    }

    private void Frames(int count)
    {
        for (int i = 0; i < count; i++)
        {
            _world.Progress(0.05f);
            _animation.Update(0.05f);
        }
    }

    private const string Wrist = "<Constraint joint=\"LeftForeArmTwist\" kind=\"Twist\" source=\"LeftHand\" weight=\"0.5\"/>";

    // How far a joint has turned about the lower arm, from it.
    private float TwistOf(Entity hero, string joint)
    {
        Quaternion arm = _animation.JointPose(hero, "LeftLowerArm").Rotation;
        Quaternion turned = Quaternion.Conjugate(arm) * _animation.JointPose(hero, joint).Rotation;
        var bone = Vector3.Normalize(new Vector3(0.29f, 0, 0.0768f));
        return 2f * MathF.Atan2(Vector3.Dot(new Vector3(turned.X, turned.Y, turned.Z), bone), turned.W) / Degree;
    }

    [Fact]
    public void TheForearmTwistsWithAHandThatAGoalTurns()
    {
        Entity hero = Hero(Wrist);
        Entity goal = _world.CreateEntity();
        _world.SetParent(goal, hero);
        _world.Set(goal, new Transform(new Vector3(0.45f, 1.4f, 0.3f), About(Vector3.UnitX, 70f), Vector3.One));
        _world.Set(goal, new IkGoal { Joint = _animation.Joint("LeftHand"), TurnJoint = true });
        Frames(3);
        float hand = TwistOf(hero, "LeftHand");
        Assert.True(MathF.Abs(hand) > 20f, $"the hand has turned {hand} degrees");
        Assert.Equal(hand * 0.5f, TwistOf(hero, "LeftForeArmTwist"), 0.1f);
        Frames(20);
        Assert.Equal(hand * 0.5f, TwistOf(hero, "LeftForeArmTwist"), 0.1f); // no more of it with each frame

        // Another share, while the game runs.
        Skeleton(Wrist.Replace("0.5", "1", StringComparison.Ordinal));
        Assert.True(_models.Skeletons.Reload("res://person.wskl"));
        Frames(1);
        Assert.Equal(hand, TwistOf(hero, "LeftForeArmTwist"), 0.1f);
        Skeleton("");
        Assert.True(_models.Skeletons.Reload("res://person.wskl"));
        Frames(1);
        Assert.Equal(0f, TwistOf(hero, "LeftForeArmTwist"), 0.1f);
    }

    // What a ragdoll does: it turns the hand.
    private sealed class HandTurner : IPoseModifier
    {
        public bool On { get; set; } = true;

        public bool Wants(Entity entity) => On;

        public void Modify(Entity entity, SkinData skin, AnimationPose pose, ReadOnlySpan<Matrix4x4> joints, float deltaSeconds) =>
            pose.Rotations[skin.FindJoint("LeftHand")] = About(Vector3.Normalize(new Vector3(0.29f, 0, 0.0768f)), 60f);
    }

    [Fact]
    public void WhatARagdollMovesIsFollowedAndAHalfWayStaysHalfWay()
    {
        var ragdoll = new HandTurner();
        _animation.PoseModifier = ragdoll;
        Entity hero = Hero(Wrist + "<Constraint joint=\"Lid\" kind=\"FollowRotation\" source=\"LeftHand\" weight=\"0.5\"/>");
        for (int i = 0; i < 4; i++)
        {
            Frames(3);
            float turned = ragdoll.On ? 60f : 0f;
            Assert.Equal(turned * 0.5f, TwistOf(hero, "LeftForeArmTwist"), 0.1f);
            Assert.Equal(turned * 0.5f, Between(Quaternion.Identity, _animation.JointPose(hero, "Lid").Rotation), 0.1f);
            ragdoll.On = !ragdoll.On;
        }
    }

    [Fact]
    public void NothingIsAllocatedForAFrame()
    {
        Entity hero = Hero(Wrist + "<Constraint joint=\"Lid\" kind=\"Follow\" source=\"LeftHand\" weight=\"0.5\"/><Constraint joint=\"Head\" kind=\"Aim\" source=\"LeftHand\"/>");
        Entity seen = _world.CreateEntity();
        _world.Set(seen, new Transform(new Vector3(2, 1, 5), Quaternion.Identity, Vector3.One));
        _world.Set(hero, new LookAt { Target = seen }); // what its joints are in a person comes from the skeleton file too
        Frames(10);
        long least = long.MaxValue;
        for (int round = 0; round < 4; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 50; i++)
            {
                _animation.Update(0.01f);
            }

            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, least);
        Assert.True(_world.IsAlive(hero));
    }
}
