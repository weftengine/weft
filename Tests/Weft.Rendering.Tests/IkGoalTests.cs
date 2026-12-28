using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Tests;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Rendering.Tests;

/// <summary>Entities that the hands of a character reach for.</summary>
public sealed class IkGoalTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("weft-goals").FullName;
    private readonly VirtualFileSystem _files = new();
    private readonly ContentLoader _content;
    private readonly ModelLibrary _models;
    private readonly World _world = new();
    private readonly AnimationSystem _animation;

    public IkGoalTests()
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

    // A person with bent arms of twice 0.3 m, the left one with a joint in it that only twists, and a straight tail of six bones. In centimetres when there is an armature.
    private Entity Character(float? armature = null)
    {
        float unit = armature is { } scale ? 1 / scale : 1;
        RigGltf.Joint J(string name, int parent, float x, float y, float z) => new(name, parent, new Vector3(x, y, z) * unit);
        RigGltf file = new RigGltf(
            J("Hips", -1, 0, 1, 0), J("Spine", 0, 0, 0.4f, 0), J("Head", 1, 0, 0.3f, 0),
            J("LeftUpperArm", 1, 0.2f, 0, 0), J("LeftLowerArm", 3, 0.29f, 0, -0.0768f), J("LeftForeArmTwist", 4, 0.145f, 0, 0.0384f), J("LeftHand", 5, 0.145f, 0, 0.0384f),
            J("RightUpperArm", 1, -0.2f, 0, 0), J("RightLowerArm", 7, -0.29f, 0, -0.0768f), J("RightHand", 8, -0.29f, 0, 0.0768f),
            J("Tail1", 0, 0, 0, -0.1f), J("Tail2", 10, 0, 0, -0.2f), J("Tail3", 11, 0, 0, -0.2f), J("Tail4", 12, 0, 0, -0.2f), J("Tail5", 13, 0, 0, -0.2f), J("Tail6", 14, 0, 0, -0.2f))
        {
            Mesh = true,
            Armature = armature,
        }.Clip("Walk", 1f, new RigGltf.Channel("Hips", new Vector3(0, unit, 0), new Vector3(0, unit, 2 * unit)));
        File.WriteAllBytes(Path.Combine(_folder, "hero.gltf"), file.ToBytes());
        File.WriteAllText(Path.Combine(_folder, "hero.gltf.wimp"), "<Import><Socket name=\"palm\" node=\"LeftHand\" position=\"0.05 0.02 0\"/></Import>");
        Assert.Empty(new AssetImporter(_files).Run().Failed);
        _content.Refresh();
        Entity entity = _world.CreateEntity("hero");
        _world.Set(entity, new ModelRenderer { Model = _models.Load("res://hero.gltf") });
        _world.Set(entity, Transform.Identity);
        return entity;
    }

    private Entity At(Double3 position, Entity parent = default, Quaternion? rotation = null)
    {
        Entity entity = _world.CreateEntity(parent: parent);
        _world.Set(entity, new Transform(position, rotation ?? Quaternion.Identity, Vector3.One));
        return entity;
    }

    private uint Joint(string name) => _models.Joints.IdOf(name);

    private void Frame(float seconds = 0.1f)
    {
        _world.Progress(seconds);
        _animation.Update(seconds);
    }

    private static void Near(Double3 expected, Double3 actual, double by = 1e-3) => Assert.True((expected - actual).Length() < by, $"expected {expected}, was {actual}");

    private static void Near(Quaternion expected, Quaternion actual) => Assert.True(MathF.Abs(Quaternion.Dot(expected, actual)) > 0.9999f, $"expected {expected}, was {actual}");

    [Theory]
    [InlineData(null)]
    [InlineData(0.01f)]
    public void AHandReachesForAnEntityAndBendsItsArm(float? armature)
    {
        Entity hero = Character(armature);
        _world.Set(hero, new Transform(new Double3(1e6, 2, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.7f), new Vector3(1.5f)));
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.8f);
        Entity goal = At(new Double3(0.35, 1.3, 0.3), hero, turn);
        _world.Set(goal, new IkGoal { Joint = Joint("LeftHand"), TurnJoint = true });
        Frame();
        Frame(); // it plays nothing: it is animated from the frame after

        Trs hand = Place(hero, "LeftHand");
        Trs wanted = _world.ComputeWorldTransform(goal);
        Near(wanted.Position, hand.Position);
        Near(wanted.Rotation, hand.Rotation);
        Double3 shoulder = Place(hero, "LeftUpperArm").Position, elbow = Place(hero, "LeftLowerArm").Position;
        Assert.Equal(0.45, (elbow - shoulder).Length(), 1e-3); // as long as before, and the joint that twists went with its bone
        Assert.Equal(0.45, (hand.Position - elbow).Length(), 1e-3);
        Assert.Equal(0.225, (Place(hero, "LeftForeArmTwist").Position - elbow).Length(), 1e-3);
        Vector3 back = Vector3.Transform((Vector3)(elbow - ((shoulder + hand.Position) * 0.5)), Quaternion.Conjugate(_world.ComputeWorldTransform(hero).Rotation));
        Assert.True(Vector3.Dot(back, Vector3.Transform(new Vector3(0, 0, -1), IkSolver.FromToRotation(Vector3.UnitX, new Vector3(0.15f, -0.1f, 0.3f)))) > 0.1f, $"the elbow stays on its side: {back}");

        // Let go by half, and wholly.
        _world.Set(goal, new IkGoal { Joint = Joint("LeftHand"), Release = 0.5f });
        Frame();
        double off = (Place(hero, "LeftHand").Position - wanted.Position).Length();
        Assert.InRange(off, 0.05, 0.5);
        _world.Set(goal, new IkGoal { Joint = Joint("LeftHand"), Release = 1f });
        Frame();
        Near(new Double3(0.78, 1.4, 0), Local(hero, "LeftHand"));
    }

    private Trs Place(Entity hero, string joint)
    {
        Assert.True(_animation.TryGetJoint(hero, joint, out Trs place));
        return place;
    }

    private Double3 Local(Entity hero, string joint) => Place(hero, joint).InLocalOf(_world.ComputeWorldTransform(hero)).Position;

    [Fact]
    public void TheOtherHandGoesWithTheRifleInTheFrameOfThePose()
    {
        Entity hero = Character();
        _world.Set(hero, new RootMotion());
        Assert.True(_animation.Play(hero, "Walk"));
        Entity rifle = At(new Double3(0.02, 0, 0.05), hero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2));
        _world.Set(rifle, new Attachment { Joint = Joint("RightHand") });
        Entity grip = At(new Double3(-0.05, 0.02, 0.2), rifle, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f));
        _world.Set(grip, new IkGoal { Joint = Joint("palm"), TurnJoint = true });
        Entity aim = At(new Double3(-0.1, 1.35, 0.4), hero);
        _world.Set(aim, new IkGoal { Joint = Joint("RightHand") });

        for (int i = 0; i < 5; i++)
        {
            _world.Set(aim, new Transform(new Double3(-0.1, 1.35 + (0.02 * i), 0.4 - (0.03 * i)), Quaternion.Identity, Vector3.One));
            Frame();
            Near(_world.Get<WorldTransform>(aim).Position, _animation.JointPose(hero, "RightHand").Position);
            (Double3 palm, Quaternion turned) = _animation.JointPose(hero, "palm");
            Near(_world.Get<WorldTransform>(grip).Position, palm); // as it is drawn
            Near(_world.Get<WorldTransform>(grip).Rotation, turned);
        }

        Assert.True(_world.Get<Transform>(hero).Position.Z > 0.9);

        // A handle of the world, while the character walks by.
        Entity handle = At(new Double3(0.5, 1.4, 1.4));
        _world.Set(grip, new IkGoal { Joint = Joint("palm"), Target = handle });
        Frame();
        Near(new Double3(0.5, 1.4, 1.4), _animation.JointPose(hero, "palm").Position, 2e-3);
        _world.Destroy(handle);
        Frame();
        Near(_world.Get<WorldTransform>(grip).Position, _animation.JointPose(hero, "palm").Position, 2e-3); // without it, the entity itself

        // No garbage in a frame: what is made in each of them is in every one of the rounds, and what happens once is not.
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
    }

    [Fact]
    public void ATailBendsToWhereItIsSentAndGoesTowardsWhatIsTooFar()
    {
        Entity hero = Character();
        Entity goal = At(new Double3(0.3, 1.2, -0.5), hero);
        _world.Set(goal, new IkGoal { Joint = Joint("Tail6"), Bones = 5 });
        Entity above = At(new Double3(0, 5, -0.3), hero);
        Frame();
        Frame();
        Near(new Double3(0.3, 1.2, -0.5), Local(hero, "Tail6"));
        Near(new Double3(0, 1, -0.1), Local(hero, "Tail1"));
        for (int i = 2; i <= 6; i++)
        {
            Assert.Equal(0.2, (Local(hero, $"Tail{i}") - Local(hero, $"Tail{i - 1}")).Length(), 1e-3);
        }

        // On its own line, and it can only get there by bending: to the side of the pole.
        _world.Set(goal, new Transform(new Double3(0, 1, -0.7), Quaternion.Identity, Vector3.One));
        _world.Set(goal, new IkGoal { Joint = Joint("Tail6"), Bones = 5, Pole = above });
        Frame();
        Near(new Double3(0, 1, -0.7), Local(hero, "Tail6"));
        Assert.InRange(Local(hero, "Tail3").Y, 1.2, 1.4); // an arc, and no zigzag
        Assert.InRange(Local(hero, "Tail4").Y, 1.2, 1.4);

        _world.Set(goal, new Transform(new Double3(0, 9, -0.1), Quaternion.Identity, Vector3.One));
        Frame();
        Near(new Double3(0, 2, -0.1), Local(hero, "Tail6"));
    }

    [Fact]
    public void AGoalThatNothingCanReachDoesNothing()
    {
        Entity hero = Character();
        Entity goal = At(new Double3(double.NaN, 0, 0), hero);
        _world.Set(goal, new IkGoal { Joint = Joint("LeftHand"), TurnJoint = true });
        Entity wing = At(default, hero);
        _world.Set(wing, new IkGoal { Joint = Joint("Wing") });
        Entity hips = At(default, hero);
        _world.Set(hips, new IkGoal { Joint = Joint("Hips") }); // nothing above it to turn
        Entity stray = At(default);
        _world.Set(stray, new IkGoal { Joint = Joint("LeftHand") }); // below no character
        Frame();
        Frame();
        Near(new Double3(0.78, 1.4, 0), Local(hero, "LeftHand"));
        Near(new Double3(0, 1, 0), Local(hero, "Hips"));
        _world.Destroy(hero); // and its goals with it
        Frame();
    }
}
