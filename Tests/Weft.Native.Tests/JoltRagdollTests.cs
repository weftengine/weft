using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Native.Jolt;
using Xunit;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Native.Tests;

/// <summary>The ragdolls of our C API (<c>aj_ragdoll_*</c>): a tree of capsules held by swing-twist joints that falls and comes to rest, keeps its joints within their limits, does not collide with its own neighbours, and can be powered or moved as hitboxes.</summary>
public unsafe partial class JoltSmokeTests
{
    // A person standing, facing +Z, 1.75 m tall, in 11 parts. The parts are in the order a parent comes before its children.
    private const int Pelvis = 0;
    private const int Spine = 1;
    private const int Head = 2;
    private const int UpperArmLeft = 3;
    private const int UpperArmRight = 4;
    private const int ForearmLeft = 5;
    private const int ForearmRight = 6;
    private const int ThighLeft = 7;
    private const int ThighRight = 8;
    private const int ShinLeft = 9;
    private const int ShinRight = 10;

    private static readonly int[] s_parents = [-1, Pelvis, Spine, Spine, Spine, UpperArmLeft, UpperArmRight, Pelvis, Pelvis, ThighLeft, ThighRight];

    private static AjRVec3 Joint(int part, double lift) => part switch
    {
        Pelvis => At(0, 0.95 + lift, 0),
        Spine => At(0, 1.15 + lift, 0),
        Head => At(0, 1.5 + lift, 0),
        UpperArmLeft => At(0.2, 1.45 + lift, 0),
        UpperArmRight => At(-0.2, 1.45 + lift, 0),
        ForearmLeft => At(0.5, 1.45 + lift, 0),
        ForearmRight => At(-0.5, 1.45 + lift, 0),
        ThighLeft => At(0.07, 0.95 + lift, 0),
        ThighRight => At(-0.07, 0.95 + lift, 0),
        ShinLeft => At(0.07, 0.5 + lift, 0),
        _ => At(-0.07, 0.5 + lift, 0),
    };

    private static AjRVec3 End(int part, double lift) => part switch
    {
        Pelvis => Joint(Spine, lift),
        Spine => Joint(Head, lift),
        Head => At(0, 1.75 + lift, 0),
        UpperArmLeft => Joint(ForearmLeft, lift),
        UpperArmRight => Joint(ForearmRight, lift),
        ForearmLeft => At(0.78, 1.45 + lift, 0),
        ForearmRight => At(-0.78, 1.45 + lift, 0),
        ThighLeft => Joint(ShinLeft, lift),
        ThighRight => Joint(ShinRight, lift),
        ShinLeft => At(0.07, 0.08 + lift, 0),
        _ => At(-0.07, 0.08 + lift, 0),
    };

    private static readonly float[] s_radii = [0.12f, 0.14f, 0.1f, 0.05f, 0.05f, 0.04f, 0.04f, 0.08f, 0.08f, 0.06f, 0.06f];
    private static readonly float[] s_masses = [10, 15, 5, 2, 2, 1.5f, 1.5f, 7, 7, 4, 4];

    private static Vector3 Axis(AjRVec3 from, AjRVec3 to) => Vector3.Normalize(new Vector3((float)(to.X - from.X), (float)(to.Y - from.Y), (float)(to.Z - from.Z)));

    // The rotation that turns +Y (the axis of a capsule) to `direction`.
    private static Quaternion TurnYTo(Vector3 direction)
    {
        float dot = Vector3.Dot(Vector3.UnitY, direction);
        if (dot > 0.99999f)
        {
            return Quaternion.Identity;
        }

        if (dot < -0.99999f)
        {
            return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        }

        Vector3 axis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, direction));
        return Quaternion.CreateFromAxisAngle(axis, MathF.Acos(dot));
    }

    private static AjQuat Ajq(Quaternion q) => new() { X = q.X, Y = q.Y, Z = q.Z, W = q.W };

    private static AjVec3 Ajv(Vector3 v) => new() { X = v.X, Y = v.Y, Z = v.Z };

    private AjRagdoll* MakeRagdoll(double lift, bool kinematic = false, bool events = false, bool allowSleeping = true, float swing = 1.2f, float twist = 0.6f)
    {
        var parts = new AjRagdollPartDesc[11];
        for (int i = 0; i < parts.Length; i++)
        {
            AjRVec3 from = Joint(i, lift);
            AjRVec3 to = End(i, lift);
            Vector3 direction = Axis(from, to);
            float length = (float)Distance(from, to);
            float radius = s_radii[i];
            AjShape* shape = Own(JoltApi.ShapeCapsule(Math.Max((length * 0.5f) - radius, 0.01f), radius));
            Vector3 perpendicular = Vector3.Normalize(Vector3.Cross(direction, Vector3.UnitZ).LengthSquared() > 0.01f ? Vector3.Cross(direction, Vector3.UnitZ) : Vector3.UnitX);
            parts[i] = new AjRagdollPartDesc
            {
                Parent = s_parents[i],
                Shape = shape,
                Position = At((from.X + to.X) * 0.5, (from.Y + to.Y) * 0.5, (from.Z + to.Z) * 0.5),
                Rotation = Ajq(TurnYTo(direction)),
                Mass = s_masses[i],
                Anchor = from,
                TwistAxis = Ajv(direction),
                PlaneAxis = Ajv(perpendicular),
                TwistMin = -twist,
                TwistMax = twist,
                SwingNormal = swing,
                SwingPlane = swing,
                FrictionTorque = 0.5f,
            };
        }

        fixed (AjRagdollPartDesc* data = parts)
        {
            var desc = new AjRagdollDesc
            {
                Parts = data,
                PartCount = (uint)parts.Length,
                Layers = 1,
                Mask = (uint)JoltApi.LayerBits,
                UserData = 77,
                Friction = 0.6f,
                Restitution = 0,
                LinearDamping = 0.05f,
                AngularDamping = 0.1f,
                Events = events,
                AllowSleeping = allowSleeping,
                Kinematic = kinematic,
            };
            AjRagdoll* ragdoll = JoltApi.RagdollCreate(_world, &desc);
            Assert.True(ragdoll != null);
            return ragdoll;
        }
    }

    private static AjPartPose[] PoseOf(AjRagdoll* ragdoll)
    {
        var poses = new AjPartPose[JoltApi.RagdollPartCount(ragdoll)];
        fixed (AjPartPose* data = poses)
        {
            JoltApi.RagdollGetPose(ragdoll, data);
        }

        return poses;
    }

    [Fact]
    public void ARagdollIsMadeOutOfTheWorldAndGoesInAndOutOfIt()
    {
        AjRagdoll* ragdoll = MakeRagdoll(0);
        Assert.Equal(11u, JoltApi.RagdollPartCount(ragdoll));
        Assert.False(JoltApi.RagdollIsInWorld(ragdoll));
        Assert.Equal(0u, JoltApi.WorldGetActiveBodies(_world, null, 0));

        JoltApi.RagdollAdd(ragdoll, true);
        Assert.True(JoltApi.RagdollIsInWorld(ragdoll));
        Assert.True(JoltApi.RagdollIsActive(ragdoll));
        Assert.Equal(11u, JoltApi.WorldGetActiveBodies(_world, null, 0));
        for (uint i = 0; i < 11; i++)
        {
            Assert.NotEqual(NoBody, JoltApi.RagdollGetBody(ragdoll, i));
        }

        Assert.Equal(NoBody, JoltApi.RagdollGetBody(ragdoll, 11));

        JoltApi.RagdollRemove(ragdoll);
        Assert.False(JoltApi.RagdollIsInWorld(ragdoll));
        Assert.Equal(0u, JoltApi.WorldGetActiveBodies(_world, null, 0));

        JoltApi.RagdollAdd(ragdoll, false);
        Assert.False(JoltApi.RagdollIsActive(ragdoll)); // added asleep
        JoltApi.RagdollActivate(ragdoll);
        Assert.True(JoltApi.RagdollIsActive(ragdoll));
        JoltApi.RagdollDestroy(ragdoll);
        Assert.Equal(0u, JoltApi.WorldGetActiveBodies(_world, null, 0));
    }

    [Fact]
    public void ADescriptionThatIsNotATreeMakesNoRagdoll()
    {
        AjShape* shape = Own(JoltApi.ShapeCapsule(0.2f, 0.05f));
        AjRagdollPartDesc root = RootOnly(shape);
        AjRagdollPartDesc child = root;
        child.Parent = 1; // a part cannot hang from itself or from a later part
        var parts = new[] { root, child };
        fixed (AjRagdollPartDesc* data = parts)
        {
            var desc = new AjRagdollDesc { Parts = data, PartCount = 2, Layers = 1, Mask = (uint)JoltApi.LayerBits };
            Assert.True(JoltApi.RagdollCreate(_world, &desc) == null);
            desc.PartCount = 0;
            Assert.True(JoltApi.RagdollCreate(_world, &desc) == null);
            desc.PartCount = 1;
            parts[0].Shape = null;
            Assert.True(JoltApi.RagdollCreate(_world, &desc) == null);
        }
    }

    private static AjRagdollPartDesc RootOnly(AjShape* shape) => new()
    {
        Parent = -1,
        Shape = shape,
        Position = At(0, 1, 0),
        Rotation = new AjQuat { W = 1 },
        Mass = 5,
        Anchor = At(0, 1, 0),
        TwistAxis = new AjVec3 { X = 1 },
        PlaneAxis = new AjVec3 { Y = 1 },
        TwistMin = -0.5f,
        TwistMax = 0.5f,
        SwingNormal = 0.5f,
        SwingPlane = 0.5f,
    };

    [Fact]
    public void ARagdollDroppedFromTwoMetersLiesOnTheFloorAndComesToRest()
    {
        _ = AddGround();
        AjRagdoll* ragdoll = MakeRagdoll(2);
        JoltApi.RagdollAdd(ragdoll, true);

        Simulate(60 * 8);

        AjPartPose[] poses = PoseOf(ragdoll);
        for (int i = 0; i < poses.Length; i++)
        {
            Assert.True(poses[i].Position.Y > s_radii[i] - 0.03, $"part {i} is at {poses[i].Position.Y}, under the floor or in it");
            Assert.True(poses[i].Position.Y < 1.0, $"part {i} is at {poses[i].Position.Y}: the person did not fall");
            AjVec3 velocity = JoltApi.BodyGetLinearVelocity(_world, JoltApi.RagdollGetBody(ragdoll, (uint)i));
            Assert.True(Math.Abs(velocity.X) + Math.Abs(velocity.Y) + Math.Abs(velocity.Z) < 0.05f, $"part {i} still moves at {velocity.X} {velocity.Y} {velocity.Z}");
        }

        Assert.False(JoltApi.RagdollIsActive(ragdoll)); // it went to sleep
    }

    [Fact]
    public void TheJointsOfAFallingRagdollStayWithinTheirLimits()
    {
        _ = AddGround();
        const float Swing = 0.7f;
        const float Twist = 0.4f;
        AjRagdoll* ragdoll = MakeRagdoll(1.2, allowSleeping: false, swing: Swing, twist: Twist);
        JoltApi.RagdollAdd(ragdoll, true);
        // A push so that the joints are used.
        JoltApi.BodyAddImpulse(_world, JoltApi.RagdollGetBody(ragdoll, Head), new AjVec3 { X = 40, Z = 25 });
        JoltApi.BodyAddImpulse(_world, JoltApi.RagdollGetBody(ragdoll, ForearmLeft), new AjVec3 { Y = 30, Z = -20 });

        float worstTwist = 0;
        float worstSwing = 0;
        for (int step = 0; step < 60 * 4; step++)
        {
            Simulate(1);
            for (uint part = 1; part < 11; part++)
            {
                AjRagdollJointState state;
                Assert.True(JoltApi.RagdollGetJointState(ragdoll, part, &state));
                worstTwist = Math.Max(worstTwist, Math.Abs(state.Twist));
                worstSwing = Math.Max(worstSwing, Math.Max(Math.Abs(state.SwingNormal), Math.Abs(state.SwingPlane)));
            }
        }

        Assert.InRange(worstTwist, 0f, Twist + 0.25f);
        Assert.InRange(worstSwing, 0f, Swing + 0.25f);
        Assert.True(worstSwing > 0.3f, $"the joints swung only {worstSwing}: the test did not use them");

        AjRagdollJointState root;
        Assert.False(JoltApi.RagdollGetJointState(ragdoll, 0, &root)); // the root has no joint
        Assert.False(JoltApi.RagdollGetJointState(ragdoll, 99, &root));
    }

    [Fact]
    public void NoPartCollidesWithItsParentOrWithAPartItOverlaps()
    {
        _ = AddGround();
        AjRagdoll* ragdoll = MakeRagdoll(0.3, events: true, allowSleeping: false);
        JoltApi.RagdollAdd(ragdoll, true);
        var part = new Dictionary<uint, int>();
        for (int i = 0; i < 11; i++)
        {
            part[JoltApi.RagdollGetBody(ragdoll, (uint)i)] = i;
        }

        var between = new List<(int, int)>();
        var buffer = new AjEvent[64];
        for (int step = 0; step < 60 * 3; step++)
        {
            Simulate(1);
            fixed (AjEvent* events = buffer)
            {
                uint count = JoltApi.EventsTake(_world, events, (uint)buffer.Length);
                for (uint i = 0; i < count; i++)
                {
                    if (events[i].Kind == (int)AjEventKind.ContactAdded && part.TryGetValue(events[i].Body1, out int a) && part.TryGetValue(events[i].Body2, out int b))
                    {
                        between.Add((a, b));
                    }
                }
            }
        }

        foreach ((int a, int b) in between)
        {
            Assert.False(s_parents[a] == b || s_parents[b] == a, $"parts {a} and {b} are parent and child and collided");
        }

        // The two thighs overlap where they start at the hips: they are free of each other too.
        Assert.DoesNotContain((ThighLeft, ThighRight), between);
        Assert.DoesNotContain((ThighRight, ThighLeft), between);
    }

    [Fact]
    public void ARagdollsPartsReportTheUserDataOfTheRagdoll()
    {
        _ = AddGround();
        AjRagdoll* ragdoll = MakeRagdoll(0.05, events: true);
        JoltApi.RagdollAdd(ragdoll, true);

        var buffer = new AjEvent[256];
        bool seen = false;
        for (int step = 0; step < 90 && !seen; step++)
        {
            Simulate(1);
            fixed (AjEvent* events = buffer)
            {
                uint count = JoltApi.EventsTake(_world, events, (uint)buffer.Length);
                for (uint i = 0; i < count; i++)
                {
                    seen |= events[i].Kind == (int)AjEventKind.ContactAdded && (events[i].UserData1 == 77 || events[i].UserData2 == 77);
                }
            }
        }

        Assert.True(seen, "landing on the floor reported nothing for the ragdoll's user data");
    }

    [Fact]
    public void AnImpulseOnAHandMovesTheHandMost()
    {
        JoltApi.WorldSetGravity(_world, default);
        AjRagdoll* ragdoll = MakeRagdoll(0, allowSleeping: false);
        JoltApi.RagdollAdd(ragdoll, true);

        JoltApi.BodyAddImpulse(_world, JoltApi.RagdollGetBody(ragdoll, ForearmLeft), new AjVec3 { Z = 6 });
        Simulate(6);

        float hand = 0;
        float others = 0;
        for (int i = 0; i < 11; i++)
        {
            AjVec3 velocity = JoltApi.BodyGetLinearVelocity(_world, JoltApi.RagdollGetBody(ragdoll, (uint)i));
            float speed = MathF.Sqrt((velocity.X * velocity.X) + (velocity.Y * velocity.Y) + (velocity.Z * velocity.Z));
            if (i == ForearmLeft)
            {
                hand = speed;
            }
            else
            {
                others = Math.Max(others, speed);
            }
        }

        Assert.True(hand > 1.0f, $"the hand moves at {hand}");
        Assert.True(hand > others, $"the hand moves at {hand} and another part at {others}");
    }

    [Fact]
    public void PoweredJointsHoldAPoseAgainstGravityAndAWeakOnesSag()
    {
        // The pelvis is held in the air; the arms stand out sideways. The joints are driven to the pose the ragdoll was made in.
        AjRagdoll* strong = MakeRagdoll(0, allowSleeping: false, swing: 1.8f, twist: 1.0f);
        JoltApi.RagdollAdd(strong, true);
        uint pelvis = JoltApi.RagdollGetBody(strong, Pelvis);
        _ = Constrain(AjConstraintKind.Fixed, NoBody, pelvis, Joint(Pelvis, 0));

        AjPartPose[] target = PoseOf(strong);
        var rotations = new AjQuat[target.Length];
        for (int i = 0; i < rotations.Length; i++)
        {
            rotations[i] = target[i].Rotation;
        }

        fixed (AjQuat* data = rotations)
        {
            for (int step = 0; step < 60 * 4; step++)
            {
                JoltApi.RagdollDrive(strong, data, 1);
                Simulate(1);
            }
        }

        AjPartPose[] held = PoseOf(strong);
        foreach (int hand in new[] { ForearmLeft, ForearmRight, ShinLeft, ShinRight })
        {
            Assert.True(Distance(held[hand].Position, target[hand].Position) < 0.12, $"part {hand} is {Distance(held[hand].Position, target[hand].Position)} m from its pose");
        }

        // Without power (released) the same ragdoll hangs from the pelvis and the arms fall.
        JoltApi.RagdollRelease(strong);
        Simulate(60 * 3);
        AjPartPose[] limp = PoseOf(strong);
        Assert.True(limp[ForearmLeft].Position.Y < target[ForearmLeft].Position.Y - 0.2, $"the released arm is at {limp[ForearmLeft].Position.Y}, from {target[ForearmLeft].Position.Y}");
    }

    [Fact]
    public void AWeakStrengthSagsUnderTheLoad()
    {
        AjRagdoll* ragdoll = MakeRagdoll(0, allowSleeping: false, swing: 1.8f, twist: 1.0f);
        JoltApi.RagdollAdd(ragdoll, true);
        _ = Constrain(AjConstraintKind.Fixed, NoBody, JoltApi.RagdollGetBody(ragdoll, Pelvis), Joint(Pelvis, 0));
        AjPartPose[] target = PoseOf(ragdoll);
        var rotations = new AjQuat[target.Length];
        for (int i = 0; i < rotations.Length; i++)
        {
            rotations[i] = target[i].Rotation;
        }

        fixed (AjQuat* data = rotations)
        {
            for (int step = 0; step < 60 * 4; step++)
            {
                JoltApi.RagdollDrive(ragdoll, data, 0.03f);
                Simulate(1);
            }
        }

        AjPartPose[] pose = PoseOf(ragdoll);
        Assert.True(pose[ForearmLeft].Position.Y < target[ForearmLeft].Position.Y - 0.2, $"a strength of 0.03 held the arm at {pose[ForearmLeft].Position.Y}, from {target[ForearmLeft].Position.Y}");
    }

    [Fact]
    public void KinematicPartsFollowAPoseExactly()
    {
        AjRagdoll* ragdoll = MakeRagdoll(0, kinematic: true);
        JoltApi.RagdollAdd(ragdoll, true);
        for (uint i = 0; i < 11; i++)
        {
            Assert.Equal(AjMotionType.Kinematic, MotionOf(JoltApi.RagdollGetBody(ragdoll, i)));
        }

        // Walk the whole figure along +X, turning it.
        AjPartPose[] pose = PoseOf(ragdoll);
        for (int step = 1; step <= 30; step++)
        {
            var next = new AjPartPose[pose.Length];
            for (int i = 0; i < next.Length; i++)
            {
                next[i] = new AjPartPose { Position = At(pose[i].Position.X + (step * 0.05), pose[i].Position.Y, pose[i].Position.Z), Rotation = pose[i].Rotation };
            }

            fixed (AjPartPose* data = next)
            {
                JoltApi.RagdollFollow(ragdoll, data, Step);
            }

            Simulate(1);
            AjPartPose[] now = PoseOf(ragdoll);
            for (int i = 0; i < now.Length; i++)
            {
                Assert.True(Distance(now[i].Position, next[i].Position) < 1e-3, $"step {step}: part {i} is {Distance(now[i].Position, next[i].Position)} m from where the pose put it");
            }
        }

        // A kinematic ragdoll does not fall.
        Assert.True(PoseOf(ragdoll)[Head].Position.Y > 1.5);
    }

    private AjMotionType MotionOf(uint body) => JoltApi.BodyGetMass(_world, body) > 0 ? AjMotionType.Dynamic : AjMotionType.Kinematic;

    [Fact]
    public void AKinematicRagdollBecomesASimulatedOneAndBack()
    {
        _ = AddGround();
        AjRagdoll* ragdoll = MakeRagdoll(0.5, kinematic: true, allowSleeping: false);
        JoltApi.RagdollAdd(ragdoll, true);
        Simulate(30);
        float held = (float)PoseOf(ragdoll)[Head].Position.Y;
        Assert.True(held > 2.0f, $"the kinematic head is at {held}");

        JoltApi.RagdollSetKinematic(ragdoll, false);
        Simulate(120);
        Assert.True(PoseOf(ragdoll)[Head].Position.Y < 1.0, "the ragdoll did not fall after it was made dynamic");

        JoltApi.RagdollSetKinematic(ragdoll, true);
        AjPartPose[] now = PoseOf(ragdoll);
        fixed (AjPartPose* data = now)
        {
            JoltApi.RagdollFollow(ragdoll, data, 0);
        }

        Simulate(30);
        Assert.Equal(now[Head].Position.Y, PoseOf(ragdoll)[Head].Position.Y, 3);
    }

    [Fact]
    public void ThePoseAndTheVelocitiesCanBeSetAndRead()
    {
        JoltApi.WorldSetGravity(_world, default);
        AjRagdoll* ragdoll = MakeRagdoll(0, allowSleeping: false);
        JoltApi.RagdollAdd(ragdoll, true);

        AjPartPose[] pose = PoseOf(ragdoll);
        var moved = new AjPartPose[pose.Length];
        for (int i = 0; i < moved.Length; i++)
        {
            moved[i] = new AjPartPose { Position = At(pose[i].Position.X + 5, pose[i].Position.Y + 1, pose[i].Position.Z - 2), Rotation = pose[i].Rotation };
        }

        fixed (AjPartPose* data = moved)
        {
            JoltApi.RagdollSetPose(ragdoll, data);
        }

        AjPartPose[] read = PoseOf(ragdoll);
        for (int i = 0; i < read.Length; i++)
        {
            Assert.True(Distance(read[i].Position, moved[i].Position) < 1e-6);
        }

        var linear = new AjVec3[pose.Length];
        for (int i = 0; i < linear.Length; i++)
        {
            linear[i] = new AjVec3 { Z = 2 };
        }

        fixed (AjVec3* data = linear)
        {
            JoltApi.RagdollSetVelocities(ragdoll, data, null);
        }

        Simulate(30);
        Assert.Equal(moved[Spine].Position.Z + 1.0, PoseOf(ragdoll)[Spine].Position.Z, 0.15); // 2 m/s for half a second

        JoltApi.RagdollSetVelocities(ragdoll, null, null);
        Assert.Equal(0f, JoltApi.BodyGetLinearVelocity(_world, JoltApi.RagdollGetBody(ragdoll, Spine)).Z);
    }

    [Fact]
    public void TheLayersOfARagdollCanChange()
    {
        _ = AddGround(); // layer 1, collides with everything
        AjRagdoll* ragdoll = MakeRagdoll(1, allowSleeping: false);
        JoltApi.RagdollSetLayers(ragdoll, 2, 4); // in layer 2, collides only with layer 4: not with the floor
        JoltApi.RagdollAdd(ragdoll, true);

        Simulate(120);

        Assert.True(PoseOf(ragdoll)[Pelvis].Position.Y < -0.5, "the ragdoll that collides only with layer 4 should fall through the floor of layer 1");
    }

    [Fact]
    public void ARagdollLeftInTheWorldIsGoneWithIt()
    {
        AjWorld* world = NewWorld(1);
        AjShape* shape = Own(JoltApi.ShapeCapsule(0.2f, 0.05f));
        AjRagdollPartDesc root = RootOnly(shape);
        var parts = new[] { root };
        fixed (AjRagdollPartDesc* data = parts)
        {
            var desc = new AjRagdollDesc { Parts = data, PartCount = 1, Layers = 1, Mask = (uint)JoltApi.LayerBits };
            AjRagdoll* inside = JoltApi.RagdollCreate(world, &desc);
            AjRagdoll* outside = JoltApi.RagdollCreate(world, &desc);
            Assert.True(inside != null && outside != null);
            JoltApi.RagdollAdd(inside, true);
        }

        JoltApi.WorldDestroy(world); // takes both with it, and nothing is left to destroy
    }
}
