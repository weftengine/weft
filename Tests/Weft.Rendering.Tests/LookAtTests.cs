using System;
using System.IO;
using System.Numerics;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Tests;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Rendering.Tests;

/// <summary>Characters that look at something, and turrets.</summary>
public sealed class LookAtTests : IDisposable
{
    private const float Degree = MathF.PI / 180;

    private readonly string _folder = Directory.CreateTempSubdirectory("weft-look").FullName;
    private readonly VirtualFileSystem _files = new();
    private readonly ContentLoader _content;
    private readonly ModelLibrary _models;
    private readonly World _world = new();
    private readonly AnimationSystem _animation;

    public LookAtTests()
    {
        _files.Mount("res://", new DirectorySource(_folder, writable: true));
        _content = new ContentLoader(_files);
        _models = new ModelLibrary(_files, _content);
        _animation = new AnimationSystem(_world, _models);
        RigGltf.Joint J(string name, int parent, float x, float y, float z) => new(name, parent, new Vector3(x, y, z));
        Import("hero", new RigGltf(
            J("Hips", -1, 0, 1, 0), J("Spine", 0, 0, 0.1f, 0), J("Chest", 1, 0, 0.2f, 0), J("Neck", 2, 0, 0.25f, 0), J("Head", 3, 0, 0.1f, 0.02f),
            J("LeftUpperArm", 2, 0.2f, 0.2f, 0), J("LeftLowerArm", 5, 0.29f, 0, -0.0768f), J("LeftHand", 6, 0.29f, 0, 0.0768f),
            J("RightUpperArm", 2, -0.2f, 0.2f, 0), J("RightLowerArm", 8, -0.29f, 0, -0.0768f), J("RightHand", 9, -0.29f, 0, 0.0768f),
            J("LeftUpperLeg", 0, 0.1f, 0, 0), J("LeftLowerLeg", 11, 0, -0.45f, 0.02f), J("LeftFoot", 12, 0, -0.45f, -0.02f),
            J("RightUpperLeg", 0, -0.1f, 0, 0), J("RightLowerLeg", 14, 0, -0.45f, 0.02f), J("RightFoot", 15, 0, -0.45f, -0.02f)) { Mesh = true });
        Import("turret", new RigGltf(J("Base", -1, 0, 1, 0), J("Gun", 0, 0, 0.5f, 0)) { Mesh = true }, "<Import><Socket name=\"muzzle\" node=\"Gun\" position=\"0.4 0.1 1\"/></Import>");
    }

    public void Dispose()
    {
        _animation.Dispose();
        _world.Dispose();
        _models.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private void Import(string name, RigGltf file, string? settings = null)
    {
        File.WriteAllBytes(Path.Combine(_folder, $"{name}.gltf"), file.ToBytes());
        if (settings is not null)
        {
            File.WriteAllText(Path.Combine(_folder, $"{name}.gltf.wimp"), settings);
        }

        Assert.Empty(new AssetImporter(_files).Run().Failed);
        _content.Refresh();
    }

    private Entity Add(string model, Double3 at = default, float turned = 0)
    {
        Entity entity = At(at, turned);
        _world.Set(entity, new ModelRenderer { Model = _models.Load($"res://{model}.gltf") });
        return entity;
    }

    private Entity At(Double3 position, float turned = 0)
    {
        Entity entity = _world.CreateEntity();
        _world.Set(entity, new Transform(position, Quaternion.CreateFromAxisAngle(Vector3.UnitY, turned), Vector3.One));
        return entity;
    }

    private void Frames(int count, float seconds = 0.05f)
    {
        for (int i = 0; i < count; i++)
        {
            _world.Progress(seconds);
            _animation.Update(seconds);
        }
    }

    // Where a joint whose rest pose is not turned looks, seen from the character, in degrees to its side and up.
    private (double Side, double Up) Look(Entity hero, string joint = "Head")
    {
        Vector3 to = Vector3.Transform(Vector3.UnitZ, Quaternion.Conjugate(_world.ComputeWorldTransform(hero).Rotation) * _animation.JointPose(hero, joint).Rotation);
        return (Math.Atan2(to.X, to.Z) / Degree, Math.Asin(Math.Clamp(to.Y, -1, 1)) / Degree);
    }

    private static Double3 Around(double degrees, double distance = 5, double height = 1.67) => new(Math.Sin(degrees * Degree) * distance, height, Math.Cos(degrees * Degree) * distance);

    private void Pointed(Entity entity, string joint, Double3 target)
    {
        (Double3 from, Quaternion turned) = _animation.JointPose(entity, joint);
        Vector3 to = Vector3.Normalize((Vector3)(target - from));
        Assert.True(Vector3.Distance(to, Vector3.Transform(Vector3.UnitZ, turned)) < 2e-3f, $"{joint} looks to {Vector3.Transform(Vector3.UnitZ, turned)}, and the target is at {to}");
    }

    [Fact]
    public void TheHeadTheNeckAndTheChestTurnToTheTarget()
    {
        Entity hero = Add("hero", new Double3(1e6, 3, 0), 0.8f);
        _world.Set(hero, _world.Get<Transform>(hero) with { Scale = new Vector3(1.5f) });
        Double3 place = _world.ComputeWorldTransform(hero).TransformPoint(new Vector3(0.7f, 2f, 0.8f)); // near: the head moves as the chest turns
        Entity target = At(place);
        _world.Set(hero, new LookAt { Target = target });
        Frames(1);
        Assert.Equal((0, 0), Look(hero));
        Frames(3);
        Assert.InRange(Look(hero).Side, 5, 40); // on its way
        Frames(60);
        Pointed(hero, "Head", place);
        (double chest, double neck, double head) = (Look(hero, "Chest").Side, Look(hero, "Neck").Side, Look(hero).Side);
        Assert.InRange(chest, 10, 20);
        Assert.Equal(chest * 2, neck, 1.5);
        Assert.InRange(head, 40, 50);
        Assert.Equal((0, 0), Look(hero, "Spine"));
        Assert.Equal(0, Vector3.Transform(Vector3.UnitX, _animation.JointPose(hero, "Head").Rotation).Y, 1e-3); // it does not tilt

        // Only the head, and then wherever the animation has it, on its way back.
        _world.Set(hero, new LookAt { Target = target, Bones = 1 });
        Frames(60);
        Pointed(hero, "Head", place);
        Assert.Equal((0, 0), Look(hero, "Neck"));
        _world.Set(hero, new LookAt { Bones = 1 });
        Frames(2);
        Assert.InRange(Look(hero).Side, 5, 40);
        Frames(60);
        Assert.Equal(0, Look(hero).Side, 0.1);
        _world.Set(hero, new LookAt { Target = target, Release = 1 });
        Frames(60);
        Assert.Equal((0, 0), Look(hero));
        _world.Set(hero, new LookAt { Target = target });
        Frames(60);
        _world.Remove<LookAt>(hero);
        Frames(1);
        Assert.Equal((0, 0), Look(hero));
    }

    [Fact]
    public void ItTurnsAsFarAsItCanAndLetsGoOfWhatIsBehind()
    {
        Entity hero = Add("hero");
        Entity target = At(Around(88));
        _world.Set(hero, new LookAt { Target = target });
        Frames(100);
        Assert.Equal(75, Look(hero).Side, 1.5);
        _world.Set(hero, new LookAt { Target = target, SideDegrees = 30, UpDegrees = 10 });
        _world.Set(target, Transform.At(Around(-40, 5, 6)));
        Frames(100);
        Assert.Equal(-30, Look(hero).Side, 1.5);
        Assert.Equal(10, Look(hero).Up, 0.5);

        // All the way round it, twice: the head goes along, lets go behind the back, and never turns over from one side to the other.
        _world.Set(hero, new LookAt { Target = target });
        _world.Set(target, Transform.At(Around(0)));
        Frames(100);
        double last = Look(hero).Side, most = 0, right = 0, left = 0;
        for (int i = 0; i < 720; i++)
        {
            _world.Set(target, Transform.At(Around(i)));
            Frames(1, 1f / 60);
            double now = Look(hero).Side;
            (most, right, left, last) = (Math.Max(most, Math.Abs(now - last)), Math.Max(right, now), Math.Min(left, now), now);
            if (i % 360 == 180)
            {
                Assert.InRange(now, -25, 25);
            }
        }

        Assert.True(most < 4, $"at most {most} degrees in a frame");
        Assert.InRange(right, 60, 77);
        Assert.InRange(left, -77, -60);
    }

    [Fact]
    public void ItIsTheSameAtAnyFrameRateAndTakesTheTimeItIsGiven()
    {
        Entity hero = Add("hero");
        double After(float seconds, int frames)
        {
            _world.Set(hero, new LookAt());
            Frames(100);
            _world.Set(hero, new LookAt { Target = At(Around(50)), Seconds = 1 });
            Frames(frames, seconds);
            return Look(hero).Side;
        }

        _ = After(0.1f, 1); // one that plays nothing begins a frame later
        Assert.Equal(50 * (1 - Math.Exp(-1.5)), After(0.25f, 2), 1.0); // half of the time
        Assert.Equal(After(0.25f, 2), After(0.01f, 50), 0.01);
        Assert.Equal(47.5, After(0.02f, 50), 0.7);
    }

    [Fact]
    public void AnotherPersonIsLookedAtInTheFace()
    {
        Entity hero = Add("hero"), child = Add("hero", new Double3(1, 0, 3), 2.5f);
        _world.Set(child, _world.Get<Transform>(child) with { Scale = new Vector3(0.6f) });
        _world.Set(hero, new LookAt { Target = child });
        _world.Set(child, new LookAt { Target = hero });
        Frames(100);
        Pointed(hero, "Head", _animation.JointPose(child, "Head").Position);
        Assert.True(Look(hero).Up < -8);
        Assert.True(Look(child).Up > 8);
    }

    [Fact]
    public void AMuzzleBesideItsJointPointsExactlyAndTurnsAllTheWayRound()
    {
        Entity turret = Add("turret");
        uint muzzle = _models.Joints.IdOf("muzzle");
        Entity target = At(new Double3(3, 2.5, 2));
        _world.Set(turret, new LookAt { Target = target, Joint = muzzle, SideDegrees = 180, UpDegrees = 80, Seconds = 0.1f });
        for (int i = 0; i < 24; i++)
        {
            Double3 at = Around((i * 30) + 5, 4, 1 + (i % 4));
            _world.Set(target, Transform.At(at));
            Frames(40);
            Pointed(turret, "muzzle", at);
        }

        _world.Set(turret, new LookAt { Target = target }); // it has no head
        Frames(3);
        Assert.Equal((0, 0), Look(turret, "Gun"));
    }

    [Fact]
    public void AHandStaysAtItsGoalWhileTheChestTurnsAndNothingIsAllocated()
    {
        Entity hero = Add("hero");
        Entity target = At(Around(60));
        _world.Set(hero, new LookAt { Target = target });
        Entity goal = _world.CreateEntity(parent: hero);
        _world.Set(goal, Transform.At(new Double3(0.3, 1.4, 0.3)));
        _world.Set(goal, new IkGoal { Joint = _models.Joints.IdOf("LeftHand") });
        Frames(60);
        Assert.InRange(Look(hero, "Chest").Side, 15, 25);
        Assert.True((_animation.JointPose(hero, "LeftHand").Position - new Double3(0.3, 1.4, 0.3)).Length() < 1e-3);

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
        _world.Set(target, Transform.At(new Double3(double.NaN, 0, 0)));
        Frames(60);
        Assert.Equal(0, Look(hero).Side, 0.1);
        _world.Destroy(target);
        Frames(2);
    }
}
