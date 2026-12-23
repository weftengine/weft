using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Native.Tests;
using Weft.Rendering;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>Particle effects in a running game: the <c>effects</c> global, the scene's <c>ParticleEmitter</c>, and the game clock the particles follow.</summary>
public sealed class ParticleSessionTests : IDisposable
{
    private const float Frame = 1f / 60;

    private const string Fire = """
        <?xml version="1.0" encoding="utf-8"?>
        <Effect version="1" uid="uid://6c3d8f2h5j9ka">
          <Emitter name="Flame" loop="true" duration="1"><Spawn rate="30"/></Emitter>
        </Effect>
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-particle-session-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public ParticleSessionTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder is not a test failure.
        }
    }

    private string Package => Path.Combine(_root, "game", "packages", "core");

    private string User => Path.Combine(_root, "user").Replace('\\', '/');

    private void Write(string relative, string text)
    {
        string path = Path.Combine(Package, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>A game with one effect and a script; the package is imported as a project.</summary>
    private string Game(string script)
    {
        Write("mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("main.luau", script);
        Write("fx/fire.wfx", Fire);
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(Package, writable: true));
        ImportReport report = new AssetImporter(files, ScriptSession.Importers).Run();
        Assert.True(report.Success, string.Join("; ", report.Failed));
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    private static void Frames(ScriptSession session, int count)
    {
        for (int i = 0; i < count; i++)
        {
            session.Progress(Frame);
            session.EndFrame();
        }
    }

    private static double Seconds(ScriptSession session)
    {
        var steps = new List<ParticleStep>();
        session.Particles.TakeSteps(steps, []);
        return steps.Sum(s => s.Dt);
    }

    [Fact]
    public void AScriptPlaysAnEffectByPathAndAsksAndStopsIt()
    {
        string game = Game("""
            local fire = effects:play("mod://core/fx/fire.wfx", Vector3(1, 2, 3))
            result = { entity = fire, playing = effects:is_playing(fire) }
            """);
        using ScriptSession session = ScriptSession.StartGame(game, User);
        Frames(session, 30);

        var found = new List<Entity>();
        session.World.Query<ParticleEmitter>().Each((Entity e, ref ParticleEmitter _) => found.Add(e));
        Entity fire = Assert.Single(found);
        Assert.EndsWith("fx/fire.wfx", session.Effects.PathOf(session.World.Get<ParticleEmitter>(fire).Effect), StringComparison.Ordinal);
        Assert.Equal(1, session.Particles.InstanceCount);
        Assert.True(session.Effects.IsPlaying(fire));

        session.Effects.Stop(fire, clear: true);
        Frames(session, 2);
        Assert.False(session.Effects.IsPlaying(fire));
    }

    [Fact]
    public void ParticlesFollowTheGameClockSoATimeScaleOfZeroStopsThem()
    {
        string game = Game("""
            effects:play("mod://core/fx/fire.wfx", Vector3(0, 0, 0))
            """);
        using ScriptSession session = ScriptSession.StartGame(game, User);

        Frames(session, 30);
        Assert.Equal(30 * Frame, Seconds(session), 3);

        GameLibrary.SetTimeScale(0);
        try
        {
            Frames(session, 30);
            Assert.Equal(0, Seconds(session), 6);
        }
        finally
        {
            GameLibrary.SetTimeScale(1);
        }

        Frames(session, 6);
        Assert.Equal(6 * Frame, Seconds(session), 3);
    }

    [Fact]
    public void ASceneSavesAndLoadsTheEffectOfAParticleEmitterAsAPath()
    {
        string game = Game("local x = 1");
        const string scene = """
            <?xml version="1.0" encoding="utf-8"?>
            <Scene version="2">
              <Entity id="1" name="torch">
                <Transform Position="0 1 0" Rotation="0 0 0 1" Scale="1 1 1"/>
                <ParticleEmitter Effect="mod://core/fx/fire.wfx|uid://6c3d8f2h5j9ka"/>
              </Entity>
            </Scene>
            """;
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: scene);
        Frames(session, 3);

        Entity torch = session.World.Lookup("torch");
        uint id = session.World.Get<ParticleEmitter>(torch).Effect;
        Assert.NotEqual(0u, id);
        Assert.NotNull(session.Effects.Find(id));
        Assert.Equal(1, session.Particles.InstanceCount);

        string saved = session.World.SaveScene();
        Assert.Contains("Effect=\"mod://core/fx/fire.wfx|uid://6c3d8f2h5j9ka\"", saved, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEffectEditedWhileTheGameRunsKeepsItsIdAndGetsANewRevision()
    {
        string game = Game("local x = 1");
        using ScriptSession session = ScriptSession.StartGame(game, User);
        uint id = session.Effects.Load("mod://core/fx/fire.wfx");
        Assert.Equal("Flame", session.Effects.Find(id)!.Emitters[0].Name);

        Write("fx/fire.wfx", Fire.Replace("Flame", "Blaze", StringComparison.Ordinal));
        Assert.True(session.Effects.Reload("mod://core/fx/fire.wfx"));

        Assert.Equal(id, session.Effects.Load("mod://core/fx/fire.wfx"));
        Assert.Equal("Blaze", session.Effects.Find(id)!.Emitters[0].Name);
        Assert.Equal(2u, session.Effects.RevisionOf(id));
    }

    [Fact]
    public void TheRenderersHandOverHasTheStepsAndTheSettingsAreOn()
    {
        string game = Game("effects:play(\"mod://core/fx/fire.wfx\", Vector3(0, 0, 0))");
        using ScriptSession session = ScriptSession.StartGame(game, User);
        Frames(session, 5);

        var steps = new List<ParticleStep>();
        var spawns = new List<int>();
        session.Particles.TakeSteps(steps, spawns);

        ParticleStep step = Assert.Single(steps);
        Assert.True(step.Started);
        Assert.Equal(5 * Frame, step.Dt, 3);
        Assert.Same(session.Effects.Find(session.Effects.IdOf("mod://core/fx/fire.wfx")), step.Effect);
        Assert.True(new RenderSettings().Particles);
    }
}
