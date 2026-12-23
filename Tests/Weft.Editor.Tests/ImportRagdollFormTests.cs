using System;
using System.IO;
using System.Text;
using Weft.Editor.Assets;
using Weft.Editor.Inspector;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using CgltfApi = Weft.Native.Cgltf.Cgltf;
using KtxApi = Weft.Native.Ktx.Ktx;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;

namespace Weft.Editor.Tests;

/// <summary>The ragdoll of a model in its import settings: the form (whether, the mass, the scale of the radii, the joints), the text it writes into the <c>.wimp</c>, and what it keeps of the file.</summary>
[Collection("editor")]
public sealed class ImportRagdollFormTests
{
    public ImportRagdollFormTests()
    {
        NativeRequirements.Require(typeof(CgltfApi).Assembly, "cgltf");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(MeshoptApi).Assembly, "meshoptimizer");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
    }

    private static string Physical(ProjectRig rig, string name) => Path.Combine(rig.Root, "game", name);

    private static ProjectRig CarRig(string? sidecar = null)
    {
        var rig = new ProjectRig();
        File.WriteAllBytes(Physical(rig, "car.glb"), TestAssets.Glb());
        ImportedProject.Mark(rig.Project);
        if (sidecar is not null)
        {
            File.WriteAllBytes(Physical(rig, "car.glb.wimp"), new UTF8Encoding(false).GetBytes(sidecar));
        }

        return rig;
    }

    [Fact]
    public void OnlyAModelHasARagdollFormAndItStartsWithoutOne()
    {
        using ProjectRig rig = CarRig();
        File.WriteAllBytes(Physical(rig, "shade.png"), TestAssets.Png(40));
        Assert.Null(new ImportSettingsModel(rig.Project, "res://shade.png").Ragdoll);

        var model = new ImportSettingsModel(rig.Project, "res://car.glb");
        Assert.NotNull(model.Ragdoll);
        Assert.False(model.Ragdoll!.Enabled);
        Assert.False(model.Dirty);
        Assert.True(model.IsValid);
        Assert.Null(model.Ragdoll.ElementText());
    }

    [Fact]
    public void TheFormHasAToggleAndOnlyWhenOnTheMassTheRadiusScaleAndTheBones()
    {
        using ProjectRig rig = CarRig();
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");
        var ui = new FakeInspectorUi();
        ImportSettingsView.DrawForm(ui, model);

        Assert.Contains("Ragdoll", ui.Headings);
        Assert.Contains(ui.Drawn, w => w.Label == "Make a ragdoll");
        Assert.DoesNotContain(ui.Drawn, w => w.Label is "Mass" or "Radius scale" or "Bones");

        ui.NextFrame();
        ui.ToggleTo["Make a ragdoll"] = true;
        ImportSettingsView.DrawForm(ui, model);
        Assert.True(model.Ragdoll!.Enabled);
        Assert.True(model.Dirty);

        ui.NextFrame();
        ImportSettingsView.DrawForm(ui, model);
        DrawnWidget mass = ui.Single("drag", "Mass");
        Assert.Equal((0d, 100000d, 70d), (mass.Min, mass.Max, mass.Numbers[0]));
        DrawnWidget scale = ui.Single("drag", "Radius scale");
        Assert.Equal((0.01d, 10d, 1d), (scale.Min, scale.Max, scale.Numbers[0]));
        Assert.Contains(ui.Drawn, w => w.Label == "Bones");

        ui.NextFrame();
        ui.DragTo["Mass"] = [55.5];
        ui.DragTo["Radius scale"] = [0.8];
        ui.TextTo["Bones"] = "Hips Spine Head";
        ImportSettingsView.DrawForm(ui, model);
        Assert.Equal((55.5f, 0.8f, "Hips Spine Head"), (model.Ragdoll.Mass, model.Ragdoll.RadiusScale, model.Ragdoll.Bones));
        Assert.Contains("<Ragdoll bones=\"Hips Spine Head\" mass=\"55.5\" radiusScale=\"0.8\"/>", model.Candidate(), StringComparison.Ordinal);

        ui.NextFrame();
        ui.Pressed.Add("ragdoll/Reset");
        ImportSettingsView.DrawForm(ui, model);
        Assert.False(model.Ragdoll.Enabled);
        Assert.False(model.Dirty);
    }

    [Fact]
    public void TheElementIsWrittenWithOnlyWhatDiffersFromTheDefaultsAndOffTakesItOut()
    {
        using ProjectRig rig = CarRig("<Import/>\n");
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");

        Assert.True(model.SetRagdollEnabled(true));
        Assert.Equal("<Import>\n  <Ragdoll/>\n</Import>\n", model.Candidate());

        Assert.True(model.SetRagdollNumber("mass", 90));
        Assert.Equal("<Import>\n  <Ragdoll mass=\"90\"/>\n</Import>\n", model.Candidate());

        Assert.True(model.SetRagdollNumber("mass", 70));
        Assert.True(model.SetRagdollBones("Hips, Spine  Head"));
        Assert.Equal("<Import>\n  <Ragdoll bones=\"Hips Spine Head\"/>\n</Import>\n", model.Candidate());

        Assert.True(model.SetRagdollEnabled(false));
        Assert.False(model.Dirty);
        Assert.Equal("<Import/>\n", model.Candidate());
        Assert.False(model.SetRagdollNumber("height", 1));
    }

    [Fact]
    public void ANumberOutOfItsRangeOrABoneNamedTwiceIsAProblemThatStopsApplying()
    {
        using ProjectRig rig = CarRig();
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");
        Assert.True(model.SetRagdollEnabled(true));

        Assert.True(model.SetRagdollNumber("mass", 0));
        Assert.False(model.IsValid);
        Assert.Contains("mass is 0", model.Ragdoll!.Problem, StringComparison.Ordinal);
        Assert.NotNull(model.CannotApply);

        Assert.True(model.SetRagdollNumber("mass", 70));
        Assert.True(model.SetRagdollNumber("radiusScale", 11));
        Assert.Contains("radiusScale is 11", model.Ragdoll.Problem, StringComparison.Ordinal);

        Assert.True(model.SetRagdollNumber("radiusScale", 1));
        Assert.True(model.SetRagdollBones("Hips Spine Hips"));
        Assert.Contains("twice", model.Ragdoll.Problem, StringComparison.Ordinal);

        Assert.True(model.SetRagdollBones("Hips Spine"));
        Assert.True(model.IsValid);
    }

    [Fact]
    public void AnExistingElementKeepsItsBoneOverridesAndEveryOtherByteOfTheFile()
    {
        string original = "<?xml version=\"1.0\"?>\r\n<!-- by hand -->\r\n<Import uid=\"" + Weft.Core.Assets.AssetUid.New() + "\">\r\n  <Ragdoll mass=\"60\"><Bone name=\"Hand.L\" radius=\"0.04\" swing1=\"30\"/></Ragdoll>\r\n  <Lod screenSize=\"0.5\" reduction=\"0.5\"/>\r\n</Import>\r\n";
        using ProjectRig rig = CarRig(original);
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");

        Assert.True(model.Ragdoll!.Enabled);
        Assert.Equal(1, model.Ragdoll.OverrideCount);
        Assert.False(model.Dirty);

        Assert.True(model.SetRagdollNumber("mass", 80));
        Assert.Equal(original.Replace("mass=\"60\"", "mass=\"80\"", StringComparison.Ordinal), model.Candidate());

        Assert.True(model.SetRagdollNumber("mass", 60));
        Assert.False(model.Dirty);
        Assert.Equal(original, model.Candidate());

        Assert.True(model.ResetRagdoll());
        Assert.DoesNotContain("<Ragdoll", model.Candidate(), StringComparison.Ordinal);
        Assert.Contains("<Lod screenSize=\"0.5\"", model.Candidate(), StringComparison.Ordinal);
    }
}
