using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using Weft.Content;
using Weft.Content.Animation;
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

/// <summary>Actions of entities, as scripts play them.</summary>
public sealed class AnimationActionTests : IDisposable, ILogSink
{
    private readonly string _folder = Directory.CreateTempSubdirectory("weft-actions").FullName;
    private readonly VirtualFileSystem _files = new();
    private readonly ContentLoader _content;
    private readonly ModelLibrary _models;
    private readonly World _world = new();
    private readonly AnimationSystem _animation;
    private readonly ConcurrentQueue<LogEntry> _log = new();
    private readonly List<(Entity Entity, string Clip, bool Finished)> _ended = [];

    private static readonly RigGltf.Joint[] s_joints = [new("Hips", -1, Vector3.UnitY), new("Arm", 0, Vector3.Zero)];

    public AnimationActionTests()
    {
        // Idle has the hips at 1 all the time, High at 5, and Up at 9; in the file of attacks, Slash at 3.
        File.WriteAllBytes(Path.Combine(_folder, "hero.gltf"), new RigGltf(s_joints) { Mesh = true }.Clip("Idle", 1f, At(1)).Clip("High", 1f, At(5)).Clip("Up", 1f, At(9)).ToBytes());
        File.WriteAllBytes(Path.Combine(_folder, "attacks.gltf"), new RigGltf(s_joints).Clip("Slash", 1f, At(3)).ToBytes());
        _files.Mount("res://", new DirectorySource(_folder, writable: true));
        _content = new ContentLoader(_files);
        _models = new ModelLibrary(_files, _content);
        _animation = new AnimationSystem(_world, _models);
        _animation.ActionEnded.Connect((entity, clip, finished) => _ended.Add((entity, clip, finished)));
        Log.AddSink(this);
    }

    private static RigGltf.Channel At(float height) => new("Hips", new Vector3(0, height, 0), new Vector3(0, height, 0));

    void ILogSink.Write(in LogEntry entry) => _log.Enqueue(entry);

    public void Dispose()
    {
        Log.RemoveSink(this);
        _animation.Dispose();
        _world.Dispose();
        _models.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private Entity Spawn()
    {
        Entity entity = _world.CreateEntity();
        _world.Set(entity, new ModelRenderer { Model = _models.Load("res://hero.gltf") });
        return entity;
    }

    private float Height(Entity entity, float seconds = 0.1f)
    {
        _animation.Update(seconds);
        return MathF.Round(_animation.GetSkinMatrices(entity).Span[0].Translation.Y, 3);
    }

    private int Logged(string text) => _log.Count(entry => entry.Message.Contains(text, StringComparison.Ordinal));

    private void WriteGraph(string name, params (string Name, string Value)[] slot) => File.WriteAllText(Path.Combine(_folder, name + ".wagh"), TestGraphs.Of(
        [TestGraphs.Node("c", "clip.sample", ("clip", "Idle")), TestGraphs.Node("s", AnimationGraphRegistry.Slot, slot)],
        [new GraphLink("c", "out", "s", "in"), new GraphLink("s", "out", "o", "in")]).ToXml());

    [Fact]
    public void AnActionPlaysOverAClipAndOverNothing()
    {
        Entity hero = Spawn();
        Assert.True(_animation.PlayAction(hero, "High", fade: 0.2f)); // which plays nothing yet
        Assert.Equal((3f, 5f), (Height(hero), Height(hero)));
        Assert.True(_animation.Play(hero, "Up"));                     // under it
        Assert.Equal(5f, Height(hero));
        Assert.Equal("High", _animation.Action(hero));
        Assert.Equal(0.3f, _animation.ActionTime(hero), 3);
        Assert.True(_animation.SetActionTime(hero, 0.8f));
        Assert.Equal(7f, Height(hero));                               // half gone
        Assert.True(_animation.StopAction(hero, fade: 0f));
        Assert.Equal(9f, Height(hero));
        Assert.Equal([(hero, "High", false)], _ended);
        Assert.Equal(("", -1f), (_animation.Action(hero), _animation.ActionTime(hero)));
        Assert.False(_animation.StopAction(hero));
        Assert.False(_animation.SetActionTime(hero, 0f));
    }

    [Fact]
    public void ItsEndIsToldOnceAndTheNextGoesOnFromIt()
    {
        Entity hero = Spawn();
        Assert.True(_animation.Play(hero, "Idle"));
        _animation.ActionEnded.Connect((entity, clip, finished) =>
        {
            if (clip == "High" && finished)
            {
                Assert.True(_animation.PlayAction(entity, "Up", fade: 0f));
            }
        });
        Assert.True(_animation.PlayAction(hero, "High", fade: 0f));
        Assert.Equal((5f, 5f, 9f), (Height(hero, 0.5f), Height(hero, 0.5f), Height(hero, 0.5f))); // never as low as Idle between them
        Assert.Equal([(hero, "High", true)], _ended);
        Assert.Equal((9f, 1f), (Height(hero, 0.5f), Height(hero, 0.5f)));
        Assert.Equal([(hero, "High", true), (hero, "Up", true)], _ended);
    }

    [Fact]
    public void WhatIsPlayedWhenOneEndsIsNoEndlessLoop()
    {
        Entity hero = Spawn();
        _animation.ActionEnded.Connect((entity, clip, _) => _animation.PlayAction(entity, clip == "High" ? "Up" : "High", fade: 0f)); // each time one is replaced too
        Assert.True(_animation.PlayAction(hero, "High", fade: 0f));
        Assert.True(_animation.PlayAction(hero, "Up", fade: 0f));
        for (int i = 0; i < 5; i++)
        {
            _animation.Update(0.1f);
            Assert.InRange(_ended.Count, i, i + 1);
        }
    }

    [Fact]
    public void AnEntityMayBeRemovedWhenOneEnds()
    {
        Entity[] heroes = [Spawn(), Spawn()];
        foreach (Entity hero in heroes)
        {
            Assert.True(_animation.PlayAction(hero, "High", fade: 0f));
        }

        _animation.ActionEnded.Connect((_, _, _) =>
        {
            foreach (Entity hero in heroes.Where(_world.IsAlive))
            {
                _world.Destroy(hero);
            }
        });
        _animation.Update(1f);
        Assert.Single(_ended);
        _animation.Update(1f);
        Assert.Single(_ended);
        Assert.False(_animation.PlayAction(heroes[0], "High"));
        Assert.Equal("", _animation.Action(heroes[0]));
    }

    [Fact]
    public void WhatIsNotThereIsNotPlayedAndIsInTheLog()
    {
        Entity hero = Spawn();
        Assert.False(_animation.PlayAction(hero, "Sidestep"));
        Assert.Equal(1, Logged("'Sidestep'"));
        Assert.False(_animation.PlayAction(hero, "High", mask: "Tail-7"));
        Assert.Equal(1, Logged("'Tail-7'"));
        Assert.False(_animation.PlayAction(hero, ""));
        Assert.False(_animation.PlayAction(_world.CreateEntity(), "High"));
        Assert.Equal(1f, Height(hero));
        Assert.Empty(_ended);
    }

    [Fact]
    public void AMaskOfTheSkeletonIsThePartItIsFor()
    {
        File.WriteAllText(Path.Combine(_folder, "person.wskl"), """<Skeleton version="1" uid="uid://7c8k4x27vxwd6"><Joint name="Hips" position="0 1 0"/><Joint name="Arm" parent="Hips"/><Mask name="most"><Part joint="Hips" weight="0.5"/></Mask></Skeleton>""");
        File.WriteAllText(Path.Combine(_folder, "hero.gltf.wimp"), "<Import skeleton=\"person.wskl\"/>");
        Assert.Empty(new AssetImporter(_files).Run().Failed);
        _content.Refresh();
        Entity hero = Spawn();
        Assert.True(_animation.PlayAction(hero, "High", fade: 0f, mask: "most"));
        Assert.Equal(3f, Height(hero));
    }

    [Fact]
    public void AClipOfAnotherFileBeginsWhenItIsRead()
    {
        Entity hero = Spawn();
        Assert.True(_animation.Play(hero, "Idle"));
        using var release = new ManualResetEventSlim();
        _models.Animations.ReadsOnWorker = true;
        _models.Animations.WorkerHook = _ => release.Wait(TimeSpan.FromSeconds(30));
        Assert.True(_animation.PlayAction(hero, "res://attacks.gltf#Slash", fade: 0f));
        Assert.Equal(1f, Height(hero));
        Assert.Equal(("res://attacks.gltf#Slash", 0f), (_animation.Action(hero), _animation.ActionTime(hero)));
        release.Set();
        Assert.True(_models.WaitForLoads(TimeSpan.FromSeconds(30)));
        Assert.Equal(3f, Height(hero));
        Assert.Equal(0.1f, _animation.ActionTime(hero), 3); // from its start

        Assert.True(_animation.PlayAction(hero, "res://attacks.gltf#Stab", fade: 0f)); // the file has none
        Assert.True(_models.WaitForLoads(TimeSpan.FromSeconds(30)));
        _animation.Update(0.1f);
        Assert.Contains((hero, "res://attacks.gltf#Stab", false), _ended);
        Assert.Equal("res://attacks.gltf#Slash", _animation.Action(hero));
    }

    [Fact]
    public void AGraphShowsItInItsSlotAndIsWarnedOfOneItHasNot()
    {
        WriteGraph("hero", ("slot", "whole"), ("mask", "Arm"));
        Entity hero = Spawn();
        Assert.True(_animation.PlayAction(hero, "High", fade: 0f)); // it goes on when a graph is set, and when it is taken off
        Assert.True(_animation.SetGraph(hero, "res://hero.wagh"));
        Assert.Equal(5f, Height(hero));
        _animation.ClearGraph(hero);
        Assert.Equal(5f, Height(hero));
        Assert.Equal(0.2f, _animation.ActionTime(hero), 3);
        Assert.True(_animation.SetGraph(hero, "res://hero.wagh"));
        Assert.True(_animation.StopAction(hero, fade: 0f));

        Assert.True(_animation.PlayAction(hero, "High", "whole", 0f));
        Assert.Equal(1f, Height(hero)); // the hips are not of the arm
        Assert.True(_animation.PlayAction(hero, "High", "wing", 0f, mask: "Arm")); // it says itself what it is for
        Assert.Equal(0, Logged("Action Slot"));
        Assert.True(_animation.PlayAction(hero, "High", "wing", 0f));
        Assert.True(_animation.PlayAction(hero, "High", "wing", 0f));
        Assert.Equal(1, Logged("no Action Slot node for 'wing'"));
        Assert.Equal(5f, Height(hero));
    }

    [Fact]
    public void ActionsOfManyMakeNoGarbage()
    {
        for (int i = 0; i < 20; i++)
        {
            Entity hero = Spawn();
            Assert.True(_animation.Play(hero, "Idle"));
            Assert.True(_animation.PlayAction(hero, "High", speed: 0f));
        }

        for (int i = 0; i < 40; i++)
        {
            _animation.Update(0.01f);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            _animation.Update(0.01f);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
