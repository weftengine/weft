using System;
using System.IO;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Import;
using Weft.Content.Tests;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Rendering.Tests;

/// <summary>The feet of a character on stairs, slopes and lifts, with a ground that is a formula.</summary>
public sealed class FootIkTests : IDisposable, IFootGround
{
    private const float Degree = MathF.PI / 180;

    private readonly string _folder = Directory.CreateTempSubdirectory("weft-feet").FullName;
    private readonly VirtualFileSystem _files = new();
    private readonly ContentLoader _content;
    private readonly ModelLibrary _models;
    private readonly World _world = new();
    private readonly AnimationSystem _animation;
    private readonly Entity _hero;

    private Func<double, double, double?> _height = (_, _) => 0; // of x and z
    private Vector3 _normal = Vector3.UnitY;
    private Entity _on;
    private bool _onGround = true;
    private int _asked;

    public FootIkTests()
    {
        _files.Mount("res://", new DirectorySource(_folder, writable: true));
        _content = new ContentLoader(_files);
        _models = new ModelLibrary(_files, _content);
        _animation = new AnimationSystem(_world, _models) { FootGround = this };
        RigGltf file = PersonRig.Make().Clip("Stand", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY)).Clip("Raise", 1f, new RigGltf.Channel("LeftFoot", new Vector3(0, -0.15f, -0.02f), new Vector3(0, -0.15f, -0.02f)));
        File.WriteAllBytes(Path.Combine(_folder, "hero.gltf"), file.ToBytes());
        Assert.Empty(new AssetImporter(_files).Run().Failed);
        _content.Refresh();
        _hero = _world.CreateEntity("hero");
        _world.Set(_hero, new ModelRenderer { Model = _models.Load("res://hero.gltf") });
        _world.Set(_hero, Transform.Identity);
        _world.Set(_hero, new FootIk());
    }

    public void Dispose()
    {
        _animation.Dispose();
        _world.Dispose();
        _models.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    bool IFootGround.IsOnGround(Entity entity) => _onGround;

    bool IFootGround.TryFind(Entity entity, Double3 from, Vector3 down, float distance, uint layers, out FootGround ground)
    {
        _asked++;
        ground = default;
        if (_height(from.X, from.Z) is not { } height || entity != _hero || height > from.Y || height < from.Y - distance)
        {
            return false;
        }

        ground = new FootGround(_on, new Double3(from.X, height, from.Z), _normal);
        return true;
    }

    private void Frames(int count, float seconds = 1f / 60)
    {
        for (int i = 0; i < count; i++)
        {
            _world.Progress(seconds);
            _animation.Update(seconds);
        }
    }

    private void Place(Double3 position, float turned = 0f, float scale = 1f) => _world.Set(_hero, new Transform(position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, turned), new Vector3(scale)));

    private Double3 At(string joint) => _animation.JointPose(_hero, joint).Position;

    private Vector3 Up(string joint) => Vector3.Transform(Vector3.UnitY, _animation.JointPose(_hero, joint).Rotation);

    private static void Near(Double3 expected, Double3 actual, double by = 2e-3) => Assert.True((expected - actual).Length() < by, $"expected {expected}, was {actual}");

    [Fact]
    public void OnFlatGroundThePoseIsThatOfTheAnimation()
    {
        Frames(2);
        Near(new Double3(0.1, 0.1, 0), At("LeftFoot"));
        Near(new Double3(0, 1, 0), At("Hips"));
        Near(new Double3(-0.1, 0.55, 0.02), At("RightLowerLeg"), 0.02);
        Assert.InRange(Vector3.Distance(Vector3.UnitY, Up("LeftFoot")), 0, 1e-3);
        Assert.Equal(4, _asked);
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(2f)]
    public void EachFootIsOnItsStepAndTheHipsGoWithTheLowerOne(float scale)
    {
        // Seen from the character, the ground is higher at its left. It is far away, and turned.
        const double Far = 1e5;
        _height = (x, z) => x < Far ? 3 + (0.2 * scale) : 3;
        Place(new Double3(Far, 3, 0), MathF.PI, scale); // at once, without a way to it
        Frames(2);
        Near(new Double3(Far - (0.1 * scale), 3 + (0.3 * scale), 0), At("LeftFoot"), 0.01);
        Near(new Double3(Far + (0.1 * scale), 3 + (0.1 * scale), 0), At("RightFoot"), 0.01);
        Assert.Equal(3 + (1.0 * scale), At("Hips").Y, 0.01);
        Assert.True(At("LeftLowerLeg").Z < -0.1 * scale, "the knee goes to the front");

        // It stands on the higher step, and the other foot is on the lower one.
        Place(new Double3(Far, 3 + (0.2 * scale), 0), MathF.PI, scale);
        Frames(60);
        Near(new Double3(Far - (0.1 * scale), 3 + (0.3 * scale), 0), At("LeftFoot"), 0.01);
        Near(new Double3(Far + (0.1 * scale), 3 + (0.1 * scale), 0), At("RightFoot"), 0.01);
        Assert.Equal(3 + (1.0 * scale), At("Hips").Y, 0.01);

        // The lower one is too far down: there is no ground, and the foot is where the animation has it.
        _height = (x, z) => x < Far ? 3 + (0.2 * scale) : 0;
        Frames(60);
        Assert.Equal(3 + (0.3 * scale), At("RightFoot").Y, 0.01);
        Assert.Equal(3 + (1.2 * scale), At("Hips").Y, 0.01);
    }

    [Fact]
    public void AFootIsTurnedAsTheSlopeIsAndNoFurtherThanItMay()
    {
        float slope = MathF.Tan(20 * Degree);
        foreach (Vector3 direction in new[] { Vector3.UnitZ, -Vector3.UnitZ, Vector3.UnitX })
        {
            _height = (x, z) => slope * ((x * direction.X) + (z * direction.Z));
            _normal = Vector3.Normalize(Vector3.UnitY - (direction * slope));
            Frames(60);
            foreach (string foot in new[] { "LeftFoot", "RightFoot" })
            {
                Assert.InRange(Vector3.Distance(_normal, Up(foot)), 0, 0.01);
                Double3 sole = At(foot) - (Double3)(_normal * 0.1f);
                Assert.Equal(_height(sole.X, sole.Z)!.Value, sole.Y, 0.005);
            }
        }

        _world.Set(_hero, new FootIk { SlopeDegrees = 10 });
        Frames(60);
        Assert.Equal(MathF.Cos(10 * Degree), Up("LeftFoot").Y, 1e-3);
    }

    [Fact]
    public void AFootOnTheEdgeOfAStepIsFlatOnTheHigherSide()
    {
        _height = (x, z) => z > 0.05 ? -0.3 : 0;
        Frames(3);
        Near(new Double3(0.1, 0.1, 0), At("LeftFoot"));
        Assert.Equal(1, Up("LeftFoot").Y, 1e-3);
        _height = (x, z) => z > 0.05 ? 0.3 : 0;
        Frames(60);
        Near(new Double3(0.1, 0.4, 0), At("LeftFoot"), 0.01);
        Assert.Equal(1, Up("LeftFoot").Y, 1e-3);
    }

    [Fact]
    public void ALiftedFootGoesOverTheGroundAsHighAsInTheClip()
    {
        Assert.True(_animation.Play(_hero, "Raise"));
        _height = (x, z) => x > 0 ? 0.2 : 0;
        Frames(3);
        Assert.Equal(0.1 + 0.3 + 0.2, At("LeftFoot").Y, 0.01);
        Assert.Equal(0.1, At("RightFoot").Y, 0.01);
    }

    [Fact]
    public void AStepIsClimbedSmoothlyAndALiftCarriesTheBody()
    {
        Frames(5);
        double before = At("Hips").Y, most = 0;
        _height = (_, _) => 0.25;
        Place(new Double3(0, 0.25, 0));
        for (int i = 0; i < 60; i++)
        {
            Frames(1);
            most = Math.Max(most, At("Hips").Y - before);
            before = At("Hips").Y;
        }

        Assert.InRange(most, 0.01, 0.07); // and not 0.25 in one frame
        Assert.Equal(1.25, before, 2e-3);

        // Up with a lift, as fast as one is, and turning.
        _on = _world.CreateEntity("lift");
        for (int i = 0; i <= 120; i++)
        {
            double height = 0.25 + (i * 3.0 / 60);
            _height = (_, _) => height;
            var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, i * 0.02f);
            _world.Set(_on, new Transform(new Double3(0, height, 0), turn, new Vector3(4)));
            Place(new Double3(0, height, 0), i * 0.02f);
            Frames(1);
            if (i > 0)
            {
                Assert.Equal(height + 1, At("Hips").Y, 2e-3);
                Near(new Double3(0, height + 0.1, 0) + (Double3)Vector3.Transform(new Vector3(0.1f, 0, 0), turn), At("LeftFoot"));
            }
        }

        Place(new Double3(50, 0.25, 0)); // far away at once: it does not come after itself
        _height = (_, _) => 0.25;
        Frames(1);
        Assert.Equal(1.25, At("Hips").Y, 2e-3);
    }

    [Fact]
    public void AStandingFootStaysWhereItIsUntilTheCharacterHasTurnedAway()
    {
        Frames(5);
        Double3 left = At("LeftFoot");
        for (int i = 1; i <= 25; i++)
        {
            Place(default, i * Degree);
            Frames(1);
            Near(left, At("LeftFoot"));
            Assert.Equal(1, Vector3.Transform(Vector3.UnitZ, _animation.JointPose(_hero, "LeftFoot").Rotation).Z, 2e-3);
        }

        double most = 0;
        for (int i = 26; i <= 90; i++)
        {
            Double3 was = At("LeftFoot");
            Place(default, i * Degree);
            Frames(1);
            most = Math.Max(most, (At("LeftFoot") - was).Length());
        }

        Frames(60);
        Assert.InRange(most, 0.005, 0.05); // it comes along, and does not jump
        Assert.True((At("LeftFoot") - left).Length() > 0.08);

        _world.Set(_hero, new FootIk { FreeFeet = true });
        Frames(60);
        Place(default, 100 * Degree);
        Frames(1);
        Near((Double3)Vector3.Transform(new Vector3(0.1f, 0.1f, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 100 * Degree)), At("LeftFoot"));
    }

    [Fact]
    public void AGraphLetsGoOfGoalsWhileItsPosesShow()
    {
        // A pose that jumps lets go of the ground and of what is looked at. Over the other, a layer for the chest lets go of the left hand's goal.
        GraphNode Release(string id, string goal) => TestGraphs.Node(id, AnimationGraphRegistry.Release, ("goal", goal));
        GraphNode Stand(string id) => TestGraphs.Node(id, "clip.sample", ("clip", "Stand"));
        GraphLink Link(string from, string to, string pin) => new(from, "out", to, pin);
        File.WriteAllText(Path.Combine(_folder, "hero.wagh"), TestGraphs.Of(
            [
                Stand("c1"), Stand("c2"), Stand("c3"), Release("hand", "LeftHand"), Release("feet", "feet"), Release("look", "look"),
                TestGraphs.Node("layer", AnimationGraphRegistry.Layer, ("param", "reload"), ("mask", "Chest")), TestGraphs.Node("blend", AnimationGraphRegistry.Blend, ("param", "jump")),
            ],
            [Link("c1", "layer", "base"), Link("c2", "hand", "in"), Link("hand", "layer", "layer"), Link("c3", "feet", "in"), Link("feet", "look", "in"), Link("layer", "blend", "a"), Link("look", "blend", "b"), Link("blend", "o", "in")],
            "reload", "jump").ToXml());
        Assert.True(_animation.SetGraph(_hero, "res://hero.wagh"));
        _height = (x, z) => x > 0 ? 0.2 : -0.2;
        Entity goal = _world.CreateEntity(parent: _hero);
        _world.Set(goal, Transform.At(new Double3(0.3, 1.1, 0.3)));
        _world.Set(goal, new IkGoal { Joint = _models.Joints.IdOf("LeftHand") });
        Entity target = _world.CreateEntity();
        _world.Set(target, Transform.At(new Double3(3, 1.5, 3)));
        _world.Set(_hero, new LookAt { Target = target });
        double Aside() => (At("LeftHand") - new Double3(0.3, 1.1, 0.3)).Length();
        float Head() => Vector3.Transform(Vector3.UnitZ, _animation.JointPose(_hero, "Head").Rotation).X;

        Frames(90);
        Assert.Equal(0.8, At("Hips").Y, 0.01);
        Assert.InRange(Aside(), 0, 1e-3);
        Assert.InRange(Head(), 0.6f, 0.75f);

        _animation.SetParam(_hero, "reload", 1f);
        Frames(1);
        double away = Aside();
        Assert.True(away > 0.3);
        Assert.Equal(0.8, At("Hips").Y, 0.01);
        Assert.InRange(Head(), 0.6f, 0.75f);
        _animation.SetParam(_hero, "reload", 0.5f);
        Frames(1);
        Assert.InRange(Aside(), 0.05, away - 0.05);

        _animation.SetParam(_hero, "reload", 0f);
        _animation.SetParam(_hero, "jump", 0.5f);
        Frames(60);
        Assert.Equal(0.9, At("Hips").Y, 0.01);
        Assert.InRange(Head(), 0.2f, 0.55f);
        _animation.SetParam(_hero, "reload", 1f);
        _animation.SetParam(_hero, "jump", 1f);
        Frames(1);
        Assert.Equal(1, At("Hips").Y, 1e-3);
        Assert.Equal(0, Head(), 1e-3);
        Assert.InRange(Aside(), 0, 1e-3); // what lets go of the hand does not show
        Frames(60);
        _asked = 0;
        Frames(5);
        Assert.Equal(0, _asked);
        _animation.ClearGraph(_hero);
        _world.Set(goal, new IkGoal());
        Frames(60);
        Assert.Equal(0.8, At("Hips").Y, 0.01);
    }

    [Fact]
    public void InTheAirTheFeetAreLeftToTheAnimation()
    {
        _height = (x, z) => x > 0 ? 0.2 : -0.2;
        Frames(5);
        Assert.Equal(0.8, At("Hips").Y, 0.01);
        _onGround = false;
        Frames(60);
        _asked = 0;
        Frames(5);
        Assert.Equal(0, _asked);
        Near(new Double3(0, 1, 0), At("Hips"));
        Near(new Double3(0.1, 0.1, 0), At("LeftFoot"));
        _onGround = true;
        _world.Set(_hero, new FootIk { Release = 1 });
        Frames(60);
        Near(new Double3(0, 1, 0), At("Hips"));
        _world.Set(_hero, new FootIk { Release = 0.5f });
        Frames(60);
        Assert.Equal(0.9, At("Hips").Y, 0.01);

        _world.Set(_hero, new FootIk());
        _height = (x, z) => double.NaN;
        Frames(5);
        Assert.True(double.IsFinite(At("Hips").Y));
        _height = (_, _) => 0;
        Frames(60);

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
}
