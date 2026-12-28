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
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Rendering.Tests;

/// <summary>Joints that swing: ponytails, tails, antennas.</summary>
public sealed class JointSpringTests
{
    private static readonly Vector3 s_gravity = new(0, -9.81f, 0);

    // A head at 1.7 m with a braid of four joints that hangs down behind it.
    private static SkinData Braid()
    {
        SkeletonJoint J(string name, int parent, float x, float y, float z) => new(name, parent, Matrix4x4.Identity, new Vector3(x, y, z), Quaternion.Identity, Vector3.One);
        return new SkinData("braid", [J("Head", -1, 0, 1.7f, 0), J("B1", 0, 0, 0, -0.12f), J("B2", 1, 0, -0.1f, 0), J("B3", 2, 0, -0.1f, 0), J("B4", 3, 0, -0.1f, 0)]);
    }

    private static readonly SkeletonSpring s_spring = new("B1", 1f, 0.3f);

    // A character in motion, frame by frame.
    private sealed class Body(SkinData skin, SkeletonSpring[] springs, params SkeletonCollider[] colliders)
    {
        private readonly SpringMotion _motion = new(new JointSprings(springs, colliders, skin));

        public Trs Place = Trs.Identity;
        public Vector3 Gravity = s_gravity;
        public Action<AnimationPose>? Animate;

        public AnimationPose Pose { get; } = AnimationPose.FromRestPose(skin);

        public Matrix4x4[] World { get; } = new Matrix4x4[skin.Joints.Length];

        public SpringMotion Motion => _motion;

        public void Frame(float seconds)
        {
            Pose.ResetToRestPose(skin);
            Animate?.Invoke(Pose);
            _motion.Update(Pose, skin, World, Place, Gravity, seconds);
            Pose.ComputeWorldMatrices(skin, World);
        }

        public void Run(double seconds, float step = 1f / 60f)
        {
            for (int i = (int)Math.Round(seconds / step); i > 0; i--)
            {
                Frame(step);
            }
        }

        // Where a joint is from the first one, in the model.
        public Vector3 From(int first, int joint) => World[joint].Translation - World[first].Translation;
    }

    private static void Near(Vector3 expected, Vector3 actual, float by, string what = "") => Assert.True(Vector3.Distance(expected, actual) <= by, $"{what} expected {expected}, was {actual}");

    [Fact]
    public void InTheRestPoseNothingMoves()
    {
        var random = new Random(1);
        Vector3 Way() => new((float)(random.NextDouble() - 0.5), (float)(random.NextDouble() - 0.5), (float)(random.NextDouble() - 0.5));
        for (int round = 0; round < 60; round++)
        {
            float unit = random.Next(2) == 0 ? 1f : 100f;
            var skin = new SkinData("tree", [.. Enumerable.Range(0, 12).Select(i => new SkeletonJoint(
                $"J{i}", i == 0 ? -1 : random.Next(i), Matrix4x4.Identity, Way() * unit, Quaternion.CreateFromAxisAngle(Vector3.Normalize(Way()), (float)random.NextDouble() * 3f), i == 0 ? new Vector3(1f / unit) : Vector3.One))]);
            var body = new Body(
                skin,
                [new($"J{random.Next(1, 12)}", 1f + (float)random.NextDouble()), new($"J{random.Next(1, 12)}", 5f, 0f)],
                [new SkeletonCollider("J0", 0.3f, Way()), new SkeletonCollider($"J{random.Next(12)}", 0.3f, Way(), Way())]);
            body.Run(1);
            for (int i = 0; i < 12; i++)
            {
                Near(skin.RestMatrices[i].Translation, body.World[i].Translation, 2e-3f, $"round {round}, J{i}:");
            }
        }
    }

    [Theory]
    [InlineData(30f)]
    [InlineData(144f)]
    [InlineData(500f)]
    [InlineData(0f)]
    public void ItSwingsAlikeAtAnyFrameRate(float rate)
    {
        Vector3[] expected = Shaken(60f);
        Vector3[] actual = Shaken(rate);
        for (int i = 0; i < expected.Length; i++)
        {
            Near(expected[i], actual[i], 0.012f, $"after {(i + 1) * 0.5} s at {rate}:");
        }

        Assert.Contains(expected, place => Vector3.Distance(place, new Vector3(0, -0.3f, 0)) > 0.05f); // it did swing

        static Vector3[] Shaken(float rate)
        {
            var random = new Random(3);
            var body = new Body(Braid(), [s_spring]);
            var seen = new List<Vector3>();
            double time = 0;
            body.Frame(0f);
            for (int half = 1; half <= 6; half++)
            {
                while (time < half * 0.5 - 1e-6)
                {
                    double step = Math.Min(rate > 0f ? 1.0 / rate : 0.004 + (random.NextDouble() * 0.03), (half * 0.5) - time);
                    time += step;
                    body.Place = new Trs(new Double3(Math.Sin(time * 5) * 0.3, 0, time * time), Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)Math.Sin(time * 3)), Vector3.One);
                    body.Frame((float)step);
                }

                seen.Add(body.From(1, 4));
            }

            return [.. seen];
        }
    }

    [Fact]
    public void ItSwingsAsOftenAsItsFrequencySaysAndComesToRest()
    {
        var skin = new SkinData("antenna", [new("Roof", -1, Matrix4x4.Identity, Vector3.UnitY, Quaternion.Identity, Vector3.One), new("Antenna", 0, Matrix4x4.Identity, new Vector3(0.3f, 0, 0), Quaternion.Identity, Vector3.One)]);
        var body = new Body(skin, [new("Antenna", 2f, 0.02f, 0f, Tip: new Vector3(0, 0.5f, 0))]);
        double lean = 0;
        body.Animate = pose => pose.Rotations[0] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, (float)lean);
        body.Run(0.1);
        lean = 0.15; // the car stops, and stays so
        int passes = 0;
        double before = 0;
        double widest = 0;
        for (int i = 0; i < 300; i++)
        {
            body.Frame(0.01f);
            double angle = Off();
            passes += before < 0 && angle >= 0 ? 1 : 0;
            before = angle;
            widest = i > 250 ? Math.Max(widest, Math.Abs(angle)) : widest;
        }

        Assert.InRange(passes, 5, 7); // 2 in a second, for 3 seconds
        Assert.InRange(widest, 0.04, 0.14); // nearly nothing holds it back
        body.Run(60);
        Assert.InRange(Off(), -2e-3, 2e-3);

        // From how the animation has it, about X.
        double Off()
        {
            Vector3 up = Vector3.Transform(Vector3.UnitY, body.Pose.Rotations[1]);
            return Math.Atan2(up.Z, up.Y);
        }
    }

    [Theory]
    [InlineData(1, 1f, 0.1f)]
    [InlineData(5, 3f, 0f)]
    [InlineData(5, 3f, 0.3f)]
    [InlineData(5, 20f, 0.1f)]
    [InlineData(20, 2f, 0.1f)]
    public void AChainSwingsAsAWholeAsItsFrequencyAndItsDampingSay(int bones, float frequency, float damping)
    {
        float length = 0.5f / bones;
        var skin = new SkinData("chain", [new("Head", -1, Matrix4x4.Identity, Vector3.UnitY, Quaternion.Identity, Vector3.One), .. Enumerable.Range(0, bones).Select(i => new SkeletonJoint($"B{i}", i, Matrix4x4.Identity, i == 0 ? Vector3.Zero : new Vector3(0, -length, 0), Quaternion.Identity, Vector3.One))]);
        var body = new Body(skin, [new("B0", frequency, damping, 0f, Tip: new Vector3(0, -length, 0))]);
        var passes = new List<double>();
        var widest = new List<double>();
        double before = 0;
        double most = 0;
        const double Step = 1.0 / 240;
        for (int i = 0; passes.Count < 6 && i < 240 * 20; i++)
        {
            double time = i * Step;
            double pushed = Math.Min(time * frequency * 1.5, 1);
            body.Place.Position = new Double3(0.05 * pushed * pushed * (3 - (2 * pushed)), 0, 0);
            body.Frame((float)Step);
            double off = Vector3.Transform(new Vector3(0, -length, 0), body.World[bones]).X;
            if (time * frequency > 1)
            {
                if (before * off < 0)
                {
                    passes.Add(time - (Step * off / (off - before)));
                    widest.Add(most);
                    most = 0;
                }

                most = Math.Max(most, Math.Abs(off));
            }

            before = off;
        }

        double swings = Math.Sqrt(1 - (damping * damping)); // a little slower when it is damped
        Assert.Equal(1, 5 / (2 * (passes[5] - passes[0]) * frequency * swings), 0.02);
        Assert.Equal(damping / swings, Math.Log(widest[1] / widest[4]) / (3 * Math.PI), 0.015);
    }

    [Theory]
    [InlineData(1.5f)]
    [InlineData(3f)]
    [InlineData(10f)]
    public void TheEndOfABraidDoesNotCrackLikeAWhip(float frequency)
    {
        var body = new Body(Braid(), [s_spring with { Frequency = frequency }]);
        body.Run(0.1);
        for (int i = 0; i < 300; i++)
        {
            double time = i / 60.0;
            body.Place.Position = new Double3(Math.Sin(time * 1.4 * Math.Tau) * 0.03, Math.Sin(time * 2.8 * Math.Tau) * 0.05, 0); // a head that runs
            body.Frame(1f / 60f);
            for (int joint = 1; joint < 5; joint++)
            {
                float down = -Vector3.Normalize(Vector3.TransformNormal(-Vector3.UnitY, body.World[joint])).Y;
                Assert.True(down > 0.93f, $"joint {joint} is {MathF.Acos(down) * 180f / MathF.PI} degrees off after {time} s");
            }
        }
    }

    [Fact]
    public void WhateverItIsMadeOfItComesToRestAfterAWildTime()
    {
        var random = new Random(5);
        Vector3 Way() => new((float)(random.NextDouble() - 0.5), (float)(random.NextDouble() - 0.5), (float)(random.NextDouble() - 0.5));
        for (int round = 0; round < 60; round++)
        {
            int count = random.Next(2, 24);
            var skin = new SkinData("tree", [.. Enumerable.Range(0, count).Select(i => new SkeletonJoint(
                $"J{i}", i == 0 ? -1 : random.Next(Math.Max(0, i - 3), i), Matrix4x4.Identity, (new Vector3(0, -1, 0) + Way()) * (0.05f + (0.15f * (float)random.NextDouble())),
                Quaternion.CreateFromAxisAngle(Vector3.Normalize(Way()), (float)random.NextDouble() * 0.3f), Vector3.One))]); // branches that hang, as hair and tails do
            var body = new Body(skin, [new("J1", 1f + (25f * (float)random.NextDouble()), 0.1f + (float)random.NextDouble(), 0f)]);
            float turned = 0f;
            for (int i = 0; i < 120; i++)
            {
                turned += ((float)random.NextDouble() - 0.5f) * 0.8f;
                body.Place = new Trs(body.Place.Position + (Double3)(Way() * 0.2f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, turned), Vector3.One);
                body.Frame(1f / 60f);
            }

            body.Run(12);
            for (int i = 0; i < count; i++)
            {
                Near(skin.RestMatrices[i].Translation, body.World[i].Translation, 0.01f, $"round {round}, J{i} of {count}:");
            }
        }
    }

    [Fact]
    public void ItLagsWhenItSetsOffAndHangsStillAtOneSpeedAndGoesAlongWhenItIsPutElsewhere()
    {
        var hanging = new Vector3(0, -0.3f, 0);
        var body = new Body(Braid(), [s_spring]);
        body.Run(0.2);
        for (int i = 0; i < 12; i++)
        {
            body.Place.Position += new Double3(0, 0, 0.05); // 3 m/s at once
            body.Frame(1f / 60f);
        }

        Assert.True(body.From(1, 4).Z < -0.05f, $"{body.From(1, 4)}"); // behind
        for (int i = 0; i < 300; i++)
        {
            body.Place.Position += new Double3(0, 0, 0.05);
            body.Frame(1f / 60f);
        }

        Near(hanging, body.From(1, 4), 2e-3f, "at one speed");
        body.Place.Position += new Double3(500, 20, 0);
        for (int i = 0; i < 30; i++)
        {
            body.Place.Position += new Double3(0, 0, 0.05);
            body.Frame(1f / 60f);
            Near(hanging, body.From(1, 4), 0.02f, $"{i} frames after it was put elsewhere");
        }

        // One that is made in a train at 80 m/s.
        body = new Body(Braid(), [s_spring]);
        for (int i = 0; i < 60; i++)
        {
            body.Place.Position += new Double3(80.0 / 60, 0, 0);
            body.Frame(1f / 60f);
            Near(hanging, body.From(1, 4), 5e-3f, $"in a train, frame {i}");
        }

        // One that a rocket takes along at once does not hang in the frame before for ever.
        for (int i = 0; i < 60; i++)
        {
            body.Place.Position += new Double3(300.0 / 60, 0, 0);
            body.Frame(1f / 60f);
            Near(hanging, body.From(1, 4), 5e-3f, $"at another speed, frame {i}");
        }

        // A clip that begins again a meter behind.
        float walked = 0f;
        body = new Body(Braid(), [s_spring]) { Animate = pose => pose.Translations[0] += new Vector3(0, 0, walked % 1.2f) };
        for (int i = 0; i < 600; i++)
        {
            walked += 0.02f;
            body.Frame(1f / 60f);
        }

        Near(hanging, body.From(1, 4), 0.01f, "in a walk that begins again");
    }

    [Fact]
    public void FarAwayItSwingsAsNearBy()
    {
        Vector3 near = Swung(default);
        Near(near, Swung(new Double3(4e7, 0, -9e7)), 1e-3f);
        Assert.True(Vector3.Distance(near, new Vector3(0, -0.3f, 0)) > 0.02f);

        static Vector3 Swung(Double3 at)
        {
            var body = new Body(Braid(), [s_spring]);
            for (int i = 0; i < 40; i++)
            {
                body.Place = new Trs(at + new Double3(Math.Sin(i * 0.1) * 0.8, 0, 0), Quaternion.Identity, Vector3.One);
                body.Frame(1f / 60f);
            }

            return body.From(1, 4);
        }
    }

    [Fact]
    public void WhenTheBodyLiesDownItFallsToTheGround()
    {
        Vector3 light = Lying(0f, s_gravity);
        Vector3 heavy = Lying(1f, s_gravity);
        Near(new Vector3(0, 0, -0.3f), light, 5e-3f, "without weight it is as the animation has it:");
        Assert.True(heavy.Y < -0.15f, $"{heavy}");
        Assert.True(MathF.Abs(Lying(1f, Vector3.Zero).Y) < 5e-3f); // in space

        // How the braid lies in the world, for one on their face: down the back is along -Z then.
        static Vector3 Lying(float weight, Vector3 gravity)
        {
            var body = new Body(Braid(), [s_spring with { Frequency = 0.8f, Gravity = weight }]) { Gravity = gravity };
            body.Run(0.1);
            body.Place = new Trs(Double3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2f), Vector3.One);
            body.Run(10);
            return Vector3.Transform(body.From(1, 4), body.Place.Rotation);
        }
    }

    [Fact]
    public void ItGoesAsFarAsItsLimitAndNotThroughTheColliders()
    {
        var body = new Body(Braid(), [s_spring with { Frequency = 0.5f, LimitDegrees = 10f }]);
        body.Run(0.1);
        for (int i = 0; i < 120; i++)
        {
            body.Place.Position += new Double3(0.002 * i, 0, 0);
            body.Frame(1f / 60f);
            for (int joint = 1; joint < 4; joint++)
            {
                float angle = 2f * MathF.Acos(Math.Clamp(MathF.Abs(body.Pose.Rotations[joint].W), 0f, 1f)) * 180f / MathF.PI;
                Assert.True(angle < 10.5f, $"joint {joint} turned {angle}");
            }
        }

        // The braid swings to the front, where the neck and the back are.
        var neck = new SkeletonCollider("Head", 0.08f, new Vector3(0, 0.05f, 0), new Vector3(0, -0.6f, 0));
        float nearest = float.MaxValue;
        float without = float.MaxValue;
        foreach (bool solid in new[] { true, false })
        {
            body = new Body(Braid(), [s_spring with { Frequency = 0.7f, Radius = 0.02f }], solid ? [neck] : []);
            body.Run(0.1);
            for (int i = 0; i < 120; i++)
            {
                body.Place.Position += new Double3(0, 0, -0.001 * i);
                body.Frame(1f / 60f);
                for (int joint = 2; joint < 5; joint++)
                {
                    Vector3 at = body.World[joint].Translation;
                    float off = new Vector2(at.X, at.Z).Length();
                    (nearest, without) = solid ? (MathF.Min(nearest, off), without) : (nearest, MathF.Min(without, off));
                }
            }
        }

        Assert.True(nearest > 0.095f, $"it came to {nearest} m from the middle of the neck, which begins with it at 0.1");
        Assert.True(without < 0.05f, $"{without}");
    }

    [Fact]
    public void WhatTheAnimationDoesWithItStays()
    {
        var lifted = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.8f);
        var body = new Body(Braid(), [s_spring with { Gravity = 0f }]) { Animate = pose => pose.Rotations[2] = lifted };
        body.Run(8);
        Assert.True(MathF.Abs(Quaternion.Dot(lifted, body.Pose.Rotations[2])) > 0.9999f);
        Assert.True(MathF.Abs(Quaternion.Dot(Quaternion.Identity, body.Pose.Rotations[3])) > 0.9999f);

        body.Animate = pose => pose.Rotations[2] = new Quaternion(float.NaN, 0, 0, 0); // a clip that is damaged for a frame
        body.Frame(0.02f);
        body.Animate = null;
        body.Run(8);
        Near(new Vector3(0, -0.3f, 0), body.From(1, 4), 5e-3f);
    }

    [Fact]
    public void ASpringFartherDownChangesTheSettingsAndWhatTheModelHasNotIsLeftOut()
    {
        var springs = new JointSprings([new("B1", 2f), new("B3", 9f), new("Cape")], [new("B2", 1f), new("Cape", 1f), new("Head", 1f)], Braid());
        Assert.Equal(4, springs.Count);
        Assert.Equal([2f, 2f, 9f, 9f], springs.Nodes.Select(node => MathF.Round(node.Speed / MathF.Tau, 3)));
        Assert.Single(springs.Solids); // one that swings itself stops nothing
        Near(new Vector3(0, -0.1f, 0), springs.Nodes[3].Tail, 1e-6f); // the last goes on as the one before
        Assert.Equal(0, new JointSprings([], [], Braid()).Count);
    }

    // ---- On a character ------------------------------------------------------------------------------------------------------------------

    private sealed class Pusher : IPoseModifier
    {
        public bool Wants(Entity entity) => true;

        public void Modify(Entity entity, SkinData skin, AnimationPose pose, ReadOnlySpan<Matrix4x4> joints, float deltaSeconds) => pose.Rotations[0] = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.5f);
    }

    [Fact]
    public void ACharacterWithASkeletonFileSwingsItsHairAndAllocatesNothing()
    {
        string folder = Directory.CreateTempSubdirectory("weft-springs").FullName;
        try
        {
            var files = new VirtualFileSystem();
            files.Mount("res://", new DirectorySource(folder, writable: true));
            var content = new ContentLoader(files);
            using var models = new ModelLibrary(files, content);
            using var world = new World();
            using var animation = new AnimationSystem(world, models);
            File.WriteAllBytes(Path.Combine(folder, "hero.gltf"), PersonRig.Make(new("Braid1", 4, new Vector3(0, 0.05f, -0.12f)), new("Braid2", 17, new Vector3(0, -0.15f, 0)), new("Braid3", 18, new Vector3(0, -0.15f, 0))).ToBytes());
            File.WriteAllText(Path.Combine(folder, "hero.gltf.wimp"), "<Import skeleton=\"person.wskl\"/>");
            string text = SkeletonAsset.FromSkin(new ContentLoader(files).LoadAnimations("res://hero.gltf").Skins[0]).ToXml();
            void Skeleton(string springs) => File.WriteAllText(Path.Combine(folder, "person.wskl"), text.Replace("</Skeleton>", springs + "</Skeleton>", StringComparison.Ordinal));
            Skeleton("<Collider joint=\"Head\" radius=\"0.1\"/><Spring joint=\"Braid1\" frequency=\"2\"/>");
            Assert.Empty(new AssetImporter(files).Run().Failed);
            content.Refresh();
            Entity hero = world.CreateEntity();
            world.Set(hero, Transform.Identity);
            world.Set(hero, new ModelRenderer { Model = models.Load("res://hero.gltf") });
            world.Set(hero, new Animator { Clip = -1 });
            double z = 0;
            Go(5, 0);
            var still = new Vector3(0, -0.3f, 0);
            Near(still, Braid(), 1e-3f);
            Go(12, 0.05);
            Assert.True(Braid().Z < -0.03f, $"{Braid()}");
            animation.ResetSprings(hero);
            Go(1, 0.05);
            Near(still, Braid(), 1e-3f, "put back");
            Go(12, 0);

            long least = long.MaxValue;
            for (int round = 0; round < 4; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 50; i++)
                {
                    animation.Update(0.01f);
                }

                least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
            }

            Assert.Equal(0, least);

            // While the game runs: without springs, and with them again, which begin at rest.
            Skeleton("");
            Assert.True(models.Skeletons.Reload("res://person.wskl"));
            Go(3, 0.1);
            Near(still, Braid(), 1e-3f, "without springs");
            Skeleton("<Spring joint=\"Braid1\" frequency=\"1\"/>");
            Assert.True(models.Skeletons.Reload("res://person.wskl"));
            Go(12, 0);
            Go(12, 0.05);
            Assert.True(Braid().Z < -0.03f);

            // On top of what a ragdoll does.
            animation.PoseModifier = new Pusher();
            Go(400, 0);
            Vector3 leaning = Braid();
            Assert.True(leaning.X is > 0.01f and < 0.14f, $"{leaning}"); // it would be at 0.144, and its weight has it hang down more

            void Go(int frames, double speed)
            {
                for (int i = 0; i < frames; i++)
                {
                    z += speed;
                    world.Set(hero, new Transform(new Double3(0, 0, z), Quaternion.Identity, Vector3.One));
                    world.Progress(1f / 60f);
                    animation.Update(1f / 60f);
                }
            }

            Vector3 Braid() => (Vector3)(animation.JointPose(hero, "Braid3").Position - animation.JointPose(hero, "Braid1").Position);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
