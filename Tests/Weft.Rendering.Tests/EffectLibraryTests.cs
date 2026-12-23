using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Effects;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Reflection;
using Xunit;
using Entity = Weft.Reflection.Entity;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Rendering.Tests;

/// <summary>The effects entities and scripts load: ids by path, files read when first needed and again when they or a curve they name change, and the calls of the <c>effects</c> global. No GPU.</summary>
public sealed class EffectLibraryTests : IDisposable
{
    // Only what this test's thread logs: the log is the process's, and the tests of other classes, which run at the same time, log effects of their own (a reload's "read again").
    private sealed class Sink : ILogSink
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;

        public List<LogEntry> Entries { get; } = [];

        public void Write(in LogEntry entry)
        {
            if (entry.Category == "Effects" && Environment.CurrentManagedThreadId == _thread)
            {
                lock (Entries)
                {
                    Entries.Add(entry);
                }
            }
        }
    }

    private readonly string _folder = Directory.CreateTempSubdirectory("weft-effect-library").FullName;
    private readonly VirtualFileSystem _files = new();
    private readonly EffectLibrary _effects;

    public EffectLibraryTests()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        _files.Mount("res://", new DirectorySource(_folder, writable: true));
        _effects = new EffectLibrary(_files, new ContentLoader(_files));
    }

    public void Dispose()
    {
        _effects.Dispose();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder is not a test failure.
        }
    }

    private void Write(string name, string text)
    {
        string path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static List<LogEntry> Logged(Action action)
    {
        var sink = new Sink();
        Log.AddSink(sink);
        try
        {
            action();
        }
        finally
        {
            Log.RemoveSink(sink);
        }

        return sink.Entries;
    }

    [Fact]
    public void AnEffectHasOneIdForItsPathAndTheFileHasToExist()
    {
        Write("fx/fire.wfx", "<Effect><Emitter/></Effect>");
        Write("fx/smoke.wfx", "<Effect><Emitter/></Effect>");

        uint fire = _effects.Load("res://fx/fire.wfx");
        uint smoke = _effects.Load("res://fx/smoke.wfx");
        Assert.NotEqual(0u, fire);
        Assert.NotEqual(fire, smoke);
        Assert.Equal(fire, _effects.Load("res://fx/fire.wfx"));
        Assert.Equal(fire, _effects.Load("res://fx/../fx/fire.wfx"));
        Assert.Equal("res://fx/fire.wfx", _effects.PathOf(fire));
        Assert.Equal(smoke, _effects.IdOf("res://fx/smoke.wfx"));
        Assert.Equal(0u, _effects.IdOf("res://fx/nothing.wfx"));
        Assert.Null(_effects.PathOf(999));
        Assert.Equal(2, _effects.Count);
        Assert.Equal(["res://fx/fire.wfx", "res://fx/smoke.wfx"], _effects.Paths.Order());
        Assert.Throws<FileNotFoundException>(() => _effects.Load("res://fx/nothing.wfx"));
        Assert.Equal(2, _effects.Count);
    }

    [Fact]
    public void AnEffectIsReadWhenFirstFoundAndIsNullForAnIdNobodyHas()
    {
        Write("fire.wfx", "<Effect><Emitter name=\"Flame\"/></Effect>");
        uint fire = _effects.Load("res://fire.wfx");

        Assert.Equal("Flame", _effects.Find(fire)!.Emitters[0].Name);
        Assert.Same(_effects.Find(fire), _effects.Find(fire));
        Assert.Null(_effects.Find(0));
        Assert.Null(_effects.Find(77));
        Assert.Equal(1u, _effects.RevisionOf(fire));
        Assert.Equal(0u, _effects.RevisionOf(77));
    }

    [Fact]
    public void AFileThatDoesNotLoadIsLoggedOnceAndPlaysNothing()
    {
        Write("bad.wfx", "<Effect><Emitter wobble=\"1\"/></Effect>");
        uint bad = _effects.Load("res://bad.wfx");

        List<LogEntry> logged = Logged(() =>
        {
            Assert.Null(_effects.Find(bad));
            Assert.Null(_effects.Find(bad));
            Assert.Null(_effects.Find(bad));
        });

        LogEntry error = Assert.Single(logged);
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.Contains("bad.wfx", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEditedFileIsReadAgainUnderTheSameIdWithAHigherRevisionAndABrokenEditKeepsTheOldOne()
    {
        Write("fire.wfx", "<Effect><Emitter name=\"One\"/></Effect>");
        uint fire = _effects.Load("res://fire.wfx");
        Assert.Equal("One", _effects.Find(fire)!.Emitters[0].Name);

        Write("fire.wfx", "<Effect><Emitter name=\"Two\"/></Effect>");
        Assert.True(_effects.Reload("res://fire.wfx"));
        Assert.Equal("Two", _effects.Find(fire)!.Emitters[0].Name);
        Assert.Equal(2u, _effects.RevisionOf(fire));

        Write("fire.wfx", "<Effect><Emitter wobble=\"1\"/></Effect>");
        List<LogEntry> logged = Logged(() => Assert.True(_effects.Reload("res://fire.wfx")));
        Assert.Equal("Two", _effects.Find(fire)!.Emitters[0].Name);           // the old one stays
        Assert.Equal(2u, _effects.RevisionOf(fire));
        Assert.Contains(logged, e => e.Level == LogLevel.Error && e.Message.Contains("the old one stays", StringComparison.Ordinal));

        Assert.False(_effects.Reload("res://other.wfx"));                      // not an effect of the library
    }

    [Fact]
    public void ACurveAnEffectNamesIsReadWithItAndReloadsItWhenTheCurveChanges()
    {
        Write("curves/grow.wcur", "<Curve><Key time=\"0\" value=\"0\"/><Key time=\"1\" value=\"2\"/></Curve>");
        Write("fire.wfx", "<Effect><Emitter><SizeOverLife curve=\"res://curves/grow.wcur\"/></Emitter></Effect>");
        uint fire = _effects.Load("res://fire.wfx");

        EmitterDesc emitter = _effects.Find(fire)!.Emitters[0];
        Assert.Equal(1f, emitter.SizeOverLife.Evaluate(0.5f));
        Assert.Equal("res://curves/grow.wcur", emitter.SizeOverLifeCurve.Path);

        Write("curves/grow.wcur", "<Curve><Key time=\"0\" value=\"0\"/><Key time=\"1\" value=\"4\"/></Curve>");
        Assert.True(_effects.Reload("res://curves/grow.wcur"));
        Assert.Equal(2f, _effects.Find(fire)!.Emitters[0].SizeOverLife.Evaluate(0.5f));
        Assert.Equal(2u, _effects.RevisionOf(fire));
    }

    [Fact]
    public void ACurveThatIsNotThereIsWarnedAboutAndTheEmitterKeepsConstantOne()
    {
        Write("fire.wfx", "<Effect><Emitter><SpeedOverLife curve=\"res://curves/missing.wcur\"/></Emitter></Effect>");
        uint fire = _effects.Load("res://fire.wfx");

        EffectAsset? asset = null;
        List<LogEntry> logged = Logged(() => asset = _effects.Find(fire));

        Assert.Equal(1f, asset!.Emitters[0].SpeedOverLife.Evaluate(0.7f));
        LogEntry warning = Assert.Single(logged);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("missing.wcur", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATextureAnEffectNamesReloadsTheEffectWhenItChanges()
    {
        Write("fx/spark.png", "x");
        Write("fire.wfx", "<Effect><Emitter><Render texture=\"res://fx/spark.png\"/></Emitter></Effect>");
        uint fire = _effects.Load("res://fire.wfx");
        _ = _effects.Find(fire);

        Assert.True(_effects.Reload("res://fx/spark.png"));
        Assert.Equal(2u, _effects.RevisionOf(fire));
        Assert.False(_effects.Reload("res://fx/other.png"));
    }

    [Fact]
    public void AFileThatBrokeAndWasFixedLoadsAtTheReload()
    {
        Write("fire.wfx", "<Effect><Emitter wobble=\"1\"/></Effect>");
        uint fire = _effects.Load("res://fire.wfx");
        _ = Logged(() => Assert.Null(_effects.Find(fire)));

        Write("fire.wfx", "<Effect><Emitter name=\"Fixed\"/></Effect>");
        Assert.True(_effects.Reload("res://fire.wfx"));
        Assert.Equal("Fixed", _effects.Find(fire)!.Emitters[0].Name);
        Assert.Equal(2u, _effects.RevisionOf(fire));
    }

    [Fact]
    public void ScriptsPlayAnEffectByIdOrByPathAndControlTheEntity()
    {
        Write("fx/pop.wfx", "<Effect><Emitter loop=\"false\"><Spawn rate=\"0\"><Burst count=\"3\"/></Spawn></Emitter></Effect>");
        using var world = new World();
        using var system = new ParticleSystem(world, _effects);
        uint pop = _effects.Load("res://fx/pop.wfx");

        Entity byPath = _effects.Play(Value.String("res://fx/pop.wfx"), new Double3(1, 2, 3));
        Entity byId = _effects.Play(Value.Int(pop), Double3.Zero, Quaternion.Identity);
        Assert.Equal(pop, world.Get<ParticleEmitter>(byPath).Effect);
        Assert.Equal(pop, world.Get<ParticleEmitter>(byId).Effect);
        Assert.True(world.Get<ParticleEmitter>(byPath).DestroyWhenDone);
        Assert.Equal(new Double3(1, 2, 3), world.Get<Transform>(byPath).Position);
        Assert.True(_effects.IsPlaying(byPath));

        world.Progress(0f);
        system.Update(0.25f);
        Assert.True(_effects.IsPlaying(byId));
        _effects.Stop(byId, clear: true);
        Assert.False(_effects.IsPlaying(byId));
        _effects.Restart(byId);
        Assert.True(_effects.IsPlaying(byId));
        Assert.False(_effects.IsPlaying(default));
    }

    [Fact]
    public void PlayRefusesAnIdThatIsNoEffectAndNeedsAParticleSystem()
    {
        Write("fx/pop.wfx", "<Effect><Emitter/></Effect>");
        Assert.Throws<InvalidOperationException>(() => _effects.Play(Value.String("res://fx/pop.wfx"), Double3.Zero));   // no system yet
        Assert.Throws<FileNotFoundException>(() => _effects.Play(Value.String("res://fx/none.wfx"), Double3.Zero));

        using var world = new World();
        using var system = new ParticleSystem(world, _effects);
        Assert.Same(system, _effects.Particles);
        Assert.Throws<ValueException>(() => _effects.Play(Value.Int(0), Double3.Zero));
        Assert.Throws<ValueException>(() => _effects.Play(Value.Int(31), Double3.Zero));
        Assert.Throws<ValueException>(() => _effects.Play(Value.Bool(true), Double3.Zero));
    }

    [Fact]
    public void TheParticleSystemLetsGoOfTheLibraryWhenItIsDestroyed()
    {
        using var world = new World();
        var system = new ParticleSystem(world, _effects);
        Assert.Same(system, _effects.Particles);

        system.Dispose();

        Assert.Null(_effects.Particles);
    }

    [Fact]
    public void TheRenderersGatherTakesTheParticleStepsAndClearEmptiesThem()
    {
        Write("fx/pop.wfx", "<Effect><Emitter><Spawn rate=\"20\"/></Emitter></Effect>");
        using var world = new World();
        using var system = new ParticleSystem(world, _effects);
        using var models = new ModelLibrary(_files, new ContentLoader(_files));
        using var view = new RenderWorld(world, models, particles: system);
        Entity e = _effects.Play(Value.String("res://fx/pop.wfx"), new Double3(1, 2, 3));
        world.Progress(0f);
        system.Update(0.5f);

        var gather = new SceneGather();
        ((IRenderSource)view).Gather(gather, Double3.Zero);

        ParticleStep step = Assert.Single(gather.Particles);
        Assert.Same(_effects.Find(_effects.IdOf("res://fx/pop.wfx")), step.Effect);
        Assert.Equal(0.5, step.Dt, 6);
        Assert.Equal(new Double3(1, 2, 3), step.Position);
        Assert.Equal(10, step.SpawnsIn(gather.ParticleSpawns).ToArray().Sum());
        Assert.True(world.IsAlive(e));

        gather.Clear();
        Assert.Empty(gather.Particles);
        Assert.Empty(gather.ParticleSpawns);
        ((IRenderSource)view).Gather(gather, Double3.Zero);   // nothing happened since: the step of the instance has no time and no spawns
        ParticleStep idle = Assert.Single(gather.Particles);
        Assert.Equal(0, idle.Dt);
        Assert.False(idle.Started);
        Assert.Equal(0, idle.SpawnsIn(gather.ParticleSpawns).ToArray().Sum());
    }

    [Fact]
    public void ParticleEmitterIsAComponentThatTakesAnEffectAssetAndEverythingZeroMeansTheUsual()
    {
        using var world = new World();
        Entity e = world.CreateEntity();
        world.Set(e, new ParticleEmitter());
        ComponentInfo info = TypeRegistry.GetComponent<ParticleEmitter>();

        Assert.Equal("effect", info.FindField("Effect")!.AssetType);
        Assert.Equal(["Effect", "Paused", "DestroyWhenDone", "SpawnScale", "Seed"], info.Fields.Select(f => f.Name));
        Assert.False(world.Get<ParticleEmitter>(e).Paused);
    }
}
