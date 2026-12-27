using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Effects;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Xunit;
using Entity = Weft.Reflection.Entity;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Rendering.Tests;

/// <summary>What the particle system works out on the CPU: how many particles each emitter spawns over time, when an instance is done, and what the renderer is handed. A real ECS world, no GPU.</summary>
public sealed class ParticleSystemTests : IDisposable
{
    // Steps of a power of two, so that the ages are exact.
    private const float Quarter = 0.25f;

    private readonly string _folder = Directory.CreateTempSubdirectory("weft-particles").FullName;
    private readonly VirtualFileSystem _files = new();
    private readonly World _world;
    private readonly EffectLibrary _effects;
    private readonly ParticleSystem _system;
    private readonly List<ParticleStep> _steps = [];
    private readonly List<int> _spawns = [];

    public ParticleSystemTests()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        _files.Mount("res://", new DirectorySource(_folder, writable: true));
        _world = new World();
        _effects = new EffectLibrary(_files, new ContentLoader(_files));
        _system = new ParticleSystem(_world, _effects);
    }

    public void Dispose()
    {
        _system.Dispose();
        _effects.Dispose();
        _world.Dispose();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder is not a test failure.
        }
    }

    private uint Effect(string name, string emitters)
    {
        File.WriteAllText(Path.Combine(_folder, name + ".wfx"), $"<Effect version=\"1\">{emitters}</Effect>");
        return _effects.Load($"res://{name}.wfx");
    }

    private Entity Spawn(uint effect, ParticleEmitter? component = null, Double3 position = default)
    {
        Entity entity = _world.CreateEntity();
        _world.Set(entity, Transform.At(position));
        ParticleEmitter value = component ?? default;
        value.Effect = effect;
        _world.Set(entity, value);
        return entity;
    }

    private void Update(float dt)
    {
        _world.Progress(0f); // composes the transforms
        _system.Update(dt);
    }

    // The spawn counts of every instance's step since the last take, for an effect of one emitter: [instance][emitter].
    private ParticleStep[] Take()
    {
        _steps.Clear();
        _spawns.Clear();
        _system.TakeSteps(_steps, _spawns);
        return [.. _steps];
    }

    private int[] SpawnsOf(ParticleStep step) => [.. step.SpawnsIn(_spawns)];

    // The particles an emitter spawned over a run of updates, counting from each update's own step.
    private List<int> Counts(Entity entity, int updates, float dt)
    {
        var counts = new List<int>();
        for (int i = 0; i < updates; i++)
        {
            Update(dt);
            ParticleStep step = Take().Single(s => s.Key == entity.Id);
            counts.Add(SpawnsOf(step).Sum());
        }

        return counts;
    }

    // ---- Spawn counts -------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ARateSpawnsAWholeNumberOfParticlesAndCarriesTheFractions()
    {
        Entity e = Spawn(Effect("rate", "<Emitter loop=\"false\"><Spawn rate=\"10\"/></Emitter>"));

        Assert.Equal([2, 3, 2, 3, 0, 0], Counts(e, 6, Quarter));      // 2.5 a step: the half is kept
    }

    [Fact]
    public void ABurstGoesOffAtItsTimeAndAgainForItsCyclesAWholeIntervalLater()
    {
        Entity e = Spawn(Effect("burst", "<Emitter loop=\"false\" duration=\"2\"><Spawn rate=\"0\"><Burst time=\"0.5\" count=\"7\" cycles=\"3\" interval=\"0.5\"/></Spawn></Emitter>"));

        Assert.Equal([0, 0, 7, 0, 7, 0, 7, 0, 0, 0], Counts(e, 10, Quarter));
    }

    [Fact]
    public void ABurstWithCyclesZeroRepeatsForAsLongAsTheEmitterPlaysAndNoLonger()
    {
        Entity e = Spawn(Effect("forever", "<Emitter loop=\"false\" duration=\"2\"><Spawn rate=\"0\"><Burst time=\"0.5\" count=\"4\" cycles=\"0\" interval=\"0.5\"/></Spawn></Emitter>"));

        Assert.Equal(12, Counts(e, 12, Quarter).Sum());                  // at 0.5, 1 and 1.5: not at 2, the emitter is done
    }

    [Fact]
    public void ABurstAfterTheEmitterHasStoppedNeverGoesOff()
    {
        Entity e = Spawn(Effect("late", "<Emitter loop=\"false\" duration=\"1\"><Spawn rate=\"0\"><Burst time=\"1\" count=\"9\"/><Burst time=\"5\" count=\"9\"/></Spawn></Emitter>"));

        Assert.Equal(0, Counts(e, 24, Quarter).Sum());
    }

    [Fact]
    public void TheDelayHoldsBackTheRateAndTheBursts()
    {
        Entity e = Spawn(Effect("delay", "<Emitter loop=\"false\" delay=\"0.5\"><Spawn rate=\"8\"><Burst time=\"0\" count=\"3\"/></Spawn></Emitter>"));

        Assert.Equal([0, 0, 5, 2, 2, 2, 0, 0], Counts(e, 8, Quarter));    // the burst at the end of the delay, then 8 a second for one second
    }

    [Fact]
    public void ALoopingEmitterStartsAgainAndSoDoItsBursts()
    {
        Entity e = Spawn(Effect("loop", "<Emitter duration=\"1\"><Spawn rate=\"0\"><Burst time=\"0\" count=\"5\"/></Spawn></Emitter>"));

        Assert.Equal([5, 0, 5, 0, 5, 0], Counts(e, 6, 0.5f));
    }

    [Fact]
    public void ALoopingEmitterWithADelayHasThatDelayInEveryCycle()
    {
        Entity e = Spawn(Effect("loopdelay", "<Emitter duration=\"0.5\" delay=\"0.5\"><Spawn rate=\"8\"/></Emitter>"));

        Assert.Equal([0, 0, 2, 2, 0, 0, 2, 2], Counts(e, 8, Quarter));     // a cycle is the delay and the duration, a second here
    }

    [Fact]
    public void AStepLongerThanTheDurationSpansTheCyclesItHolds()
    {
        // 4 cycles of 0.5 s in one step: the rate for all of it, and the burst of each cycle.
        Entity a = Spawn(Effect("long", "<Emitter duration=\"0.5\"><Spawn rate=\"10\"><Burst count=\"3\"/></Spawn></Emitter>"));
        Update(2f);
        Assert.Equal(20 + 4 * 3, SpawnsOf(Take().Single(s => s.Key == a.Id)).Sum());

        // With a delay the cycle is a second and only half of it spawns: 2 whole cycles and a quarter of the third, which is in the delay.
        Entity b = Spawn(Effect("longdelay", "<Emitter duration=\"0.5\" delay=\"0.5\"><Spawn rate=\"10\"><Burst count=\"1\"/></Spawn></Emitter>"));
        Update(2.25f);
        ParticleStep step = Take().Single(s => s.Key == b.Id);
        Assert.Equal(10 + 2, SpawnsOf(step).Sum());                  // 10 a second for 1 s, and bursts at 0.5 and 1.5
    }

    [Fact]
    public void AStepThatStartsInTheMiddleOfACycleAndEndsInAnotherCountsBothParts()
    {
        Entity e = Spawn(Effect("middle", "<Emitter duration=\"1\"><Spawn rate=\"4\"/></Emitter>"));
        Update(0.75f);
        Take();
        Update(0.75f);           // 0.25 s left of the cycle and 0.5 s of the next
        Assert.Equal(3, SpawnsOf(Take().Single(s => s.Key == e.Id)).Sum());
    }

    [Fact]
    public void AnEmitterThatPrewarmsSpawnsItsLastSpanAtOnceInItsFirstStep()
    {
        uint fire = Effect("prewarm", "<Emitter prewarm=\"true\" duration=\"2\"><Spawn rate=\"10\"/><Lifetime min=\"3\" max=\"3\"/></Emitter>");
        Entity e = Spawn(fire);
        Update(0f);
        ParticleStep first = Take().Single();
        Assert.True(first.Started);
        Assert.Equal(20, SpawnsOf(first).Sum());                      // the 2 seconds it ran already
        Assert.Equal(2f, first.PrewarmSeconds);
        Assert.Equal(0f, first.Dt);

        Update(Quarter);
        ParticleStep next = Take().Single();
        Assert.Equal(2, SpawnsOf(next).Sum());                         // from here on 2.5 a step: 2 and 3 alternate
        Assert.Equal(0f, next.PrewarmSeconds);
        Assert.False(next.Started);
        _ = e;
    }

    [Fact]
    public void AShortLifeShortensThePrewarmAndItsBursts()
    {
        Spawn(Effect("prewarmshort", "<Emitter prewarm=\"true\" duration=\"2\"><Spawn rate=\"10\"><Burst time=\"1.5\" count=\"4\"/><Burst time=\"0.5\" count=\"100\"/></Spawn><Lifetime min=\"1\" max=\"1\"/></Emitter>"));
        Update(0f);

        ParticleStep step = Take().Single();
        Assert.Equal(10 + 4, SpawnsOf(step).Sum());                   // the last second: 10 from the rate and the burst at 1.5, not the one at 0.5
        Assert.Equal(1f, step.PrewarmSeconds);
    }

    [Fact]
    public void AnEmitterThatDoesNotLoopDoesNotPrewarm()
    {
        Spawn(Effect("noprewarm", "<Emitter prewarm=\"true\" loop=\"false\"><Spawn rate=\"10\"/></Emitter>"));
        Update(0f);

        ParticleStep step = Take().Single();
        Assert.Equal(0, SpawnsOf(step).Sum());
        Assert.Equal(0f, step.PrewarmSeconds);
    }

    [Fact]
    public void APausedEffectDoesNotAgeSpawnOrAdvance()
    {
        Entity e = Spawn(Effect("pause", "<Emitter><Spawn rate=\"8\"/></Emitter>"));
        Assert.Equal([2, 2], Counts(e, 2, Quarter));

        _world.Set(e, new ParticleEmitter { Effect = _world.Get<ParticleEmitter>(e).Effect, Paused = true });
        Update(Quarter);
        Update(Quarter);
        ParticleStep paused = Take().Single();
        Assert.Equal(0, SpawnsOf(paused).Sum());
        Assert.Equal(0f, paused.Dt);                                   // nothing moves on the GPU either
        Assert.Equal(0.5f, paused.Age);

        _world.Set(e, new ParticleEmitter { Effect = _world.Get<ParticleEmitter>(e).Effect });
        Assert.Equal([2, 2], Counts(e, 2, Quarter));
    }

    [Fact]
    public void SpawnScaleScalesTheRateAndTheBurstsAndZeroIsOne()
    {
        uint effect = Effect("scale", "<Emitter loop=\"false\"><Spawn rate=\"10\"><Burst count=\"5\"/></Spawn></Emitter>");
        Entity one = Spawn(effect);
        Entity zero = Spawn(effect, new ParticleEmitter { SpawnScale = 0f });
        Entity two = Spawn(effect, new ParticleEmitter { SpawnScale = 2f });
        Entity half = Spawn(effect, new ParticleEmitter { SpawnScale = 0.5f });
        Update(1f);

        ParticleStep[] steps = Take();
        int Total(Entity entity) => SpawnsOf(steps.Single(s => s.Key == entity.Id)).Sum();
        Assert.Equal(15, Total(one));
        Assert.Equal(15, Total(zero));
        Assert.Equal(30, Total(two));
        Assert.Equal(5 + 3, Total(half));                              // half of 10 a second, and half of 5 rounded to 3
    }

    [Fact]
    public void AnEmitterThatMovesSpawnsByTheDistanceItMovedAndPassesItsVelocityOn()
    {
        Entity e = Spawn(Effect("distance", "<Emitter><Spawn rate=\"0\" rateOverDistance=\"3\"/></Emitter>"), position: new Double3(0, 0, 0));
        Update(Quarter);
        Take();

        _world.Set(e, Transform.At(new Double3(2, 0, 0)));
        Update(0.5f);
        ParticleStep step = Take().Single();
        Assert.Equal(6, SpawnsOf(step).Sum());                          // 2 metres at 3 a metre
        Assert.Equal(new Vector3(4, 0, 0), step.Velocity);               // 2 m in half a second
        Assert.Equal(new Double3(2, 0, 0), step.Position);

        Update(Quarter);
        Assert.Equal(Vector3.Zero, Take().Single().Velocity);            // it stood still
    }

    [Fact]
    public void ASpawnCountIsNeverMoreThanTheCapacityOfTheEmitter()
    {
        Entity e = Spawn(Effect("capacity", "<Emitter capacity=\"50\"><Spawn rate=\"1000\"/></Emitter>"));
        Update(1f);

        Assert.Equal(50, SpawnsOf(Take().Single(s => s.Key == e.Id)).Sum());
    }

    // ---- Merging ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void UpdatesTakenTogetherAreTheSameAsOneStepAndAsTheSameUpdatesTakenOneByOne()
    {
        const string Emitters = "<Emitter duration=\"1\" delay=\"0.25\"><Spawn rate=\"6\" rateOverDistance=\"2\"><Burst time=\"0.25\" count=\"3\" cycles=\"2\" interval=\"0.25\"/></Spawn></Emitter><Emitter loop=\"false\"><Spawn rate=\"3\"/></Emitter>";
        const string Still = "<Emitter duration=\"1\" delay=\"0.25\"><Spawn rate=\"6\"><Burst time=\"0.25\" count=\"3\" cycles=\"2\" interval=\"0.25\"/></Spawn></Emitter><Emitter loop=\"false\"><Spawn rate=\"3\"/></Emitter>";
        float[] steps = [0.25f, 0.5f, 0.125f, 0.375f, 0.75f, 0.25f, 0.5f, 0.125f, 0.625f];
        Double3 Where(int i) => new(i * 0.5, 0, 0);

        Run one = Play(Emitters, steps, takeEach: true, Where);
        Run together = Play(Emitters, steps, takeEach: false, Where);
        Run stillOne = Play(Still, steps, takeEach: true, Where);
        Run big = Play(Still, [steps.Sum()], takeEach: false, _ => Where(steps.Length - 1));

        Assert.Equal(one.Spawns, together.Spawns);
        Assert.Equal(one.Dt, together.Dt, 5);
        Assert.Equal(steps.Sum(), big.Dt, 5);
        Assert.Equal(one.Last.Age, together.Last.Age);
        Assert.Equal(one.Last.Position, together.Last.Position);
        Assert.Equal(one.Last.Velocity, together.Last.Velocity);
        Assert.Equal(stillOne.Spawns, big.Spawns);                         // the rate and the bursts of the schedule do not depend on how time was cut
        Assert.True(one.Spawns[0] > stillOne.Spawns[0]);                  // and the distance moved adds to them
    }

    private sealed record Run(int[] Spawns, float Dt, ParticleStep Last);

    private static Run Play(string emitters, float[] dts, bool takeEach, Func<int, Double3> where)
    {
        using var rig = new ParticleSystemTests();
        uint effect = rig.Effect("merge", emitters);
        Entity e = rig.Spawn(effect);
        int[] total = new int[2];
        float dt = 0;
        ParticleStep last = default;
        for (int i = 0; i < dts.Length; i++)
        {
            rig._world.Set(e, Transform.At(where(i)));
            rig.Update(dts[i]);
            if (takeEach)
            {
                Collect(rig, e, total, ref dt, ref last);
            }
        }

        if (!takeEach)
        {
            Collect(rig, e, total, ref dt, ref last);
        }

        return new Run(total, dt, last);
    }

    private static void Collect(ParticleSystemTests rig, Entity e, int[] total, ref float dt, ref ParticleStep last)
    {
        ParticleStep step = rig.Take().Single(s => s.Key == e.Id);
        int[] counts = rig.SpawnsOf(step);
        total[0] += counts[0];
        total[1] += counts[1];
        dt += step.Dt;
        last = step;
    }

    [Fact]
    public void AFlagsAreKeptUntilTheStepIsTakenAndThenCleared()
    {
        Entity e = Spawn(Effect("flags", "<Emitter><Spawn rate=\"4\"/></Emitter>"));
        Update(Quarter);
        Update(Quarter);
        ParticleStep both = Take().Single();
        Assert.True(both.Started);                                       // the first update of the two began it
        Assert.True(both.Cleared);
        Assert.Equal(0.5f, both.Dt);
        Assert.Equal(2, SpawnsOf(both).Sum());

        Update(Quarter);
        ParticleStep next = Take().Single();
        Assert.False(next.Started);
        Assert.False(next.Cleared);
        Assert.False(next.Ended);
        Assert.Equal(Quarter, next.Dt);
        Assert.Equal(0.75f, next.Age);
        _ = e;
    }

    [Fact]
    public void EveryLiveInstanceIsInEveryStepAlsoWhenItDidNothing()
    {
        Entity a = Spawn(Effect("a", "<Emitter loop=\"false\"><Spawn rate=\"4\"/></Emitter>"));
        Entity b = Spawn(Effect("b", "<Emitter><Spawn rate=\"0\"/></Emitter>"), new ParticleEmitter { Seed = 77 });
        Update(Quarter);
        Take();

        ParticleStep[] steps = Take();                                           // nothing happened since the last take...
        Assert.All(steps, s => Assert.Equal((0f, 0), (s.Dt, SpawnsOf(s).Sum())));
        Assert.Equal(new[] { a.Id, b.Id }.Order(), steps.Select(s => s.Key).Order());   // ...and both are there
        Assert.All(steps, s => Assert.NotNull(s.Effect));
        Assert.Equal(77u, steps.Single(s => s.Key == b.Id).Seed);
        Assert.NotEqual(0u, steps.Single(s => s.Key == a.Id).Seed);            // an entity's own seed when the component has none
        Assert.NotEqual(steps.Single(s => s.Key == a.Id).Seed, steps.Single(s => s.Key == b.Id).Seed);
        Assert.Equal(_effects.Find(_world.Get<ParticleEmitter>(a).Effect), steps.Single(s => s.Key == a.Id).Effect);
        Assert.Equal(1u, steps[0].Revision);
        Assert.Equal(1, steps.Single(s => s.Key == a.Id).SpawnCount);          // a count for each emitter of the effect
    }

    // ---- Finishing, stopping, restarting ------------------------------------------------------------------------------------------

    [Fact]
    public void ANonLoopingEffectIsDoneWhenItsTimeIsOutAndItsLastParticleHasDied()
    {
        Entity e = Spawn(Effect("done", "<Emitter loop=\"false\"><Spawn rate=\"8\"/><Lifetime min=\"0.5\" max=\"0.5\"/></Emitter>"));

        Assert.True(_system.IsPlaying(e));                              // before its first update
        for (int i = 0; i < 5; i++)
        {
            Update(Quarter);
            Assert.True(_system.IsPlaying(e), $"after {(i + 1) * Quarter} s");   // spawning until 1 s, and the last particle lives to 1.5 s
        }

        Update(Quarter);
        Assert.False(_system.IsPlaying(e));                                   // at 1.5 s
        Assert.True(_world.IsAlive(e));                                   // it is only destroyed when asked
    }

    [Fact]
    public void ALoopingEffectIsNeverDone()
    {
        Entity e = Spawn(Effect("never", "<Emitter><Spawn rate=\"1\"/><Lifetime min=\"0.1\" max=\"0.1\"/></Emitter>"), new ParticleEmitter { DestroyWhenDone = true });
        for (int i = 0; i < 40; i++)
        {
            Update(Quarter);
        }

        Assert.True(_system.IsPlaying(e));
        Assert.True(_world.IsAlive(e));
    }

    [Fact]
    public void AnEntityThatDestroysItselfWhenDoneIsDestroyedOnceItIs()
    {
        Entity e = Spawn(Effect("once", "<Emitter loop=\"false\" duration=\"0.5\"><Spawn rate=\"8\"/><Lifetime min=\"0.25\" max=\"0.25\"/></Emitter>"), new ParticleEmitter { DestroyWhenDone = true });
        for (int i = 0; i < 2; i++)
        {
            Update(Quarter);
            Assert.True(_world.IsAlive(e));
            Assert.False(Assert.Single(Take()).Ended);                    // the renderer plays it
        }

        Update(Quarter);                                                  // 0.75 s: spawned until 0.5 s, and the last particle lived 0.25 s
        Assert.False(_world.IsAlive(e));
        Assert.Equal(0, _system.InstanceCount);
        ParticleStep[] steps = Take();
        ParticleStep ended = Assert.Single(steps);
        Assert.True(ended.Ended);
        Assert.Equal(e.Id, ended.Key);
        Assert.False(_system.IsPlaying(e));
        Assert.Empty(Take());                                              // told once
    }

    [Fact]
    public void StopEndsTheSpawningAndTheEffectIsDoneWhenWhatIsAliveHasDied()
    {
        Entity e = Spawn(Effect("stop", "<Emitter><Spawn rate=\"8\"/><Lifetime min=\"0.5\" max=\"0.5\"/></Emitter>"));
        Update(Quarter);
        Update(Quarter);
        Take();

        _system.Stop(e);
        Update(Quarter);
        Assert.Equal(0, SpawnsOf(Take().Single()).Sum());
        Assert.True(_system.IsPlaying(e));                                // particles are alive
        Update(Quarter);
        Assert.False(_system.IsPlaying(e));                               // the last was spawned at 0.5 s and lives to 1 s
        Assert.True(_world.IsAlive(e));
    }

    [Fact]
    public void StopWithClearRemovesTheParticlesAtOnceAndFinishesTheEffect()
    {
        Entity e = Spawn(Effect("clear", "<Emitter><Spawn rate=\"8\"/><Lifetime min=\"5\" max=\"5\"/></Emitter>"), new ParticleEmitter { DestroyWhenDone = true });
        Update(Quarter);
        Update(Quarter);
        Take();

        _system.Stop(e, clear: true);
        Assert.False(_system.IsPlaying(e));
        ParticleStep step = Take().Single();
        Assert.True(step.Cleared);
        Assert.Equal(0, step.Dt);
        Assert.Equal(0, SpawnsOf(step).Sum());
        Update(Quarter);
        Assert.False(_world.IsAlive(e));                                   // done, so destroyed
    }

    // ---- What a tool that previews effects uses ---------------------------------------------------------------------------------

    [Fact]
    public void AFilterKeepsTheEmittersItRefusesFromPlayingAndTheyBeginAgainWhenItAcceptsThem()
    {
        uint effect = Effect("filtered", "<Emitter><Spawn rate=\"8\"/></Emitter>");
        Entity wanted = Spawn(effect);
        Entity refused = Spawn(effect);
        bool refuse = true;
        _system.Filter = e => e != refused || !refuse;

        Update(Quarter);
        Update(Quarter);
        ParticleStep only = Take().Single();
        Assert.Equal(wanted.Id, only.Key);
        Assert.Equal(1, _system.InstanceCount);
        Assert.Equal(Quarter * 2, only.Dt);

        refuse = false;
        Update(Quarter);
        ParticleStep[] both = Take();
        Assert.Equal(2, both.Length);
        ParticleStep begun = both.Single(step => step.Key == refused.Id);
        Assert.True(begun.Started);                                         // from its start, as if it had just been made
        Assert.Equal(Quarter, begun.Age);

        refuse = true;
        Update(Quarter);
        ParticleStep[] again = Take();
        Assert.Contains(again, step => step.Ended && step.Key == refused.Id);   // the renderer is told it is over
        Assert.Equal(1, _system.InstanceCount);
    }

    [Fact]
    public void AFinishedEmitterIsKeptWhenTheSystemDoesNotDestroyFinishedOnesAndRestartPlaysItAgain()
    {
        Entity e = Spawn(Effect("kept", "<Emitter loop=\"false\" duration=\"0.5\"><Spawn rate=\"8\"/><Lifetime min=\"0.25\" max=\"0.25\"/></Emitter>"), new ParticleEmitter { DestroyWhenDone = true });
        _system.DestroysFinished = false;
        for (int i = 0; i < 6; i++)
        {
            Update(Quarter);
        }

        Assert.True(_world.IsAlive(e));
        Assert.False(_system.IsPlaying(e));
        var finished = new List<Entity>();
        _system.FinishedEntities(finished);
        Assert.Equal([e], finished);

        _system.Restart(e);
        Assert.True(_system.IsPlaying(e));
        finished.Clear();
        _system.FinishedEntities(finished);
        Assert.Empty(finished);
        Update(Quarter);
        Assert.True(_world.IsAlive(e));
        Assert.Equal(1, _system.InstanceCount);
    }

    [Fact]
    public void AStoppedEmitterSaysSoUntilItIsRestarted()
    {
        Entity e = Spawn(Effect("stopped", "<Emitter><Spawn rate=\"8\"/><Lifetime min=\"0.25\" max=\"0.25\"/></Emitter>"));
        Update(Quarter);
        Assert.False(_system.IsStopped(e));

        _system.Stop(e);
        Assert.True(_system.IsStopped(e));
        Update(Quarter);
        Update(Quarter);
        Assert.True(_system.IsStopped(e));

        _system.Restart(e);
        Assert.False(_system.IsStopped(e));
        Assert.False(_system.IsStopped(_world.CreateEntity()));              // an entity with no instance is not stopped
    }

    [Fact]
    public void StopBeforeTheFirstUpdateStopsItBeforeItSpawnsAnything()
    {
        Entity e = Spawn(Effect("early", "<Emitter><Spawn rate=\"8\"/></Emitter>"));
        _world.Progress(0f);
        _system.Stop(e);
        Update(1f);

        Assert.Equal(0, SpawnsOf(Take().Single()).Sum());
    }

    [Fact]
    public void RestartPlaysFromTheStartAgainAndClearsWhatWasAlive()
    {
        Entity e = Spawn(Effect("restart", "<Emitter loop=\"false\" duration=\"0.5\"><Spawn rate=\"8\"/><Lifetime min=\"0.25\" max=\"0.25\"/></Emitter>"));
        for (int i = 0; i < 4; i++)
        {
            Update(Quarter);
        }

        Take();
        Assert.False(_system.IsPlaying(e));

        _system.Restart(e);
        Assert.True(_system.IsPlaying(e));
        Update(Quarter);
        ParticleStep step = Take().Single();
        Assert.True(step.Cleared);
        Assert.Equal(Quarter, step.Age);
        Assert.Equal(2, SpawnsOf(step).Sum());                              // from the start, not what was pending before
    }

    [Fact]
    public void AnotherEffectOrAnEditedFileBeginsTheInstanceAgain()
    {
        uint first = Effect("first", "<Emitter><Spawn rate=\"4\"/></Emitter>");
        uint second = Effect("second", "<Emitter><Spawn rate=\"8\"/></Emitter>");
        Entity e = Spawn(first);
        Update(Quarter);
        Update(Quarter);
        Take();

        _world.Set(e, new ParticleEmitter { Effect = second });
        Update(Quarter);
        ParticleStep switched = Take().Single();
        Assert.True(switched.Started);
        Assert.True(switched.Cleared);
        Assert.Equal(Quarter, switched.Age);
        Assert.Equal(2, SpawnsOf(switched).Sum());

        File.WriteAllText(Path.Combine(_folder, "second.wfx"), "<Effect version=\"1\"><Emitter><Spawn rate=\"16\"/></Emitter><Emitter/></Effect>");
        Assert.True(_effects.Reload("res://second.wfx"));
        Update(Quarter);
        ParticleStep edited = Take().Single();
        Assert.True(edited.Cleared);
        Assert.Equal(2u, edited.Revision);
        Assert.Equal(2, edited.SpawnCount);                                  // the emitters of the new file
        Assert.Equal(4, SpawnsOf(edited)[0]);
        Assert.Equal(Quarter, edited.Age);
    }

    [Fact]
    public void ARemovedComponentADestroyedEntityAndAnEffectThatIsNotThereEndTheInstance()
    {
        uint effect = Effect("ends", "<Emitter><Spawn rate=\"4\"/></Emitter>");
        Entity removed = Spawn(effect);
        Entity destroyed = Spawn(effect);
        Entity unset = Spawn(effect);
        Update(Quarter);
        Take();
        Assert.Equal(3, _system.InstanceCount);

        _world.Remove<ParticleEmitter>(removed);
        _world.Destroy(destroyed);
        _world.Set(unset, new ParticleEmitter());                              // no effect: nothing to play
        Update(Quarter);

        Assert.Equal(0, _system.InstanceCount);
        ParticleStep[] steps = Take();
        Assert.Equal(3, steps.Length);
        Assert.All(steps, s => Assert.True(s.Ended));
        Assert.Equal(new[] { removed.Id, destroyed.Id, unset.Id }.Order(), steps.Select(s => s.Key).Order());
        Assert.All(steps, s => Assert.NotNull(s.Effect));                       // what to give back is named
        Assert.Empty(Take());
    }

    [Fact]
    public void AnEffectThatDoesNotLoadPlaysNothingAndOneThatLoadsLaterStarts()
    {
        File.WriteAllText(Path.Combine(_folder, "broken.wfx"), "<Effect><Emitter wobble=\"1\"/></Effect>");
        uint id = _effects.Load("res://broken.wfx");
        Entity e = Spawn(id);
        Update(Quarter);

        Assert.Empty(Take());
        Assert.Equal(0, _system.InstanceCount);

        File.WriteAllText(Path.Combine(_folder, "broken.wfx"), "<Effect><Emitter><Spawn rate=\"4\"/></Emitter></Effect>");
        Assert.True(_effects.Reload("res://broken.wfx"));
        Update(Quarter);
        ParticleStep step = Take().Single();
        Assert.Equal(e.Id, step.Key);
        Assert.True(step.Started);
    }

    [Fact]
    public void NoTimeAtAllMovesNothing()
    {
        Entity e = Spawn(Effect("frozen", "<Emitter><Spawn rate=\"8\"/></Emitter>"));
        Update(0f);
        Update(-1f);
        Update(float.NaN);

        ParticleStep step = Take().Single();
        Assert.Equal(0f, step.Dt);
        Assert.Equal(0, SpawnsOf(step).Sum());
        Assert.Equal(0f, step.Age);
        Assert.True(_system.IsPlaying(e));
    }

    // ---- Playing an effect once -----------------------------------------------------------------------------------------------------

    [Fact]
    public void PlayMakesAnEntityThatPlaysOnceAtThePlaceAndIsDestroyedWhenDone()
    {
        uint effect = Effect("burstonce", "<Emitter loop=\"false\" duration=\"0.25\"><Spawn rate=\"0\"><Burst count=\"6\"/></Spawn><Lifetime min=\"0.25\" max=\"0.25\"/></Emitter>");
        Entity e = _system.Play(effect, new Double3(1, 2, 3), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f));

        Assert.True(_world.Has<Transform>(e));
        Assert.True(_world.Get<ParticleEmitter>(e).DestroyWhenDone);
        Assert.Equal(effect, _world.Get<ParticleEmitter>(e).Effect);
        Assert.Equal(new Double3(1, 2, 3), _world.Get<Transform>(e).Position);
        Assert.True(_system.IsPlaying(e));

        Update(Quarter);
        ParticleStep step = Take().Single();
        Assert.Equal(6, SpawnsOf(step).Sum());
        Assert.Equal(new Double3(1, 2, 3), step.Position);
        Assert.True(Quaternion.Dot(Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f), step.Rotation) > 0.9999f);
        Update(Quarter);
        Assert.False(_world.IsAlive(e));

        // No rotation (a quaternion of zeros, what a script that leaves it out gives) is no turn.
        Entity straight = _system.Play(effect, Double3.Zero, default);
        Assert.Equal(Quaternion.Identity, _world.Get<Transform>(straight).Rotation);
    }

    [Fact]
    public void AnEffectThatEndsWithNoRendererLeavesNothingBehind()
    {
        uint effect = Effect("puff", "<Emitter loop=\"false\" duration=\"0.25\"><Lifetime min=\"0.25\" max=\"0.25\"/><Spawn rate=\"10\"/></Emitter>");
        for (int i = 0; i < 20; i++)
        {
            _system.Play(effect, Double3.Zero);
            Update(Quarter);
            Update(Quarter);
            Update(Quarter);
        }

        Assert.Equal(0, _system.InstanceCount);
        Assert.Empty(Take()); // a dedicated server never takes the steps: what it never handed out is not kept for a renderer

        Entity seen = _system.Play(effect, Double3.Zero);
        Update(Quarter);
        Assert.Single(Take());
        Update(Quarter);
        Update(Quarter);
        Assert.Equal(seen.Id, Assert.Single(Take(), s => s.Ended).Key);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void AnEffectPlayedAfterTheTransformsWereComposedBeginsWhereItIs(bool underAParent, bool stopped)
    {
        uint effect = Effect("step", "<Emitter loop=\"false\"><Spawn rate=\"0\" rateOverDistance=\"1\"><Burst time=\"0\" count=\"5\"/></Spawn></Emitter>");
        Entity parent = _world.CreateEntity();
        _world.Set(parent, Transform.At(new Double3(100, 0, 0)));
        _world.Progress(0f);

        // As a handler of animation.event_fired does: the world has been stepped, the particles have not.
        Entity e = _system.Play(effect, new Double3(10, 20, 30));
        Double3 where = new(10, 20, 30);
        if (underAParent)
        {
            _world.SetParent(e, parent);
            where = new Double3(110, 20, 30);
        }

        if (stopped)
        {
            _system.Stop(e);
        }

        _system.Update(Quarter);

        ParticleStep first = Take().Single(s => s.Key == e.Id);
        Assert.Equal(where, first.Position);
        Assert.Equal(Vector3.One, first.Scale);
        Update(Quarter);
        ParticleStep second = Take().Single(s => s.Key == e.Id);
        Assert.Equal(where, second.Position);
        Assert.Equal(Vector3.Zero, second.Velocity);      // it did not come from anywhere
        Assert.Equal(0, SpawnsOf(second).Sum());
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void AFrameAtAPositionThatIsNoneDoesNotBreakTheEmitter(double bad)
    {
        uint effect = Effect("trail", "<Emitter><Spawn rate=\"0\" rateOverDistance=\"4\"/></Emitter>");
        Entity e = Spawn(effect, position: new Double3(1, 0, 0));
        Entity late = Spawn(effect, position: new Double3(bad, 0, 0));      // its first frame is the bad one
        ParticleStep Step(Entity entity, double x)
        {
            _world.Set(entity, Transform.At(new Double3(x, 0, 0)));
            Update(Quarter);
            return Take().Single(s => s.Key == entity.Id);
        }

        Step(e, 1);
        ParticleStep broken = Step(e, bad);
        Assert.Equal(new Double3(1, 0, 0), broken.Position);
        Assert.Equal(Vector3.Zero, broken.Velocity);
        ParticleStep back = Step(e, 2);
        Assert.Equal(new Double3(2, 0, 0), back.Position);
        Assert.Equal([4], SpawnsOf(back));                                  // a metre from where it was

        Assert.Equal([0], SpawnsOf(Step(late, 50)));                        // it begins there
        Assert.Equal([8], SpawnsOf(Step(late, 52)));
    }

    [Fact]
    public void AnUpdateOfEffectsThatPlayMakesNoGarbage()
    {
        uint effect = Effect("steady", "<Emitter><Spawn rate=\"10\"><Burst time=\"0.5\" count=\"3\" cycles=\"0\" interval=\"0.5\"/></Spawn></Emitter><Emitter><Spawn rate=\"3\"/></Emitter>");
        for (int i = 0; i < 100; i++)
        {
            Spawn(effect);
        }

        for (int i = 0; i < 10; i++)
        {
            Update(Quarter);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
        {
            _system.Update(Quarter);
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100); // for 1000 steps
    }
}
