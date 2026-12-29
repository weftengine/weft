using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Navigation.Tests;

/// <summary>Links: ways over what is not ground, which paths go through and agents are moved over, on static and dynamic meshes, with no bake.</summary>
[Collection("Log")] // the log is the process's: a line another class writes on purpose must not count in this one
public sealed class LinkTests : NavigationFixture
{
    private static readonly Double3 West = new(-8, 0, 0);
    private static readonly Double3 East = new(8, 0, 0);

    /// <summary>Two floors with a gap of 4 metres between them (x from -2 to 2); the top of the eastern one is at <paramref name="step"/>.</summary>
    private Entity Gap(bool dynamic = false, float step = 0)
    {
        AddBox(new Double3(-7, -0.5, 0), new Vector3(5, 0.5f, 12));
        AddBox(new Double3(7, step - 0.5, 0), new Vector3(5, 0.5f, 12));
        Entity volume = AddVolume(settings: Volume() with { Dynamic = dynamic });
        _ = BakeToFile(volume);
        return volume;
    }

    private Entity AddLink(Double3 start, Vector3 end, NavLink? link = null)
    {
        Entity entity = Spawn(start);
        Ecs.Set(entity, (link ?? default) with { End = end });
        return entity;
    }

    private Entity AddAgent(Double3 at, NavAgent? agent = null)
    {
        Entity entity = Spawn(at);
        Ecs.Set(entity, agent ?? default);
        return entity;
    }

    private Double3 PositionOf(Entity entity) => Ecs.ComputeWorldTransform(entity).Position;

    private bool Reaches(Double3 from, Double3 to) => Find(from, to, out _, out bool partial) && !partial;

    private bool RunUntil(Func<bool> done, int frames)
    {
        for (int i = 0; i < frames && !done(); i++)
        {
            Frame();
        }

        return done();
    }

    private void Run(int frames) => _ = RunUntil(() => false, frames);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALinkLeadsAPathOverAGapAtOnceAndOnlyWhileItIsOn(bool dynamic)
    {
        _ = Gap(dynamic);
        Assert.False(Reaches(West, East));

        Entity link = AddLink(new Double3(-2, 0, 3), new Vector3(4, 0, 0)); // right at the ledges: the ground of the mesh is a little further in
        Frame();
        Assert.True(Navigation.IsLinkConnected(link));
        Assert.Null(Navigation.WhyNotConnected(link));
        Assert.True(Find(West, East, out List<Double3> path, out bool partial));
        Assert.False(partial);
        Assert.Contains(path, p => p.X is < -2 and > -3.2 && Math.Abs(p.Z - 3) < 0.5);
        Assert.Contains(path, p => p.X is > 2 and < 3.2 && Math.Abs(p.Z - 3) < 0.5);
        Assert.True(Reaches(East, West));

        Ecs.Ensure<NavLink>(link).Disabled = true;
        Frame();
        Assert.False(Navigation.IsLinkConnected(link));
        Assert.Equal("The link is switched off.", Navigation.WhyNotConnected(link));
        Assert.False(Reaches(West, East));

        Ecs.Ensure<NavLink>(link).Disabled = false;
        Ecs.Ensure<NavLink>(link).OneWay = true;
        Frame();
        Assert.True(Reaches(West, East));
        Assert.False(Reaches(East, West));

        Ecs.Destroy(link);
        Frame();
        Assert.False(Reaches(West, East));
    }

    [Fact]
    public void ALinkFollowsItsEntityAndTheOneItLeadsTo()
    {
        _ = Gap();
        Entity target = Spawn(new Double3(3, 0, -5));
        Entity link = Spawn(new Double3(-3, 0, -5));
        Ecs.Set(link, new NavLink { Target = target });
        Frame();
        Assert.True(Find(West, East, out List<Double3> path, out bool partial));
        Assert.False(partial);
        Assert.Contains(path, p => Math.Abs(p.X - 3) < 0.3 && Math.Abs(p.Z + 5) < 0.3);

        Ecs.Set(target, Transform.At(new Double3(3, 0, 6)));
        Frame();
        Frame();
        Assert.True(Find(West, East, out path, out partial));
        Assert.False(partial);
        Assert.Contains(path, p => Math.Abs(p.X - 3) < 0.3 && Math.Abs(p.Z - 6) < 0.3);

        Ecs.Destroy(target);
        Frame();
        Assert.False(Navigation.IsLinkConnected(link));
        Assert.Equal("The entity the link leads to is gone.", Navigation.WhyNotConnected(link));
        Assert.False(Reaches(West, East));
    }

    [Fact]
    public void AnAgentJumpsOverAGapInAnArcAndWalksOn()
    {
        _ = Gap(step: 1);
        Entity link = AddLink(new Double3(-3, 0, 0), new Vector3(6, 1, 0), new NavLink { Motion = NavLinkMotion.Jump, JumpHeight = 0.75f });
        Entity agent = AddAgent(West, new NavAgent { FaceMovement = true });
        var said = new List<string>();
        _ = Navigation.LinkStarted.Connect((a, l) => said.Add($"start {a == agent} {l == link} {Navigation.GetLink(agent) == link}"));
        _ = Navigation.LinkEnded.Connect((a, l) => said.Add($"end {a == agent} {l == link} {Navigation.GetLink(agent).Id == 0}"));
        Frame();

        var goal = new Double3(8, 1, 0);
        Assert.True(Navigation.SetDestination(agent, goal));
        double top = 0, step = 0;
        Double3 before = PositionOf(agent);
        Assert.True(RunUntil(() =>
        {
            Double3 now = PositionOf(agent);
            step = Math.Max(step, (now - before).Length());
            before = now;
            top = Math.Max(top, now.Y);
            return Navigation.HasArrived(agent);
        }, 900), $"the agent is at {PositionOf(agent)}");
        Assert.Equal(["start True True True", "end True True True"], said);
        Assert.Equal(1.875, top, 0.05); // the jump height over the higher end, which is on the mesh: 0.125 above the ground here
        Assert.True(step < 0.25, $"it moved {step} metres in one frame");

        // Back down, which is the same link the other way.
        Assert.True(Navigation.SetDestination(agent, West));
        Assert.True(RunUntil(() => Navigation.HasArrived(agent), 900));
        Assert.Equal(4, said.Count);
        Assert.Equal(0, PositionOf(agent).Y, 0.2);
    }

    [Fact]
    public void ALadderTakesTheTimeOfItsHeight()
    {
        // The upper floor overhangs nothing: its edge is right above the foot of the ladder.
        AddBox(new Double3(-6, -0.5, 0), new Vector3(6, 0.5f, 12));
        AddBox(new Double3(6, 1.5, 0), new Vector3(6, 1.5f, 12));
        Entity volume = AddVolume(settings: Volume());
        _ = BakeToFile(volume);
        Assert.False(Reaches(West, new Double3(8, 3, 0)));
        Entity link = AddLink(new Double3(-0.5, 0, 0), new Vector3(1, 3, 0), new NavLink { Speed = 1 });
        Entity agent = AddAgent(new Double3(-3, 0, 0));
        Frame();
        Assert.True(Navigation.IsLinkConnected(link), Navigation.WhyNotConnected(link));
        Assert.True(Navigation.SetDestination(agent, new Double3(4, 3, 0)));
        Assert.True(RunUntil(() => Navigation.GetLink(agent) == link, 300));
        int frames = 0;
        Assert.True(RunUntil(() =>
        {
            frames++;
            return Navigation.GetLink(agent).Id == 0;
        }, 600));
        Assert.InRange(frames, 170, 290); // more than three metres at one a second
        Assert.True(RunUntil(() => Navigation.HasArrived(agent), 300));
        Assert.Equal(3, PositionOf(agent).Y, 0.2);
    }

    [Fact]
    public void AScriptMovesAnAgentOverAManualLink()
    {
        _ = Gap();
        Entity link = AddLink(new Double3(-3, 0, 0), new Vector3(6, 0, 0), new NavLink { Motion = NavLinkMotion.Manual });
        Entity agent = AddAgent(West);
        Frame();
        Assert.False(Navigation.FinishLink(agent)); // it is on none
        Assert.True(Navigation.SetDestination(agent, East));
        Assert.True(RunUntil(() => Navigation.GetLink(agent) == link, 300));

        // Nobody moves it: it waits.
        Double3 waits = PositionOf(agent);
        Run(120);
        Assert.Equal(waits, PositionOf(agent));
        Assert.True(Navigation.GetVelocity(agent).X > 3); // it says where it wants to go

        // Far, in one step, as a teleporter does: it is over when it is at the end.
        Ecs.Set(agent, Transform.At(new Double3(0, 5, 0)));
        Run(3);
        Assert.Equal(link, Navigation.GetLink(agent));
        Assert.Equal(new Double3(0, 5, 0), PositionOf(agent));
        Ecs.Set(agent, Transform.At(new Double3(3.1, 0, 0)));
        Run(2);
        Assert.Equal(0ul, Navigation.GetLink(agent).Id);
        Assert.True(RunUntil(() => Navigation.HasArrived(agent), 300));

        // Back, and the script only says that it is over: the agent is put at the end.
        Assert.True(Navigation.SetDestination(agent, West));
        Assert.True(RunUntil(() => Navigation.GetLink(agent) == link, 300));
        Assert.True(Navigation.FinishLink(agent));
        Frame();
        Assert.True((PositionOf(agent) - new Double3(-3, 0, 0)).Length() < 0.3, $"it is at {PositionOf(agent)}");
        Assert.True(RunUntil(() => Navigation.HasArrived(agent), 300));
        Assert.Throws<ValueException>(() => Navigation.FinishLink(link));
    }

    [Fact]
    public void AnAgentThatOnlySteersIsLedOverALink()
    {
        _ = Gap();
        _ = AddLink(new Double3(-3, 0, 0), new Vector3(6, 0, 0));
        Entity agent = AddAgent(West, new NavAgent { SteerOnly = true });
        Frame();
        Assert.True(Navigation.SetDestination(agent, East));
        Assert.True(RunUntil(() =>
        {
            Transform at = Ecs.Get<Transform>(agent);
            at.Position += Navigation.GetVelocity(agent) * (1f / 60);
            Ecs.Set(agent, at);
            return Navigation.HasArrived(agent);
        }, 900), $"the agent is at {PositionOf(agent)}");
    }

    [Fact]
    public void AnAgentThatOnlySteersIsNeverPutAnywhereByALink()
    {
        Entity volume = Gap();
        Entity link = AddLink(new Double3(-3, 0, 0), new Vector3(6, 0, 0));
        Entity agent = AddAgent(West, new NavAgent { SteerOnly = true });
        Frame();
        bool Step(Func<bool> done)
        {
            Transform at = Ecs.Get<Transform>(agent);
            at.Position += Navigation.GetVelocity(agent) * (1f / 60);
            Ecs.Set(agent, at);
            return done();
        }

        Assert.True(Navigation.SetDestination(agent, East));
        Assert.True(RunUntil(() => Step(() => Navigation.GetLink(agent) == link && PositionOf(agent).X > -1), 900));

        // The mesh is replaced while it is over the gap, and its crossing is cut short there: it stays where it is.
        _ = BakeToFile(volume, "again.wnav");
        Double3 here = PositionOf(agent);
        Run(3);
        Assert.Equal(here, PositionOf(agent));
        Assert.Equal(link, Navigation.GetLink(agent));
        Assert.True(Navigation.FinishLink(agent));
        Run(3);
        Assert.Equal(here, PositionOf(agent));
        Assert.Equal(0ul, Navigation.GetLink(agent).Id);

        // What moves it takes it to the other side: it is led on from there.
        Ecs.Set(agent, Transform.At(new Double3(4, 0, 0)));
        Assert.True(RunUntil(() => Step(() => Navigation.HasArrived(agent)), 900), $"the agent is at {PositionOf(agent)}");

        // The same in the crowd it began in.
        Assert.True(Navigation.SetDestination(agent, West));
        Assert.True(RunUntil(() => Step(() => Navigation.GetLink(agent) == link && PositionOf(agent).X < 1), 900));
        here = PositionOf(agent);
        Assert.True(Navigation.FinishLink(agent));
        Run(3);
        Assert.Equal(here, PositionOf(agent));
    }

    [Fact]
    public void ACrossingThatBeginsAndEndsInOneUpdateSaysSoInThatOrder()
    {
        _ = Gap();
        _ = AddLink(new Double3(-3, 0, 0), new Vector3(6, 0, 0), new NavLink { Speed = 10_000 });
        Entity agent = AddAgent(West, new NavAgent { MaxSpeed = 20, MaxAcceleration = 100 });
        int update = 0;
        var said = new List<(string, int)>();
        _ = Navigation.LinkStarted.Connect((_, _) => said.Add(("start", update)));
        _ = Navigation.LinkEnded.Connect((_, _) => said.Add(("end", update)));
        Frame();
        Assert.True(Navigation.SetDestination(agent, East));
        for (; update < 100 && said.Count < 2; update++)
        {
            Navigation.Update(0.25f);
        }

        Assert.Equal([("start", said[0].Item2), ("end", said[0].Item2)], said);
    }

    [Fact]
    public void ALinkConnectsGroundRightAtTheBorderOfTheVolume()
    {
        // The ground goes on past the volume: the mesh ends at its border, where no tile follows.
        AddFloor(size: 60);
        Entity volume = AddVolume();
        _ = BakeToFile(volume);
        Entity[] links = [AddLink(new Double3(6, 0, 2), new Vector3(6, 0, 0)), AddLink(new Double3(2, 0, 6), new Vector3(0, 0, 6)), AddLink(new Double3(-12, 0, -12), new Vector3(4, 0, 4)), AddLink(new Double3(12, 0, 12), new Vector3(-4, 0, -4))];
        Frame();
        Assert.All(links, link => Assert.True(Navigation.IsLinkConnected(link), Navigation.WhyNotConnected(link)));
    }

    [Fact]
    public void AnObstacleOnAnEndClosesTheLinkUntilItGoes()
    {
        Entity volume = Gap(dynamic: true);
        Entity link = AddLink(new Double3(-3, 0, 0), new Vector3(6, 0, 0));
        Frame();
        Assert.True(Navigation.IsLinkConnected(link));

        Entity crate = Spawn(new Double3(3, 1, 0));
        Ecs.Set(crate, new NavObstacle { Shape = NavObstacleShape.Box, Size = new Vector3(2, 2, 2) });
        Assert.True(RunUntil(() => Navigation.ObstaclesUpToDate(volume) && !Navigation.IsLinkConnected(link), 60));
        Assert.Equal("Something stands on an end of the link.", Navigation.WhyNotConnected(link));
        Assert.False(Reaches(West, East));

        Ecs.Destroy(crate);
        Assert.True(RunUntil(() => Navigation.IsLinkConnected(link), 60), Navigation.WhyNotConnected(link));
        Assert.True(Reaches(West, East));

        // One that is put where something stands is found when that goes.
        crate = Spawn(new Double3(4, 1, 6));
        Ecs.Set(crate, new NavObstacle { Shape = NavObstacleShape.Box, Size = new Vector3(8, 2, 6) });
        Assert.True(RunUntil(() => Navigation.ObstaclesUpToDate(volume), 60));
        Run(2);
        Entity second = AddLink(new Double3(-3, 0, 6), new Vector3(6, 0, 0));
        Run(2);
        Assert.False(Navigation.IsLinkConnected(second));
        Assert.Equal("There is no walkable ground near the end of the link.", Navigation.WhyNotConnected(second));
        Ecs.Destroy(crate);
        Assert.True(RunUntil(() => Navigation.IsLinkConnected(second), 60), Navigation.WhyNotConnected(second));
    }

    [Fact]
    public void ALinkWithACostIsLeftForTheWayRound()
    {
        // One floor with a wall across most of it: 0.5 metres through, some 14 metres round.
        AddFloor();
        AddBox(new Double3(0, 1.5, 0), new Vector3(0.25f, 1.5f, 6));
        Entity volume = AddVolume();
        _ = BakeToFile(volume);
        Entity link = AddLink(new Double3(-1.5, 0, 0), new Vector3(3, 0, 0));
        Frame();
        Double3 from = new(-3, 0, 0), to = new(3, 0, 0);
        Assert.True(Find(from, to, out List<Double3> path, out _));
        Assert.True(LengthOf(path) < 6.5);

        Ecs.Ensure<NavLink>(link).Area = 4;
        Frame();
        Assert.True(Find(from, to, out path, out _));
        Assert.True(LengthOf(path) < 6.5);
        Assert.True(Find(from, to, out path, out _, options: new NavQueryOptions { ExcludeAreas = [4] }));
        Assert.True(LengthOf(path) > 12);

        Ecs.Ensure<NavLink>(link).Cost = 20;
        Frame();
        Assert.True(Find(from, to, out path, out _));
        Assert.True(LengthOf(path) > 12, "it paid sixty metres' worth for the link");
    }

    [Fact]
    public void ALinkThatCannotBeSaysWhyOnce()
    {
        using var log = new LogCapture();
        _ = Gap();
        Entity nowhere = AddLink(new Double3(-3, 0, 0), new Vector3(3, 0, 0));
        Entity floating = AddLink(new Double3(-3, 3, 5), new Vector3(6, 0, 0));
        Entity outside = AddLink(new Double3(-30, 0, 0), new Vector3(3, 0, 0));
        Run(5);
        Assert.Equal("There is no walkable ground near the end of the link.", Navigation.WhyNotConnected(nowhere));
        Assert.Equal("There is no walkable ground near the start of the link.", Navigation.WhyNotConnected(floating));
        Assert.Equal("The link does not start in a navigation volume that has a mesh.", Navigation.WhyNotConnected(outside));
        Assert.Equal("The entity has no NavLink.", Navigation.WhyNotConnected(Spawn(default)));
        Assert.Equal(1, log.Count(LogLevel.Warning, $"the NavLink {nowhere.Id} is not connected"));
        Assert.Equal(1, log.Count(LogLevel.Warning, $"the NavLink {floating.Id} is not connected"));
        Assert.Equal(0, log.Count(LogLevel.Warning, $"the NavLink {outside.Id}"));
    }

    [Fact]
    public void ALinkReachesTheNextTileAndNoFurther()
    {
        AddFloor();
        Entity volume = AddVolume(settings: Volume(tile: 16)); // tiles of 4 metres from x = -12
        _ = BakeToFile(volume);
        Entity near = AddLink(new Double3(-10, 0, 1), new Vector3(5, 0, 0));
        Entity far = AddLink(new Double3(-10, 0, 2), new Vector3(9, 0, 0));
        Frame();
        Assert.True(Navigation.IsLinkConnected(near), Navigation.WhyNotConnected(near));
        Assert.False(Navigation.IsLinkConnected(far));
        Assert.StartsWith("The link is too long", Navigation.WhyNotConnected(far), StringComparison.Ordinal);
    }

    [Fact]
    public void AMeshThatIsBakedAgainHasItsLinks()
    {
        Entity volume = Gap();
        Entity link = AddLink(new Double3(-3, 0, 0), new Vector3(6, 0, 0));
        Frame();
        Ecs.Ensure<NavMeshVolume>(volume).NavMesh = 0;
        Frame();
        Assert.False(Navigation.IsLinkConnected(link));
        BakeAndWait(volume);
        Run(2);
        Assert.True(Navigation.IsLinkConnected(link));
        Assert.True(Reaches(West, East));
    }

    [Fact]
    public void AnAgentOnALinkOutlivesTheLinkItsCrowdAndItsMesh()
    {
        Entity volume = Gap();
        Entity link = AddLink(new Double3(-3, 0, 0), new Vector3(6, 0, 0), new NavLink { Speed = 1 });
        Entity agent = AddAgent(new Double3(-5, 0, 0));
        Frame();
        void OntoTheLink(Entity which, double z)
        {
            Assert.True(Navigation.SetDestination(which, new Double3(8, 0, z))); // each to its own place: who has arrived stays there
            Assert.True(RunUntil(() => Navigation.GetLink(which).Id != 0 && PositionOf(which).X > -1, 600), $"the agent is at {PositionOf(which)}");
        }

        // The link goes: it crosses to the end, and walks on.
        OntoTheLink(agent, 0);
        Ecs.Destroy(link);
        Assert.True(RunUntil(() => Navigation.HasArrived(agent), 900), $"the agent is at {PositionOf(agent)}");

        // The crowd grows (it has room for 64 to begin with) while an agent is on the link.
        link = AddLink(new Double3(-3, 0, 0), new Vector3(6, 0, 0), new NavLink { Speed = 1 });
        Entity second = AddAgent(new Double3(-5, 0, 0));
        Frame();
        OntoTheLink(second, 4);
        for (int i = 0; i < 70; i++)
        {
            _ = AddAgent(new Double3(-10 + (i % 10 * 0.7), 0, -10 + (i / 10 * 0.8)));
        }

        double x = PositionOf(second).X;
        Run(2);
        Assert.True(Navigation.CrowdCapacity(volume) > 64);
        Assert.Equal(link, Navigation.GetLink(second));
        Assert.InRange(PositionOf(second).X, x, x + 0.1); // it goes on over the gap at its speed
        Assert.True(RunUntil(() => Navigation.HasArrived(second), 900), $"the agent is at {PositionOf(second)}");

        // Another mesh takes the place of this one.
        int ended = 0;
        _ = Navigation.LinkEnded.Connect((_, _) => ended++);
        Entity third = AddAgent(new Double3(-5, 0, 3));
        Frame();
        OntoTheLink(third, -4);
        ended = 0;
        x = PositionOf(third).X;
        uint again = BakeToFile(volume, "again.wnav");
        Run(2);
        Assert.Equal(link, Navigation.GetLink(third));
        Assert.InRange(PositionOf(third).X, x, x + 0.1);
        Assert.True(Navigation.SetDestination(third, new Double3(8, 0, -6))); // it can be sent elsewhere on its way
        Assert.False(Navigation.SetDestination(third, new Double3(0, 0, -6)));
        Assert.True(RunUntil(() => Navigation.HasArrived(third), 900), $"the agent is at {PositionOf(third)}");
        Assert.Equal(-6, PositionOf(third).Z, 0.6);
        Assert.Equal(1, ended);

        // The mesh goes and none comes: the agent lands, and stands there.
        Entity fourth = AddAgent(new Double3(-5, 0, 3));
        Frame();
        OntoTheLink(fourth, 2);
        Ecs.Ensure<NavMeshVolume>(volume).NavMesh = 0;
        Assert.True(RunUntil(() => Navigation.GetLink(fourth).Id == 0, 600));
        Assert.True((PositionOf(fourth) - new Double3(3, 0, 0)).Length() < 0.3, $"the agent is at {PositionOf(fourth)}");
        Assert.Equal(2, ended);

        // A script that takes the agent off the link ends it at once, whatever crowd it is in.
        Ecs.Ensure<NavMeshVolume>(volume).NavMesh = again;
        Run(2);
        Ecs.Set(fourth, Transform.At(new Double3(-5, 0, 3)));
        Run(2);
        OntoTheLink(fourth, 2);
        Ecs.Ensure<NavMeshVolume>(volume).NavMesh = 0;
        Run(2);
        Assert.Equal(link, Navigation.GetLink(fourth));
        Ecs.Set(fourth, Transform.At(new Double3(-5, 0, 3)));
        Run(2);
        Assert.Equal(0ul, Navigation.GetLink(fourth).Id);
        Assert.Equal(new Double3(-5, 0, 3), PositionOf(fourth));
    }

    [Theory]
    [InlineData(0f, 2f, 0.5f)]
    [InlineData(2f, 0f, 0.5f)]
    [InlineData(1f, 1f, 3f)]
    public void TheTopOfAJumpIsItsHeightOverTheHigherEnd(float from, float to, float height)
    {
        float top = float.MinValue;
        Vector3 start = new(0, from, 0), end = new(4, to, 0);
        for (int i = 0; i <= 1000; i++)
        {
            top = MathF.Max(top, NavLink.PointOn(NavLinkMotion.Jump, start, end, height, i / 1000f).Y);
        }

        Assert.Equal(MathF.Max(from, to) + height, top, 0.001f);
        Assert.Equal(start, NavLink.PointOn(NavLinkMotion.Jump, start, end, height, 0));
        Assert.Equal(end, NavLink.PointOn(NavLinkMotion.Jump, start, end, height, 1));
        Assert.Equal(new Vector3(2, (from + to) / 2, 0), NavLink.PointOn(NavLinkMotion.Walk, start, end, height, 0.5f));
    }
}
