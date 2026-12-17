using System;
using System.IO;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.PhysicsMaterials;
using Weft.Core.Assets;
using Weft.Editor.Assets;
using Weft.Editor.Inspector;
using Xunit;

namespace Weft.Editor.Tests;

[Collection("editor")]
public sealed class PhysicsMaterialInspectorTests
{
    private static ProjectRig PhysicsMaterialRig()
    {
        var rig = new ProjectRig();
        Directory.CreateDirectory(Path.Combine(rig.Root, "game", "physics"));

        AssetUid baseUid = AssetUid.New();
        var baseMat = new PhysicsMaterialAsset
        {
            Uid = baseUid,
            Friction = 0.8f,
            Restitution = 0.2f,
            Density = 2400f,
            Surface = "concrete",
        };
        rig.Project.Session.World.Files!.WriteAllText("res://physics/base.wphy", AssetTemplates.Declaration + baseMat.ToXml());

        AssetUid childUid = AssetUid.New();
        var childMat = new PhysicsMaterialAsset
        {
            Uid = childUid,
            Parent = new AssetRef("res://physics/base.wphy", baseUid),
            Friction = 0.1f,
        };
        rig.Project.Session.World.Files!.WriteAllText("res://physics/child.wphy", AssetTemplates.Declaration + childMat.ToXml());
        return rig;
    }

    [Fact]
    public void EditsPersistToDiskAndRespectParentInheritance()
    {
        using ProjectRig rig = PhysicsMaterialRig();
        var baseModel = new PhysicsMaterialInspectorModel(rig.Project, "res://physics/base.wphy");
        Assert.Null(baseModel.LoadProblem);
        Assert.Equal(0.8f, baseModel.Friction);
        Assert.Equal(0.2f, baseModel.Restitution);
        Assert.Equal(2400f, baseModel.Density);
        Assert.Equal("concrete", baseModel.Surface);

        baseModel.SetFriction(0.45f);
        baseModel.SetSurface("wet_concrete");
        Assert.Null(baseModel.SaveProblem);

        PhysicsMaterialAsset reloaded = PhysicsMaterialAsset.Load(rig.Project.Session.World.Files!, "res://physics/base.wphy");
        Assert.Equal(0.45f, reloaded.Friction);
        Assert.Equal("wet_concrete", reloaded.Surface);

        var childModel = new PhysicsMaterialInspectorModel(rig.Project, "res://physics/child.wphy");
        Assert.True(childModel.HasParent);
        Assert.True(childModel.IsFrictionOverridden);
        Assert.False(childModel.IsRestitutionOverridden);
        Assert.Equal(0.1f, childModel.Friction);
        Assert.Equal(0.2f, childModel.Restitution);
        Assert.Equal("wet_concrete", childModel.Surface);

        childModel.ResetFriction();
        Assert.False(childModel.IsFrictionOverridden);
        Assert.Equal(0.45f, childModel.Friction);

        // Self-parent cycle must be rejected without corrupting disk file
        childModel.SetParent(AssetRef.FromPath("res://physics/child.wphy"));
        Assert.NotNull(childModel.SaveProblem);
        Assert.Equal("res://physics/base.wphy", childModel.Parent.Path);
    }

    [Fact]
    public void ViewDrawsHeadingAndAppliesEditsThroughFakeUi()
    {
        using ProjectRig rig = PhysicsMaterialRig();
        var model = new PhysicsMaterialInspectorModel(rig.Project, "res://physics/base.wphy");
        var ui = new FakeInspectorUi();

        PhysicsMaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);
        Assert.Contains("Physics material", ui.Headings);

        ui.DragTo["Friction"] = [0.65];
        ui.DragTo["Restitution"] = [0.75];
        PhysicsMaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(0.65f, model.Friction);
        Assert.Equal(0.75f, model.Restitution);
    }

    private static float? FrictionOnDisk(ProjectRig rig, string path = "res://physics/base.wphy") =>
        PhysicsMaterialAsset.Load(rig.Project.Session.World.Files!, path).Friction;

    [Fact]
    public void ADragChangesTheDocumentAtOnceAndTheFileWhenItIsCommitted()
    {
        using ProjectRig rig = PhysicsMaterialRig();
        var model = new PhysicsMaterialInspectorModel(rig.Project, "res://physics/base.wphy");

        model.Preview(() => model.SetFriction(0.3f));
        model.Preview(() => model.SetFriction(0.4f));

        Assert.Equal(0.4f, model.Friction);                                  // the inspector shows it
        Assert.True(model.HasPendingEdit);
        Assert.Equal(0.8f, FrictionOnDisk(rig));                             // the file is as it was

        model.Commit();
        Assert.False(model.HasPendingEdit);
        Assert.Equal(0.4f, FrictionOnDisk(rig));

        rig.Project.Session.World.Files!.WriteAllText("res://physics/base.wphy", AssetTemplates.Declaration + new PhysicsMaterialAsset { Friction = 7f }.ToXml());
        model.Commit();                                                      // nothing pending: the file is not written again
        Assert.Equal(7f, FrictionOnDisk(rig));
    }

    [Fact]
    public void ASetterCalledOnItsOwnWritesAtOnce()
    {
        using ProjectRig rig = PhysicsMaterialRig();
        var model = new PhysicsMaterialInspectorModel(rig.Project, "res://physics/base.wphy");

        model.SetFriction(0.25f);
        model.ResetRestitution();

        Assert.False(model.HasPendingEdit);
        PhysicsMaterialAsset onDisk = PhysicsMaterialAsset.Load(rig.Project.Session.World.Files!, "res://physics/base.wphy");
        Assert.Equal(0.25f, onDisk.Friction);
        Assert.Null(onDisk.Restitution);
        Assert.Equal(2400f, onDisk.Density);                                 // what the edit did not touch is kept
        Assert.Equal("concrete", onDisk.Surface);
    }

    [Fact]
    public void ReloadingGivesUpAPendingEdit()
    {
        using ProjectRig rig = PhysicsMaterialRig();
        var model = new PhysicsMaterialInspectorModel(rig.Project, "res://physics/base.wphy");

        model.Preview(() => model.SetFriction(0.1f));
        model.Reload();

        Assert.False(model.HasPendingEdit);
        Assert.Equal(0.8f, model.Friction);
        model.Commit();
        Assert.Equal(0.8f, FrictionOnDisk(rig));
    }

    [Fact]
    public void EditsKeepTheParentAndTheOtherValuesAndClampToTheFormat()
    {
        using ProjectRig rig = PhysicsMaterialRig();
        var child = new PhysicsMaterialInspectorModel(rig.Project, "res://physics/child.wphy");
        AssetRef parent = child.Parent;

        child.SetDensity(-5f);
        child.SetFriction(1000f);
        child.SetSurface("  ice ");

        Assert.Equal(parent, child.Parent);
        Assert.Equal(0.001f, child.Density);
        Assert.Equal(PhysicsMaterialAsset.MaxFriction, child.Friction);
        Assert.Equal("ice", child.Surface);
        child.SetSurface("  ");
        Assert.False(child.IsSurfaceOverridden);
        Assert.Equal("concrete", child.Surface);                             // inherited again
    }

    [Fact]
    public void ADragThroughTheViewWritesTheFileOnTheFrameItIsLetGo()
    {
        using ProjectRig rig = PhysicsMaterialRig();
        var model = new PhysicsMaterialInspectorModel(rig.Project, "res://physics/base.wphy");
        var ui = new FakeInspectorUi();

        ui.HeldOn.Add("Friction");
        ui.DragTo["Friction"] = [0.2];
        PhysicsMaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);
        ui.DragTo["Friction"] = [0.3];
        PhysicsMaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(0.3f, model.Friction);
        Assert.Equal(0.8f, FrictionOnDisk(rig));

        ui.HeldOn.Clear();
        ui.DragTo.Clear();
        ui.ReleasedOn.Add("Friction");
        PhysicsMaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal(0.3f, FrictionOnDisk(rig));
        Assert.False(model.HasPendingEdit);
    }

    [Fact]
    public void ATypedSurfaceIsWrittenWhenTheFieldIsLeft()
    {
        using ProjectRig rig = PhysicsMaterialRig();
        var model = new PhysicsMaterialInspectorModel(rig.Project, "res://physics/base.wphy");
        var ui = new FakeInspectorUi();
        VirtualFileSystem files = rig.Project.Session.World.Files!;

        ui.HeldOn.Add("Surface");
        ui.TextTo["Surface"] = "gravel";
        PhysicsMaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal("gravel", model.Surface);
        Assert.Equal("concrete", PhysicsMaterialAsset.Load(files, "res://physics/base.wphy").Surface);

        ui.HeldOn.Clear();
        ui.TextTo.Clear();
        ui.ReleasedOn.Add("Surface");
        PhysicsMaterialInspectorView.Draw(ui, model, rig.Project.Catalog, rig.Project.Session.World.Assets);

        Assert.Equal("gravel", PhysicsMaterialAsset.Load(files, "res://physics/base.wphy").Surface);
    }

    [Fact]
    public void APhysicsMaterialIsPlainDataThatCopiesWithWith()
    {
        var material = new PhysicsMaterialAsset { Uid = AssetUid.New(), Friction = 0.5f, Surface = "wood" };

        PhysicsMaterialAsset copy = material with { Friction = 0.9f };

        Assert.Equal(material.Uid, copy.Uid);
        Assert.Equal("wood", copy.Surface);
        Assert.Equal(0.9f, copy.Friction);
        Assert.Equal(0.5f, material.Friction);
        Assert.Equal(material with { }, material);
    }

    [Fact]
    public void AModsPhysicsMaterialCannotBeEdited()
    {
        using ProjectRig rig = PhysicsMaterialRig();
        Assert.True(AssetFileModel.IsReadOnlyPath("mod://pack/surface.wphy"));
        Assert.False(new PhysicsMaterialInspectorModel(rig.Project, "res://physics/base.wphy").ReadOnly);
    }
}
