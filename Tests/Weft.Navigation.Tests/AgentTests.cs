using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Physics;
using Weft.Reflection;
using Xunit;

namespace Weft.Navigation.Tests;

/// <summary>Agents: a crowd for each volume that walks entities to destinations round walls and each other, and writes their transforms.</summary>
[Collection("Log")] // the log is the process's: a line another class writes on purpose must not count in this one
public sealed class AgentTests : NavigationFixture
{
    /// <summary>A 40 by 40 floor with a wall 12 metres long across the middle (x = 0, z from -6 to 6), and a volume over it.</summary>
    private Entity Level(NavMeshVolume? settings = null)
    {
        AddFloor();
        AddBox(new Double3(0, 1.5, 0), new Vector3(0.25f, 1.5f, 6));
        Entity volume = AddVolume(settings: settings);
        _ = BakeToFile(volume);
        return volume;
    }

    private Entity AddAgent(Double3 at, NavAgent? agent = null)
    {
        Entity entity = Spawn(at);
        Ecs.Set(entity, agent ?? default);
        return entity;
    }

    private Double3 PositionOf(Entity entity) => Ecs.ComputeWorldTransform(entity).Position;

    private static double Ground(Double3 a, Double3 b) => Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Z - b.Z) * (a.Z - b.Z)));

    private void Run(int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            Frame();
        }
    }

    private bool RunUntil(Func<bool> done, int frames)
    {
        for (int i = 0; i < frames && !done(); i++)
        {
            Frame();
        }

        return done();
    }

    [Fact]
    public void AnAgentIsMovedAlongTheMeshAndKeepsItsWay()
    {
        _ = Level();
        Entity agent = AddAgent(new Double3(-3, 0, 0));
        Frame();
        Assert.True(Navigation.IsOnMesh(agent));
        for (int i = 0; i < 20; i++)
        {
            Assert.True(Navigation.MoveAgent(agent, new Vector3(0.25f, 0, 0))); // five metres, into the wall that is three away
        }

        Assert.InRange(PositionOf(agent).X, -1.5, -0.5);
        Assert.True(Navigation.SetDestination(agent, new Double3(-10, 0, 0)));
        Assert.True(Navigation.MoveAgent(agent, new Vector3(0, 0, 2)));
        Assert.Equal(2, PositionOf(agent).Z, 0.05);
        Assert.True(RunUntil(() => Navigation.HasArrived(agent), 600), "the push took its destination away");
        Assert.False(Navigation.MoveAgent(agent, new Vector3(float.NaN, 0, 0)));
        Assert.Throws<ValueException>(() => Navigation.MoveAgent(Spawn(default), Vector3.UnitX));
    }

    [Fact]
    public void AnAgentThatOnlySteersIsMovedBySomethingElse()
    {
        _ = Level();
        Entity agent = AddAgent(new Double3(-8, 0, 0), new NavAgent { SteerOnly = true });
        Frame();
        Assert.True(Navigation.SetDestination(agent, new Double3(8, 0, 0)));
        Run(60);
        Assert.Equal(new Double3(-8, 0, 0), PositionOf(agent)); // it says where to go, and stays
        Assert.True(Navigation.GetVelocity(agent).Length() > 1);

        // Half as fast as it would go, by its transform: the agent keeps finding the way from where it is.
        double furthest = 0;
        bool got = RunUntil(() =>
        {
            Vector3 way = Navigation.GetVelocity(agent);
            Transform at = Ecs.Get<Transform>(agent);
            at.Position += way * (0.5f / 60);
            Ecs.Set(agent, at);
            furthest = Math.Max(furthest, Math.Abs(at.Position.Z));
            return Navigation.HasArrived(agent);
        }, 3000);
        Assert.True(got, $"the agent did not get there: it is at {PositionOf(agent)}");
        Assert.True(furthest > 5.5, $"it went through the wall, {furthest} to the side");
        Assert.True(Ground(PositionOf(agent), new Double3(8, 0, 0)) <= 0.5);

        Ecs.Set(agent, Ecs.Get<Transform>(agent) with { Position = new Double3(-8, 0, 3) }); // taken elsewhere: found there again
        Run(2);
        Assert.True(Navigation.SetDestination(agent, new Double3(-8, 0, -3)));
        Run(30);
        Assert.True(Navigation.GetVelocity(agent).Z < -1);
    }

    [Fact]
    public void AnAgentWalksRoundAWallToItsDestinationAndArrivedFiresOnce()
    {
        _ = Level();
        Entity agent = AddAgent(new Double3(-8, 0, 0));
        var arrived = new List<Entity>();
        _ = Navigation.Arrived.Connect(arrived.Add);
        Frame();
        var goal = new Double3(8, 0, 0);

        Assert.True(Navigation.SetDestination(agent, goal));
        Assert.False(Navigation.HasArrived(agent));
        double furthest = 0;
        bool got = RunUntil(() =>
        {
            furthest = Math.Max(furthest, Math.Abs(PositionOf(agent).Z));
            return Navigation.HasArrived(agent);
        }, 1500);

        Assert.True(got, "the agent did not get there");
        Assert.True(furthest > 5.5, $"the wall is 6 metres out each way and the agent only went {furthest} to the side");
        Assert.True(Ground(PositionOf(agent), goal) <= 0.5);
        Assert.Equal(0, PositionOf(agent).Y, 0.3);
        Run(120);
        Assert.Equal([agent], arrived);
        Assert.True(Navigation.HasArrived(agent));
        Assert.True(Navigation.GetVelocity(agent).Length() < 0.2f);
        Assert.Equal(1, Navigation.AgentCount);
    }

    [Fact]
    public void AnAgentOnGroundJustOutsideTheVolumesBoxStillJoinsItsCrowd()
    {
        _ = Level();
        Entity agent = AddAgent(new Double3(13, 0, 8));   // the box is 24 metres: the mesh may reach past it, and an agent there walks
        Entity inside = AddAgent(new Double3(-8, 0, 8));
        Frame();

        Assert.Equal(2, Navigation.AgentCount);
        Assert.True(Navigation.SetDestination(agent, new Double3(8, 0, 8)));
        Assert.True(Navigation.SetDestination(inside, new Double3(-8, 0, -8)));
    }

    [Fact]
    public void StopHaltsAnAgentAndADestinationOffTheMeshIsRefused()
    {
        _ = Level();
        Entity agent = AddAgent(new Double3(-8, 0, 8));
        Frame();

        Assert.False(Navigation.SetDestination(agent, new Double3(8, 30, 8)));      // far above the ground
        Assert.False(Navigation.SetDestination(agent, new Double3(100, 0, 100)));   // outside the volume
        Assert.False(Navigation.HasArrived(agent));
        Assert.True(Navigation.SetDestination(agent, new Double3(8, 0, 8)));
        Run(60);
        Assert.True(Navigation.GetVelocity(agent).Length() > 1f);
        double moved = PositionOf(agent).X;
        Assert.True(moved > -8);

        Navigation.Stop(agent);
        Run(90);

        Assert.True(Navigation.GetVelocity(agent).Length() < 0.05f);
        double stopped = PositionOf(agent).X;
        Run(30);
        Assert.Equal(stopped, PositionOf(agent).X, 3);
        Assert.False(Navigation.HasArrived(agent));
        Assert.True(stopped < 7, "it stopped on the way");
    }

    [Fact]
    public void AnAgentWithoutARadiusHasTheOneOfItsVolumeFromTheStart()
    {
        AddFloor();
        _ = BakeToFile(AddVolume(settings: Volume() with { AgentRadius = 1 }));
        Entity a = AddAgent(new Double3(-0.6, 0, 0)), b = AddAgent(new Double3(0.6, 0, 0));

        Run(240);

        // They stood 1.2 metres apart, which is too near for two that are 2 metres wide.
        Assert.True(Ground(PositionOf(a), PositionOf(b)) > 1.8, $"they are {Ground(PositionOf(a), PositionOf(b))} apart");
    }

    [Theory]
    [InlineData(1e30f, 0, 0)]
    [InlineData(20000, 0, 0)]
    [InlineData(0, 1e30f, 1e30f)]
    public void AnAgentWithAbsurdNumbersNeitherStopsTheGameNorLeavesTheMesh(float radius, float speed, float acceleration)
    {
        _ = Level();
        Entity agent = AddAgent(new Double3(-8, 0, 0), new NavAgent { Radius = radius, MaxSpeed = speed, MaxAcceleration = acceleration });
        Frame();
        _ = Navigation.SetDestination(agent, new Double3(8, 0, 0));

        Run(60);

        Double3 at = PositionOf(agent);
        Assert.True(Math.Abs(at.X) <= 21 && Math.Abs(at.Y) <= 1 && Math.Abs(at.Z) <= 21, $"it is at {at}");
    }

    [Fact]
    public void AnEntityWithoutAnAgentCannotBeSentAnywhere()
    {
        _ = Level();
        Entity plain = Spawn(new Double3(0, 0, 8));

        Assert.Throws<ValueException>(() => Navigation.SetDestination(plain, new Double3(1, 0, 8)));
        Assert.Throws<ValueException>(() => Navigation.Stop(plain));
        Entity off = AddAgent(new Double3(2, 0, 8), new NavAgent { Disabled = true });
        Assert.Throws<ValueException>(() => Navigation.HasArrived(off));
    }

    [Fact]
    public void TwoAgentsCrossingHeadOnDoNotOverlapAndBothArrive()
    {
        AddFloor();
        Entity volume = AddVolume();
        _ = BakeToFile(volume);
        var settings = new NavAgent { Avoidance = NavAvoidance.High };
        Entity a = AddAgent(new Double3(-8, 0, 0), settings);
        Entity b = AddAgent(new Double3(8, 0, 0), settings);
        Frame();
        Assert.True(Navigation.SetDestination(a, new Double3(8, 0, 0)));
        Assert.True(Navigation.SetDestination(b, new Double3(-8, 0, 0)));

        // Each has the volume's radius, 0.4: they may not come closer than the two together, less a little because avoidance is a push and not a wall.
        double closest = double.MaxValue;
        bool both = RunUntil(() =>
        {
            closest = Math.Min(closest, Ground(PositionOf(a), PositionOf(b)));
            return Navigation.HasArrived(a) && Navigation.HasArrived(b);
        }, 1500);

        Assert.True(both, "they did not both arrive");
        Assert.True(closest >= 0.8 - 0.15, $"they came within {closest} metres of each other");
    }

    [Fact]
    public void ACrowdOfAHundredGrowsPastItsFirstRoomAndEveryAgentStaysOnTheMesh()
    {
        AddFloor();
        Entity volume = AddVolume(settings: Volume(size: 24) with { AgentRadius = 0.3f });
        _ = BakeToFile(volume);
        var agents = new List<Entity>();
        for (int i = 0; i < 100; i++)
        {
            agents.Add(AddAgent(new Double3(-9 + ((i % 10) * 1.2), 0, -5 + ((i / 10) * 1.2))));
        }

        Frame();

        Assert.Equal(100, Navigation.AgentCount);
        Assert.Equal(128, Navigation.CrowdCapacity(volume));
        foreach (Entity agent in agents)
        {
            Assert.True(Navigation.SetDestination(agent, new Double3(8, 0, 8)), $"agent {agent.Id} of {agents.Count} at {PositionOf(agent)}");
        }

        Run(180);

        foreach (Entity agent in agents)
        {
            Double3 at = PositionOf(agent);
            Assert.True(Navigation.TryNearestPoint(at, out Double3 on, new Vector3(0.05f, 0.5f, 0.05f)), $"agent {agent.Id} left the mesh at {at}");
            Assert.True(Ground(at, on) < 0.06);
            Assert.True(double.IsFinite(at.X) && double.IsFinite(at.Z));
        }

        Assert.Equal(100, Navigation.AgentCount);
    }

    [Fact]
    public void AnAgentThatFacesItsMovementTurnsTheEntityTowardTheWayItWalks()
    {
        AddFloor();
        _ = BakeToFile(AddVolume());
        Entity east = AddAgent(new Double3(-6, 0, 0), new NavAgent { FaceMovement = true });
        Entity north = AddAgent(new Double3(0, 0, -6), new NavAgent { FaceMovement = true });
        Entity still = AddAgent(new Double3(0, 0, 6));
        Frame();
        Assert.True(Navigation.SetDestination(east, new Double3(6, 0, 0)));
        Assert.True(Navigation.SetDestination(north, new Double3(0, 0, 6)));
        Assert.True(Navigation.SetDestination(still, new Double3(0, 0, 10)));

        Run(60);

        // +Z is forward: facing +X is a quarter turn, facing +Z is none.
        Vector3 faceEast = Vector3.Transform(Vector3.UnitZ, Ecs.Get<Transform>(east).Rotation);
        Vector3 faceNorth = Vector3.Transform(Vector3.UnitZ, Ecs.Get<Transform>(north).Rotation);
        Assert.True(faceEast.X > 0.95f, $"facing {faceEast}");
        Assert.True(faceNorth.Z > 0.95f, $"facing {faceNorth}");
        Assert.Equal(Quaternion.Identity, Ecs.Get<Transform>(still).Rotation);
    }

    [Fact]
    public void AParentedAgentWritesItsLocalPositionAndTheWorldTransformShowsItTheSameFrame()
    {
        AddFloor();
        _ = BakeToFile(AddVolume());
        Entity parent = Spawn(new Double3(3, 0, 2), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2));
        Entity agent = AddAgent(new Double3(-4, 0, -4), new NavAgent { FaceMovement = true });
        Ecs.Reparent(agent, parent, keepWorldTransform: true);
        Ecs.Progress(1f / 60);
        Assert.Equal(-4, Ecs.ComputeWorldTransform(agent).Position.X, 3);
        var goal = new Double3(5, 0, 4);

        Assert.True(Navigation.SetDestination(agent, goal));
        bool got = RunUntil(() => Navigation.HasArrived(agent), 1500);
        Assert.True(got);
        for (int i = 0; i < 3; i++)
        {
            Frame();
            Trs world = Ecs.ComputeWorldTransform(agent);

            // The transform system has run in this frame, so the world transform is where the agent is.
            Assert.Equal(world.Position.X, Ecs.Get<WorldTransform>(agent).Position.X, 6);
            Assert.Equal(world.Position.Z, Ecs.Get<WorldTransform>(agent).Position.Z, 6);
            Assert.True(Ground(world.Position, goal) <= 0.5);
        }

        // The parent is turned a quarter about Y, so its local +X is the world's -Z: the local place is the world one taken into the parent's space.
        Double3 local = Ecs.Get<Transform>(agent).Position;
        Trs placed = Ecs.ComputeWorldTransform(agent);
        Double3 expected = new Trs(new Double3(3, 0, 2), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), Vector3.One).TransformPoint((Vector3)local);
        Assert.Equal(expected.X, placed.Position.X, 4);
        Assert.Equal(expected.Z, placed.Position.Z, 4);
        Assert.True(Math.Abs(local.X - goal.X) > 1, "the local position is not the world position");
    }

    [Fact]
    public void AHandlerOfBakedMaySendAgentsAndMakeAndBakeVolumes()
    {
        Entity volume = Level();
        Entity agent = AddAgent(new Double3(-8, 0, 0));
        Frame();
        Assert.True(Navigation.SetDestination(agent, new Double3(-8, 0, 8)));
        Entity second = default;
        bool? sent = null;
        using var log = new LogCapture();
        _ = Navigation.Baked.Connect(entity =>
        {
            if (entity == volume)
            {
                Navigation.Stop(agent);
                sent = Navigation.SetDestination(agent, new Double3(8, 0, 0));
                second = AddVolume(x: 1);
                Navigation.Bake(second);
            }
        });
        Ecs.Ensure<NavMeshVolume>(volume).NavMesh = 0;
        Navigation.Bake(volume);

        WaitUntil(() => second.Id != 0 && Navigation.IsReady(second));

        Assert.True(sent);
        Assert.Equal(0, log.Count(Weft.Core.Logging.LogLevel.Error, string.Empty));
        Assert.True(RunUntil(() => Navigation.HasArrived(agent), 1500));
    }

    [Fact]
    public void AnAgentUnderAParentThatIsScaledToNothingKeepsATransform()
    {
        _ = Level();
        Entity parent = Spawn(new Double3(-8, 0, 0));
        Entity agent = AddAgent(new Double3(1, 0, 2));
        Ecs.SetParent(agent, parent);
        Frame();
        Assert.True(Navigation.SetDestination(agent, new Double3(8, 0, 0)));

        Ecs.Set(parent, new Transform(new Double3(-8, 0, 0), Quaternion.Identity, Vector3.Zero));
        Run(30);

        Transform at = Ecs.Get<Transform>(agent);
        Assert.True(double.IsFinite(at.Position.X + at.Position.Y + at.Position.Z) && float.IsFinite(at.Rotation.Length()), $"{at.Position} {at.Rotation}");
    }

    [Fact]
    public void AnAgentThatIsTeleportedIsPlacedInTheCrowdAgainAndKeepsGoing()
    {
        _ = Level();
        Entity agent = AddAgent(new Double3(-8, 0, -8));
        Frame();
        var goal = new Double3(8, 0, 8);
        Assert.True(Navigation.SetDestination(agent, goal));
        Run(30);

        // A script puts it 12 metres away: it carries on from there.
        Ecs.Set(agent, Transform.At(new Double3(-8, 0, 8)));
        Frame();

        Assert.True(Ground(PositionOf(agent), new Double3(-8, 0, 8)) < 0.5, $"it was pulled back to {PositionOf(agent)}");
        Assert.Equal(1, Navigation.AgentCount);
        Assert.True(RunUntil(() => Navigation.HasArrived(agent), 1500));
        Assert.True(Ground(PositionOf(agent), goal) <= 0.5);

        // A nudge under a metre is the crowd's to correct.
        Ecs.Set(agent, Transform.At(new Double3(PositionOf(agent).X + 0.3, 0, PositionOf(agent).Z)));
        Frame();
        Assert.Equal(1, Navigation.AgentCount);
    }

    [Fact]
    public void RemovingTheComponentOrTheEntityTakesTheAgentOutOfTheCrowd()
    {
        _ = Level();
        Entity first = AddAgent(new Double3(-8, 0, 8));
        Entity second = AddAgent(new Double3(-6, 0, 8));
        Entity third = AddAgent(new Double3(-4, 0, 8));
        Frame();
        Assert.Equal(3, Navigation.AgentCount);

        Ecs.Remove<NavAgent>(first);
        Frame();
        Assert.Equal(2, Navigation.AgentCount);

        Ecs.Destroy(second);
        Frame();
        Assert.Equal(1, Navigation.AgentCount);

        // Switching one off is the same, and on again joins it again.
        Ecs.Set(third, new NavAgent { Disabled = true });
        Frame();
        Assert.Equal(0, Navigation.AgentCount);
        Ecs.Set(third, default(NavAgent));
        Frame();
        Assert.Equal(1, Navigation.AgentCount);
    }

    [Fact]
    public void AnAgentWaitsForAMeshAndJoinsWhenThereIsOne()
    {
        AddFloor();
        Entity volume = AddVolume();
        Entity agent = AddAgent(new Double3(-4, 0, 0));

        Run(5);
        Assert.Equal(0, Navigation.AgentCount);
        Assert.False(Navigation.SetDestination(agent, new Double3(4, 0, 0)));

        _ = BakeToFile(volume);

        Assert.Equal(1, Navigation.AgentCount);
        Assert.True(Navigation.SetDestination(agent, new Double3(4, 0, 0)));
    }

    [Fact]
    public void ABakeThatReplacesTheMeshKeepsTheAgentOnItsWay()
    {
        AddFloor();
        Entity volume = AddVolume();
        BakeAndWait(volume);
        Entity agent = AddAgent(new Double3(-8, 0, 0));
        Frame();
        Assert.True(Navigation.SetDestination(agent, new Double3(8, 0, 0)));
        Run(30);

        // The agent walks on while the workers bake, for as many frames as the machine takes: what must not happen is a jump when the new mesh is swapped in, so no frame may move
        // it farther than it walks in one (3.5 m/s at 60 frames a second is 0.06 m) by a wide margin.
        double largestStep = 0;
        double last = PositionOf(agent).X;
        Navigation.Bake(volume);
        WaitUntil(() =>
        {
            double now = PositionOf(agent).X;
            largestStep = Math.Max(largestStep, Math.Abs(now - last));
            last = now;
            return !Navigation.IsBaking(volume);
        });
        Run(2);
        largestStep = Math.Max(largestStep, Math.Abs(PositionOf(agent).X - last));

        Assert.True(Navigation.IsReady(volume));
        Assert.Equal(1, Navigation.AgentCount);
        Assert.True(largestStep < 0.5, $"the agent jumped {largestStep} m in one frame");
        Assert.True(RunUntil(() => Navigation.HasArrived(agent), 1500));
    }

    [Fact]
    public void AnAgentWithADynamicBodyIsLeftAloneAndSaidSoOnce()
    {
        _ = Level();
        using var log = new LogCapture();
        Entity agent = AddAgent(new Double3(-8, 0, 8));
        Physics.AddBody(agent, new BodyDesc { Shape = PhysicsShape.Sphere(0.4f), Motion = MotionKind.Dynamic });

        Run(5);

        Assert.Equal(0, Navigation.AgentCount);
        Assert.Equal(1, log.Count(Weft.Core.Logging.LogLevel.Warning, $"the agent {agent.Id} has a dynamic rigid body"));
    }

    [Fact]
    public void AKinematicBodyFollowsTheAgentsTransform()
    {
        _ = Level();
        Entity agent = AddAgent(new Double3(-8, 0, 8));
        Physics.AddBody(agent, new BodyDesc { Shape = PhysicsShape.Sphere(0.4f), Motion = MotionKind.Kinematic });
        Frame();
        Assert.Equal(1, Navigation.AgentCount);
        Assert.True(Navigation.SetDestination(agent, new Double3(8, 0, 8)));

        Run(120);

        Assert.True(PositionOf(agent).X > -6);

        // The body is where the entity is (it was moved there at the physics step of a frame after it), and no longer where the agent began.
        Double3 at = PositionOf(agent);
        Assert.Contains(agent, Physics.OverlapBox(new Double3(at.X, 0, at.Z), Quaternion.Identity, new Vector3(0.6f, 0.6f, 0.6f)));
        Assert.DoesNotContain(agent, Physics.OverlapBox(new Double3(-8, 0, 8), Quaternion.Identity, new Vector3(0.3f, 0.3f, 0.3f)));
    }

    [Fact]
    public void TheSameScenarioGivesTheSameAgentPositionsBitForBit()
    {
        double[] first = Scenario.Run();
        double[] second = Scenario.Run();

        Assert.Equal(first.Length, second.Length);
        Assert.True(first.Length > 100);
        for (int i = 0; i < first.Length; i++)
        {
            Assert.True(BitConverter.DoubleToInt64Bits(first[i]) == BitConverter.DoubleToInt64Bits(second[i]), $"the {i}th number differs: {first[i]:R} then {second[i]:R}");
        }
    }

    // Twenty agents sent across a floor with a wall, in a world of its own: the positions of all of them after every frame.
    private sealed class Scenario : NavigationFixture
    {
        public static double[] Run()
        {
            using var scenario = new Scenario();
            return scenario.Go();
        }

        private double[] Go()
        {
            AddFloor();
            AddBox(new Double3(0, 1.5, 0), new Vector3(0.25f, 1.5f, 6));
            Entity volume = AddVolume();
            _ = BakeToFile(volume);
            var agents = new List<Entity>();
            for (int i = 0; i < 20; i++)
            {
                Entity agent = Spawn(new Double3(-9 + ((i % 4) * 1.1), 0, -4 + ((i / 4) * 1.3)));
                Ecs.Set(agent, new NavAgent { Avoidance = (NavAvoidance)(i % 4), FaceMovement = i % 2 == 0 });
                agents.Add(agent);
            }

            Frame();
            for (int i = 0; i < agents.Count; i++)
            {
                _ = Navigation.SetDestination(agents[i], new Double3(9 - ((i % 4) * 1.1), 0, 4 - ((i / 4) * 1.3)));
            }

            var positions = new List<double>();
            for (int frame = 0; frame < 240; frame++)
            {
                Frame();
                foreach (Entity agent in agents)
                {
                    Double3 at = Ecs.ComputeWorldTransform(agent).Position;
                    positions.Add(at.X);
                    positions.Add(at.Y);
                    positions.Add(at.Z);
                }
            }

            return [.. positions];
        }
    }
}
