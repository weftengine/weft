using System;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Tests;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Something held in a hand, made in the editor: the joint picked from a list, or the entity dropped on the joint.</summary>
[Collection("editor")]
public sealed class AttachmentEditorTests : IDisposable
{
    private readonly InspectorRig _rig = new();
    private readonly Entity _id;
    private readonly ComponentInfo _info;
    private readonly Entity _hero;
    private readonly Entity _sword;

    public AttachmentEditorTests()
    {
        _id = _rig.World.Component<Attachment>();
        _info = TypeRegistry.GetComponent<Attachment>();
        RigGltf file = new(new("Hips", -1, Vector3.UnitY), new("Hand.R", 0, Vector3.UnitX), new("Finger", 1, new Vector3(0.25f, 0, 0)), new("Hand.L", 0, -Vector3.UnitX)) { Mesh = true };
        _rig.Write("game/hero.gltf", Encoding.UTF8.GetString(file.ToBytes()));
        _rig.Write("game/hero.gltf.wimp", "<Import><Socket name=\"palm\" node=\"Hand.R\" position=\"0 0.25 0\"/></Import>");
        Assert.Empty(new Weft.Content.Import.AssetImporter(_rig.Project.Session.World.Files!).Run().Failed);
        _hero = Make("hero", new Double3(10, 0, 0));
        _rig.World.Set(_hero, new ModelRenderer { Model = _rig.Project.Session.Models.Load("res://hero.gltf") });
        _sword = Make("sword", new Double3(3, 4, 5));
        _rig.World.Set(_sword, _rig.World.Get<Transform>(_sword) with { Scale = new Vector3(2) });
        _rig.ForgetHistory();
        _rig.Project.Update(0f);
    }

    public void Dispose() => _rig.Dispose();

    private Entity Make(string name, Double3 at)
    {
        Entity entity = _rig.World.CreateEntity(name);
        _rig.World.Set(entity, Transform.At(at));
        return entity;
    }

    private string? JointOf(Entity entity) => _rig.Project.Session.Models.Joints.NameOf(_rig.World.Get<Attachment>(entity).Joint);

    private Double3 PlaceOf(Entity entity)
    {
        _rig.Project.Update(0f);
        return _rig.World.Get<WorldTransform>(entity).Position;
    }

    private int Joint(string name) => _rig.Project.Session.Models.JointsOf(_rig.World.Get<ModelRenderer>(_hero).Model).ToList().FindIndex(j => j.Name == name);

    private DrawnWidget Draw(Entity entity)
    {
        _rig.Select([entity]);
        _rig.Ui.NextFrame();
        _rig.DrawKeeping(entity, info: _info, id: _id);
        return _rig.Ui.Single("name", "Joint");
    }

    [Fact]
    public void TheJointIsPickedFromTheTreeOfTheParentsModel()
    {
        _rig.World.Set(_sword, new Attachment());
        Assert.Equal("The model itself", Draw(_sword).Text);
        Assert.Contains(_rig.Ui.Errors, e => e.Contains("put it under a character", StringComparison.Ordinal));
        Assert.Empty(_rig.Ui.PopupListed["Joint"]);

        _rig.World.SetParent(_sword, _hero);
        _rig.World.Set(_sword, Transform.Identity);
        _ = Draw(_sword);
        Assert.Equal(["palm (socket)", "Hips", " Hand.R", "  Finger", " Hand.L"], _rig.Ui.PopupListed["Joint"]);

        _rig.Ui.AssetPickTo["Joint"] = "Hand.L";
        _rig.Draw(_sword, info: _info, id: _id);
        Assert.Equal("Hand.L", JointOf(_sword));
        Assert.Equal(new Double3(9, 1, 0), PlaceOf(_sword)); // at once, while editing
        DrawnWidget field = Draw(_sword);
        Assert.Equal(("Hand.L", false), (field.Text, field.Asset!.Value.Broken));
        Assert.Equal("Hand.L", _rig.Project.Session.Models.Joints.NameOf(_rig.World.Get<Attachment>(_sword).Joint));

        _rig.Project.History.Undo();
        Assert.Equal(0u, _rig.World.Get<Attachment>(_sword).Joint);
        Assert.Equal(new Double3(10, 0, 0), PlaceOf(_sword));

        _rig.World.Set(_sword, new Attachment { Joint = _rig.Project.Session.Models.Joints.IdOf("Tail") });
        field = Draw(_sword);
        Assert.True(field.Asset!.Value.Broken);
        Assert.Contains("no joint and no socket named Tail", field.Asset.Value.Detail, StringComparison.Ordinal);
        _rig.Ui.AssetClear.Add("Joint");
        _rig.Draw(_sword, info: _info, id: _id);
        Assert.Equal(0u, _rig.World.Get<Attachment>(_sword).Joint);
    }

    [Fact]
    public void WhatIsDroppedNearAHandHangsFromItInOneStep()
    {
        // From in front, at the end of the arm: a little nearer to the socket than to the joints beside it.
        var ray = new PickRay(new Double3(11, 1.2, 5), -Vector3.UnitZ);
        JointDropPlan plan = JointDrop.Plan(_rig.Project, [_sword], ray);
        Assert.Equal((_hero, Joint("palm"), "sword > palm of hero", false), (plan.Character, plan.Joint, plan.Hint, plan.Refused));

        plan = JointDrop.Plan(_rig.Project, [_sword], new PickRay(new Double3(10.1, 0.5, 5), -Vector3.UnitZ)); // over the mesh: its nearest joint, however far
        Assert.Equal((_hero, Joint("Hips")), (plan.Character, plan.Joint));

        Assert.True(_rig.Project.Attach([_sword], _hero, Joint("palm"), out string? refusal), refusal);
        Assert.Equal(_hero, _rig.World.GetParent(_sword));
        Assert.Equal("palm", JointOf(_sword));
        Assert.Equal(new Vector3(2), _rig.World.Get<Transform>(_sword).Scale); // as big as it was
        Assert.Equal(new Double3(11, 1.25, 0), PlaceOf(_sword));
        Assert.Equal([_sword], _rig.Project.Selected.Items);
        Assert.Equal(["Attach sword to palm"], _rig.Project.History.Steps);

        // Again on another joint: it is there already, and only the joint changes.
        Assert.True(_rig.Project.Attach([_sword], _hero, Joint("Finger"), out refusal), refusal);
        Assert.Equal(new Double3(11.25, 1, 0), PlaceOf(_sword));
        Assert.False(_rig.Project.Attach([_sword], _hero, Joint("Finger"), out refusal));

        _rig.Project.History.Undo();
        _rig.Project.History.Undo();
        Assert.True(_rig.World.GetParent(_sword).IsNull);
        Assert.False(_rig.World.Has<Attachment>(_sword));
        Assert.Equal(new Double3(3, 4, 5), PlaceOf(_sword));
        _rig.Project.History.Redo();
        Assert.Equal(new Double3(11, 1.25, 0), PlaceOf(_sword));
    }

    [Fact]
    public void ADropThatCannotBeSaysWhy()
    {
        JointDropPlan nothing = JointDrop.Plan(_rig.Project, [_sword], new PickRay(new Double3(100, 1, 5), -Vector3.UnitZ));
        Assert.True(nothing.Refused);
        Assert.Contains("on a character", nothing.Hint, StringComparison.Ordinal);
        Assert.True(JointDrop.Plan(_rig.Project, [_hero], new PickRay(new Double3(11, 1, 5), -Vector3.UnitZ)).Refused); // not on itself
        Assert.False(_rig.Project.Attach([_sword], _sword, 0, out _));
        Assert.False(_rig.Project.Attach([_sword], _hero, 99, out _));
        Assert.False(_rig.Project.Attach([_hero], _hero, 0, out _));
    }

    [Fact]
    public void AHeldThingMovedToAnotherCharacterIsHeldTheSame()
    {
        Assert.True(_rig.Project.Attach([_sword], _hero, Joint("Hand.R"), out _));
        Entity other = Make("other", new Double3(0, 0, 20));
        _rig.World.Set(other, _rig.World.Get<ModelRenderer>(_hero));
        Assert.True(_rig.Project.Move([_sword], other, default, out string? refusal), refusal);
        Assert.Equal(new Double3(1, 1, 20), PlaceOf(_sword));

        Assert.True(_rig.Project.Move([_sword], default, default, out refusal), refusal); // and put down, it stays where it was
        Assert.Equal(new Double3(1, 1, 20), PlaceOf(_sword));
    }

    [Fact]
    public void TheSkeletonIsShownForWhatHangsFromIt()
    {
        var debug = new DebugDraw();
        ModelLibrary models = _rig.Project.Session.Models;
        Assert.False(SkeletonGizmos.DrawAttached(debug, _rig.World, models, null, _sword));
        Assert.True(debug.IsEmpty);
        Assert.True(_rig.Project.Attach([_sword], _hero, Joint("palm"), out _));
        Assert.True(SkeletonGizmos.DrawAttached(debug, _rig.World, models, null, _sword));
        Assert.Contains(debug.Lines.ToArray(), l => l.From == new Double3(10, 1, 0) && l.To == new Double3(11, 1, 0) && l.Color == SkeletonGizmos.BoneColor);
        Assert.Contains(debug.Lines.ToArray(), l => l.To == new Double3(11, 1.25, 0) && l.Color == SkeletonGizmos.SocketColor);
        Assert.Contains(debug.Lines.ToArray(), l => l.Color == SkeletonGizmos.MarkColor);
    }

    [Fact]
    public void AGoalNamesAJointOfTheCharacterAboveIt()
    {
        ModelLibrary models = _rig.Project.Session.Models;
        ComponentInfo info = TypeRegistry.GetComponent<IkGoal>();
        Entity id = _rig.World.Component<IkGoal>();
        Entity grip = Make("grip", new Double3(0, 0, 1));
        _rig.World.Set(grip, new IkGoal());
        DrawnWidget Show()
        {
            _rig.Select([grip]);
            _rig.Ui.NextFrame();
            _rig.DrawKeeping(grip, info: info, id: id);
            return _rig.Ui.Single("name", "Joint");
        }

        Assert.Equal("Pick what reaches", Show().Text);
        Assert.Contains(_rig.Ui.Errors, e => e.Contains("put it under a character", StringComparison.Ordinal));
        var debug = new DebugDraw();
        Assert.False(SkeletonGizmos.DrawGoal(debug, _rig.World, models, null, grip));

        // Below a sword that the character holds, and that is no character itself.
        _rig.World.SetParent(_sword, _hero);
        _rig.World.Set(_sword, Transform.Identity);
        _rig.World.SetParent(grip, _sword);
        _ = Show();
        Assert.Empty(_rig.Ui.Errors);
        Assert.Equal(["palm (socket)", "Hips", " Hand.R", "  Finger", " Hand.L"], _rig.Ui.PopupListed["Joint"]);
        _rig.Ui.AssetPickTo["Joint"] = "Hand.L";
        _rig.Draw(grip, info: info, id: id);
        Assert.Equal("Hand.L", models.Joints.NameOf(_rig.World.Get<IkGoal>(grip).Joint));
        Assert.False(Show().Asset!.Value.Broken);

        _ = PlaceOf(grip);
        Assert.True(SkeletonGizmos.DrawGoal(debug, _rig.World, models, null, grip));
        Assert.Contains(debug.Lines.ToArray(), l => l.From == new Double3(9, 1, 0) && l.To == PlaceOf(grip) && l.Color == SkeletonGizmos.GoalColor);

        _rig.World.Set(grip, new IkGoal { Joint = models.Joints.IdOf("Tail") });
        DrawnWidget field = Show();
        Assert.True(field.Asset!.Value.Broken);
        Assert.Contains("named Tail: nothing reaches for it", field.Asset.Value.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void TheGroundOfFeetIsAListOfLayers()
    {
        _rig.World.Set(_hero, new FootIk());
        _rig.Select([_hero]);
        _rig.Ui.NextFrame();
        _rig.DrawKeeping(_hero, info: TypeRegistry.GetComponent<FootIk>(), id: _rig.World.Component<FootIk>());
        Assert.Equal("Layers: all layers", _rig.Ui.Single("node", "Layers").Text);
        _rig.Ui.NextFrame();
        _rig.Ui.ToggleTo["Layer 3"] = false;
        _rig.Draw(_hero, info: TypeRegistry.GetComponent<FootIk>(), id: _rig.World.Component<FootIk>());
        Assert.Equal(((1u << 14) - 1) & ~(1u << 3), _rig.World.Get<FootIk>(_hero).Layers);
    }

    [Fact]
    public void ALookNamesAJointOfItsOwnModelAndShowsItsTarget()
    {
        ModelLibrary models = _rig.Project.Session.Models;
        ComponentInfo info = TypeRegistry.GetComponent<LookAt>();
        Entity id = _rig.World.Component<LookAt>();
        _rig.World.Set(_hero, new LookAt { Target = _sword });
        _rig.Select([_hero]);
        _rig.Ui.NextFrame();
        _rig.DrawKeeping(_hero, info: info, id: id);
        Assert.Equal("The head of a person", _rig.Ui.Single("name", "Joint").Text);
        Assert.Contains("palm (socket)", _rig.Ui.PopupListed["Joint"]);

        var debug = new DebugDraw();
        Assert.False(SkeletonGizmos.DrawLook(debug, _rig.World, models, null, _hero)); // this one has no head
        _rig.World.Set(_hero, new LookAt { Target = _sword, Joint = models.Joints.IdOf("Hand.R") });
        Assert.True(SkeletonGizmos.DrawLook(debug, _rig.World, models, null, _hero));
        Assert.Contains(debug.Lines.ToArray(), l => l.From == new Double3(11, 1, 0) && l.To == new Double3(3, 4, 5) && l.Color == SkeletonGizmos.GoalColor);
        Assert.False(SkeletonGizmos.DrawLook(debug, _rig.World, models, null, _sword));
    }
}
