using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Physics.Tests;

/// <summary>The <see cref="Joint"/> component: what each kind holds, limits and motors, breaking, the connected entity coming and going, and the constraints leaving with their bodies.</summary>
public sealed class JointTests : PhysicsFixture
{
    private Entity Frame(Double3 position, Vector3? size = null)
    {
        Entity frame = Spawn(position);
        Ecs.Set(frame, new Collider { Size = size ?? new Vector3(0.2f, 3, 0.2f) });
        return frame;
    }

    private Entity Body(Double3 position, Vector3 size, float mass = 0, Rigidbody? body = null)
    {
        Entity entity = Spawn(position);
        Ecs.Set(entity, new Collider { Size = size });
        Rigidbody rigidbody = body ?? new Rigidbody { LinearDamping = 0.05f, AngularDamping = 0.05f };
        rigidbody.Mass = mass;
        Ecs.Set(entity, rigidbody);
        return entity;
    }

    // A door 1 by 2 by 0.1 whose hinge edge is at the origin (it is centered 0.5 along X), on a frame post at the hinge unless `connect` is false.
    private (Entity Door, Entity Frame) Door(Joint joint, bool connect = true)
    {
        Entity frame = Frame(new Double3(0, 1, 0));
        Entity door = Body(new Double3(0.5, 1, 0), new Vector3(1, 2, 0.1f), 20);
        joint.Kind = JointKind.Hinge;
        joint.Anchor = new Vector3(-0.5f, 0, 0);
        joint.Axis = Vector3.UnitY;
        joint.Connected = connect ? frame : default;
        Ecs.Set(door, joint);
        return (door, frame);
    }

    private JointState StateOf(Entity entity)
    {
        Assert.True(Physics.TryGetJointState(entity, out JointState state));
        return state;
    }

    private void Push(Entity door, float torque, double seconds)
    {
        for (double t = 0; t < seconds - 1e-9; t += Step)
        {
            Physics.AddTorque(door, new Vector3(0, torque, 0));
            Run(Step);
        }
    }

    [Fact]
    public void AJointWhoseNumbersAreNotFiniteIsNotMadeOrKeepsWhatItHad()
    {
        (Entity door, _) = Door(new Joint { LowerLimit = float.NaN, UpperLimit = 90 });
        Run(0.1);
        Assert.Equal(0, Physics.JointCount);

        Joint joint = Ecs.Get<Joint>(door);
        joint.LowerLimit = 0;
        Ecs.Set(door, joint);
        Run(0.1);
        Assert.Equal(1, Physics.JointCount);

        joint.UpperLimit = float.NaN;
        Ecs.Set(door, joint);
        Run(0.5);
        Assert.Equal(1, Physics.JointCount);
        Assert.InRange(StateOf(door).Value, -2, 92);
    }

    [Fact]
    public void ADoorWithLimitsFromZeroToNinetyDegreesStaysWithinThemWhicheverWayItIsPushed()
    {
        (Entity door, _) = Door(new Joint { LowerLimit = 0, UpperLimit = 90 });
        Physics.SyncComponents();

        double widest = double.MinValue;
        double narrowest = double.MaxValue;
        for (int i = 0; i < 200; i++)
        {
            Physics.AddTorque(door, new Vector3(0, 40, 0));
            Run(Step);
            widest = Math.Max(widest, StateOf(door).Value);
        }

        for (int i = 0; i < 300; i++)
        {
            Physics.AddTorque(door, new Vector3(0, -40, 0));
            Run(Step);
            narrowest = Math.Min(narrowest, StateOf(door).Value);
            widest = Math.Max(widest, StateOf(door).Value);
        }

        Assert.InRange(widest, 85, 93); // a hard limit catches the door within a step's turn
        Assert.InRange(narrowest, -4, 3);
    }

    [Fact]
    public void AMotorTurnsTheDoorToFortyFiveDegreesAndHoldsIt()
    {
        (Entity door, _) = Door(new Joint { MotorMode = JointMotorMode.Position, MotorTarget = 45, MotorFrequency = 3, MotorDamping = 1 });

        Run(4);

        JointState state = StateOf(door);
        Assert.Equal(45f, state.Value, 1f);
        Assert.InRange(Math.Abs(state.Velocity), 0, 2);

        // A speed motor, changed in place on the component: the door turns at 30 degrees a second.
        Joint joint = Ecs.Get<Joint>(door);
        joint.MotorMode = JointMotorMode.Velocity;
        joint.MotorTarget = -30;
        Ecs.Set(door, joint);
        Run(1);
        Assert.Equal(-30f, StateOf(door).Velocity, 2f);
        Assert.Equal(1, Physics.JointCount); // changed in place: the same constraint
    }

    [Fact]
    public void AChainOfTenPointJointsHangsAndKeepsItsLength()
    {
        Entity previous = default;
        var links = new List<Entity>();
        for (int i = 0; i < 10; i++)
        {
            Entity link = Body(new Double3(0, 9.5 - i, 0), new Vector3(0.1f, 0.9f, 0.1f), 1);
            Ecs.Set(link, new Joint { Kind = JointKind.Point, Anchor = new Vector3(0, 0.5f, 0), Connected = previous });
            links.Add(link);
            previous = link;
        }

        Run(6);

        Assert.Equal(10, Physics.JointCount);
        // The top of the first link is the pinned point (0, 10, 0); the last link's top is nine links of one meter below it.
        for (int i = 0; i < 10; i++)
        {
            Double3 top = WorldOf(links[i]).Position + new Double3(0, 0.5, 0);
            Assert.InRange(top.Y, 10 - i - 0.35, 10 - i + 0.05);
            Assert.InRange(top.X, -0.3, 0.3);
        }

        Assert.Equal(1, WorldOf(links[0]).Position.X + 1, 0.1);
    }

    [Fact]
    public void AJointThatCarriesMoreThanItsBreakForceBreaksOnceAndSaysSoAndResettingBrokenJoinsAgain()
    {
        Entity weight = Body(new Double3(0, 4, 0), new Vector3(0.5f), 50);
        Ecs.Set(weight, new Joint { Kind = JointKind.Point, Anchor = new Vector3(0, 0.25f, 0), BreakForce = 300 }); // the weight pulls with 490 N
        var broken = new List<Entity>();
        _ = Physics.JointBroken.Connect(broken.Add);

        Run(2);

        Assert.Equal([weight], broken);
        Assert.True(Ecs.Get<Joint>(weight).Broken);
        Assert.True(WorldOf(weight).Position.Y < 0, "it fell");
        Run(1);
        Assert.Single(broken); // once

        Joint joint = Ecs.Get<Joint>(weight);
        joint.Broken = false;
        joint.BreakForce = 0;
        Ecs.Set(weight, joint);
        Physics.SyncComponents();
        Run(4);

        Assert.Single(broken);
        Assert.InRange(WorldOf(weight).Position.Y, 3.0, 4.1); // pulled back up to its anchor and hanging again
        Assert.InRange(StateOf(weight).Force, 400, 600);
    }

    [Fact]
    public void AJointBelowItsBreakForceHolds()
    {
        Entity weight = Body(new Double3(0, 4, 0), new Vector3(0.5f), 50);
        Ecs.Set(weight, new Joint { Kind = JointKind.Point, Anchor = new Vector3(0, 0.25f, 0), BreakForce = 700, BreakTorque = 700 });
        int count = 0;
        _ = Physics.JointBroken.Connect(_ => count++);

        Run(3);

        Assert.Equal(0, count);
        Assert.False(Ecs.Get<Joint>(weight).Broken);
        Assert.InRange(StateOf(weight).Force, 450, 520);
        Assert.InRange(WorldOf(weight).Position.Y, 3.5, 4.1);
    }

    [Fact]
    public void ADisabledJointHoldsNothing()
    {
        Entity weight = Body(new Double3(0, 4, 0), new Vector3(0.5f), 50);
        Ecs.Set(weight, new Joint { Kind = JointKind.Point, Anchor = new Vector3(0, 0.25f, 0), Disabled = true });

        Run(1.5);

        Assert.True(WorldOf(weight).Position.Y < 1);
        Joint joint = Ecs.Get<Joint>(weight);
        joint.Disabled = false;
        Ecs.Set(weight, joint);
        Physics.SyncComponents();
        Assert.Equal(1, Physics.JointCount);
    }

    [Fact]
    public void ConnectedBodiesDoNotCollideUnlessAskedTo()
    {
        foreach (bool collide in new[] { false, true })
        {
            using var ecs = new World();
            using var physics = new PhysicsWorld(ecs, new PhysicsOptions { ThreadCount = 1, StepRate = 64, TempBufferBytes = 4 * 1024 * 1024, MaxBodies = 256 });
            physics.EventInterest = _ => true;
            Entity ground = ecs.CreateEntity();
            ecs.Set(ground, new Transform(new Double3(0, -1, 0), Quaternion.Identity, Vector3.One));
            ecs.Set(ground, new Collider { Size = new Vector3(50, 2, 50) });
            Entity Box(double y)
            {
                Entity box = ecs.CreateEntity();
                ecs.Set(box, new Transform(new Double3(0, y, 0), Quaternion.Identity, Vector3.One));
                ecs.Set(box, new Collider { Size = Vector3.One });
                ecs.Set(box, new Rigidbody { LinearDamping = 0.05f });
                return box;
            }

            Entity lower = Box(0.5);
            Entity upper = Box(1.5);
            ecs.Set(upper, new Joint { Kind = JointKind.Point, Anchor = new Vector3(0, -0.5f, 0), Connected = lower, CollideConnected = collide });
            int contacts = 0;
            _ = physics.ContactBegan.Connect((a, b, _, _) => contacts += (a == lower && b == upper) || (a == upper && b == lower) ? 1 : 0);

            for (int i = 0; i < 128; i++)
            {
                physics.Update(Step);
                ecs.Progress(Step);
            }

            if (collide)
            {
                Assert.True(contacts > 0, "they collide");
            }
            else
            {
                Assert.Equal(0, contacts);
            }
        }
    }

    [Fact]
    public void AJointWhoseConnectedEntityHasNoBodyIsMadeWhenItGetsOne()
    {
        Entity post = Spawn(new Double3(0, 1, 0));
        (Entity door, _) = Door(new Joint(), connect: false);
        Joint joint = Ecs.Get<Joint>(door);
        joint.Connected = post;
        Ecs.Set(door, joint);

        var warnings = new List<string>();
        var sink = new WarningSink(warnings);
        Weft.Core.Logging.Log.AddSink(sink);
        try
        {
            Run(0.5);
            Run(0.5);
        }
        finally
        {
            Weft.Core.Logging.Log.RemoveSink(sink);
        }

        Assert.Equal(0, Physics.JointCount);
        Assert.False(Physics.TryGetJointState(door, out _));
        Assert.Single(warnings.FindAll(w => w.Contains("has no body", StringComparison.Ordinal)));

        Ecs.Set(post, new Collider { Size = new Vector3(0.2f, 3, 0.2f) });
        Physics.SyncComponents();

        Assert.Equal(1, Physics.JointCount);
        Assert.True(Physics.TryGetJointState(door, out _));
    }

    // The log is the whole process's: only the warnings of this test's thread count (another test, in parallel, may warn about an entity of its own world with the same id).
    private sealed class WarningSink(List<string> into) : Weft.Core.Logging.ILogSink
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;

        public void Write(in Weft.Core.Logging.LogEntry entry)
        {
            if (entry.Level == Weft.Core.Logging.LogLevel.Warning && Environment.CurrentManagedThreadId == _thread)
            {
                into.Add(entry.Message);
            }
        }
    }

    [Fact]
    public void RemovingEitherBodyRemovesTheConstraintAndItComesBackWithTheBody()
    {
        int before = Physics.ConstraintCount;
        (Entity door, Entity frame) = Door(new Joint());
        Physics.SyncComponents();
        Assert.Equal(before + 1, Physics.ConstraintCount);

        // The connected body goes.
        Ecs.Remove<Collider>(frame);
        Physics.SyncComponents();
        Assert.Equal(before, Physics.ConstraintCount);
        Assert.Equal(0, Physics.JointCount);

        Ecs.Set(frame, new Collider { Size = new Vector3(0.2f, 3, 0.2f) });
        Physics.SyncComponents();
        Assert.Equal(before + 1, Physics.ConstraintCount);

        // The joint's own body goes.
        Ecs.Remove<Rigidbody>(door);
        Physics.SyncComponents();
        Assert.Equal(2, Physics.AuthoredBodyCount); // the door is a static collider now, next to the frame
        Ecs.Remove<Collider>(door);
        Physics.SyncComponents();
        Assert.Equal(before, Physics.ConstraintCount);

        // The component goes.
        Ecs.Set(door, new Collider { Size = new Vector3(1, 2, 0.1f) });
        Ecs.Set(door, new Rigidbody { Mass = 5 });
        Physics.SyncComponents();
        Assert.Equal(before + 1, Physics.ConstraintCount);
        Ecs.Remove<Joint>(door);
        Physics.SyncComponents();
        Assert.Equal(before, Physics.ConstraintCount);

        // An entity that is destroyed takes its joint with it.
        Ecs.Set(door, Joint.Default with { Connected = frame });
        Physics.SyncComponents();
        Assert.Equal(before + 1, Physics.ConstraintCount);
        Ecs.Destroy(frame);
        Physics.SyncComponents();
        Assert.Equal(before, Physics.ConstraintCount);
    }

    [Fact]
    public void AChangeOfTheAnchorMakesTheJointAgainAndAChangeOfTheLimitDoesNot()
    {
        (Entity door, _) = Door(new Joint { LowerLimit = -30, UpperLimit = 30 });
        Physics.SyncComponents();
        Push(door, 300, 1);
        Assert.InRange(StateOf(door).Value, 25, 31);

        Joint joint = Ecs.Get<Joint>(door);
        joint.UpperLimit = 60;
        Ecs.Set(door, joint);
        Push(door, 300, 1);
        Assert.InRange(StateOf(door).Value, 55, 61); // the same reference: the angle did not start again from 0

        joint.Anchor = new Vector3(-0.4f, 0, 0);
        Ecs.Set(door, joint);
        Physics.SyncComponents();
        Assert.Equal(1, Physics.JointCount);
        Assert.InRange(StateOf(door).Value, -1, 1); // made again: its rest is the pose it is in
    }

    [Fact]
    public void ASliderAndADistanceJointAndAJointOnAChildEntityWork()
    {
        Entity rail = Frame(new Double3(0, 5, 0), new Vector3(10, 0.1f, 0.1f));
        Entity cart = Body(new Double3(0, 5, 0), new Vector3(0.5f), 5);
        Entity mount = Spawn(new Double3(0, 0, 0), parent: cart); // a joint can be on a child of the body: one body, as many joints as children
        Ecs.Set(mount, new Joint { Kind = JointKind.Slider, Axis = Vector3.UnitX, Connected = rail, LowerLimit = -1, UpperLimit = 2 });
        Physics.SyncComponents();
        for (int i = 0; i < 128; i++)
        {
            Physics.AddForce(cart, new Vector3(200, 0, 0));
            Run(Step);
        }

        JointState slider = StateOf(mount);
        Assert.InRange(slider.Value, 1.9, 2.05);
        Assert.InRange(WorldOf(cart).Position.Y, 4.97, 5.03);

        Entity rope = Body(new Double3(3, 10, 0), new Vector3(0.3f), 1);
        Ecs.Set(rope, new Joint { Kind = JointKind.Distance, Anchor = Vector3.Zero, UpperLimit = 3, ManualConnectedAnchor = true, ConnectedAnchor = new Vector3(3, 12, 0) }); // from a point of the world 2 m above it
        Physics.SyncComponents();
        Run(3);
        Assert.InRange(StateOf(rope).Value, 2.9, 3.1); // the rope is taut: it fell a meter and hangs
        Assert.InRange((WorldOf(rope).Position - new Double3(3, 12, 0)).Length(), 0, 3.1);
    }

    [Fact]
    public void TheSameSimulationTwiceGivesTheSameBitsAndTheStateIsSavedWithTheScene()
    {
        Double3[] Simulate(out string scene)
        {
            using var ecs = new World();
            using var physics = new PhysicsWorld(ecs, new PhysicsOptions { ThreadCount = 1, StepRate = 64, TempBufferBytes = 4 * 1024 * 1024, MaxBodies = 256 });
            Entity previous = default;
            var links = new List<Entity>();
            for (int i = 0; i < 6; i++)
            {
                Entity link = ecs.CreateEntity("link" + i);
                ecs.Set(link, new Transform(new Double3(i * 0.9, 5, 0), Quaternion.Identity, Vector3.One));
                ecs.Set(link, new Collider { Size = new Vector3(0.8f, 0.2f, 0.2f) });
                ecs.Set(link, new Rigidbody { LinearDamping = 0.05f, AngularDamping = 0.05f });
                ecs.Set(link, new Joint { Kind = i % 2 == 0 ? JointKind.Hinge : JointKind.Point, Axis = Vector3.UnitZ, Anchor = new Vector3(-0.45f, 0, 0), Connected = previous, UpperLimit = 80, LowerLimit = -80 });
                links.Add(link);
                previous = link;
            }

            for (int i = 0; i < 200; i++)
            {
                physics.Update(Step);
                ecs.Progress(Step);
            }

            scene = ecs.SaveScene();
            return [.. links.ConvertAll(l => ecs.Get<WorldTransform>(l).Position)];
        }

        Double3[] first = Simulate(out string scene);
        Double3[] second = Simulate(out _);

        for (int i = 0; i < first.Length; i++)
        {
            Assert.Equal(BitConverter.DoubleToInt64Bits(first[i].X), BitConverter.DoubleToInt64Bits(second[i].X));
            Assert.Equal(BitConverter.DoubleToInt64Bits(first[i].Y), BitConverter.DoubleToInt64Bits(second[i].Y));
            Assert.Equal(BitConverter.DoubleToInt64Bits(first[i].Z), BitConverter.DoubleToInt64Bits(second[i].Z));
        }

        using var other = new World();
        _ = other.LoadScene(scene);
        Entity link1 = other.Lookup("link1");
        Joint loaded = other.Get<Joint>(link1);
        Assert.Equal(JointKind.Point, loaded.Kind);
        Assert.Equal(other.Lookup("link0"), loaded.Connected); // the reference is an entity of the scene
        Assert.Equal(80f, loaded.UpperLimit);
    }

    [Fact]
    public void TheDebugDrawShowsJointsWhenConstraintsAreOn()
    {
        _ = Door(new Joint { LowerLimit = 0, UpperLimit = 90 });
        Physics.SyncComponents();
        var withJoints = new DebugDraw();
        var without = new DebugDraw();

        Physics.DrawDebug(withJoints, new PhysicsDebugOptions { Shapes = false, Constraints = true, ConstraintLimits = true });
        Physics.DrawDebug(without, new PhysicsDebugOptions { Shapes = false, Constraints = false });

        Assert.True(withJoints.LineCount + withJoints.TriangleCount > 0);
        Assert.Equal(0, without.LineCount + without.TriangleCount);
    }

    [Fact]
    public void AJointAndABodyOnAnAnchoredChildAreWhereItHangs()
    {
        // The mount is a metre above the body's middle, by its anchor: the ball hangs from there.
        Entity rail = Frame(new Double3(0, 6, 0), new Vector3(0.1f, 0.1f, 0.1f));
        Entity cart = Body(new Double3(0, 5, 0), new Vector3(0.5f), 5);
        Entity mount = Spawn(Double3.Zero, parent: cart);
        Ecs.Set(mount, ParentAnchor.From(new Trs(new Double3(0, 1, 0), Quaternion.Identity, Vector3.One)));
        Ecs.Set(mount, new Joint { Kind = JointKind.Point, Connected = rail, ManualConnectedAnchor = true });
        Run(1);
        Assert.InRange((WorldOf(mount).Position - new Double3(0, 6, 0)).Length(), 0, 0.02);
        Assert.InRange((WorldOf(cart).Position - new Double3(0, 5, 0)).Length(), 0, 0.02); // held at its top, it does not move

        // A body falls in the world, whatever place of its parent it hangs from.
        Entity holder = Spawn(new Double3(10, 0, 0));
        Entity ball = Spawn(new Double3(0, 10, 0), parent: holder);
        Ecs.Set(ball, ParentAnchor.From(new Trs(new Double3(0, 0, 3), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1), new Vector3(2))));
        Physics.AddBody(ball, new BodyDesc { Shape = PhysicsShape.Sphere(0.5f) });
        Run(0.5);
        Double3 at = WorldOf(ball).Position;
        Assert.InRange(Math.Abs(at.X - 10) + Math.Abs(at.Z - 3), 0, 1e-3);
        Assert.InRange(at.Y, 18, 19.5); // it began at 20
    }
}
