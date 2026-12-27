using System;
using System.IO;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Tests;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Rendering.Animation;
using Xunit;
using Entity = Weft.Reflection.Entity;

namespace Weft.Rendering.Tests;

/// <summary>Where the joints and the sockets of a character are in the world.</summary>
public sealed class AnimationJointTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("weft-joints").FullName;
    private readonly VirtualFileSystem _files = new();
    private readonly ContentLoader _content;
    private readonly ModelLibrary _models;
    private readonly World _world = new();
    private readonly AnimationSystem _animation;

    public AnimationJointTests()
    {
        _files.Mount("res://", new DirectorySource(_folder, writable: true));
        _content = new ContentLoader(_files);
        _models = new ModelLibrary(_files, _content);
        _animation = new AnimationSystem(_world, _models, _files);
    }

    public void Dispose()
    {
        _animation.Dispose();
        _world.Dispose();
        _models.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private static readonly Quaternion s_quarter = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);

    // Hips at (0, 1, 0), a hand one along X from them, and an empty in the hand, turned a quarter about Z. In centimetres when there is an armature, as Mixamo writes them.
    private Entity Character(string sockets, float? armature = null)
    {
        float unit = armature is { } scale ? 1 / scale : 1;
        RigGltf file = new RigGltf(new("Hips", -1, new Vector3(0, unit, 0)), new("Hand", 0, new Vector3(unit, 0, 0)))
        {
            Mesh = true,
            Armature = armature,
            Empty = new("Grip", 1, new Vector3(0, 0, 0.25f * unit)),
        }.Clip("Swing", 1f, new RigGltf.Channel("Hips", Turn: s_quarter));
        File.WriteAllBytes(Path.Combine(_folder, "hero.gltf"), file.ToBytes());
        File.WriteAllText(Path.Combine(_folder, "hero.gltf.wimp"), $"<Import>{sockets}</Import>");
        Assert.Empty(new AssetImporter(_files).Run().Failed);
        _content.Refresh();
        Entity entity = _world.CreateEntity();
        _world.Set(entity, new ModelRenderer { Model = _models.Load("res://hero.gltf") });
        return entity;
    }

    private static void Near(Vector3 expected, Double3 actual) => Assert.True(Vector3.Distance(expected, (Vector3)actual) < 1e-4f, $"expected {expected}, was {actual}");

    private static void Near(Quaternion expected, Quaternion actual) => Assert.True(MathF.Abs(Quaternion.Dot(expected, actual)) > 0.99999f, $"expected {expected}, was {actual}");

    [Theory]
    [InlineData(null)]
    [InlineData(0.01f)]
    public void AJointIsWhereItsPoseAndItsEntityPutIt(float? armature)
    {
        Entity hero = Character("", armature);
        (Double3 at, Quaternion turn) = _animation.JointPose(hero, "Hand"); // nothing plays: the rest pose
        Near(new Vector3(1, 1, 0), at);
        Near(Quaternion.Identity, turn);

        _world.Set(hero, new Transform(new Double3(1e7, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), new Vector3(2)));
        Assert.True(_animation.Play(hero, "Swing", loop: false));
        _animation.Update(1f); // the hips have turned a quarter: the hand is above them
        (at, turn) = _animation.JointPose(hero, "Hand");
        Near(new Vector3(0, 4, 0), at - new Double3(1e7, 0, 0));
        Near(Quaternion.Concatenate(s_quarter, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2)), turn);
        Assert.True(_animation.TryGetJoint(hero, "Hand", out Trs place));
        Assert.True(Vector3.Distance(new Vector3(2), place.Scale) < 1e-4f, $"the unit of the file is not a size: {place.Scale}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.01f)]
    public void ASocketIsOnItsJointInMetresAndANodeThatIsNoJointIsTakenToOne(float? armature)
    {
        Entity hero = Character("<Socket name=\"palm\" node=\"Hand\" position=\"0 0.5 0\"/><Socket name=\"grip\" node=\"Grip\" position=\"0.5 0 0\"/><Socket name=\"over\" position=\"0 3 0\"/><Socket name=\"Hips\" node=\"Hand\"/>", armature);
        Near(new Vector3(1, 1.5f, 0), _animation.JointPose(hero, "palm").Position);
        (Double3 at, Quaternion turn) = _animation.JointPose(hero, "grip"); // half a metre along the X of the empty, which is the Y of the hand
        Near(new Vector3(1, 1.5f, 0.25f), at);
        Near(s_quarter, turn);
        Near(new Vector3(0, 3, 0), _animation.JointPose(hero, "over").Position);
        Near(new Vector3(1, 1, 0), _animation.JointPose(hero, "Hips").Position); // the socket goes before the joint

        Assert.True(_animation.Play(hero, "Swing", loop: false));
        _animation.Update(1f);
        Near(new Vector3(-0.5f, 2, 0), _animation.JointPose(hero, "palm").Position);
        Near(new Vector3(-0.5f, 2, 0.25f), _animation.JointPose(hero, "grip").Position);
        Near(new Vector3(0, 3, 0), _animation.JointPose(hero, "over").Position); // on the model, not on a joint
    }

    [Fact]
    public void WhatIsNotThereIsSaid()
    {
        Entity hero = Character("<Socket name=\"lost\" node=\"Nowhere\"/>");
        Entity stone = _world.CreateEntity();
        Assert.True(_animation.HasJoint(hero, "Hand"));
        Assert.False(_animation.HasJoint(hero, "hand"));
        Assert.False(_animation.HasJoint(hero, "lost"));
        Assert.False(_animation.HasJoint(hero, ""));
        Assert.False(_animation.HasJoint(stone, "Hand"));
        Assert.False(_animation.HasJoint(default, "Hand"));
        Assert.Contains("'Tail'", Assert.Throws<ArgumentException>(() => _animation.JointPose(hero, "Tail")).Message);
        Assert.Contains("no model", Assert.Throws<ArgumentException>(() => _animation.JointPose(stone, "Hand")).Message);
    }

    [Fact]
    public void AMatrixIsReadWhateverItsScale()
    {
        Quaternion turn = Quaternion.Normalize(new Quaternion(0.1f, 0.7f, -0.3f, 0.5f));
        foreach (Vector3 scale in new[] { Vector3.One, new Vector3(0.01f), new Vector3(2, 3, 4), new Vector3(1, 1, -1) })
        {
            JointPlace place = JointPlace.Of(Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(turn) * Matrix4x4.CreateTranslation(1, 2, 3));
            Assert.Equal(new Vector3(1, 2, 3), place.Position);
            Near(turn, place.Rotation);
            Assert.True(Vector3.Distance(scale, place.Scale) < 1e-4f * scale.Length(), $"{scale}: {place.Scale}");
        }

        foreach (Vector3 flat in new[] { Vector3.Zero, new Vector3(1, 0, 1), new Vector3(0, 1, 1), new Vector3(1, 1, 0), new Vector3(0, 0, 1) })
        {
            JointPlace place = JointPlace.Of(Matrix4x4.CreateScale(flat));
            Assert.InRange(place.Rotation.Length(), 0.999f, 1.001f);
            Assert.Equal(flat, place.Scale);
        }
    }
}
