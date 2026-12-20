using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.Import;
using Weft.Content.Models;
using Weft.Core.Assets;
using Weft.Editor.Assets;
using Weft.Editor.Inspector;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using CgltfApi = Weft.Native.Cgltf.Cgltf;
using KtxApi = Weft.Native.Ktx.Ktx;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;

namespace Weft.Editor.Tests;

/// <summary>The collision shape of a model in its import settings: the form (kind and the numbers of a decomposition), the text it writes into the <c>.wimp</c>, and the re-import it starts.</summary>
[Collection("editor")]
public sealed class ImportCollisionFormTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(60);

    public ImportCollisionFormTests()
    {
        NativeRequirements.Require(typeof(CgltfApi).Assembly, "cgltf");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(MeshoptApi).Assembly, "meshoptimizer");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
    }

    private static string Physical(ProjectRig rig, string name) => Path.Combine(rig.Root, "game", name);

    private static string Sidecar(ProjectRig rig) => File.ReadAllText(Physical(rig, "car.glb.wimp"));

    /// <summary>A project with <c>car.glb</c> imported once; its sidecar is <paramref name="sidecar"/> when one is given (written after that first import, as a person would have it).</summary>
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

    private static void Finish(EditorProject project)
    {
        Assert.True(project.Job is not null, "no import was started");
        Assert.True(project.Job!.Wait(s_wait));
        Assert.True(project.ImportGate.TryEnter());
        try
        {
            project.Update(0f);
        }
        finally
        {
            project.ImportGate.Exit();
        }

        Assert.Null(project.Job);
    }

    [Fact]
    public void OnlyAModelHasACollisionFormAndItStartsAtNone()
    {
        using ProjectRig rig = CarRig();
        File.WriteAllBytes(Physical(rig, "shade.png"), TestAssets.Png(40));
        Assert.Null(new ImportSettingsModel(rig.Project, "res://shade.png").Collision);

        var model = new ImportSettingsModel(rig.Project, "res://car.glb");
        Assert.NotNull(model.Collision);
        Assert.Equal("none", model.Collision!.Kind);
        Assert.False(model.Dirty);
        Assert.True(model.IsValid);
        Assert.Null(model.CannotApply);
        Assert.Empty(model.Elements);
    }

    [Fact]
    public void TheFormHasAKindAndOnlyTheNumbersOfTheKindWithTheLimitsOfTheSchema()
    {
        using ProjectRig rig = CarRig();
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");
        var ui = new FakeInspectorUi();
        ImportSettingsView.DrawForm(ui, model);

        Assert.Contains("Collision", ui.Headings);
        DrawnWidget kind = ui.Single("combo", "Collision");
        Assert.Equal(["none", "box", "convex_hull", "decomposed", "mesh"], kind.Items);
        Assert.Equal(0, kind.Selected);
        Assert.DoesNotContain(ui.Drawn, w => w.Label is "Max hulls" or "Resolution" or "Max vertices per hull");
        Assert.DoesNotContain(ui.Drawn, w => w.Kind == "button" && w.Label.EndsWith("Reset", StringComparison.Ordinal));

        ui.NextFrame();
        Assert.True(model.SetCollisionKind("decomposed"));
        ImportSettingsView.DrawForm(ui, model);
        DrawnWidget hulls = ui.Single("drag", "Max hulls");
        Assert.Equal((1d, 1024d, 16d), (hulls.Min, hulls.Max, hulls.Numbers[0]));
        DrawnWidget resolution = ui.Single("drag", "Resolution");
        Assert.Equal((10000d, 64000000d, 100000d), (resolution.Min, resolution.Max, resolution.Numbers[0]));
        DrawnWidget vertices = ui.Single("drag", "Max vertices per hull");
        Assert.Equal((4d, 1024d, 64d), (vertices.Min, vertices.Max, vertices.Numbers[0]));
        Assert.Contains(ui.Drawn, w => w.Kind == "button" && w.Label.EndsWith("Reset", StringComparison.Ordinal));
        Assert.Equal("Apply and re-import", model.ApplyLabel);

        ui.NextFrame();
        Assert.True(model.SetCollisionKind("convex_hull"));
        ImportSettingsView.DrawForm(ui, model);
        Assert.Contains(ui.Drawn, w => w.Label == "Max vertices per hull");
        Assert.DoesNotContain(ui.Drawn, w => w.Label is "Max hulls" or "Resolution");

        ui.NextFrame();
        Assert.True(model.SetCollisionKind("mesh"));
        ImportSettingsView.DrawForm(ui, model);
        Assert.DoesNotContain(ui.Drawn, w => w.Kind == "drag" && w.Label is "Max hulls" or "Resolution" or "Max vertices per hull");
        Assert.Contains(ui.Texts, t => t.Contains("static and kinematic", StringComparison.Ordinal));
    }

    [Fact]
    public void ChoosingAKindAndTypingNumbersInTheFormIsAnEditOfTheModel()
    {
        using ProjectRig rig = CarRig();
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");
        var ui = new FakeInspectorUi();
        ui.PickIndex["Collision"] = 3;
        ImportSettingsView.DrawForm(ui, model);
        Assert.Equal("decomposed", model.Collision!.Kind);

        ui.NextFrame();
        ui.DragTo["Max hulls"] = [32];
        ui.DragTo["Resolution"] = [250000.4];
        ui.DragTo["Max vertices per hull"] = [48];
        ImportSettingsView.DrawForm(ui, model);
        Assert.Equal((32, 250000, 48), (model.Collision.MaxHulls, model.Collision.Resolution, model.Collision.MaxVerticesPerHull));
        Assert.True(model.Dirty);
        Assert.Contains("<Collision kind=\"decomposed\" maxHulls=\"32\" resolution=\"250000\" maxVerticesPerHull=\"48\"/>", model.Candidate(), StringComparison.Ordinal);

        ui.NextFrame();
        ui.Pressed.Add("collision/Reset");
        ImportSettingsView.DrawForm(ui, model);
        Assert.Equal("none", model.Collision.Kind);
        Assert.False(model.Dirty);
    }

    [Fact]
    public void TheElementIsWrittenWithOnlyWhatDiffersFromTheDefaultsAndNoneTakesItOut()
    {
        using ProjectRig rig = CarRig("<Import/>\n");   // what a person's sidecar is before the importer adds its own data
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");

        Assert.True(model.SetCollisionKind("box"));
        Assert.Equal("<Import>\n  <Collision kind=\"box\"/>\n</Import>\n", model.Candidate());

        Assert.True(model.SetCollisionKind("decomposed"));
        Assert.Equal("<Import>\n  <Collision kind=\"decomposed\"/>\n</Import>\n", model.Candidate());   // the defaults are not written

        Assert.True(model.SetCollisionNumber("maxHulls", 5));
        Assert.True(model.SetCollisionKind("convex_hull"));
        Assert.True(model.SetCollisionNumber("maxVerticesPerHull", 32));
        Assert.Equal("<Import>\n  <Collision kind=\"convex_hull\" maxVerticesPerHull=\"32\"/>\n</Import>\n", model.Candidate());   // the hulls do not apply to a single hull

        Assert.True(model.SetCollisionKind("none"));
        Assert.False(model.Dirty);
        Assert.Equal("<Import/>\n", model.Candidate());
    }

    [Fact]
    public void AnExistingSidecarKeepsEveryOtherByteAndTheElementIsChangedInPlace()
    {
        string original = "<?xml version=\"1.0\"?>\r\n<!-- by hand -->\r\n<Import uid=\"" + AssetUid.New() + "\" optimize='false'>\r\n  <!-- sockets stay -->\r\n  <Collision kind=\"box\"/>\r\n  <Lod screenSize=\"0.5\" reduction=\"0.5\"/>\r\n</Import>\r\n";
        using ProjectRig rig = CarRig(original);
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");

        Assert.Equal("box", model.Collision!.Kind);
        Assert.True(model.Collision.WasInFile);
        Assert.False(model.Dirty);

        Assert.True(model.SetCollisionKind("mesh"));
        Assert.Equal(original.Replace("<Collision kind=\"box\"/>", "<Collision kind=\"mesh\"/>", StringComparison.Ordinal), model.Candidate());

        Assert.True(model.ResetCollision());
        Assert.Equal(original.Replace("  <Collision kind=\"box\"/>\r\n", "", StringComparison.Ordinal), model.Candidate());   // its line goes with it

        Assert.True(model.SetCollisionKind("box"));
        Assert.False(model.Dirty);                                                                                            // back to what the file says
        Assert.Equal(original, model.Candidate());
    }

    [Fact]
    public void TheOlderSpellingOfTheKindIsReadAndRewrittenAsTheNewOne()
    {
        string original = "<Import>\n  <Collision shape=\"convex\"/>\n</Import>\n";
        using ProjectRig rig = CarRig(original);
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");

        Assert.Equal("convex_hull", model.Collision!.Kind);
        Assert.False(model.Dirty);
        Assert.True(model.SetCollisionKind("box"));
        Assert.Equal("<Import>\n  <Collision kind=\"box\"/>\n</Import>\n", model.Candidate());
    }

    [Fact]
    public void ANumberOutOfItsRangeIsAProblemThatStopsApplyAndNamesTheSetting()
    {
        using ProjectRig rig = CarRig();
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");
        Assert.True(model.SetCollisionKind("decomposed"));

        Assert.True(model.SetCollisionNumber("maxHulls", 5000));
        Assert.Contains("maxHulls is 5000", model.Collision!.Problem, StringComparison.Ordinal);
        Assert.False(model.IsValid);
        Assert.Equal(model.Collision.Problem, model.CannotApply);
        var ui = new FakeInspectorUi();
        ImportSettingsView.DrawForm(ui, model);
        Assert.Contains(model.Collision.Problem!, ui.Errors);

        Assert.True(model.SetCollisionNumber("maxHulls", 16));
        Assert.True(model.SetCollisionNumber("resolution", 5));
        Assert.Contains("resolution is 5", model.Collision.Problem, StringComparison.Ordinal);
        Assert.True(model.SetCollisionNumber("resolution", 100000));
        Assert.True(model.SetCollisionNumber("maxVerticesPerHull", 2));
        Assert.Contains("maxVerticesPerHull is 2", model.Collision.Problem, StringComparison.Ordinal);
        Assert.True(model.SetCollisionNumber("maxVerticesPerHull", 64));
        Assert.Null(model.Collision.Problem);
        Assert.True(model.IsValid);

        Assert.False(model.SetCollisionNumber("nonsense", 1));
        Assert.True(model.SetCollisionKind("sphere"));
        Assert.Contains("one of none, box", model.Collision.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyWritesTheElementImportsAgainAndTheFormShowsWhatWasBaked()
    {
        using ProjectRig rig = CarRig();
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");
        Assert.Equal("no collision shape", model.BakedCollision!.Describe());

        Assert.True(model.SetCollisionKind("box"));
        ApplyOutcome outcome = model.Apply();
        Assert.True(outcome.Success && outcome.Written && outcome.Started, outcome.Problem);
        Assert.Contains("<Collision kind=\"box\"/>", Sidecar(rig), StringComparison.Ordinal);
        Finish(rig.Project);

        Assert.Equal(ImportPhase.Done, model.Phase);
        Assert.False(model.Dirty);
        Assert.Equal("box", model.Collision!.Kind);
        Assert.True(model.Collision.WasInFile);
        Assert.Equal(CollisionKind.Box, model.BakedCollision!.Kind);
        Assert.Equal("a box", model.BakedCollision.Describe());
        Assert.NotEqual(AssetUid.None, ImportSidecar.ReadUid(Sidecar(rig)));      // the importer gave the asset its UID

        var ui = new FakeInspectorUi();
        ImportSettingsView.DrawForm(ui, model);
        Assert.Contains("Baked in the model file: a box", ui.Texts);

        // The same shape written the way the model file has it: the physics world reads what the import baked.
        Assert.Equal(CollisionKind.Box, new ContentLoader(rig.Project.Session.Files!).LoadModelCollision("res://car.glb").Kind);
    }

    [Fact]
    public void ATriangleMeshImportsAndIsSummarisedByItsTriangles()
    {
        using ProjectRig rig = CarRig();
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");
        Assert.True(model.SetCollisionKind("mesh"));
        Assert.True(model.Apply().Success);
        Finish(rig.Project);

        Assert.Equal("a triangle mesh, 1 triangle", model.BakedCollision!.Describe());
    }

    [Fact]
    public void AFailedImportCanBeTakenBackWithTheCollisionPutBackToo()
    {
        string original = "<Import>\n  <Collision kind=\"box\"/>\n</Import>\n";
        using ProjectRig rig = CarRig(original);
        rig.Project.Importers = [new FailingImporter(new ModelImporter(), "the hulls ran out of patience")];
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");
        Assert.True(model.SetCollisionKind("decomposed"));
        Assert.True(model.Apply().Success);
        Finish(rig.Project);

        Assert.Equal(ImportPhase.Failed, model.Phase);
        Assert.Contains("kind=\"decomposed\"", Sidecar(rig), StringComparison.Ordinal);
        Assert.True(model.CanRestore);
        Assert.Null(model.Restore());
        Assert.Equal(original, Sidecar(rig));
        Assert.Equal("box", model.Collision!.Kind);

        // A collision that was added by the failed apply is taken out again, whatever else the importer wrote since.
        File.WriteAllBytes(Physical(rig, "car.glb.wimp"), new UTF8Encoding(false).GetBytes("<Import/>\n"));
        model.Revert();
        Assert.True(model.SetCollisionKind("mesh"));
        Assert.True(model.Apply().Success);
        Finish(rig.Project);
        Assert.Contains("<Collision kind=\"mesh\"/>", Sidecar(rig), StringComparison.Ordinal);
        File.WriteAllText(Physical(rig, "car.glb.wimp"), Sidecar(rig).Replace("<Import>", "<Import sourceHash=\"" + new string('a', 64) + "\">", StringComparison.Ordinal));   // the importer added to it
        model.Update();
        rig.Project.NotifyAssetsChanged();
        model.Update();
        Assert.Null(model.Restore());
        Assert.DoesNotContain("Collision", Sidecar(rig), StringComparison.Ordinal);
        Assert.Contains("sourceHash", Sidecar(rig), StringComparison.Ordinal);
    }

    [Fact]
    public void ASidecarEditTextOperationsAreExactAndRefuseWhatIsNotACollisionElement()
    {
        string text = "<Import a=\"1\">\n  <Clip name=\"x\"/>\n</Import>\n";
        Assert.Null(ImportSidecar.ReadCollision(text));
        string added = ImportSidecar.SetCollision(text, "<Collision kind=\"box\"/>");
        Assert.Equal("<Import a=\"1\">\n  <Clip name=\"x\"/>\n  <Collision kind=\"box\"/>\n</Import>\n", added);
        Assert.Equal("<Collision kind=\"box\"/>", ImportSidecar.ReadCollision(added));
        Assert.Equal(text, ImportSidecar.SetCollision(added, null));
        Assert.Equal("", ImportSidecar.SetCollision("", null));
        Assert.Equal("<Import/>\n".Replace("<Import/>", "<Import>\n  <Collision kind=\"mesh\"/>\n</Import>", StringComparison.Ordinal), ImportSidecar.SetCollision("", "<Collision kind=\"mesh\"/>"));

        // Two of them (the schema allows one): the second goes.
        string twice = "<Import>\n  <Collision kind=\"box\"/>\n  <Collision kind=\"mesh\"/>\n</Import>\n";
        Assert.Equal("<Import>\n  <Collision kind=\"mesh\"/>\n</Import>\n", ImportSidecar.SetCollision(twice, "<Collision kind=\"mesh\"/>"));

        Assert.Throws<ArgumentException>(() => ImportSidecar.SetCollision(text, "<Socket/>"));
        Assert.Throws<ArgumentException>(() => ImportSidecar.SetCollision(text, "<Collision kind=\"box\"/>\n<Lod/>"));
        Assert.Throws<ContentException>(() => ImportSidecar.SetCollision("<Other/>", "<Collision kind=\"box\"/>"));
        Assert.Null(ImportSidecar.ReadCollision("not xml"));
    }

    [Fact]
    public void ARunningImportOrAReadOnlyAssetLeavesTheCollisionFormAlone()
    {
        using ProjectRig rig = CarRig();
        var model = new ImportSettingsModel(rig.Project, "res://car.glb");
        File.WriteAllBytes(Physical(rig, "car.glb.wimp"), new UTF8Encoding(false).GetBytes("<Import><Collision/></Import>\n"));   // no kind: the importer refuses it
        model.Revert();

        Assert.NotNull(model.LoadProblem);
        Assert.False(model.SetCollisionKind("box"));
        Assert.False(model.SetCollisionNumber("maxHulls", 3));
        Assert.False(model.ResetCollision());
    }
}
