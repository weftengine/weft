using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Content.Tests;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Weft.Editor.Preview;
using Weft.Editor.Thumbnails;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The clips of the selected model file, played on a model: which model that is, how the time goes, where the camera is, and what happens when the files change.</summary>
[Collection("editor")]
public sealed class ClipPreviewTests : IDisposable
{
    private static readonly RigGltf.Joint[] s_person = [new("Hips", -1, Vector3.UnitY), new("Chest", 0, Vector3.UnitY)];

    private readonly ProjectRig _rig = new();
    private readonly FakeThumbnailGpu _gpu = new();
    private readonly List<IDisposable> _deferred = [];
    private readonly ClipPreview _preview;

    public ClipPreviewTests() => _preview = new ClipPreview(_rig.Project, () => _gpu, TextureCaps.None, static work =>
    {
        work();
        return Task.CompletedTask;
    });

    public void Dispose()
    {
        _preview.Dispose();
        _rig.Dispose();
    }

    private static RigGltf Rig(RigGltf.Joint[] joints, bool mesh = false) => new(joints) { Mesh = mesh };

    private void Write(string name, RigGltf file) => _rig.Write($"game/{name}", Encoding.UTF8.GetString(file.ToBytes()));

    // The listing of the project's models is made on a worker; everything else happens in the call.
    private void Look(string path, float seconds = 0f)
    {
        AssetsListed();
        _preview.Show(path);
        _preview.Update(0f, _deferred.Add); // reads
        _preview.Show(path);
        _preview.Update(seconds, _deferred.Add);
    }

    private void AssetsListed()
    {
        _rig.Project.Catalog.Refresh();
        _rig.Project.Catalog.Wait();
    }

    private void Step(float seconds)
    {
        _preview.Show(_preview.Path!);
        _preview.Update(seconds, _deferred.Add);
    }

    [Fact]
    public void TheWayOfAClipIsToldWithItsSpeed()
    {
        Write("hero.gltf", Rig(s_person, mesh: true)
            .Clip("Walk", 2f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY + (Vector3.UnitZ * 3f)))
            .Clip("Climb", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, new Vector3(0, 2.5f, 0.5f)), new RigGltf.Channel("Hips", Turn: Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 2)))
            .Clip("Nod", 1f, new RigGltf.Channel("Chest", Turn: Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.5f))));
        Look("res://hero.gltf");

        Assert.Null(_preview.Problem);
        Assert.Equal("The clip moves 3.00 m, at 1.50 m/s.", _preview.Way!.Text);
        Assert.Equal(new Vector3(0, 0, 0.75f), _preview.Way.At(0.5f), new Near());
        _preview.Play(1);
        Assert.Matches("^The clip moves 0\\.5. m, at 0\\.5. m/s, goes up 1\\.50 m and turns 90° to the right\\.$", _preview.Way!.Text);
        _preview.Play(2);
        Assert.Equal((true, "The clip stays in place."), (_preview.Way!.IsStill, _preview.Way.Text));

        Assert.True(new ClipWay([default, Vector3.UnitX, default], 2f, 0f, 1f) is { IsStill: false }); // there and back is a way too
    }

    private sealed class Near : System.Collections.Generic.IEqualityComparer<Vector3>
    {
        public bool Equals(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < 1e-3f;

        public int GetHashCode(Vector3 value) => 0;
    }

    [Fact]
    public void ACharacterPlaysItsOwnClipsAndTheCameraGoesWithIt()
    {
        Write("hero.gltf", Rig(s_person, mesh: true)
            .Clip("Walk", 2f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY + (Vector3.UnitZ * 4f)))
            .Clip("Jump", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY * 3f)));
        Look("res://hero.gltf");

        Assert.Null(_preview.Problem);
        Assert.Equal("res://hero.gltf", _preview.Body);
        Assert.Equal(["Walk", "Jump"], _preview.Clips.Select(clip => clip.Name));
        FakeLiveModel live = Assert.Single(_gpu.Live);
        Vector3 center = live.View.Center;
        Assert.NotEqual(0u, _preview.Picture);

        Step(0.5f);
        Assert.Equal(0.5f, _preview.Time, 4);
        Assert.Equal(1f, live.Joints[0].Translation.Z, 4);          // a quarter of the way
        Assert.Equal(1f, live.View.Center.Z - center.Z, 4);         // and the camera went along
        Step(1.75f);
        Assert.Equal(0.25f, _preview.Time, 4);                      // from the start again

        _preview.Play(1);
        Assert.Equal((1, 0f, 1f), (_preview.Selected, _preview.Time, _preview.Duration));
        Step(0f);
        ThumbnailView standing = live.View;
        Step(0.5f);
        Assert.Equal(2f, live.Joints[0].Translation.Y, 4);
        Assert.Equal(standing, live.View);                          // a jump is seen to go up
        Assert.True(standing.Radius > 1.5f, $"all of the jump is in the picture, not {standing.Radius}");
        Assert.Single(_gpu.Live);                                   // the model stays on the GPU
    }

    [Fact]
    public void AClipThatDoesNotLoopStopsOnItsLastPoseAndPlaysAgainFromItsStart()
    {
        Write("hero.gltf", Rig(s_person, mesh: true).Clip("Wave", 1f, new RigGltf.Channel("Chest", Vector3.UnitY, Vector3.UnitY * 2f)));
        Look("res://hero.gltf");
        FakeLiveModel live = _gpu.Live[0];

        _preview.Loop = false;
        _preview.Speed = 2f;
        Step(0.25f);
        Assert.Equal(0.5f, _preview.Time, 4);
        Step(5f);
        Assert.Equal((1f, false), (_preview.Time, _preview.Playing));
        Assert.Equal(3f, live.Joints[1].Translation.Y, 4);          // the hips' one and the last key's two

        int draws = live.Draws;
        Step(1f);
        Assert.Equal(draws, live.Draws);                            // nothing moves: nothing is drawn
        _preview.Orbit(0.5f, 9f);
        Step(1f);
        Assert.Equal(draws + 1, live.Draws);
        Assert.True(_preview.Pitch < MathF.PI / 2f);                // not over the top

        _preview.TogglePlaying();
        Assert.Equal((0f, true), (_preview.Time, _preview.Playing));
        _preview.Time = 9f;
        Assert.Equal(1f, _preview.Time);

        _preview.Update(0.1f, _deferred.Add);                       // a frame in which the inspector shows something else
        Assert.Equal(1f, _preview.Time);
    }

    [Fact]
    public void AFileOfClipsAloneIsSeenOnTheModelThatHasTheMostOfItsJoints()
    {
        Write("anims/walk.gltf", Rig(s_person).Clip("Walk", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY * 2f), new RigGltf.Channel("Chest", Vector3.UnitY, Vector3.UnitY * 2f)));
        Write("a_bird.gltf", Rig([new("Hips", -1, Vector3.UnitY), new("Wing", 0, Vector3.UnitX)], mesh: true));
        Write("b_bones.gltf", Rig(s_person));                       // all the joints, and nothing to see
        Write("c_hero.gltf", Rig(s_person, mesh: true));
        Write("d_villain.gltf", Rig(s_person, mesh: true));
        Look("res://anims/walk.gltf");
        Assert.Null(_preview.Problem);
        Assert.Equal("res://c_hero.gltf", _preview.Body);

        _preview.ChosenBody = "res://a_bird.gltf";
        Look("res://anims/walk.gltf");
        Assert.Equal("res://a_bird.gltf", _preview.Body);
        Assert.Equal("a_bird.gltf does not have the joint 'Chest' that this clip moves.", _preview.Problem);
        Assert.Equal(2, _gpu.Live.Count);
        Assert.Same(_gpu.Live[0], Assert.Single(_deferred));        // the one it replaced goes when the frame is finished

        _preview.ChosenBody = null;
        Look("res://anims/walk.gltf");
        Assert.Equal("res://c_hero.gltf", _preview.Body);
        _deferred.ForEach(old => old.Dispose());
    }

    [Fact]
    public void AFileOfClipsWithNoModelToSeeThemOnSaysSoUntilThereIsOne()
    {
        Write("walk.gltf", Rig(s_person).Clip("Walk", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY * 2f)));
        Look("res://walk.gltf");
        Assert.Null(_preview.Body);
        Assert.Contains("no model of the project has the joints", _preview.Problem);
        Assert.Equal(["Walk"], _preview.Clips.Select(clip => clip.Name));
        Assert.Empty(_gpu.Live);

        Write("hero.gltf", Rig(s_person, mesh: true));
        _rig.Project.NotifyAssetsChanged();
        Look("res://walk.gltf");
        Assert.Null(_preview.Problem);
        Assert.Equal("res://hero.gltf", _preview.Body);
        Assert.Single(_gpu.Live);
    }

    [Fact]
    public void AFileThatChangesGoesOnWithTheSameClipAndOtherFilesDoNotDisturbIt()
    {
        var turn = new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY * 2f);
        Write("hero.gltf", Rig(s_person, mesh: true).Clip("Idle", 1f, turn).Clip("Walk", 2f, turn));
        Look("res://hero.gltf");
        _preview.Play(1);
        Step(1.5f);

        _rig.Write("game/notes.txt", "nothing");
        _rig.Project.NotifyAssetsChanged();
        Look("res://hero.gltf");
        Assert.Single(_gpu.Live);

        Write("hero.gltf", Rig(s_person, mesh: true).Clip("Crouch", 1f, turn).Clip("Idle", 1f, turn).Clip("Walk", 4f, turn, new RigGltf.Channel("Chest", Vector3.UnitY, Vector3.UnitY)));
        _rig.Project.NotifyAssetsChanged();
        Look("res://hero.gltf");
        Assert.Equal((2, 4f, 1.5f), (_preview.Selected, _preview.Duration, _preview.Time));
        Assert.Equal(2, _gpu.Live.Count);

        Write("other.gltf", Rig(s_person, mesh: true).Clip("Run", 1f, turn));
        Look("res://other.gltf");
        Assert.Equal((0, 0f), (_preview.Selected, _preview.Time));
        Assert.Equal(2, _deferred.Count);
        _deferred.ForEach(old => old.Dispose());
        _preview.Dispose();
        Assert.All(_gpu.Live, live => Assert.True(live.Disposed));
        Assert.Contains("wait", _gpu.Events);
    }

    [Fact]
    public void AFileThatDoesNotLoadAndAGpuThatFailsAreSaidInThePreview()
    {
        _rig.Write("game/broken.gltf", "not a model");
        Look("res://broken.gltf");
        Assert.NotNull(_preview.Problem);
        Assert.False(_preview.Loading);

        Write("hero.gltf", Rig(s_person, mesh: true).Clip("Walk", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY * 2f)));
        _gpu.Fails = static () => true;
        Look("res://hero.gltf");
        Assert.Contains("the GPU said no", _preview.Problem);
        Assert.Equal(0u, _preview.Picture);
        Assert.False(_preview.Playing);                             // not tried again in every frame
        _gpu.Fails = null;
        _preview.TogglePlaying();
        Step(0.1f);
        Assert.NotEqual(0u, _preview.Picture);
    }

    [Fact]
    public void ASkeletonIsSeenOnTheModelThatNamesItAtRestOrPlayingAClipOfAnotherFile()
    {
        _rig.Write("game/person.wskl", "<Skeleton version=\"1\" uid=\"uid://0123456789abc\"><Joint name=\"Hips\"/><Joint name=\"Chest\" parent=\"Hips\"/></Skeleton>");
        Write("a_hero.gltf", Rig(s_person, mesh: true));                                     // has its joints
        Write("b_villain.gltf", Rig(s_person, mesh: true).Clip("Idle", 1f, new RigGltf.Channel("Chest", Vector3.UnitY, Vector3.UnitY * 2f)));
        _rig.Write("game/b_villain.gltf.wimp", "<Import skeleton=\"res://person.wskl|uid://0123456789abc\"><Socket name=\"palm\" node=\"Chest\"/></Import>");
        Write("anims/walk.gltf", Rig(s_person).Clip("Walk", 2f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY + (Vector3.UnitZ * 4f))));
        _rig.Project.Session.World.Assets!.Refresh();
        Assert.Empty(new Weft.Content.Import.AssetImporter(_rig.Project.Session.World.Files!).Run().Failed); // the settings of a model are in what the import made
        _preview.Show("res://person.wskl");
        _preview.AtRest = true;
        Look("res://person.wskl");
        Assert.Null(_preview.Problem);
        Assert.Equal("res://b_villain.gltf", _preview.Body);                                 // names it: before one that only has its joints
        Assert.Equal(("palm", "res://person.wskl"), (_preview.BodySockets.Single().Name, _preview.BodySkeleton.Path));
        Assert.Equal(["res://b_villain.gltf"], Users());
        Assert.Equal(["Idle"], _preview.Clips.Select(clip => clip.Name));
        FakeLiveModel live = _gpu.Live[0];
        Step(0.5f);
        Assert.Equal((0f, 2f), (_preview.Time, _preview.Joints[1].Translation.Y));           // it rests, whatever its clip does

        _preview.ClipsFrom = "res://anims/walk.gltf";
        _preview.AtRest = false;
        Step(0f);
        Step(0f);
        Assert.Equal(["Walk"], _preview.Clips.Select(clip => clip.Name));
        live = _gpu.Live[^1];
        Assert.Equal(1f, _preview.Joints[0].Translation.Y, 4);

        // The window's own camera goes along with a body that walks.
        (Vector3 min, Vector3 max) = _preview.Box!.Value;
        ThumbnailView camera = new OrbitCamera().View(min, max);
        _preview.Camera = camera;
        Step(0.5f);
        Assert.Equal(1f, _preview.Joints[0].Translation.Z, 4);
        Assert.Equal(1f, live.View.Center.Z - camera.Center.Z, 4);
        Assert.Equal(live.View, _preview.View);

        string[] Users()
        {
            string[] users = [];
            Assert.True(System.Threading.SpinWait.SpinUntil(() => (users = [.. _rig.Project.Catalog.KnownUsersOf("res://person.wskl", default)]).Length > 0, TimeSpan.FromSeconds(30)));
            return users;
        }
    }

    [Fact]
    public void WhatSwingsIsSeenToSwingWhenTheModelIsShaken()
    {
        const string Joints = "<Joint name=\"Hips\"/><Joint name=\"Chest\" parent=\"Hips\" position=\"0 1 0\"/>";
        _rig.Write("game/person.wskl", $"<Skeleton version=\"1\">{Joints}</Skeleton>");
        Write("hero.gltf", Rig(s_person, mesh: true));
        _preview.Show("res://person.wskl");
        _preview.AtRest = true;
        Look("res://person.wskl");
        Assert.Null(_preview.Problem);
        _preview.Shake();
        Assert.Equal(0f, Most(), 5); // nothing swings

        _preview.Edited = SkeletonAsset.Parse($"<Skeleton version=\"1\">{Joints}<Spring joint=\"Chest\" frequency=\"2\" tip=\"0 0.5 0\"/></Skeleton>", "person.wskl");
        Assert.Equal(0f, Most(), 3); // as it was made, until it is shaken
        _preview.Shake();
        Assert.InRange(Most(), 0.05f, 1f);
        _ = Most();
        _ = Most();
        Assert.Equal(0f, Most(), 2); // and at rest again

        // How far the chest turns to a side in the two seconds that come.
        float Most()
        {
            float most = 0f;
            for (int i = 0; i < 120; i++)
            {
                Step(1f / 60f);
                most = MathF.Max(most, MathF.Abs(_preview.Joints[1].M21));
            }

            return most;
        }
    }

    [Fact]
    public void ASkeletonThatNoModelHasSaysSo()
    {
        _rig.Write("game/tail.wskl", "<Skeleton version=\"1\"><Joint name=\"Tail\"/></Skeleton>");
        Write("hero.gltf", Rig(s_person, mesh: true));
        Look("res://tail.wskl");
        Assert.Contains("No model of the project has these joints", _preview.Problem, StringComparison.Ordinal);
        Assert.Null(_preview.Box);

        _preview.ChosenBody = "res://hero.gltf";
        Step(0f);
        Step(0f);
        Assert.Null(_preview.Problem);
        Assert.Equal("res://hero.gltf", _preview.Body);
    }

    [Fact]
    public void AGraphIsTriedOnTheModelThatHasItsClips()
    {
        var up = new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY * 3f);
        var away = new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY + (Vector3.UnitZ * 4f));
        Write("a_dog.gltf", Rig(s_person, mesh: true).Clip("Walk", 1f, up));
        Write("b_clips.gltf", Rig(s_person).Clip("Walk", 1f, up).Clip("Jump", 1f, up));                                     // nothing to see
        Write("c_hero.gltf", Rig(s_person, mesh: true).Clip("Walk", 2f, away).Clip("Jump", 1f, up).Clip("Wave", 1f, up));
        GraphDocument document = GraphDocument.Parse("""
            <AnimationGraph version="2"><Parameter name="jump" type="trigger"/>
              <Node id="m" type="state.machine"><Pin name="out" direction="out" type="pose"/><Graph>
                <Node id="walk" type="state"><Property name="clip" value="Walk"/><Event at="enter" name="step"/></Node>
                <Node id="jump" type="state"><Property name="clip" value="Jump"/></Node>
                <Node id="swim" type="state"><Property name="clip" value="Swim"/></Node>
                <Transition from="walk" to="jump" duration="0"><Condition parameter="jump"/></Transition>
              </Graph></Node>
              <Node id="o" type="output.pose"><Pin name="in" direction="in" type="pose"/></Node><Link from="m" fromPin="out" to="o" toPin="in"/>
            </AnimationGraph>
            """, "hero.wagh", AssetFormats.AnimationGraph);
        _rig.Write("game/hero.wagh", document.ToXml());
        var trial = new GraphTrial();
        trial.Use(null, null);
        Assert.Contains("a mistake", trial.Problem, StringComparison.Ordinal);                                              // and not that no model has its clips
        trial.Use(AnimationGraphCompiler.Compile(document).Graph, null);
        Assert.Null(trial.Problem);
        Assert.Equal(["Walk", "Jump", "Swim"], trial.Clips);
        _preview.Player = trial.Play;
        _preview.Wanted = trial.Clips;
        Look("res://hero.wagh", 0.5f);

        Assert.Null(_preview.Problem);
        Assert.Equal("res://c_hero.gltf", _preview.Body);
        Assert.Equal(["Swim"], trial.MissingFrom(_preview.Clips));
        Assert.Equal(("step", 1), (trial.LastEvent, trial.Events));
        FakeLiveModel live = Assert.Single(_gpu.Live);
        float walked = live.Joints[0].Translation.Z;
        Vector3 center = live.View.Center;
        Step(0.5f);
        Assert.Equal(1f, live.Joints[0].Translation.Z - walked, 3);
        Assert.Equal(1f, live.View.Center.Z - center.Z, 3);                                                                 // the camera goes along

        Assert.True(trial.Playing!.SetParam("jump", 1f));
        Step(0.5f);
        Assert.Equal("jump", trial.Playing.StatusOf()!.Value.State.Id);
        Assert.Equal(2f, live.Joints[0].Translation.Y, 3);
        _preview.TogglePlaying();
        int draws = live.Draws;
        Step(0.5f);
        Assert.Equal((draws, 2f), (live.Draws, MathF.Round(live.Joints[0].Translation.Y, 3)));                              // held
        _preview.TogglePlaying();

        trial.Use(null, null);                                                                                              // an edit that does not compile: the last one plays on
        Assert.Equal("jump", trial.Playing.StatusOf()!.Value.State.Id);
        trial.Restart();
        Step(0.1f);
        Assert.Equal(("walk", 1), (trial.Playing!.StatusOf()!.Value.State.Id, trial.Events));

        _preview.ChosenBody = "res://a_dog.gltf";
        AssetsListed();
        Step(0f);
        Step(0f);
        Assert.Equal("res://a_dog.gltf", _preview.Body);
    }

    [Fact]
    public void AnActionIsTriedOverAGraph()
    {
        Write("hero.gltf", Rig(s_person, mesh: true)
            .Clip("Stand", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY))
            .Clip("Jump", 1f, new RigGltf.Channel("Hips", Vector3.UnitY * 3f, Vector3.UnitY * 3f), new RigGltf.Channel("Chest", Vector3.UnitY * 5f, Vector3.UnitY * 5f)));
        GraphNode Node(string id, string type, params GraphProperty[] properties) => AnimationGraphRegistry.CreateNode(id, type, 0f, 0f) with { Properties = properties };
        var document = new GraphDocument
        {
            Format = AssetFormats.AnimationGraph,
            Nodes = [Node("c", "clip.sample", GraphProperty.Text("clip", "Stand")), Node("s", AnimationGraphRegistry.Slot, GraphProperty.Text("slot", "upper"), GraphProperty.Text("mask", "Chest")), Node("o", AnimationGraphRegistry.Output)],
            Links = [new GraphLink("c", "out", "s", "in"), new GraphLink("s", "out", "o", "in")],
        };
        _rig.Write("game/hero.wagh", document.ToXml());
        var trial = new GraphTrial();
        Assert.Equal("", trial.ActionSlot);
        trial.Use(AnimationGraphCompiler.Compile(document).Graph, null);
        Assert.Equal(["upper"], trial.Slots);
        Assert.Equal("upper", trial.ActionSlot);
        _preview.Player = trial.Play;
        _preview.Wanted = trial.Clips;
        Look("res://hero.wagh", 0.1f);
        FakeLiveModel live = Assert.Single(_gpu.Live);

        trial.ActionClip = "Jump";
        trial.PlayAction();
        Step(0.5f);
        Assert.Equal((1f, 6f), (live.Joints[0].Translation.Y, live.Joints[1].Translation.Y));   // the chest alone, as the node says
        Assert.Equal("Jump", trial.PlayingAction);
        trial.StopAction();
        Assert.Null(trial.PlayingAction);
        Step(0.2f);
        Assert.Equal(2f, live.Joints[1].Translation.Y, 3);

        trial.ActionSlot = "";
        trial.PlayAction();
        Step(0.5f);
        Assert.Equal(3f, live.Joints[0].Translation.Y, 3);                                      // the whole body
        trial.Restart();
        Assert.Null(trial.PlayingAction);

        trial.ActionClip = "Swim";
        trial.PlayAction();
        Step(0.1f);
        Assert.Contains("Swim", trial.ActionProblem, StringComparison.Ordinal);
        trial.ActionClip = "res://other.glb#Swim";
        trial.PlayAction();                                                                     // no library here
        Assert.Contains("other.glb", trial.ActionProblem, StringComparison.Ordinal);
    }

    [Fact]
    public void AGraphOfClipsOfOtherFilesIsTriedOnAModelWithTheirJoints()
    {
        Write("anims/walk.gltf", Rig(s_person).Clip("Walk", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitY * 2f), new RigGltf.Channel("Chest", Vector3.UnitY, Vector3.UnitY * 2f)));
        Write("a_bird.gltf", Rig([new("Beak", -1, Vector3.UnitY)], mesh: true));
        _rig.Write("game/hero.wagh", AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        _preview.Wanted = ["res://anims/walk.gltf#Walk", "res://anims/gone.gltf#Run"];
        Look("res://hero.wagh");
        Assert.Null(_preview.Body);
        Assert.Contains("Choose a model", _preview.Problem, StringComparison.Ordinal);

        Write("b_hero.gltf", Rig(s_person, mesh: true));
        Look("res://hero.wagh");
        Assert.Equal("res://b_hero.gltf", _preview.Body);
        Assert.Null(_preview.Problem);
    }
}
