using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Import;
using Weft.Content.Tests;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Rendering.Tests;

/// <summary>Clips of one file that the models of others play.</summary>
public sealed class AnimationLibraryTests : IDisposable, ILogSink
{
    private readonly string _folder = Directory.CreateTempSubdirectory("weft-clips").FullName;
    private readonly VirtualFileSystem _files = new();
    private readonly ContentLoader _content;
    private readonly ModelLibrary _models;
    private readonly World _world = new();
    private readonly AnimationSystem _animation;
    private readonly ConcurrentQueue<LogEntry> _log = new();

    private static readonly RigGltf.Joint s_hips = new("Hips", -1, new Vector3(0, 1, 0));

    public AnimationLibraryTests()
    {
        // Two characters with the same skeleton, whose files list the joints in another order.
        Write("knight", new RigGltf(s_hips, new("Spine", 0, Vector3.UnitY), new("Head", 1, Vector3.UnitY)) { Mesh = true }.Clip("Own", 1f, new RigGltf.Channel("Hips", new Vector3(0, 1, 0), new Vector3(0, 5, 0))));
        Write("goblin", new RigGltf(s_hips, new("Tail", 0, -Vector3.UnitZ), new("Spine", 0, Vector3.UnitY), new("Head", 2, Vector3.UnitY)) { Mesh = true });
        Write("walk", Walk(2));
        _files.Mount("res://", new DirectorySource(_folder, writable: true));
        _content = new ContentLoader(_files);
        _models = new ModelLibrary(_files, _content);
        _animation = new AnimationSystem(_world, _models, _files);
        Log.AddSink(this);
    }

    void ILogSink.Write(in LogEntry entry) => _log.Enqueue(entry);

    public void Dispose()
    {
        Log.RemoveSink(this);
        _animation.Dispose();
        _world.Dispose();
        _models.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private void Write(string name, RigGltf file) => File.WriteAllBytes(Path.Combine(_folder, name + ".gltf"), file.ToBytes());

    // A file with no mesh: a walk that moves the hips by `metres` along X and the head up by one, and an idle that moves nothing.
    private static RigGltf Walk(float metres) => new RigGltf(new("Head", 1, Vector3.UnitY), new("Spine", 2, Vector3.UnitY), s_hips)
        .Clip("Walk", 1f, new RigGltf.Channel("Hips", new Vector3(0, 1, 0), new Vector3(metres, 1, 0)), new RigGltf.Channel("Head", new Vector3(0, 1, 0), new Vector3(0, 2, 0)))
        .Clip("Idle|1", 1f, new RigGltf.Channel("Hips", new Vector3(0, 1, 0), new Vector3(0, 1, 0)));

    private Entity Spawn(string model)
    {
        Entity entity = _world.CreateEntity();
        _world.Set(entity, new ModelRenderer { Model = _models.Load($"res://{model}.gltf") });
        return entity;
    }

    private Vector3 At(Entity entity, string joint)
    {
        SkinData skin = _models.AnimationDataOf(_world.Get<ModelRenderer>(entity).Model)!.Value.Skins[0];
        Vector3 at = _animation.GetSkinMatrices(entity).Span[skin.FindJoint(joint)].Translation; // the file has no inverse bind matrices
        return new Vector3(MathF.Round(at.X, 3), MathF.Round(at.Y, 3), MathF.Round(at.Z, 3));
    }

    // The log is one for all the tests that run beside this one: what it says of a file of this test only.
    private string[] Logged(string about) => [.. _log.Where(entry => entry.Level >= LogLevel.Warning && entry.Message.Contains(about, StringComparison.Ordinal)).Select(entry => entry.Message)];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneWalkMovesEveryCharacterWithTheSameJoints(bool imported)
    {
        if (imported)
        {
            Assert.Empty(new AssetImporter(_files).Run().Failed);
            _content.Refresh();
            foreach (string source in Directory.GetFiles(_folder, "*.gltf"))
            {
                File.Delete(source); // as in a game that ships
            }
        }

        Entity knight = Spawn("knight");
        Entity goblin = Spawn("goblin");
        Assert.True(_animation.Play(knight, "res://walk.gltf#Walk"));
        Assert.True(_animation.Play(goblin, "res://walk.gltf"));                     // the first clip of the file
        _animation.Update(0.5f);
        Assert.Equal((new Vector3(1, 1, 0), new Vector3(1, 3.5f, 0)), (At(knight, "Hips"), At(knight, "Head")));
        Assert.Equal((new Vector3(1, 1, 0), new Vector3(1, 3.5f, 0)), (At(goblin, "Hips"), At(goblin, "Head")));
        Assert.Equal(new Vector3(1, 1, -1), At(goblin, "Tail"));                     // which the walk knows nothing of: at rest

        Assert.True(_animation.Play(knight, "Own"));                                 // and back to a clip of its own
        Assert.Equal(0u, _world.Get<Animator>(knight).Animation);
        _animation.Update(0.5f);
        Assert.Equal(new Vector3(0, 3, 0), At(knight, "Hips"));
        Assert.Empty(Logged("res://walk.gltf"));
    }

    [Fact]
    public void AClipHasOneIdHoweverItIsNamed()
    {
        Assert.Empty(new AssetImporter(_files).Run().Failed);
        _content.Refresh();
        uint walk = _animation.Load("res://walk.gltf#Walk");
        AssetDatabase assets = _content.Assets;
        Assert.Equal(walk, _animation.Load("res://./walk.gltf#Walk"));
        Assert.Equal(walk, _animation.Load($"{assets.UidOf("res://walk.gltf")}#Walk"));
        Assert.Equal(walk, _animation.Load(assets.RefOf("res://walk.gltf#Walk").ToString()));
        Assert.NotEqual(walk, _animation.Load("res://walk.gltf#Idle|1"));
        Assert.Equal("res://walk.gltf#Walk", _models.Animations.PathOf(walk));
        Assert.Null(_models.Animations.PathOf(0));
        Assert.Null(_models.Animations.PathOf(99));
    }

    [Fact]
    public void AFadeGoesBetweenClipsOfDifferentFiles()
    {
        Write("jump", new RigGltf(s_hips).Clip("Jump", 1f, new RigGltf.Channel("Hips", new Vector3(0, 3, 0), new Vector3(0, 3, 0))));
        Entity knight = Spawn("knight");
        Assert.True(_animation.Play(knight, "res://walk.gltf#Idle|1"));
        _animation.Update(0.1f);
        Assert.True(_animation.CrossFade(knight, "res://jump.gltf", 1f));
        _animation.Update(0.5f);
        Assert.Equal(new Vector3(0, 2, 0), At(knight, "Hips"));
        _animation.Update(0.5f);
        Assert.Equal(new Vector3(0, 3, 0), At(knight, "Hips"));
        Assert.True(_animation.CrossFade(knight, "Own", 1f));                        // from 3 to where its own clip is, 3 at the half
        _animation.Update(0.5f);
        Assert.Equal(new Vector3(0, 3, 0), At(knight, "Hips"));
        Assert.True(_animation.CrossFade(knight, "res://walk.gltf#Idle|1", 1f));     // from its own clip, which goes on: 4 a quarter later
        _animation.Update(0.25f);
        Assert.Equal(new Vector3(0, 3.25f, 0), At(knight, "Hips"));
    }

    [Fact]
    public void WhileAClipIsReadTheEntityGoesOnAndTheFadeWaits()
    {
        Entity knight = Spawn("knight");
        Entity goblin = Spawn("goblin");
        Assert.True(_animation.Play(knight, "Own"));
        _animation.Update(0.25f);
        Assert.Equal(new Vector3(0, 2, 0), At(knight, "Hips"));

        using var release = new ManualResetEventSlim();
        _models.Animations.ReadsOnWorker = true;
        _models.Animations.WorkerHook = _ => release.Wait(TimeSpan.FromSeconds(30));
        Assert.True(_animation.CrossFade(knight, "res://walk.gltf#Idle|1", 0.5f, loop: false));
        Assert.True(_animation.Play(goblin, "res://walk.gltf#Walk"));
        _animation.Update(0.25f);
        Assert.Equal(new Vector3(0, 3, 0), At(knight, "Hips"));                      // the clip it leaves goes on
        Assert.Equal(new Vector3(0, 1, 0), At(goblin, "Hips"));                      // and with none to leave, the pose stays
        Assert.Equal((0f, true), (_world.Get<Animator>(goblin).Time, _animation.IsPlaying(goblin)));
        Assert.False(_models.WaitForLoads(TimeSpan.Zero));

        release.Set();
        Assert.True(_models.WaitForLoads(TimeSpan.FromSeconds(30)));
        _animation.Update(0.25f);
        Assert.Equal(new Vector3(0, 2.5f, 0), At(knight, "Hips"));                   // half way from 4 to 1
        Assert.Equal(new Vector3(0.5f, 1, 0), At(goblin, "Hips"));
        _animation.Update(0.25f);
        Assert.Equal(new Vector3(0, 1, 0), At(knight, "Hips"));
    }

    [Fact]
    public void WhatDoesNotFitIsSaidOnceAndTheRestPlays()
    {
        Write("winged", new RigGltf(s_hips, new("Wing", 0, Vector3.UnitY), new("Feather", 1, Vector3.UnitY))
            .Clip("Fly", 1f, new RigGltf.Channel("Hips", Vector3.UnitY, Vector3.UnitX), new RigGltf.Channel("Wing", Vector3.UnitY, Vector3.UnitX), new RigGltf.Channel("Feather", Vector3.UnitY, Vector3.UnitY)));
        Write("alien", new RigGltf(new RigGltf.Joint("mixamorig:Hips", -1, Vector3.UnitY)).Clip("Fly", 1f, new RigGltf.Channel("mixamorig:Hips", Vector3.UnitY, Vector3.UnitX)));
        Entity knight = Spawn("knight");
        Entity other = Spawn("knight");
        Assert.True(_animation.Play(knight, "res://winged.gltf#Fly"));
        Assert.True(_animation.Play(other, "res://winged.gltf#Fly"));
        _animation.Update(0.5f);
        _animation.Update(0f);
        Assert.Equal(new Vector3(0.5f, 0.5f, 0), At(knight, "Hips"));
        string left = Assert.Single(Logged("res://winged.gltf"));
        Assert.Contains("'Wing'", left, StringComparison.Ordinal);
        Assert.DoesNotContain("Feather", left, StringComparison.Ordinal);            // which the clip does not move

        Assert.True(_animation.Play(knight, "res://alien.gltf", loop: false));
        _animation.Update(0.5f);
        _animation.Update(0.5f);
        Assert.Equal(new Vector3(0, 1, 0), At(knight, "Hips"));
        Assert.False(_animation.IsPlaying(knight));                                  // a script that waits for its end does not wait for ever
        Assert.Contains("'mixamorig:Hips'", Assert.Single(Logged("res://alien.gltf")), StringComparison.Ordinal);

        Assert.True(_animation.Play(knight, "res://winged.gltf#Flee"));
        _animation.Update(0.5f);
        _animation.Update(0.5f);
        Assert.Contains("'Fly'", Assert.Single(Logged("'Flee'")), StringComparison.Ordinal);

        Assert.False(_animation.Play(knight, "res://nowhere.gltf#Fly"));
        Assert.False(_animation.CrossFade(knight, "res://nowhere.gltf#Fly", 1f));
        Assert.Single(Logged("res://nowhere.gltf"));
        Assert.False(_animation.Play(knight, "uid://nonsense"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileThatChangesIsPlayedAsItIsNow(bool onWorker)
    {
        _models.Animations.ReadsOnWorker = onWorker;
        Entity knight = Spawn("knight");
        void Settle()
        {
            Assert.True(_models.WaitForLoads(TimeSpan.FromSeconds(30)));
            _animation.Update(0f);
        }

        Assert.True(_animation.Play(knight, "res://walk.gltf#Walk"));
        Settle();
        _animation.Update(0.5f);
        Assert.Equal(new Vector3(1, 1, 0), At(knight, "Hips"));

        Write("walk", Walk(10));
        Assert.True(_models.Reload("res://walk.gltf"));                              // which has no id as a model
        Settle();
        Assert.Equal(new Vector3(5, 1, 0), At(knight, "Hips"));                      // from where it was

        File.WriteAllText(Path.Combine(_folder, "walk.gltf"), "not a model");
        Assert.True(_models.Reload("res://walk.gltf"));
        Settle();
        Assert.Equal(new Vector3(5, 1, 0), At(knight, "Hips"));
        Assert.Contains("the old ones stay", Assert.Single(Logged("The clips of res://walk.gltf")), StringComparison.Ordinal);

        Write("walk", Walk(4));
        Assert.True(_models.Reload("res://walk.gltf"));
        Settle();
        Assert.Equal(new Vector3(2, 1, 0), At(knight, "Hips"));
        Assert.False(_models.Reload("res://nobody-asked.gltf"));
    }

    private void WriteGraph(string name, string type, params (string Name, string Value)[] properties)
    {
        GraphNode node = AnimationGraphRegistry.CreateNode("n", type, 0f, 0f) with { Properties = [.. properties.Select(p => GraphProperty.Text(p.Name, p.Value))] };
        var graph = new GraphDocument { Format = AssetFormats.AnimationGraph, Nodes = [node, AnimationGraphRegistry.CreateNode("o", "output.pose", 0f, 0f)], Links = [new GraphLink("n", "out", "o", "in")] };
        File.WriteAllText(Path.Combine(_folder, name + ".wagh"), graph.ToXml());
    }

    [Fact]
    public void AGraphPlaysClipsOfOtherFilesBesideThoseOfItsModel()
    {
        WriteGraph("walker", "state.machine", ("states", "Rest:Own;Walk:res://walk.gltf#Walk:true:2;Stand:res://walk.gltf#Idle|1"), ("defaultState", "Rest"), ("transitions", "Rest->Walk:go>0.5:0;Walk->Stand:go<0.5:0"), ("events", "Walk@0.1:ByName;res://walk.gltf#Walk@0.1:ByPath"));
        Entity knight = Spawn("knight");
        Entity goblin = Spawn("goblin");
        var fired = new System.Collections.Generic.List<string>();
        _animation.EventFired.Connect((entity, name) => fired.Add(name));
        Assert.True(_animation.SetGraph(knight, "res://walker.wagh"));
        Assert.True(_animation.SetGraph(goblin, "res://walker.wagh"));
        _animation.Update(0.5f);
        Assert.Equal(new Vector3(0, 3, 0), At(knight, "Hips"));
        Assert.Equal(new Vector3(0, 1, 0), At(goblin, "Hips"));                      // which has no clip of that name
        _animation.SetParam(knight, "go", 1f);
        _animation.SetParam(goblin, "go", 1f);
        _animation.Update(0.25f);                                                    // at twice the speed
        Assert.Equal((new Vector3(1, 1, 0), new Vector3(1, 1, 0)), (At(knight, "Hips"), At(goblin, "Hips")));
        Assert.Equal(["ByName", "ByName", "ByPath", "ByPath"], fired.Order());

        Write("walk", Walk(10));
        Assert.True(_models.Reload("res://walk.gltf"));
        _animation.Update(0f);
        Assert.Equal(new Vector3(5, 1, 0), At(knight, "Hips"));
        _animation.SetParam(knight, "go", 0f);
        _animation.Update(0.25f);
        Assert.Equal(new Vector3(0, 1, 0), At(knight, "Hips"));
    }

    [Fact]
    public void AGraphStartsWhenItsClipsAreRead()
    {
        WriteGraph("walker", "clip.sample", ("clip", "res://walk.gltf#Walk"));
        WriteGraph("lost", "clip.sample", ("clip", "res://not-here.gltf#Walk"));
        Entity knight = Spawn("knight");
        Assert.True(_animation.Play(knight, "Own"));
        _animation.Update(0.5f);
        using var release = new ManualResetEventSlim();
        _models.Animations.ReadsOnWorker = true;
        _models.Animations.WorkerHook = _ => release.Wait(TimeSpan.FromSeconds(30));
        Assert.True(_animation.SetGraph(knight, "res://walker.wagh"));
        _animation.Update(0.25f);
        Assert.Equal(new Vector3(0, 3, 0), At(knight, "Hips"));                      // as it was
        release.Set();
        Assert.True(_models.WaitForLoads(TimeSpan.FromSeconds(30)));
        _animation.Update(0.25f);
        Assert.Equal(new Vector3(0.5f, 1, 0), At(knight, "Hips"));                   // from the start of the clip

        Assert.True(_animation.SetGraph(knight, "res://lost.wagh"));
        _animation.Update(0.25f);
        Assert.Equal(new Vector3(0, 1, 0), At(knight, "Hips"));
        Assert.Single(Logged("res://not-here.gltf"));
    }

    [Theory]
    [InlineData("A:res://a.glb#Walk", "res://a.glb#Walk", true, 1f)]
    [InlineData("A:res://a.glb#Walk:false", "res://a.glb#Walk", false, 1f)]
    [InlineData("A:uid://0000000000abc#x:y : true : 0.5", "uid://0000000000abc#x:y", true, 0.5f)]
    [InlineData("A:Walk:false:2", "Walk", false, 2f)]
    public void AStateNamesItsClipByAPathToo(string states, string clip, bool loop, float speed)
    {
        WriteGraph("state", "state.machine", ("states", states));
        AnimationGraphCompileResult result = AnimationGraphCompiler.Compile(GraphDocument.Load(_files, "res://state.wagh"));
        Assert.True(result.Success, string.Join(" ", result.Diagnostics));
        AnimationStateDef state = result.Graph!.Nodes[0].States[0];
        Assert.Equal(("A", clip, loop, speed), (state.Name, state.ClipName, state.Loop, state.Speed));
    }

    [Fact]
    public void SharedClipsMakeNoGarbage()
    {
        WriteGraph("walker", "clip.sample", ("clip", "res://walk.gltf#Walk"));
        for (int i = 0; i < 100; i++)
        {
            Entity entity = Spawn(i % 2 == 0 ? "knight" : "goblin");
            Assert.True(i % 3 == 0 ? _animation.SetGraph(entity, "res://walker.wagh") : _animation.Play(entity, "res://walk.gltf#Walk"));
        }

        for (int i = 0; i < 40; i++)
        {
            _animation.Update(1f / 60f);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            _animation.Update(1f / 60f);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
