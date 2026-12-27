using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using Weft.Content.Effects;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Editor.Inspector;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Particle effects in the editor: the preview while editing, the Inspector's controls, the spawn shape the viewport outlines, editing an effect's file, and creating an emitter.</summary>
[Collection("editor")]
public sealed class ParticleEditorTests
{
    private const string Looping = "<Effect version=\"1\"><Emitter><Spawn rate=\"8\"/><Lifetime min=\"0.5\" max=\"0.5\"/></Emitter></Effect>";
    private const string Once = "<Effect version=\"1\"><Emitter loop=\"false\" duration=\"0.5\"><Spawn rate=\"8\"/><Lifetime min=\"0.25\" max=\"0.25\"/></Emitter></Effect>";

    // Steps of a power of two, so that the times add up exactly.
    private const float Quarter = 0.25f;

    private sealed class Rig : IDisposable
    {
        private readonly InspectorRig _inspector = new();

        public Rig()
        {
            System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(ParticleEmitter).Module.ModuleHandle);
            _inspector.Write("game/fx/fire.wfx", Looping);
            _inspector.Write("game/fx/once.wfx", Once);
            Info = TypeRegistry.GetComponent<ParticleEmitter>();
            Id = World.Component<ParticleEmitter>();
        }

        public EditorProject Project => _inspector.Project;

        public World World => _inspector.World;

        public FakeInspectorUi Ui => _inspector.Ui;

        public EffectPreview Preview => Project.EffectPreview;

        public ParticleSystem Particles => Project.Session.Particles;

        public ComponentInfo Info { get; }

        public Entity Id { get; }

        public string Write(string name, string text) => _inspector.Write(name, text);

        public uint Effect(string name = "fire") => Project.Session.Effects.Load($"res://fx/{name}.wfx");

        public Entity Emitter(string name, string effect = "fire", bool destroyWhenDone = false, Double3 at = default)
        {
            Entity entity = World.CreateEntity(name);
            World.Set(entity, Transform.At(at));
            World.Set(entity, new ParticleEmitter { Effect = Effect(effect), DestroyWhenDone = destroyWhenDone });
            return entity;
        }

        public void Select(params Entity[] entities) => Project.Selected.Set(entities, entities.Length > 0 ? entities[^1] : null);

        /// <summary>One editor frame, with the selection and mode as they are.</summary>
        public void Frame(float dt = Quarter) => Project.Update(dt);

        /// <summary>What the particle system hands the renderer: one step for each instance alive.</summary>
        public ParticleStep[] Take()
        {
            var steps = new List<ParticleStep>();
            Spawns.Clear();
            Particles.TakeSteps(steps, Spawns);
            return [.. steps];
        }

        /// <summary>The spawn counts of the steps <see cref="Take"/> returned last.</summary>
        public List<int> Spawns { get; } = [];

        public void Draw(Entity e)
        {
            _inspector.DrawKeeping(e, info: Info, id: Id);
        }

        public void Dispose() => _inspector.Dispose();
    }

    // ---- The preview ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void WithSelectedOnlyTheSelectedEmittersAndTheOnesUnderThemPlayAndTheOthersHaveNoInstance()
    {
        using var rig = new Rig();
        Entity a = rig.Emitter("a");
        Entity b = rig.Emitter("b");
        Entity parent = rig.World.CreateEntity("parent");
        Entity child = rig.Emitter("child");
        rig.World.SetParent(child, parent);
        rig.Preview.Mode = EffectPreviewMode.Selected;

        rig.Select(a);
        rig.Frame();
        rig.Frame();
        ParticleStep only = Assert.Single(rig.Take());
        Assert.Equal(a.Id, only.Key);
        Assert.Equal(Quarter * 2, only.Dt);                                   // the real frame time, not a stand-in
        Assert.Equal(1, rig.Particles.InstanceCount);

        rig.Select(parent);                                                   // an emitter under a selected entity plays with it
        rig.Frame();
        ParticleStep[] steps = rig.Take();
        Assert.Equal([child.Id], steps.Where(s => !s.Ended).Select(s => s.Key));
        Assert.Contains(steps, s => s.Ended && s.Key == a.Id);                // the one that is not selected any more is let go
        Assert.DoesNotContain(steps, s => s.Key == b.Id);
    }

    [Fact]
    public void WithAllEveryEmitterPlaysAndWithOffNoneDoesAndItsInstancesAreLetGo()
    {
        using var rig = new Rig();
        Entity a = rig.Emitter("a");
        _ = rig.Emitter("b");
        rig.Select(a);

        rig.Preview.Mode = EffectPreviewMode.All;
        rig.Frame();
        Assert.Equal(2, rig.Take().Count(s => s.Dt > 0f));
        Assert.Equal(2, rig.Particles.InstanceCount);

        rig.Preview.Mode = EffectPreviewMode.Off;
        rig.Frame();
        ParticleStep[] steps = rig.Take();
        Assert.All(steps, s => Assert.True(s.Ended));
        Assert.Equal(0, rig.Particles.InstanceCount);
        rig.Frame();
        Assert.Empty(rig.Take());
    }

    [Fact]
    public void ThePreviewStopsWhileTheViewportIsHiddenAndBeginsAgainWhenItIsShown()
    {
        using var rig = new Rig();
        Entity a = rig.Emitter("a");
        rig.Select(a);
        rig.Frame();
        Assert.Equal(1, rig.Particles.InstanceCount);

        rig.Preview.Visible = false;
        rig.Frame();
        Assert.Equal(0, rig.Particles.InstanceCount);                         // time does not pass unseen, and nothing piles up for a renderer that does not ask
        rig.Preview.Visible = true;
        rig.Frame();
        Assert.Equal(1, rig.Particles.InstanceCount);
    }

    [Fact]
    public void PlayingGivesTheGameItsOwnSessionAndStoppingLeavesNothingOfItInThePreview()
    {
        using var rig = new Rig();
        Entity a = rig.Emitter("a");
        rig.Preview.Mode = EffectPreviewMode.All;
        rig.Frame();
        ParticleSystem editing = rig.Particles;
        Assert.Equal(1, editing.InstanceCount);
        Assert.False(editing.DestroysFinished);                               // an editing world keeps its entities

        Assert.True(rig.Project.Play(), rig.Project.PlayError);
        ParticleSystem playing = rig.Particles;
        Assert.NotSame(editing, playing);
        Assert.Null(playing.Filter);                                          // the game plays everything, and destroys what says so
        Assert.True(playing.DestroysFinished);
        rig.Frame();
        rig.Frame();
        Assert.Equal(1, playing.InstanceCount);

        rig.Project.Stop();
        ParticleSystem back = rig.Particles;
        Assert.NotSame(playing, back);
        Assert.Equal(0, back.InstanceCount);                                  // nothing of the game's instances
        Assert.False(rig.Preview.Paused);
        rig.Frame();
        Assert.Equal(1, back.InstanceCount);
        Assert.Contains(rig.Take(), s => s.Started);                          // it began from its start
        Assert.True(rig.World.IsAlive(a));
    }

    [Fact]
    public void AnUndoneOrDeletedEmitterLeavesNoInstanceAndANewSceneReplacesTheOnesOfTheOldOne()
    {
        using var rig = new Rig();
        rig.Preview.Mode = EffectPreviewMode.All;
        Entity made = rig.Project.CreateEffectEmitter("res://fx/fire.wfx");
        rig.Frame();
        Assert.Equal(1, rig.Particles.InstanceCount);
        Assert.Contains(rig.Take(), s => s.Started && s.Key == made.Id);      // the renderer takes the steps of each frame: it is told only of the end of what it was given

        rig.Project.History.Undo();
        rig.Frame();
        Assert.Equal(0, rig.Particles.InstanceCount);
        Assert.Contains(rig.Take(), s => s.Ended && s.Key == made.Id);        // the renderer is told

        rig.Project.History.Redo();
        rig.Frame();
        Assert.Equal(1, rig.Particles.InstanceCount);

        rig.Project.Delete(made);
        rig.Frame();
        Assert.Equal(0, rig.Particles.InstanceCount);

        // A scene opened over this one: the old entities are destroyed and the new scene's emitters are the only ones.
        rig.Project.History.Undo();
        Assert.True(rig.Project.TrySaveSceneAs("res://one.wscn", out string? error), error);
        rig.Project.Delete(made);
        Entity other = rig.Emitter("other");
        rig.Frame();
        Assert.Equal(1, rig.Particles.InstanceCount);
        Assert.True(rig.Project.TryOpenScene("res://one.wscn", out error), error);
        rig.Frame();
        Assert.Equal(1, rig.Particles.InstanceCount);
        Assert.False(rig.World.IsAlive(other));
        Assert.Equal(1, rig.Take().Count(s => !s.Ended && s.Started));
    }

    [Fact]
    public void ADestroyWhenDoneEmitterIsNeverDestroyedWhileEditingAndPlaysAgainAfterAShortPause()
    {
        using var rig = new Rig();
        Entity e = rig.Emitter("burst", "once", destroyWhenDone: true);
        rig.Preview.Mode = EffectPreviewMode.All;
        for (int i = 0; i < 3; i++)
        {
            rig.Frame();                                                      // 0.75 s: spawned until 0.5 s, and the last particle lived 0.25 s
        }

        Assert.True(rig.World.IsAlive(e));
        Assert.False(rig.Particles.IsPlaying(e));
        Assert.Equal(EffectPreviewState.Finished, rig.Preview.StateOf(e));
        rig.Take();

        rig.Frame();
        Assert.False(rig.Particles.IsPlaying(e));                             // still resting
        rig.Frame();
        Assert.True(rig.World.IsAlive(e));
        Assert.True(rig.Particles.IsPlaying(e));                              // it rested for EffectPreview.RestartPause and began again
        Assert.Contains(rig.Take(), s => s.Cleared && s.Key == e.Id);
        Assert.Equal(0.75f, EffectPreview.RestartPause);
    }

    // ---- The controls ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void RestartPauseAndStopActOnThePreviewAndTheSceneStaysAsItWasAndUnmodified()
    {
        using var rig = new Rig();
        Entity e = rig.Emitter("e");
        rig.Preview.Mode = EffectPreviewMode.All;
        rig.Select(e);
        rig.Frame();
        rig.Frame();
        rig.Take();
        Assert.Equal(EffectPreviewState.Playing, rig.Preview.StateOf(e));

        rig.Preview.TogglePause();
        Assert.True(rig.Preview.Paused);
        Assert.Equal(EffectPreviewState.Paused, rig.Preview.StateOf(e));
        rig.Frame();
        Assert.Equal(0f, Assert.Single(rig.Take()).Dt);                       // the particles stand still

        rig.Preview.Restart([e]);
        Assert.False(rig.Preview.Paused);                                     // a restart plays
        rig.Frame();
        ParticleStep restarted = Assert.Single(rig.Take());
        Assert.True(restarted.Cleared);
        Assert.Equal(Quarter, restarted.Age);

        rig.Preview.Stop([e], clear: false);
        Assert.Equal(EffectPreviewState.Stopped, rig.Preview.StateOf(e));
        rig.Frame();
        Assert.Equal(0, rig.Take().Single().SpawnsIn(rig.Spawns).ToArray().Sum());   // nothing spawns
        rig.Preview.Stop([e], clear: true);
        Assert.True(rig.Take().Single().Cleared);

        Assert.False(rig.Project.Dirty);
        Assert.False(rig.Project.History.CanUndo);
        Assert.False(rig.World.Get<ParticleEmitter>(e).Paused);               // the component's own field is not the preview's
    }

    [Fact]
    public void AStoppedEmitterStaysStoppedUntilRestartedEvenAfterItHasFinished()
    {
        using var rig = new Rig();
        Entity e = rig.Emitter("e");
        rig.Preview.Mode = EffectPreviewMode.All;
        rig.Frame();
        rig.Preview.Stop([e], clear: false);
        for (int i = 0; i < 8; i++)
        {
            rig.Frame();                                                      // the last particle lives to 0.5 s; then it rests for 0.75 s, and nothing starts it
        }

        Assert.Equal(EffectPreviewState.Finished, rig.Preview.StateOf(e));
        Assert.True(rig.Particles.IsStopped(e));
        Assert.False(rig.Particles.IsPlaying(e));

        rig.Preview.Restart([e]);
        Assert.Equal(EffectPreviewState.Playing, rig.Preview.StateOf(e));
    }

    [Fact]
    public void TheControlsDoNothingWhileTheGameRuns()
    {
        using var rig = new Rig();
        Entity e = rig.Emitter("e");
        rig.Preview.Mode = EffectPreviewMode.All;
        rig.Frame();
        Assert.True(rig.Project.Play(), rig.Project.PlayError);

        Assert.False(rig.Preview.CanControl);
        rig.Preview.TogglePause();
        Assert.False(rig.Preview.Paused);
        Assert.Equal(EffectPreviewState.NotPreviewed, rig.Preview.StateOf(e));
        rig.Project.Stop();
    }

    [Fact]
    public void TheInspectorHasTheControlsUnderTheEffectAndTheirButtonsDoWhatThePreviewDoes()
    {
        using var rig = new Rig();
        Entity e = rig.Emitter("e");
        rig.Preview.Mode = EffectPreviewMode.Selected;
        rig.Select(e);
        rig.Frame();
        rig.Frame();

        rig.Draw(e);
        Assert.Contains(rig.Ui.Drawn, w => w.Kind == "button" && w.Label == "Effect/Restart" && !w.Disabled);
        Assert.Contains(rig.Ui.Drawn, w => w.Kind == "button" && w.Label == "Effect/Pause");
        Assert.Contains(rig.Ui.Drawn, w => w.Kind == "button" && w.Label == "Effect/Stop");
        Assert.Contains(rig.Ui.Texts, t => t == "Playing in the viewport.");  // no viewport counted the particles: the line has no number
        Assert.Contains(rig.Ui.Texts, t => t == "1 emitter, 1 s long, loops.");
        rig.Ui.NextFrame();

        rig.Ui.Pressed.Add("Effect/Pause");
        rig.Draw(e);
        Assert.True(rig.Preview.Paused);
        rig.Ui.NextFrame();
        rig.Draw(e);
        Assert.Contains(rig.Ui.Drawn, w => w.Kind == "button" && w.Label == "Effect/Resume");
        Assert.Contains(rig.Ui.Texts, t => t == "Preview paused.");
        rig.Ui.NextFrame();

        rig.Ui.Pressed.Add("Effect/Restart");
        rig.Draw(e);
        Assert.False(rig.Preview.Paused);
        Assert.Contains(rig.Take(), s => s.Cleared);
        rig.Ui.NextFrame();

        rig.Ui.Pressed.Add("Effect/Stop");
        rig.Ui.Shift = true;
        rig.Draw(e);
        Assert.True(rig.Particles.IsStopped(e));
        Assert.Contains(rig.Take(), s => s.Cleared);                          // Shift cleared the particles
        Assert.False(rig.Project.Dirty);
    }

    [Fact]
    public void TheInspectorSaysWhyAnEmitterIsNotPreviewedAndShowsTheCountWhenTheRendererHasOne()
    {
        using var rig = new Rig();
        Entity e = rig.Emitter("e");
        Entity other = rig.Emitter("other");
        rig.Preview.Mode = EffectPreviewMode.Selected;
        rig.Select(other);
        rig.Frame();
        rig.Draw(e);
        Assert.Contains(rig.Ui.Texts, t => t.StartsWith("Not previewed: it is not selected", StringComparison.Ordinal));
        rig.Ui.NextFrame();

        rig.Preview.Mode = EffectPreviewMode.Off;
        rig.Frame();
        rig.Draw(e);
        Assert.Contains(rig.Ui.Texts, t => t.StartsWith("Not previewed: the effects are off", StringComparison.Ordinal));
        rig.Ui.NextFrame();

        rig.Preview.Mode = EffectPreviewMode.All;
        rig.Preview.LiveCount = id => id == e.Id ? 37 : 0;
        rig.Frame();
        rig.Draw(e);
        Assert.Contains(rig.Ui.Texts, t => t == "Playing in the viewport, 37 particles alive.");
        rig.Ui.NextFrame();

        rig.World.Set(e, new ParticleEmitter());
        rig.Draw(e);
        Assert.Contains(rig.Ui.Texts, t => t == "No effect chosen: nothing plays.");
    }

    [Fact]
    public void AnEffectIsDescribedByItsEmittersItsLengthAndWhetherItLoops()
    {
        EffectAsset once = EffectAsset.Parse("<Effect version=\"1\"><Emitter loop=\"false\" duration=\"2\" delay=\"0.5\"/><Emitter loop=\"false\"/></Effect>", "test");
        Assert.Equal("2 emitters, 2.5 s long, plays once.", ParticleRows.DescribeEffect(once));
        EffectAsset looping = EffectAsset.Parse(Looping, "test");
        Assert.Equal("1 emitter, 1 s long, loops.", ParticleRows.DescribeEffect(looping));
        Assert.StartsWith("The effect file does not load", ParticleRows.DescribeEffect(null), StringComparison.Ordinal);
    }

    // ---- The shape gizmo ---------------------------------------------------------------------------------------------------------

    private static (Vector3 Min, Vector3 Max) Bounds(DebugDraw debug)
    {
        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        foreach (DebugLine line in debug.Lines)
        {
            foreach (Double3 point in new[] { line.From, line.To })
            {
                var p = (Vector3)point;
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        }

        return (min, max);
    }

    private static DebugDraw Shape(EmitterDesc emitter, Trs? placement = null)
    {
        var debug = new DebugDraw();
        EffectGizmos.DrawShape(debug, emitter, placement ?? new Trs(Double3.Zero, Quaternion.Identity, Vector3.One), 0xffffffffu);
        return debug;
    }

    [Theory]
    [InlineData(EmitterShapeKind.Point, 3)]
    [InlineData(EmitterShapeKind.Sphere, 72)]          // the equator and four meridians of 12 segments
    [InlineData(EmitterShapeKind.Hemisphere, 48)]      // the equator and four meridians of 6
    [InlineData(EmitterShapeKind.Box, 12)]
    [InlineData(EmitterShapeKind.Cone, 52)]            // the base, the circle the spread reaches, and four lines between
    [InlineData(EmitterShapeKind.Circle, 28)]          // the ring and four ticks outward
    public void EachShapeKindIsDrawnAsItsPrimitives(EmitterShapeKind kind, int lines)
    {
        DebugDraw debug = Shape(new EmitterDesc { ShapeKind = kind, ShapeRadius = 2f, ShapeSize = new Vector3(2, 4, 6) });
        Assert.Equal(lines, debug.LineCount);
    }

    [Fact]
    public void TheShapesSitWhereTheParticlesStartInTheEntitysScaleAndTurn()
    {
        // A sphere of 2 m radius, the entity at x = 10 and twice as wide along its own X.
        var at = new Trs(new Double3(10, 0, 0), Quaternion.Identity, new Vector3(2, 1, 1));
        (Vector3 min, Vector3 max) = Bounds(Shape(new EmitterDesc { ShapeKind = EmitterShapeKind.Sphere, ShapeRadius = 2f }, at));
        Assert.Equal(6f, min.X, 3);
        Assert.Equal(14f, max.X, 3);
        Assert.Equal(-2f, min.Y, 3);
        Assert.Equal(2f, max.Y, 3);

        // A box 4 by 1 by 1 turned a quarter about Y lies along Z.
        var turned = new Trs(Double3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), Vector3.One);
        (min, max) = Bounds(Shape(new EmitterDesc { ShapeKind = EmitterShapeKind.Box, ShapeSize = new Vector3(4, 1, 1) }, turned));
        Assert.Equal(2f, max.Z, 3);
        Assert.Equal(-2f, min.Z, 3);
        Assert.Equal(0.5f, max.X, 3);

        // A hemisphere is the upper half.
        (min, max) = Bounds(Shape(new EmitterDesc { ShapeKind = EmitterShapeKind.Hemisphere, ShapeRadius = 1f }));
        Assert.True(min.Y > -1e-4f);
        Assert.Equal(1f, max.Y, 3);
    }

    [Fact]
    public void AConeShowsItsAngleAndAnArcDrawsOnlyThePartAndItsEdges()
    {
        // A cone of 0.5 m radius and 60 degrees reaches 0.5 + sin(60) m wide at cos(60) m up.
        (Vector3 min, Vector3 max) = Bounds(Shape(new EmitterDesc { ShapeKind = EmitterShapeKind.Cone, ShapeRadius = 0.5f, ShapeAngle = MathF.PI / 3 }));
        Assert.Equal(0.5f + MathF.Sin(MathF.PI / 3), max.X, 3);
        Assert.Equal(0.5f, max.Y, 3);
        Assert.Equal(0f, min.Y, 3);

        // Half a circle: the ring's half (12 segments), three ticks and the two edges that close it, all on one side.
        DebugDraw half = Shape(new EmitterDesc { ShapeKind = EmitterShapeKind.Circle, ShapeRadius = 1f, ShapeArc = MathF.PI });
        Assert.Equal(17, half.LineCount);
        (min, _) = Bounds(half);
        Assert.True(min.Z > -1e-4f);

        DebugDraw wedge = Shape(new EmitterDesc { ShapeKind = EmitterShapeKind.Sphere, ShapeRadius = 1f, ShapeArc = MathF.PI / 2 });
        Assert.True(wedge.LineCount < 72);
        (min, max) = Bounds(wedge);
        Assert.True(min.X > -1e-4f && min.Z > -1e-4f);
    }

    [Fact]
    public void ASelectedEmitterGetsItsShapesInTheViewportAndAnUnselectedOneDoesNot()
    {
        using var rig = new Rig();
        rig.Write("game/fx/two.wfx", "<Effect version=\"1\"><Emitter><Shape kind=\"box\" size=\"1 1 1\"/></Emitter><Emitter><Shape kind=\"point\"/></Emitter></Effect>");
        Entity e = rig.Emitter("e", "two", at: new Double3(3, 1, 0));
        var noShapes = new DebugDraw();
        var shapes = new DebugDraw();
        var unselected = new DebugDraw();
        var unselectedBare = new DebugDraw();
        rig.Select(e);
        EditorHelpers.Draw(rig.World, rig.Project.Session.Models, noShapes, rig.Project.Selected, default);
        EditorHelpers.Draw(rig.World, rig.Project.Session.Models, shapes, rig.Project.Selected, default, rig.Project.Session.Effects);
        rig.Select();
        EditorHelpers.Draw(rig.World, rig.Project.Session.Models, unselected, rig.Project.Selected, default, rig.Project.Session.Effects);
        EditorHelpers.Draw(rig.World, rig.Project.Session.Models, unselectedBare, rig.Project.Selected, default);

        Assert.Equal(noShapes.LineCount + 12 + 3, shapes.LineCount);          // the box of the first emitter and the point of the second
        Assert.Equal(unselectedBare.LineCount, unselected.LineCount);         // nothing selected: nothing of the shapes
    }

    // ---- Editing an effect -------------------------------------------------------------------------------------------------------

    [Fact]
    public void SavingAChangedEffectFileReloadsItAndTheInstanceBeginsAgainWithTheNewOne()
    {
        using var rig = new Rig();
        Entity e = rig.Emitter("e");
        rig.Preview.Mode = EffectPreviewMode.All;
        uint id = rig.Effect();
        Thread.Sleep(400);                                                    // longer than the reloader's quiet time: the files written above are reported before the edit that is looked at
        rig.Frame();
        rig.Take();
        uint before = rig.Project.Session.Effects.RevisionOf(id);

        rig.Write("game/fx/fire.wfx", Looping.Replace("rate=\"8\"", "rate=\"20\"", StringComparison.Ordinal));
        DateTime until = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (rig.Project.Session.Effects.Find(id)!.Emitters[0].Rate != 20f && DateTime.UtcNow < until)
        {
            Thread.Sleep(100);
            rig.Frame(0f);                                                    // what the editor does every frame: the reloader notices the file
        }

        Assert.Equal(20f, rig.Project.Session.Effects.Find(id)!.Emitters[0].Rate);
        Assert.True(rig.Project.Session.Effects.RevisionOf(id) > before);
        rig.Frame(0f);
        ParticleStep step = rig.Take().Single(s => s.Key == e.Id);
        Assert.True(step.Cleared);                                            // the preview restarted with the change
        Assert.Equal(20f, step.Effect!.Emitters[0].Rate);
        Assert.False(rig.Project.Dirty);
    }

    [Fact]
    public void AnEffectFileOpensInTheSystemsTextEditorFromTheAssetsPanel()
    {
        using var rig = new Rig();
        string? opened = null;
        Assert.True(rig.Project.Browser.Navigate("res://fx"));
        Weft.Editor.Assets.OpenOutcome outcome = rig.Project.Browser.Open("res://fx/fire.wfx", new Weft.Editor.Assets.OpenHandlers(OpenExternally: path => opened = path));
        Assert.Equal(Weft.Editor.Assets.OpenOutcome.OpenedExternally, outcome);
        Assert.EndsWith("fire.wfx", opened, StringComparison.Ordinal);
    }

    // ---- Creating an emitter -----------------------------------------------------------------------------------------------------

    [Fact]
    public void CreatingAnEmitterWithAnEffectMakesOneEntityNamedAfterItAtThePointAsOneUndoStep()
    {
        using var rig = new Rig();
        Entity made = rig.Project.CreateEffectEmitter("res://fx/fire.wfx", default, new Double3(1, 2, 3));

        Assert.Equal("fire", rig.World.GetName(made));
        Assert.Equal(rig.Effect(), rig.World.Get<ParticleEmitter>(made).Effect);
        Assert.Equal(new Double3(1, 2, 3), rig.World.Get<Transform>(made).Position);
        Assert.Equal(made, rig.Project.Selection);
        Assert.True(rig.Project.Dirty);

        rig.Project.History.Undo();
        Assert.False(rig.World.IsAlive(made));
        Assert.False(rig.Project.History.CanUndo);                            // one step made it
        rig.Project.History.Redo();
        Assert.True(rig.World.IsAlive(made));
    }

    [Fact]
    public void CreatingAnEmitterWithNoEffectOrWithAFileThatIsNotOneLeavesTheEffectEmpty()
    {
        using var rig = new Rig();
        Entity bare = rig.Project.CreateEffectEmitter();
        Assert.Equal("Particle emitter", rig.World.GetName(bare));
        Assert.Equal(0u, rig.World.Get<ParticleEmitter>(bare).Effect);

        Entity missing = rig.Project.CreateEffectEmitter("res://fx/nothing.wfx");
        Assert.Equal(0u, rig.World.Get<ParticleEmitter>(missing).Effect);
        Assert.Equal("Particle emitter 2", rig.World.GetName(missing));

        Entity notAnEffect = rig.Project.CreateEffectEmitter("res://fx/fire.png");
        Assert.Equal(0u, rig.World.Get<ParticleEmitter>(notAnEffect).Effect);
    }

    [Fact]
    public void TheCreateMenuUsesTheEffectSelectedInTheAssetsPanel()
    {
        using var rig = new Rig();
        Assert.Null(rig.Project.SelectedEffectAsset);                         // the panel has not been used
        Assert.True(rig.Project.Browser.Navigate("res://fx"));
        rig.Project.Browser.Select(["res://fx/once.wfx"]);
        Assert.Equal("res://fx/once.wfx", rig.Project.SelectedEffectAsset);

        Entity made = rig.Project.CreateEffectEmitter(rig.Project.SelectedEffectAsset);
        Assert.Equal("once", rig.World.GetName(made));
        Assert.Equal(rig.Effect("once"), rig.World.Get<ParticleEmitter>(made).Effect);
    }
}
