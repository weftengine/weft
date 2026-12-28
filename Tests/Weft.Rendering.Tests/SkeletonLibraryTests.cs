using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packs;
using Weft.Content.Tests;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Rendering.Tests;

/// <summary>The skeletons that models share, and the sockets they get from them.</summary>
public sealed class SkeletonLibraryTests : IDisposable, ILogSink
{
    private const string Uid = "uid://0123456789abc";
    private readonly string _folder = Directory.CreateTempSubdirectory("weft-skeletons").FullName;
    private readonly ConcurrentQueue<LogEntry> _log = new();
    private readonly VirtualFileSystem _files = new();
    private readonly ContentLoader _content;
    private readonly ModelLibrary _models;
    private readonly World _world = new();
    private readonly AnimationSystem _animation;

    public SkeletonLibraryTests()
    {
        _files.Mount("res://", new DirectorySource(_folder, writable: true));
        _content = new ContentLoader(_files);
        _models = new ModelLibrary(_files, _content);
        _animation = new AnimationSystem(_world, _models);
        Log.AddSink(this);
    }

    public void Dispose()
    {
        Log.RemoveSink(this);
        _animation.Dispose();
        _world.Dispose();
        _models.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    void ILogSink.Write(in LogEntry entry) => _log.Enqueue(entry);

    // What the log says of one of the files of this test; other tests log at the same time.
    private int Logged(string text) => _log.Count(entry => entry.Message.Contains(text, StringComparison.Ordinal));

    private void Skeleton(string name, string sockets) =>
        File.WriteAllText(Path.Combine(_folder, name), $"<Skeleton version=\"1\" uid=\"{Uid}\"><Joint name=\"Hips\" position=\"0 1 0\"/><Joint name=\"Hand\" parent=\"Hips\" position=\"1 0 0\"/><Joint name=\"Tail\" parent=\"Hips\"/>{sockets}</Skeleton>");

    // Hips at (0, 1, 0) and a hand one along X from them.
    private uint Model(string name, string skeleton, string sockets = "")
    {
        RigGltf file = new(new("Hips", -1, Vector3.UnitY), new("Hand", 0, Vector3.UnitX)) { Mesh = true };
        File.WriteAllBytes(Path.Combine(_folder, name), file.ToBytes());
        File.WriteAllText(Path.Combine(_folder, name + ".wimp"), $"<Import skeleton=\"{skeleton}\">{sockets}</Import>");
        Assert.Empty(new AssetImporter(_files).Run().Failed);
        _content.Refresh();
        return _models.Load("res://" + name);
    }

    private Entity Character(uint model)
    {
        Entity entity = _world.CreateEntity();
        _world.Set(entity, new ModelRenderer { Model = model });
        return entity;
    }

    private static void Near(Vector3 expected, Double3 actual) => Assert.True(Vector3.Distance(expected, (Vector3)actual) < 1e-4f, $"expected {expected}, was {actual}");

    [Fact]
    public void AModelHasTheSocketsOfItsSkeletonAndItsOwnComeFirst()
    {
        Skeleton("person.wskl", "<Socket name=\"palm\" joint=\"Hand\" position=\"0 0.5 0\"/><Socket name=\"belt\" joint=\"Hips\" position=\"0 0 0.25\"/><Socket name=\"tip\" joint=\"Tail\"/><Socket name=\"over\" position=\"0 3 0\"/>");
        uint hero = Model("hero.gltf", "person.wskl");
        uint brute = Model("brute.gltf", Uid, "<Socket name=\"palm\" node=\"Hand\" position=\"0 2 0\"/>");
        Assert.Equal(["palm", "belt", "over"], _models.SocketsOf(hero).Select(s => s.Name));
        Assert.Equal(["palm", "belt", "over"], _models.SocketsOf(brute).Select(s => s.Name));
        Assert.Same(_models.SocketsOf(hero), _models.SocketsOf(hero));
        Assert.Same(_models.SkeletonOf(hero), _models.SkeletonOf(brute));
        Assert.Equal(["Hips", "Hand", "Tail"], _models.SkeletonOf(hero)!.Joints.Select(j => j.Name));
        Assert.Equal(1, Logged("hero.gltf does not have the joints of some sockets of its skeleton, which are left out: 'tip' (on 'Tail')"));

        Near(new Vector3(1, 1.5f, 0), _animation.JointPose(Character(hero), "palm").Position);
        Near(new Vector3(1, 3, 0), _animation.JointPose(Character(brute), "palm").Position);
        Near(new Vector3(0, 1, 0.25f), _animation.JointPose(Character(brute), "belt").Position);
        Near(new Vector3(0, 3, 0), _animation.JointPose(Character(hero), "over").Position);
        Assert.False(_animation.HasJoint(Character(hero), "tip"));
        Assert.Contains(_models.JointsOf(hero), joint => joint.Name == "belt");
    }

    [Fact]
    public void AModelWithoutASkeletonHasItsOwnSockets()
    {
        uint hero = Model("hero.gltf", "", "<Socket name=\"palm\" node=\"Hand\"/>");
        Assert.Null(_models.SkeletonOf(hero));
        Assert.Null(_models.SkeletonOf(99));
        Assert.Equal(["palm"], _models.SocketsOf(hero).Select(s => s.Name));
        Assert.Empty(_models.SocketsOf(99));
    }

    [Fact]
    public void ASkeletonThatChangesMovesWhatIsHeld()
    {
        Skeleton("person.wskl", "<Socket name=\"palm\" joint=\"Hand\" position=\"0 0.5 0\"/>");
        Entity hero = Character(Model("hero.gltf", "person.wskl"));
        Entity sword = _world.CreateEntity();
        _world.SetParent(sword, hero);
        _world.Set(sword, Transform.Identity);
        _world.Set(sword, new Attachment { Joint = _animation.Joint("palm") });
        Assert.False(_models.Skeletons.Reload("res://person.wskl")); // nobody has asked for it
        Frame();
        Near(new Vector3(1, 1.5f, 0), _world.Get<WorldTransform>(sword).Position);

        Skeleton("person.wskl", "<Socket name=\"palm\" joint=\"Hips\" position=\"0 0.25 0\"/>");
        Assert.True(_models.Skeletons.Reload("res://person.wskl"));
        Frame();
        Near(new Vector3(0, 1.25f, 0), _world.Get<WorldTransform>(sword).Position);

        File.WriteAllText(Path.Combine(_folder, "person.wskl"), "<Skeleton><Joint"); // saved half way
        Assert.False(_models.Skeletons.Reload("res://person.wskl"));
        Assert.Equal(1, Logged("res://person.wskl does not load, the old one stays"));
        Frame();
        Near(new Vector3(0, 1.25f, 0), _world.Get<WorldTransform>(sword).Position);
        Assert.False(_models.Skeletons.Reload("res://hero.gltf"));

        void Frame()
        {
            _world.Progress(0f);
            _animation.Update(0f);
        }
    }

    // The names say nothing of a side: only what the joints are in a person does.
    [Fact]
    public void WhatIsPlayedMirroredChangesTheSidesThatTheSkeletonNames()
    {
        void Write(string one, string two) => File.WriteAllText(
            Path.Combine(_folder, "person.wskl"),
            $"<Skeleton version=\"1\" uid=\"{Uid}\"><Joint name=\"Hips\" role=\"Hips\" position=\"0 1 0\"/><Joint name=\"b1\" parent=\"Hips\"{one} position=\"1 0 0\"/><Joint name=\"b2\" parent=\"Hips\"{two} position=\"-1 0 0\"/></Skeleton>");

        Write("", "");
        RigGltf rig = new(new("Hips", -1, Vector3.UnitY), new("b1", 0, Vector3.UnitX), new("b2", 0, -Vector3.UnitX)) { Mesh = true };
        File.WriteAllBytes(Path.Combine(_folder, "hero.gltf"), rig.Clip("Raise", 1f, new RigGltf.Channel("b1", new Vector3(1, 0, 0), new Vector3(1, 1, 0))).ToBytes());
        File.WriteAllText(Path.Combine(_folder, "hero.gltf.wimp"), "<Import skeleton=\"person.wskl\"/>");
        File.WriteAllText(Path.Combine(_folder, "raise.wagh"), """
            <AnimationGraph version="2">
              <Node id="c" type="clip.sample"><Pin name="out" direction="out"/><Property name="clip" value="Raise"/><Property name="loop" value="false"/><Property name="mirror" value="true"/></Node>
              <Node id="o" type="output.pose"><Pin name="in" direction="in"/></Node><Link from="c" fromPin="out" to="o" toPin="in"/>
            </AnimationGraph>
            """);
        Assert.Empty(new AssetImporter(_files).Run().Failed);
        _content.Refresh();
        Entity hero = Character(_models.Load("res://hero.gltf"));
        Assert.True(_animation.SetGraph(hero, "res://raise.wagh"));
        _animation.Update(1f);
        Near(new Vector3(-1, 1, 0), _animation.JointPose(hero, "b2").Position);

        Write(" role=\"LeftHand\"", " role=\"RightHand\"");
        Assert.True(_models.Skeletons.Reload("res://person.wskl"));
        _animation.Update(0f);
        Near(new Vector3(-1, 2, 0), _animation.JointPose(hero, "b2").Position);
        Near(new Vector3(1, 1, 0), _animation.JointPose(hero, "b1").Position);
    }

    [Fact]
    public void ALayerMovesAsMuchOfAJointAsTheMaskOfTheSkeletonSays()
    {
        void Write(string mask) => Skeleton("person.wskl", $"<Mask name=\"Arm\"><Part joint=\"Hand\" weight=\"{mask}\"/></Mask>");
        Write("0.5");
        RigGltf rig = new(new("Hips", -1, Vector3.UnitY), new("Hand", 0, Vector3.UnitX), new("Glove", 1, Vector3.UnitX)) { Mesh = true };
        var up = new RigGltf.Channel("Hips", new Vector3(0, 1, 0), new Vector3(0, 3, 0));
        File.WriteAllBytes(Path.Combine(_folder, "hero.gltf"), rig.Clip("Raise", 1f, up, new("Hand", new Vector3(1, 0, 0), new Vector3(1, 2, 0)), new("Glove", new Vector3(1, 0, 0), new Vector3(1, 4, 0))).ToBytes());
        File.WriteAllText(Path.Combine(_folder, "hero.gltf.wimp"), "<Import skeleton=\"person.wskl\"/>");
        void Graph(string name, string mask) => File.WriteAllText(Path.Combine(_folder, name), $"""
            <AnimationGraph version="2">
              <Node id="c" type="clip.sample"><Pin name="out" direction="out"/><Property name="clip" value="Raise"/><Property name="loop" value="false"/></Node>
              <Node id="l" type="blend.layer"><Pin name="base" direction="in"/><Pin name="layer" direction="in"/><Pin name="out" direction="out"/><Property name="mask" value="{mask}"/></Node>
              <Node id="o" type="output.pose"><Pin name="in" direction="in"/></Node>
              <Link from="c" fromPin="out" to="l" toPin="layer"/><Link from="l" fromPin="out" to="o" toPin="in"/>
            </AnimationGraph>
            """);
        Graph("arm.wagh", "Arm");
        Graph("typo.wagh", "Arn");
        Assert.Empty(new AssetImporter(_files).Run().Failed);
        _content.Refresh();
        Entity hero = Character(_models.Load("res://hero.gltf"));
        Assert.True(_animation.SetGraph(hero, "res://arm.wagh"));
        _animation.Update(1f);
        Near(new Vector3(0, 1, 0), _animation.JointPose(hero, "Hips").Position);
        Near(new Vector3(1, 2, 0), _animation.JointPose(hero, "Hand").Position);
        Near(new Vector3(2, 4, 0), _animation.JointPose(hero, "Glove").Position); // the skeleton does not know it: as the hand

        Write("1");
        Assert.True(_models.Skeletons.Reload("res://person.wskl"));
        _animation.Update(0f);
        Near(new Vector3(1, 3, 0), _animation.JointPose(hero, "Hand").Position);

        Assert.True(_animation.SetGraph(hero, "res://typo.wagh"));
        _animation.Update(1f);
        _animation.Update(0f);
        Near(new Vector3(1, 1, 0), _animation.JointPose(hero, "Hand").Position);
        Assert.Equal(1, Logged("res://typo.wagh has something for the part 'Arn', which is neither a mask of the skeleton of res://hero.gltf nor a joint of it"));
    }

    [Theory]
    [InlineData("There is no skeleton res://late.wskl", null)]
    [InlineData("The skeleton res://late.wskl does not load:", "<Skeleton>")]
    public void ASkeletonThatIsNotThereIsSaidOnceAndFoundWhenItIs(string said, string? broken)
    {
        uint hero = Model("hero.gltf", "res://late.wskl", "<Socket name=\"own\" node=\"Hand\"/>");
        if (broken is not null)
        {
            File.WriteAllText(Path.Combine(_folder, "late.wskl"), broken);
        }

        Assert.Null(_models.SkeletonOf(hero));
        Assert.Equal(["own"], _models.SocketsOf(hero).Select(s => s.Name));
        Assert.Null(_models.SkeletonOf(hero));
        Assert.Equal(1, Logged(said));

        Skeleton("late.wskl", "<Socket name=\"palm\" joint=\"Hand\"/>");
        _content.Refresh();
        Assert.True(_models.Skeletons.Reload("res://late.wskl"));
        Assert.Equal(["own", "palm"], _models.SocketsOf(hero).Select(s => s.Name));
        Assert.NotNull(_models.SkeletonOf(hero));
    }

    [Fact]
    public void ASkeletonIsFoundInACookedPack()
    {
        Skeleton("person.wskl", "<Socket name=\"palm\" joint=\"Hand\" position=\"0 0.5 0\"/>");
        _ = Model("hero.gltf", "person.wskl");
        string pack = Path.Combine(_folder, "game.wpak");
        _ = GamePacker.Pack(new PackRequest { Folder = _folder, Output = pack, Cooked = true });
        using PackSource packed = PackSource.Open(pack);
        var shipped = new VirtualFileSystem();
        shipped.Mount("res://", packed);
        using var models = new ModelLibrary(shipped, new ContentLoader(shipped));
        Assert.Equal(["palm"], models.SocketsOf(models.Load("res://hero.gltf")).Select(s => s.Name));
    }
}
