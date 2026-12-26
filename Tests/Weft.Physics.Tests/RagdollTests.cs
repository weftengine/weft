using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Physics.Tests;

/// <summary>The <see cref="Ragdoll"/> component: the bodies the modes make, the poses the animation gives and takes, hitboxes, limits, the entity following the pelvis, and what queries and events report for a part.</summary>
public sealed class RagdollTests : PhysicsFixture
{
    private const float Pi = MathF.PI;

    private static readonly string[] s_names = ["Pelvis", "Spine", "Head", "UpperArm.L", "Forearm.L", "UpperArm.R", "Forearm.R", "Thigh.L", "Shin.L", "Thigh.R", "Shin.R"];

    // (start, end, radius, parent) of each part of a person that is 1.7 m tall with its arms out to the sides.
    private static readonly (Vector3 Start, Vector3 End, float Radius, int Parent)[] s_bones =
    [
        (new(0, 0.9f, 0), new(0, 1.05f, 0), 0.14f, -1),
        (new(0, 1.05f, 0), new(0, 1.4f, 0), 0.15f, 0),
        (new(0, 1.45f, 0), new(0, 1.7f, 0), 0.1f, 1),
        (new(0.2f, 1.35f, 0), new(0.5f, 1.35f, 0), 0.05f, 1),
        (new(0.5f, 1.35f, 0), new(0.8f, 1.35f, 0), 0.04f, 3),
        (new(-0.2f, 1.35f, 0), new(-0.5f, 1.35f, 0), 0.05f, 1),
        (new(-0.5f, 1.35f, 0), new(-0.8f, 1.35f, 0), 0.04f, 5),
        (new(0.1f, 0.9f, 0), new(0.1f, 0.5f, 0), 0.08f, 0),
        (new(0.1f, 0.5f, 0), new(0.1f, 0.08f, 0), 0.06f, 7),
        (new(-0.1f, 0.9f, 0), new(-0.1f, 0.5f, 0), 0.08f, 0),
        (new(-0.1f, 0.5f, 0), new(-0.1f, 0.08f, 0), 0.06f, 9),
    ];

    private static Quaternion TurnYTo(Vector3 direction)
    {
        Vector3 axis = Vector3.Cross(Vector3.UnitY, direction);
        float length = axis.Length();
        if (length < 1e-6f)
        {
            return direction.Y > 0 ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.UnitX, Pi);
        }

        return Quaternion.CreateFromAxisAngle(axis / length, MathF.Acos(Math.Clamp(direction.Y, -1f, 1f)));
    }

    /// <summary>The ragdoll of that person: a capsule on each bone, ball joints of 45 degrees of swing and 30 of twist, and each skeleton joint at the start of its bone with no turn.</summary>
    private static RagdollTemplate Person()
    {
        var parts = new List<RagdollPartTemplate>();
        for (int i = 0; i < s_bones.Length; i++)
        {
            (Vector3 start, Vector3 end, float radius, int parent) = s_bones[i];
            Vector3 direction = Vector3.Normalize(end - start);
            Vector3 plane = Math.Abs(direction.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            plane = Vector3.Normalize(plane - (direction * Vector3.Dot(direction, plane)));
            parts.Add(new RagdollPartTemplate(
                s_names[i], i, parent, RagdollPartShape.Capsule, radius, Vector3.Distance(start, end), i == 0 ? 10f : i == 1 ? 18f : 3f + (radius * 40f),
                (start + end) / 2, TurnYTo(direction), start, Quaternion.Identity, start, direction, plane, -30f * Pi / 180f, 30f * Pi / 180f, 45f * Pi / 180f, 45f * Pi / 180f));
        }

        return new RagdollTemplate(parts, parts.Count);
    }

    private static Matrix4x4[] BindPose(Vector3? offset = null) => [.. s_bones.Select(b => Matrix4x4.CreateTranslation(b.Start + (offset ?? Vector3.Zero)))];

    private sealed class FakeAssets(RagdollTemplate? template) : IPhysicsAssets
    {
        public PhysicsShape ModelShape(uint model) => throw new ValueException("no collision shape");

        public PhysicsMaterial? Material(uint handle) => null;

        public uint ModelOf(Entity entity) => 3;

        public bool TryGetBounds(uint model, out Vector3 min, out Vector3 max)
        {
            min = max = default;
            return false;
        }

        public RagdollTemplate? RagdollOf(uint model) => template;
    }

    private Entity Person(Ragdoll component, Double3 position, Vector3? scale = null, bool ground = false)
    {
        Physics.Assets = new FakeAssets(Person());
        if (ground)
        {
            AddGround();
        }

        Entity person = Spawn(position, scale: scale);
        Ecs.Set(person, component);
        Physics.SyncComponents();
        Physics.Update(0); // makes what the mode asks for
        return person;
    }

    private Double3 PartPosition(Entity person, string joint)
    {
        Assert.True(Physics.TryGetRagdollPart(person, joint, out Double3 position, out _, out _));
        return position;
    }

    [Fact]
    public void OffMakesNoBodiesAndAnEntityWhoseModelHasNoRagdollMakesNone()
    {
        Entity person = Person(new Ragdoll(), new Double3(0, 0, 0));

        Assert.True(Physics.HasRagdoll(person));
        Assert.Equal(0, Physics.RagdollBodyCount);
        Assert.Equal(s_names, Physics.RagdollParts(person));
        Assert.Equal(0f, Physics.RagdollWeight(person));

        Physics.Assets = new FakeAssets(null);
        Entity other = Spawn(new Double3(5, 0, 0));
        Ecs.Set(other, new Ragdoll { Mode = RagdollMode.Simulated });
        Physics.SyncComponents();
        Assert.False(Physics.HasRagdoll(other));
        Assert.Equal(0, Physics.RagdollBodyCount);
    }

    [Fact]
    public void HitboxesAreKinematicBodiesThatAQueryFindsAndThatFollowTheAnimationExactly()
    {
        Entity person = Person(new Ragdoll { Hitboxes = true }, new Double3(0, 0, 0));
        Physics.SetRagdollAnimationPose(person, BindPose(), 1f / 60);
        Physics.Update(Step);
        Assert.Equal(11, Physics.RagdollBodyCount);

        // A ray at the left forearm hits the ragdoll's entity and says which part.
        PhysicsHit[] hits = Physics.RaycastAll(new Double3(0.65, 1.35, 5), new Vector3(0, 0, -1), 10);
        PhysicsHit hit = Assert.Single(hits);
        Assert.Equal((person, "Forearm.L"), (hit.Entity, hit.Part));

        // The animation moves the whole skeleton 1 m to the side and 0.3 m up: the parts get there, and push nothing that is not in the way.
        Matrix4x4[] moved = BindPose(new Vector3(1, 0.3f, 0));
        for (int i = 0; i < 5; i++)
        {
            Physics.SetRagdollAnimationPose(person, moved, Step);
            Run(Step);
        }

        Assert.InRange(Vector3.Distance((Vector3)PartPosition(person, "Forearm.L"), new Vector3(1.65f, 1.65f, 0)), 0, 0.005f);
        Assert.InRange(Vector3.Distance((Vector3)PartPosition(person, "Head"), new Vector3(1, 1.575f + 0.3f, 0)), 0, 0.005f);
        Assert.Equal(0f, Physics.RagdollWeight(person)); // the skin is the animation's: nothing to take from the bodies
        Assert.False(Physics.TryGetRagdollPose(person, [], out _));
    }

    [Fact]
    public void ASimulatedRagdollFallsFromTwoMetresAndComesToRestOnTheGroundWithTheEntityOnItsPelvis()
    {
        Entity person = Person(new Ragdoll(), new Double3(0, 2, 0), ground: true);
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        Ecs.Set(person, new Ragdoll { Mode = RagdollMode.Simulated });
        Run(4);

        Assert.Equal(11, Physics.RagdollBodyCount);
        Assert.Equal(1f, Physics.RagdollWeight(person));
        foreach (string joint in s_names)
        {
            double y = PartPosition(person, joint).Y;
            Assert.InRange(y, 0.03, 0.9); // every part is on or near the floor: none fell through, none is still up where it was
        }

        // The entity went down with the pelvis and sideways with it: its place is where it started plus what the pelvis moved.
        Double3 pelvis = PartPosition(person, "Pelvis");
        Double3 entity = WorldOf(person).Position;
        Assert.InRange(entity.Y - (pelvis.Y - 0.975), -0.01, 0.01);
        Assert.InRange(entity.X - pelvis.X, -0.01, 0.01);

        // The pose the skin takes: each joint in the model's space, a parent before its children, as far from the entity as the part is.
        var pose = new List<RagdollJointPose>();
        Assert.True(Physics.TryGetRagdollPose(person, pose, out float weight));
        Assert.Equal(1f, weight);
        Assert.Equal(Enumerable.Range(0, 11), pose.Select(p => p.Joint));
        Assert.InRange(Vector3.Distance((Vector3)(PartPosition(person, "Head") - entity), pose[2].Position), 0, 0.3f); // the entity is not turned or scaled: a joint is where its part is, from the entity
    }

    [Fact]
    public void TheJointsKeepTheirLimitsAndTheRagdollKeepsTogetherWhateverHitsIt()
    {
        Entity person = Person(new Ragdoll { Mode = RagdollMode.Simulated }, new Double3(0, 3, 0), ground: true);
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        float widest = 0;
        for (int i = 0; i < 4 * 64; i++)
        {
            if (i % 16 == 0)
            {
                Assert.True(Physics.ApplyRagdollImpulse(person, "Forearm.L", new Vector3(20, 0, 30)));
                Assert.True(Physics.ApplyRagdollImpulse(person, "Shin.R", new Vector3(-30, 10, -20)));
            }

            Run(Step);
            // The angle between the upper arm's bone and the forearm's is the swing of the elbow's joint (45 degrees) at the most; the parts stay joined (the forearm starts where the upper arm ends).
            Assert.True(Physics.TryGetRagdollPart(person, "UpperArm.L", out Double3 upperPosition, out Quaternion upperRotation, out _));
            Assert.True(Physics.TryGetRagdollPart(person, "Forearm.L", out Double3 forearmPosition, out Quaternion forearmRotation, out _));
            Vector3 upper = Vector3.Transform(Vector3.UnitY, upperRotation);
            Vector3 forearm = Vector3.Transform(Vector3.UnitY, forearmRotation);
            widest = Math.Max(widest, MathF.Acos(Math.Clamp(Vector3.Dot(upper, forearm), -1f, 1f)));
            Vector3 upperEnd = (Vector3)upperPosition + (upper * 0.15f);
            Vector3 forearmStart = (Vector3)forearmPosition - (forearm * 0.15f);
            Assert.InRange(Vector3.Distance(upperEnd, forearmStart), 0, 0.12f);
        }

        Assert.InRange(widest, 0.05f, (45f + 20f) * Pi / 180f);
    }

    [Fact]
    public void ThePartsOfOneRagdollDoNotPushEachOtherApart()
    {
        // In zero gravity a limp ragdoll made in the bind pose, where its capsules overlap at the joints, does not move: the joints and the parent-child pairs do not collide.
        Physics.Gravity = Vector3.Zero;
        Entity person = Person(new Ragdoll { Mode = RagdollMode.Simulated }, new Double3(0, 5, 0));
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        Run(1);

        Double3 head = PartPosition(person, "Head");
        Double3 pelvis = PartPosition(person, "Pelvis");
        Assert.InRange(Vector3.Distance((Vector3)(head - pelvis), new Vector3(0, 1.575f - 0.975f, 0)), 0, 0.03f);
        Assert.InRange(Vector3.Distance((Vector3)(PartPosition(person, "Forearm.L") - pelvis), new Vector3(0.65f, 1.35f - 0.975f, 0)), 0, 0.03f);
    }

    [Fact]
    public void ASimulatedRagdollStartsWithTheSpeedsOfTheLastTwoAnimationPoses()
    {
        Physics.Gravity = Vector3.Zero;
        Entity person = Person(new Ragdoll(), new Double3(0, 5, 0));
        float dt = 1f / 64;
        Physics.SetRagdollAnimationPose(person, BindPose(), dt);
        Physics.SetRagdollAnimationPose(person, BindPose(new Vector3(2 * dt, 0, 0)), dt); // 2 m/s along X
        Ecs.Set(person, new Ragdoll { Mode = RagdollMode.Simulated });
        Physics.Update(Step);

        Assert.True(Physics.TryGetRagdollPart(person, "Head", out _, out _, out Vector3 velocity));
        Assert.InRange(velocity.X, 1.7f, 2.1f);
        Assert.InRange(Math.Abs(velocity.Y) + Math.Abs(velocity.Z), 0, 0.2f);
    }

    [Fact]
    public void ThePoseTheSkinTakesIsTheModelsOwnWhereverTheEntityIsAndHowItIsTurnedAndScaled()
    {
        Physics.Gravity = Vector3.Zero;
        Quaternion turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1.2f);
        Physics.Assets = new FakeAssets(Person());
        Entity person = Spawn(new Double3(4, 7, -3), turn, new Vector3(1.5f));
        Ecs.Set(person, new Ragdoll { Mode = RagdollMode.Simulated });
        Physics.SyncComponents();
        Ecs.Progress(Step);
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        Run(0.5);

        var pose = new List<RagdollJointPose>();
        Assert.True(Physics.TryGetRagdollPose(person, pose, out _));
        for (int i = 0; i < pose.Count; i++)
        {
            Assert.InRange(Vector3.Distance(pose[i].Position, s_bones[i].Start), 0, 0.03f); // joint i is where the bind pose has it, in the model's own space
        }

        Assert.InRange(Vector3.Distance((Vector3)(PartPosition(person, "Forearm.L") - PartPosition(person, "Pelvis")), Vector3.Transform(new Vector3(0.65f, 0.375f, 0) * 1.5f, turn)), 0, 0.06f);
    }

    [Fact]
    public void PoweredHoldsThePoseOfTheAnimationWhereASimulatedOneCollapsesAndStrengthIsWhatHoldsIt()
    {
        float Hand(RagdollMode mode, float strength)
        {
            using var world = new World();
            using var physics = new PhysicsWorld(world, new PhysicsOptions { ThreadCount = 1, StepRate = 64, TempBufferBytes = 4 * 1024 * 1024, MaxBodies = 2048 });
            physics.Assets = new FakeAssets(Person());
            Entity ground = world.CreateEntity();
            world.Set(ground, new Transform(new Double3(0, -1, 0), Quaternion.Identity, Vector3.One));
            physics.AddBody(ground, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(100, 1, 100)), Motion = MotionKind.Static });
            Entity person = world.CreateEntity();
            world.Set(person, new Transform(new Double3(0, 0.02, 0), Quaternion.Identity, Vector3.One));
            world.Set(person, new Ragdoll { Mode = mode, Strength = strength });
            physics.SyncComponents();
            for (int i = 0; i < 4 * 64; i++)
            {
                physics.SetRagdollAnimationPose(person, BindPose(), Step); // the animation holds the T pose
                physics.Update(Step);
                world.Progress(Step);
            }

            Assert.True(physics.TryGetRagdollPart(person, "Forearm.L", out Double3 hand, out _, out _));
            return (float)hand.Y;
        }

        float limp = Hand(RagdollMode.Simulated, 0);
        float powered = Hand(RagdollMode.Powered, 1.5f);
        float weak = Hand(RagdollMode.Powered, 0.02f);

        Assert.InRange(limp, 0, 0.5f); // the arms fell to the floor
        Assert.InRange(powered, 1.0f, 1.8f); // and held out
        Assert.True(weak < powered - 0.2f, $"a weak ragdoll ({weak}) sags more than a strong one ({powered})");
    }

    [Fact]
    public void TheSkinsWeightGoesUpMonotonicallyOverTheBlendTimeAndBackDownAndTheBodiesGoWithIt()
    {
        Entity person = Person(new Ragdoll { BlendTime = 0.5f }, new Double3(0, 5, 0));
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        Ecs.Set(person, new Ragdoll { BlendTime = 0.5f, Mode = RagdollMode.Simulated });

        var up = new List<float>();
        for (int i = 0; i < 40; i++)
        {
            Run(Step);
            up.Add(Physics.RagdollWeight(person));
        }

        Assert.Equal(up.Order(), up);
        Assert.InRange(up[15], 0.4f, 0.6f); // 16 frames of 1/64 s of 0.5 s
        Assert.Equal(1f, up[^1]);

        Ecs.Set(person, new Ragdoll { BlendTime = 0.5f, Mode = RagdollMode.Off });
        var down = new List<float>();
        for (int i = 0; i < 40; i++)
        {
            Run(Step);
            down.Add(Physics.RagdollWeight(person));
        }

        Assert.Equal(down.OrderDescending(), down);
        Assert.Equal(0f, down[^1]);
        Assert.Equal(0, Physics.RagdollBodyCount); // no hitboxes: no bodies
        Assert.True(Physics.HasRagdoll(person));

        // Back to simulated again: the bodies are made again.
        Ecs.Set(person, new Ragdoll { Mode = RagdollMode.Simulated });
        Run(Step);
        Assert.Equal(11, Physics.RagdollBodyCount);
    }

    [Fact]
    public void WithHitboxesTheBodiesStayAsKinematicOnesWhenTheRagdollGoesBackToOff()
    {
        Entity person = Person(new Ragdoll { Hitboxes = true, BlendTime = 0.1f }, new Double3(0, 5, 0));
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        Ecs.Set(person, new Ragdoll { Hitboxes = true, BlendTime = 0.1f, Mode = RagdollMode.Simulated });
        Run(0.5);
        Ecs.Set(person, new Ragdoll { Hitboxes = true, BlendTime = 0.1f });
        Run(0.5);

        Assert.Equal(11, Physics.RagdollBodyCount);
        Assert.Equal(0f, Physics.RagdollWeight(person));
        Assert.False(Physics.ApplyRagdollImpulse(person, "Head", Vector3.UnitX)); // a kinematic part is not pushed
    }

    [Fact]
    public void ImpulsesPushThePartTheyAreGivenToAndAnUnknownJointIsNone()
    {
        Physics.Gravity = Vector3.Zero;
        Entity person = Person(new Ragdoll { Mode = RagdollMode.Simulated }, new Double3(0, 5, 0));
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        Run(Step);

        Assert.False(Physics.ApplyRagdollImpulse(person, "Tail", Vector3.UnitX));
        Assert.True(Physics.ApplyRagdollImpulse(person, "Forearm.L", new Vector3(0, 0, 10), new Double3(0.8, 5.375, 0)));
        Run(Step);

        Assert.True(Physics.TryGetRagdollPart(person, "Forearm.L", out _, out _, out Vector3 hand));
        Assert.True(Physics.TryGetRagdollPart(person, "Shin.R", out _, out _, out Vector3 foot));
        Assert.True(hand.Z > 1f && hand.Length() > foot.Length() * 3, $"the hand ({hand}) moves most, the foot ({foot}) hardly");
        ScriptTable table = Assert.IsAssignableFrom<ScriptTable>(Physics.GetRagdollPart(person, "Forearm.L"));
        Assert.NotNull(table);
        Assert.Null(Physics.GetRagdollPart(person, "Tail"));
    }

    [Fact]
    public void TheEventsOfAPartAreTheRagdollsAndTheLayerIsTheComponents()
    {
        Entity person = Person(new Ragdoll { Mode = RagdollMode.Simulated, Layer = 3 }, new Double3(0, 0.02, 0), ground: true);
        Physics.EventInterest = entity => entity == person;
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        Run(2);

        var collided = new List<(Entity, Entity)>();
        Physics.Collided.Connect((a, b, _) => collided.Add((a, b)));
        Double3 spine = PartPosition(person, "Spine");
        Entity ball = AddBall(spine + new Vector3(0, 2, 0), 0.2f, events: true);
        Run(1.5);

        Assert.Contains(collided, pair => pair == (person, ball) || pair == (ball, person));

        // The parts are in layer 3 and the rest of the world is not.
        Double3 forearm = PartPosition(person, "Forearm.L");
        Assert.Contains(Physics.RaycastAll(forearm + new Vector3(0, 3, 0), -Vector3.UnitY, 10, new QueryOptions(Mask: 1u << 3)), h => h.Entity == person);
        Assert.DoesNotContain(Physics.RaycastAll(forearm + new Vector3(0, 3, 0), -Vector3.UnitY, 10, new QueryOptions(Mask: 1u << 4)), h => h.Entity == person);
    }

    [Fact]
    public void ARagdollLeavesAZoneWithItsLastPart()
    {
        // The hitboxes follow the pose exactly; the zone is a box of 10 m whose top is at y 0.
        Entity zone = Spawn(new Double3(0, -5, 0));
        Physics.AddBody(zone, new BodyDesc { Shape = PhysicsShape.Box(new Vector3(5)), Motion = MotionKind.Static, IsSensor = true });
        var log = new List<string>();
        Physics.SensorEntered.Connect((sensor, other) => log.Add("in"));
        Physics.SensorExited.Connect((sensor, other) => log.Add("out"));
        Entity person = Person(new Ragdoll { Hitboxes = true }, new Double3(0, 0, 0));

        void MoveTo(float y)
        {
            Physics.SetRagdollAnimationPose(person, BindPose(new Vector3(0, y, 0)), Step);
            Run(3 * Step);
        }

        MoveTo(3);
        Assert.Empty(log);
        MoveTo(-2); // all of it
        Assert.Equal(["in"], log);
        MoveTo(-1); // the head, the spine and the arms are out, the legs are in
        Assert.Equal(["in"], log);
        MoveTo(3);
        Assert.Equal(["in", "out"], log);

        // The bodies go while they are in it: one end, and none is left over for the next time.
        MoveTo(-2);
        Ecs.Remove<Ragdoll>(person);
        Run(2 * Step);
        Assert.Equal(["in", "out", "in", "out"], log);
    }

    [Theory]
    [InlineData(RagdollMode.Powered, false)]
    [InlineData(RagdollMode.Off, true)]
    public void AFrameWithARagdollMakesNoGarbage(RagdollMode mode, bool hitboxes)
    {
        Entity person = Person(new Ragdoll { Mode = mode, Hitboxes = hitboxes }, new Double3(0, 0.02, 0), ground: true);
        Matrix4x4[] pose = BindPose();
        long before = 0;
        for (int i = 0; i < 100; i++)
        {
            before = i == 50 ? GC.GetAllocatedBytesForCurrentThread() : before;
            Physics.SetRagdollAnimationPose(person, pose, Step);
            Physics.Update(Step);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void AnInterestInContactsThatComesLaterReachesTheParts()
    {
        Entity person = Person(new Ragdoll { Mode = RagdollMode.Simulated }, new Double3(0, 0.02, 0), ground: true);
        Physics.SetRagdollAnimationPose(person, BindPose(), Step);
        Run(2);
        var collided = new List<(Entity, Entity)>();
        Physics.Collided.Connect((a, b, _) => collided.Add((a, b)));

        Physics.EventInterest = entity => entity == person;
        Physics.RefreshEvents(person); // what a behaviour with a collision callback does when it is added
        Entity ball = AddBall(PartPosition(person, "Spine") + new Vector3(0, 2, 0), 0.2f);
        Run(1.5);

        Assert.Contains(collided, pair => pair == (person, ball) || pair == (ball, person));
    }

    [Fact]
    public void RemovingTheComponentOrDestroyingTheEntityTakesTheBodiesAndAWorldWithRagdollsCanBeDisposed()
    {
        Entity first = Person(new Ragdoll { Mode = RagdollMode.Simulated }, new Double3(0, 5, 0));
        Entity second = Spawn(new Double3(5, 5, 0));
        Ecs.Set(second, new Ragdoll { Mode = RagdollMode.Simulated });
        Physics.SyncComponents();
        Run(Step);
        Assert.Equal(22, Physics.RagdollBodyCount);

        Ecs.Remove<Ragdoll>(first);
        Physics.SyncComponents();
        Assert.Equal(11, Physics.RagdollBodyCount);
        Assert.False(Physics.HasRagdoll(first));

        Ecs.Destroy(second);
        Physics.SyncComponents();
        Run(Step);
        Assert.Equal(0, Physics.RagdollBodyCount);

        Entity third = Spawn(new Double3(9, 5, 0));
        Ecs.Set(third, new Ragdoll { Mode = RagdollMode.Simulated });
        Physics.SyncComponents();
        Run(Step);
        Assert.Equal(11, Physics.RagdollBodyCount); // the fixture disposes the world with it
    }

    [Fact]
    public void TheModeAsAScriptNamesItAndAWrongOneIsAnError()
    {
        Entity person = Person(new Ragdoll(), new Double3(0, 5, 0));

        Physics.SetRagdoll(person, "powered");
        Assert.Equal(RagdollMode.Powered, Ecs.Get<Ragdoll>(person).Mode);
        Physics.SetRagdoll(person, "off");
        Assert.Equal(RagdollMode.Off, Ecs.Get<Ragdoll>(person).Mode);
        Assert.Throws<ValueException>(() => Physics.SetRagdoll(person, "limp"));
        Entity bare = Spawn(new Double3(0, 0, 0));
        Physics.SetRagdoll(bare, "simulated");
        Assert.Equal(RagdollMode.Simulated, Ecs.Get<Ragdoll>(bare).Mode); // the component is added
    }
}
