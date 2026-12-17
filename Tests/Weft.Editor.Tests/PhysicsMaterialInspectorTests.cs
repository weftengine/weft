using System;
using System.IO;
using Weft.Content.Assets;
using Weft.Content.PhysicsMaterials;
using Weft.Core.Assets;
using Weft.Editor.Assets;
using Weft.Editor.Inspector;
using Xunit;

namespace Weft.Editor.Tests;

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
}
