using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Import;
using Weft.Editor.Assets;
using Weft.Editor.Skeletons;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The skeleton that is edited in its window: every edit is in the file and can be taken back, and what the format does not allow is refused with the reason.</summary>
[Collection("editor")]
public sealed class SkeletonEditorModelTests : IDisposable
{
    private const string Path = "res://body.wskl";
    private const string Person = """
        <Skeleton version="1" uid="uid://0123456789abc">
          <Joint name="Hips" role="Hips" position="0 1 0"/>
          <Joint name="Spine" parent="Hips" position="0 0.5 0"/>
          <Joint name="Hand" parent="Spine" position="0.5 0 0" rotation="0 0 0.70710677 0.70710677"/>
          <Joint name="Leg" parent="Hips" position="0 -0.5 0"/>
          <Socket name="grip" joint="Hand" position="0.1 0 0"/>
          <Mask name="Top"><Part joint="Spine"/></Mask>
        </Skeleton>
        """;

    private readonly ProjectRig _rig = new();
    private readonly SkeletonEditorModel _model;

    public SkeletonEditorModelTests()
    {
        _rig.Write("game/body.wskl", Person);
        _rig.Project.Session.World.Assets!.Refresh();
        _model = new SkeletonEditorModel(_rig.Project, Path);
        Assert.Null(_model.LoadProblem);
    }

    public void Dispose() => _rig.Dispose();

    private SkeletonAsset File => SkeletonAsset.Load(_rig.Project.Session.World.Files!, Path);

    [Fact]
    public void ASocketIsMadeOnTheSelectedJointChangedAndTakenOutAndEachIsAStepOfUndo()
    {
        _model.SelectJoint(1);
        Assert.True(_model.AddSocket());
        Assert.Equal(("Socket", "Spine"), (_model.Socket!.Name, _model.Socket.Node));
        Assert.Equal(1, _model.Joint);
        Assert.Equal(["grip", "Socket"], File.Sockets.Select(s => s.Name));

        Assert.True(_model.SetSocket(_model.Socket with { Name = "back", Position = Vector3.UnitZ }));
        Assert.Equal("back", _model.Socket!.Name);                     // still selected under its new name
        Assert.Equal(Vector3.UnitZ, File.Sockets[1].Position);
        Assert.True(_model.SetSocket(_model.Socket with { Node = "" }));
        Assert.Equal(-1, _model.Joint);                                // on the model itself

        Assert.True(_model.RemoveSocket());
        Assert.Null(_model.Socket);
        Assert.Single(File.Sockets);

        for (int step = 0; step < 4; step++)
        {
            Assert.True(_rig.Project.Undo());
        }

        _model.Update();
        Assert.Equal("grip", Assert.Single(_model.Skeleton!.Sockets).Name);
    }

    [Fact]
    public void ANameThatIsTakenOrEmptyIsRefusedAndTheFileStaysAsItWas()
    {
        string before = System.IO.File.ReadAllText(System.IO.Path.Combine(_rig.Root, "game", "body.wskl"));
        _model.SelectSocket("grip");
        Assert.False(_model.SetSocket(_model.Socket! with { Name = " " }));
        Assert.Contains("has to have a name", _model.SaveProblem, StringComparison.Ordinal);
        Assert.False(_model.SetSocket(_model.Socket! with { Name = "grip " }));
        Assert.Contains("space", _model.SaveProblem, StringComparison.Ordinal);
        Assert.False(_model.SetSocket(_model.Socket! with { Position = new Vector3(float.NaN, 0f, 0f) }));
        Assert.NotNull(_model.SaveProblem);
        Assert.Equal(before, System.IO.File.ReadAllText(System.IO.Path.Combine(_rig.Root, "game", "body.wskl")));

        Assert.True(_model.AddSocket());
        Assert.Null(_model.SaveProblem);
        Assert.False(_model.SetSocket(_model.Socket! with { Name = "grip" }));
        Assert.Contains("'grip' already", _model.SaveProblem, StringComparison.Ordinal);

        _model.SelectMask("Top");
        Assert.True(_model.AddMask());
        Assert.Equal("Mask", _model.Mask!.Name);
        Assert.False(_model.RenameMask("Top"));
        Assert.True(_model.RenameMask("Legs"));
        Assert.Equal(["Top", "Legs"], File.Masks.Select(m => m.Name));
        Assert.True(_model.RemoveMask());
        Assert.Null(_model.Weights);
    }

    [Fact]
    public void AMaskTakesAJointWithWhatHangsFromItOrAlone()
    {
        Assert.Null(_model.Weights);
        _model.SelectMask("Top");
        Assert.Equal([0f, 1f, 1f, 0f], _model.Weights!);
        Assert.True(_model.SetWeight(2, 0.25f, below: true));
        Assert.Equal([0f, 1f, 0.25f, 0f], _model.Weights!);
        Assert.True(_model.SetWeight(0, 1f, below: false));
        Assert.Equal([1f, 1f, 0.25f, 0f], _model.Weights!);
        Assert.True(_model.SetWeight(0, 0f, below: true));
        Assert.Equal([0f, 0f, 0f, 0f], File.WeightsOf(File.Masks[0]));
    }

    [Fact]
    public void ADragIsWrittenOnceWhenItEnds()
    {
        _model.SelectSocket("grip");
        for (int i = 1; i <= 3; i++)
        {
            float x = i;
            _model.Preview(() => _model.SetSocket(_model.Socket! with { Position = new Vector3(x, 0f, 0f) }));
        }

        Assert.Equal(3f, _model.Socket!.Position.X);
        Assert.Equal(0.1f, File.Sockets[0].Position.X);
        _model.Commit();
        Assert.Equal(3f, File.Sockets[0].Position.X);
        Assert.True(_rig.Project.Undo());
        Assert.Equal(0.1f, File.Sockets[0].Position.X);
    }

    [Fact]
    public void WhatAJointIsInAPersonIsSaidFoundAndCleared()
    {
        _model.SelectJoint(1);
        Assert.True(_model.SetRole(HumanoidRole.Hips));                // no two joints are the hips
        Assert.Equal([null, HumanoidRole.Hips, null, null], File.Joints.Select(j => j.Role));
        Assert.True(_model.ClearRoles());
        Assert.All(File.Joints, joint => Assert.Null(joint.Role));

        _rig.Write("game/odd.wskl", "<Skeleton version=\"1\"><Joint name=\"q1\"/><Joint name=\"q2\" parent=\"q1\"/></Skeleton>");
        var odd = new SkeletonEditorModel(_rig.Project, "res://odd.wskl");
        Assert.False(odd.GuessRoles());
        Assert.NotNull(odd.SaveProblem);
    }

    [Fact]
    public void TheJointsOfAModelThatChangedAreTakenAndTheRestStays()
    {
        static SkeletonJoint Joint(string name, int parent, Vector3 at) => new(name, parent, Matrix4x4.Identity, at, Quaternion.Identity, Vector3.One);
        Assert.True(_model.TakeJoints(new SkinData("rig", [Joint("Hips", -1, Vector3.UnitY * 2f), Joint("Spine", 0, Vector3.UnitY), Joint("Hand", 1, Vector3.UnitX), Joint("Finger", 2, Vector3.UnitX)])));
        Assert.Equal(["Hips", "Spine", "Hand", "Finger"], File.Joints.Select(j => j.Name));
        Assert.Equal((2f, HumanoidRole.Hips), (File.Joints[0].Position.Y, File.Joints[0].Role));
        Assert.Equal("Hand", File.Sockets.Single().Node);
        Assert.Equal([0f, 1f, 1f, 1f], File.WeightsOf(File.Masks[0]));

        Assert.False(_model.TakeJoints(new SkinData("none", [])));
        Assert.NotNull(_model.SaveProblem);
    }

    [Fact]
    public void TheFileOfAPackageIsSeenAndNotEdited()
    {
        _rig.Write("game/packages/scene/body.wskl", Person);
        var model = new SkeletonEditorModel(_rig.Project, "mod://scene/body.wskl");
        Assert.True(model.ReadOnly);
        model.SelectJoint(0);
        Assert.False(model.AddSocket());
        Assert.False(model.SetRole(null));
    }

    [Fact]
    public void AJointIsWhereTheBodyHasItAndElseWhereTheReferencePosePutsIt()
    {
        SkeletonAsset skeleton = _model.Skeleton!;
        JointPlace[] rest = SkeletonEditorModel.PlacesOf(skeleton, null, []);
        Assert.Equal(new Vector3(0.5f, 1.5f, 0f), rest[2].Position);
        Vector3 grip = SkeletonEditorModel.PlaceOf(skeleton, rest, skeleton.Sockets[0]).Position;
        Assert.True(Vector3.Distance(new Vector3(0.5f, 1.6f, 0f), grip) < 1e-5f, $"the hand is turned a quarter, so its X goes up, not {grip}");

        // A body whose spine leans, and that has no hand: the hand goes with the spine.
        var skin = new SkinData("rig", [new SkeletonJoint("Spine", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One)]);
        JointPlace[] posed = SkeletonEditorModel.PlacesOf(skeleton, skin, [Matrix4x4.CreateScale(2f) * Matrix4x4.CreateTranslation(3f, 0f, 0f)]);
        Assert.Equal(new Vector3(0f, 1f, 0f), posed[0].Position);
        Assert.Equal(new Vector3(3f, 0f, 0f), posed[1].Position);
        Assert.Equal(new Vector3(3.5f, 0f, 0f), posed[2].Position);
    }

    // ---- What is drawn beside the picture ----------------------------------------------------------------------------------------------

    [Fact]
    public void TheInspectorEditsWhatIsSelected()
    {
        var view = new SkeletonInspectorView();
        var ui = new FakeInspectorUi();
        _model.SelectJoint(3);
        view.Draw(ui, _model, [], null);
        Assert.Equal(["Joint", "Constraints", "Swing", "Colliders", "Masks", "Person"], ui.Headings);
        Assert.Contains("Hangs from Hips", ui.Texts);
        Assert.Contains(ui.Texts, text => text.StartsWith("Not a person's yet", StringComparison.Ordinal));

        ui.NextFrame();
        ui.PickIndex["In a person"] = (int)HumanoidRole.LeftUpperLeg + 1;
        ui.PickIndex["Shown"] = 1;
        view.Draw(ui, _model, [], null);
        Assert.Equal(HumanoidRole.LeftUpperLeg, File.Joints[3].Role);
        Assert.Equal("Top", _model.Mask!.Name);

        // A weight that is dragged is written when the button is let go, for the joint alone when that is what the box says.
        _model.SelectJoint(1);
        ui.NextFrame();
        ui.ToggleTo["With children"] = false;
        view.Draw(ui, _model, [], null);
        ui.NextFrame();
        ui.DragTo["Weight"] = [0.5];
        _ = ui.HeldOn.Add("Weight");
        view.Draw(ui, _model, [], null);
        Assert.Equal([0f, 0.5f, 1f, 0f], _model.Weights!);
        Assert.Equal([0f, 1f, 1f, 0f], File.WeightsOf(File.Masks[0]));
        ui.NextFrame();
        _ = ui.ReleasedOn.Add("Weight");
        view.Draw(ui, _model, [], null);
        Assert.Equal([0f, 0.5f, 1f, 0f], File.WeightsOf(File.Masks[0]));
    }

    [Fact]
    public void TheNameOfASocketIsGivenWhenItIsTypedToItsEnd()
    {
        var view = new SkeletonInspectorView();
        var ui = new FakeInspectorUi();
        _model.SelectSocket("grip");
        ui.TextTo["Name"] = "gr";
        _ = ui.HeldOn.Add("Name");
        view.Draw(ui, _model, [], null);
        Assert.Equal("grip", File.Sockets[0].Name);
        Assert.Equal("grip", ui.Single("text", "Name").Text);

        ui.NextFrame();
        _ = ui.HeldOn.Add("Name");
        view.Draw(ui, _model, [], null);
        Assert.Equal("gr", ui.Single("text", "Name").Text);

        ui.NextFrame();
        ui.TextTo["Name"] = "grasp";
        _ = ui.ReleasedOn.Add("Name");
        view.Draw(ui, _model, [], null);
        Assert.Equal("grasp", File.Sockets[0].Name);
        Assert.Equal("grasp", _model.Socket!.Name);

        ui.NextFrame();
        ui.AssetPickTo["Joint"] = "Leg";
        view.Draw(ui, _model, [new ImportSocket("grasp", "Hand", Vector3.Zero, Quaternion.Identity)], "hero.glb");
        Assert.Equal("Leg", File.Sockets[0].Node);
        Assert.Equal(["Hips (Hips)", " Spine", "  Hand", " Leg"], ui.PopupListed["Joint"]);
        Assert.Contains(ui.Errors, error => error.StartsWith("hero.glb has a socket 'grasp' of its own", StringComparison.Ordinal));

        ui.NextFrame();
        _ = ui.Pressed.Add("socket/Remove the socket");
        view.Draw(ui, _model, [], null);
        Assert.Empty(File.Sockets);
    }

    [Fact]
    public void AJointIsMadeToGoByAnotherOneInItsSection()
    {
        var view = new SkeletonInspectorView();
        _model.SelectJoint(-1);
        Assert.DoesNotContain("Constraints", Draw(_ => { }).Headings);

        _model.SelectJoint(1); // the spine
        FakeInspectorUi ui = Draw(ui => ui.AssetPickTo["Go by"] = "Leg");
        Assert.Equal(["Hips (Hips)", " Leg"], ui.PopupListed["Go by"]); // not itself, nor the hand that hangs from it
        Assert.Equal([new SkeletonConstraint("Spine", SkeletonConstraintKind.Follow, "Leg")], File.Constraints);

        ui = Draw(ui => ui.PickIndex["Does"] = 0);
        Assert.Equal(["Twist", "Follow", "Follow rotation", "Follow position", "Aim"], ui.Drawn.Single(w => w.Label == "Does").Items!);
        _ = Draw(ui => ui.DragTo["Share"] = [-0.75]);
        _ = Draw(ui => ui.AssetPickTo["Source"] = "Hips");
        Assert.Equal([new SkeletonConstraint("Spine", SkeletonConstraintKind.Twist, "Hips", -0.75f)], File.Constraints);
        _ = Draw(ui => ui.PickIndex["Does"] = 4);
        Assert.Equal([new SkeletonConstraint("Spine", SkeletonConstraintKind.Aim, "Hips", 0f)], File.Constraints); // which has no other way round

        _model.SelectJoint(3);
        Assert.True(_model.AddConstraint("Hand"));
        Assert.False(_model.AddConstraint("Leg"));
        Assert.Contains("constrained to itself", _model.SaveProblem, StringComparison.Ordinal);
        Assert.Equal(2, File.Constraints.Count);
        ui = Draw(ui => ui.Pressed.Add("constraint 1/Remove the constraint"));
        Assert.Single(ui.Drawn, w => w.Label == "Source"); // those of this joint alone
        Assert.Equal("Spine", File.Constraints.Single().Joint);
        for (int step = 0; step < 7; step++)
        {
            Assert.True(_rig.Project.Undo());
        }

        Assert.Empty(File.Constraints);

        FakeInspectorUi Draw(Action<FakeInspectorUi> does)
        {
            var ui = new FakeInspectorUi();
            does(ui);
            view.Draw(ui, _model, [], null);
            return ui;
        }
    }

    [Fact]
    public void AJointIsMadeToSwingInItsSection()
    {
        var view = new SkeletonInspectorView();
        _model.SelectJoint(1); // the spine, with the hand on it
        _ = Draw(ui => ui.Pressed.Add("Have it swing"));
        Assert.Equal([new SkeletonSpring("Spine")], File.Springs);
        foreach ((string field, double[] to) in new (string, double[])[] { ("Frequency", [2]), ("Damping", [0.5]), ("Gravity", [0.25]), ("Limit", [40]), ("Thickness", [0.05]), ("Tip", [0, 0.1, 0]) })
        {
            _ = Draw(ui => ui.DragTo[field] = to);
        }

        var spring = new SkeletonSpring("Spine", 2f, 0.5f, 0.25f, 0.05f, 40f, new Vector3(0f, 0.1f, 0f));
        Assert.Equal([spring], File.Springs);
        Assert.False(view.Shake);
        _ = Draw(ui => ui.Pressed.Add("spring/Shake"));
        Assert.True(view.Shake);

        _model.SelectJoint(2);
        FakeInspectorUi ui = Draw(ui => ui.Pressed.Add("Swing another way from here"));
        Assert.Contains("Swings with Spine.", ui.Texts);
        Assert.False(view.Shake);
        Assert.Equal([spring, spring with { Joint = "Hand", Tip = Vector3.Zero }], File.Springs);
        _ = Draw(ui => ui.Pressed.Add("spring/Stop swinging"));
        Assert.Equal([spring], File.Springs);

        FakeInspectorUi Draw(Action<FakeInspectorUi> does)
        {
            var ui = new FakeInspectorUi();
            does(ui);
            view.Draw(ui, _model, [], null);
            return ui;
        }
    }

    [Fact]
    public void WhatStopsTheSpringsIsPutOnAJoint()
    {
        var view = new SkeletonInspectorView();
        _model.SelectJoint(0); // the hips
        _ = Draw(ui => ui.Pressed.Add("Add a collider"));
        SkeletonCollider made = Assert.Single(File.Colliders);
        Assert.Equal(("Hips", Vector3.Zero, null), (made.Joint, made.Position, made.End));
        Assert.True(made.Radius > 0f);
        _ = Draw(ui => ui.DragTo["Radius"] = [0.2]);
        _ = Draw(ui => ui.DragTo["Position"] = [0.1, 0, 0]);
        _ = Draw(ui => ui.ToggleTo["Capsule"] = true);
        Assert.Equal([new SkeletonCollider("Hips", 0.2f, new Vector3(0.1f, 0f, 0f), File.Joints[1].Position)], File.Colliders); // to the joint after it
        _ = Draw(ui => ui.DragTo["End"] = [0, 0.3, 0]);
        Assert.Equal(new Vector3(0f, 0.3f, 0f), File.Colliders[0].End);
        _ = Draw(ui => ui.ToggleTo["Capsule"] = false);
        Assert.Null(File.Colliders[0].End);

        Assert.Empty(Draw(_ => { }).Errors);
        Assert.True(_model.AddSpring());
        Assert.Contains(Draw(_ => { }).Errors, text => text.Contains("stop nothing", StringComparison.Ordinal));
        _ = Draw(ui => ui.Pressed.Add("collider 0/Remove the collider"));
        Assert.Empty(File.Colliders);

        FakeInspectorUi Draw(Action<FakeInspectorUi> does)
        {
            var ui = new FakeInspectorUi();
            does(ui);
            view.Draw(ui, _model, [], null);
            return ui;
        }
    }

    [Fact]
    public void ATwistJointBeginsWithHalfOfTheTurn()
    {
        _rig.Write("game/arm.wskl", "<Skeleton version=\"1\"><Joint name=\"Arm\"/><Joint name=\"Hand\" parent=\"Arm\"/><Joint name=\"ArmTwist\" parent=\"Arm\"/></Skeleton>");
        _rig.Project.Session.World.Assets!.Refresh();
        var model = new SkeletonEditorModel(_rig.Project, "res://arm.wskl");
        model.SelectJoint(2);
        Assert.True(model.AddConstraint("Hand") && model.AddConstraint("Arm"));
        Assert.Equal([new("ArmTwist", SkeletonConstraintKind.Twist, "Hand", 0.5f), new SkeletonConstraint("ArmTwist", SkeletonConstraintKind.Twist, "Arm", -0.5f)], model.Skeleton!.Constraints);
    }
}
