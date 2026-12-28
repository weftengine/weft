using System;
using System.IO;
using System.Linq;
using Weft.Content.Import;
using Weft.Reflection;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Editor.Inspector;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using CgltfApi = Weft.Native.Cgltf.Cgltf;
using KtxApi = Weft.Native.Ktx.Ktx;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;

namespace Weft.Editor.Tests;

/// <summary>The form drawn through the inspector's widget interface, driven by a fake that clicks and types as a person would; no ImGui.</summary>
[Collection("editor")]
public sealed class ImportSettingsViewTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(60);

    public ImportSettingsViewTests()
    {
        NativeRequirements.Require(typeof(CgltfApi).Assembly, "cgltf");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(MeshoptApi).Assembly, "meshoptimizer");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
    }

    private static ProjectRig PngRig()
    {
        var rig = new ProjectRig();
        File.WriteAllBytes(Path.Combine(rig.Root, "game", "shade.png"), TestAssets.Png(40));
        ImportedProject.Mark(rig.Project);
        return rig;
    }

    [Fact]
    public void EachSettingIsAWidgetOfItsKindWithItsLimitsAndItsHelp()
    {
        using ProjectRig rig = PngRig();
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        var ui = new FakeInspectorUi();
        ImportSettingsView.DrawForm(ui, model);

        Assert.Equal(1, ui.Single("toggle", "sRGB color").Numbers[0]);
        DrawnWidget compression = ui.Single("combo", "Compression");
        Assert.Equal(["uastc", "none"], compression.Items);
        Assert.Equal(0, compression.Selected);
        DrawnWidget bias = ui.Single("drag", "Mip bias");
        Assert.Equal((-8d, 8d), (bias.Min, bias.Max));
        Assert.Equal("%.0f", bias.Format);
        DrawnWidget cutoff = ui.Single("drag", "Alpha cutoff");
        Assert.Equal((0d, 1d), (cutoff.Min, cutoff.Max));
        Assert.Equal(0.5, cutoff.Numbers[0]);
        Assert.Equal(model.Fields.Count, ui.Drawn.Count(w => w.Kind is "toggle" or "combo" or "drag" or "text"));
        Assert.Contains(ImportSettingTable.Find("image", "alphaCutoff")!.Help, ui.Tooltips);
        Assert.Contains(ui.Drawn, w => w is { Kind: "node", Text: "Import settings" });
        Assert.Empty(ui.Errors);
        Assert.DoesNotContain(ui.Drawn, w => w.Kind == "button" && w.Label.EndsWith("Reset", StringComparison.Ordinal));   // nothing differs from its default
        Assert.Equal("Re-import", model.ApplyLabel);
        Assert.True(ui.Single("button", "Revert").Disabled);   // nothing to throw away
    }

    [Fact]
    public void AChangeInTheFormIsAnEditOfTheModelAndResetPutsTheDefaultBack()
    {
        using ProjectRig rig = PngRig();
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        var ui = new FakeInspectorUi();
        ui.ToggleTo["sRGB color"] = false;
        ui.PickIndex["Compression"] = 1;
        ui.DragTo["Mip bias"] = [3.4];
        ImportSettingsView.DrawForm(ui, model);
        Assert.Equal("false", model.Field("srgb")!.Text);
        Assert.Equal("none", model.Field("compression")!.Text);
        Assert.Equal("3", model.Field("lodBias")!.Text);
        Assert.True(model.Dirty);

        ui.NextFrame();
        ImportSettingsView.DrawForm(ui, model);
        Assert.Equal(3, ui.Drawn.Count(w => w.Kind == "button" && w.Label.EndsWith("/Reset", StringComparison.Ordinal)));
        Assert.Equal("Apply and re-import", model.ApplyLabel);
        Assert.False(ui.Single("button", "Apply and re-import").Disabled);

        ui.NextFrame();
        ui.Pressed.Add("srgb/Reset");
        ImportSettingsView.DrawForm(ui, model);
        Assert.Equal("true", model.Field("srgb")!.Text);
        Assert.Equal("none", model.Field("compression")!.Text);
    }

    [Fact]
    public void AWrongValueShowsItsProblemAndDisablesApply()
    {
        using var rig = new ProjectRig();
        File.WriteAllBytes(Path.Combine(rig.Root, "game", "boom.wav"), [0]);
        var model = new ImportSettingsModel(rig.Project, "res://boom.wav");
        var ui = new FakeInspectorUi();
        ui.TextTo["Loop start (frame)"] = "soon";
        ImportSettingsView.DrawForm(ui, model);
        ui.NextFrame();
        ImportSettingsView.DrawForm(ui, model);
        Assert.Contains("loopStart is 'soon': it has to be a whole number of frames, 0 or more.", ui.Errors);
        Assert.True(ui.Single("button", "Apply and re-import").Disabled);

        ui.NextFrame();
        ui.TextTo["Loop start (frame)"] = "10";
        ui.PickIndex["Imported as"] = 1;
        ui.ToggleTo["Stream"] = true;
        ImportSettingsView.DrawForm(ui, model);
        ui.NextFrame();
        ImportSettingsView.DrawForm(ui, model);
        Assert.Contains(ui.Errors, e => e.Contains("pcm and stream cannot go together", StringComparison.Ordinal));
    }

    [Fact]
    public void ApplyInTheFormStartsTheReimportAndTheStateIsShown()
    {
        using ProjectRig rig = PngRig();
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        var ui = new FakeInspectorUi();
        ui.ToggleTo["Mip chain"] = false;
        ImportSettingsView.DrawForm(ui, model);
        ui.NextFrame();
        ui.Pressed.Add("Apply and re-import");
        ImportSettingsView.DrawForm(ui, model);
        Assert.True(rig.Project.Job is { ReimportPath: "res://shade.png" });

        ui.NextFrame();
        ImportSettingsView.DrawForm(ui, model);
        if (model.IsImporting)
        {
            Assert.All(ui.Drawn.Where(w => w.Kind is "toggle" or "combo" or "drag"), w => Assert.True(w.Disabled));   // the form is held while the worker has the file
        }

        Assert.True(rig.Project.Job!.Wait(s_wait));
        rig.Project.Update(0f);
        ui.NextFrame();
        ImportSettingsView.DrawForm(ui, model);
        Assert.Contains(ui.Texts, t => t.StartsWith("Imported shade.png again.", StringComparison.Ordinal));
        Assert.Equal("false", model.Field("mips")!.Text);
        Assert.False(model.Dirty);
        ui.NextFrame();
        ImportSettingsView.DrawInfo(ui, model);
        Assert.Contains(ui.Texts, t => t.StartsWith("Source: res://shade.png", StringComparison.Ordinal));
        Assert.Contains(ui.Texts, t => t.StartsWith("UID: uid://", StringComparison.Ordinal));
    }

    [Fact]
    public void AFailedImportSaysTheSettingsAreSavedAndOffersToPutTheEarlierOnesBack()
    {
        using ProjectRig rig = PngRig();
        rig.Project.Importers = [new FailingImporter(new ImageImporter(), "no luck")];
        var model = new ImportSettingsModel(rig.Project, "res://shade.png");
        var ui = new FakeInspectorUi();
        ui.PickIndex["Compression"] = 1;
        ImportSettingsView.DrawForm(ui, model);
        Assert.DoesNotContain(ui.Drawn, w => w.Label == "Restore previous settings");           // nothing was applied
        Assert.Contains(ui.Tooltips, t => t.StartsWith("Saves the changed settings to the settings file, then imports", StringComparison.Ordinal));
        ui.NextFrame();
        ui.Pressed.Add("Apply and re-import");
        ImportSettingsView.DrawForm(ui, model);
        Assert.True(rig.Project.Job!.Wait(s_wait));
        rig.Project.Update(0f);

        ui.NextFrame();
        ImportSettingsView.DrawForm(ui, model);
        Assert.Contains(ui.Errors, e => e.Contains("no luck", StringComparison.Ordinal));
        Assert.Contains(ui.Texts, t => t.Contains("the settings are saved in the file", StringComparison.Ordinal));
        Assert.False(ui.Single("button", "Restore previous settings").Disabled);
        string saved = File.ReadAllText(Path.Combine(rig.Root, "game", "shade.png.wimp"));
        Assert.Contains("compression=\"none\"", saved, StringComparison.Ordinal);

        ui.NextFrame();
        ui.Pressed.Add("Restore previous settings");
        ImportSettingsView.DrawForm(ui, model);
        Assert.DoesNotContain("compression", File.ReadAllText(Path.Combine(rig.Root, "game", "shade.png.wimp")), StringComparison.Ordinal);
        Assert.Null(model.ApplyProblem);
        ui.NextFrame();
        ImportSettingsView.DrawForm(ui, model);
        Assert.DoesNotContain(ui.Drawn, w => w.Label == "Restore previous settings");           // it was done
    }

    [Fact]
    public void AFileNoImporterTakesAndAFileThatCannotBeReadSaySoAndShowTheText()
    {
        using var rig = new ProjectRig();
        rig.Write("game/notes.txt", "n");
        var none = new ImportSettingsModel(rig.Project, "res://notes.txt");
        var ui = new FakeInspectorUi();
        ImportSettingsView.DrawForm(ui, none);
        Assert.Empty(ui.Drawn);                                                                  // there is nothing to set; the information says why
        Assert.DoesNotContain(ui.Drawn, w => w.Kind == "button");

        File.WriteAllBytes(Path.Combine(rig.Root, "game", "shade.png"), TestAssets.Png(1));
        File.WriteAllText(Path.Combine(rig.Root, "game", "shade.png.wimp"), "<Import\n srgb=\"maybe\"/>\n");
        var broken = new ImportSettingsModel(rig.Project, "res://shade.png");
        ui.NextFrame();
        ImportSettingsView.DrawForm(ui, broken);
        Assert.Single(ui.Errors, e => e.Contains("srgb", StringComparison.Ordinal));
        Assert.Contains(ui.Texts, t => t.Contains("srgb=\"maybe\"", StringComparison.Ordinal));   // the text, as it is
        Assert.All(ui.Drawn.Where(w => w.Kind is "toggle" or "combo" or "drag"), w => Assert.True(w.Disabled));
        Assert.True(ui.Single("button", "Re-import").Disabled);
    }

    [Fact]
    public void TheInspectorFollowsTheSelectionThatChangedLast()
    {
        using var rig = new ProjectRig();
        rig.Write("game/notes.txt", "n");
        EditorProject project = rig.Project;
        var focus = new InspectorFocus(project);
        Assert.Equal(InspectorTarget.Entity, focus.Target);
        Assert.Null(focus.AssetPath);

        _ = project.Browser.Entries.Count;
        project.Browser.Click("res://notes.txt");
        Assert.Equal(InspectorTarget.Asset, focus.Target);
        Assert.Equal("res://notes.txt", focus.AssetPath);

        Entity entity = project.CreateEmpty();
        Assert.Equal(entity, project.Selection);
        Assert.Equal(InspectorTarget.Entity, focus.Target);     // the entity was selected last
        Assert.Null(focus.AssetPath);

        project.Browser.Click("res://notes.txt", ctrl: true);   // toggled off: the asset selection is empty, and the entity keeps the inspector
        Assert.Equal(InspectorTarget.Entity, focus.Target);
        project.Browser.Click("res://notes.txt");
        Assert.Equal(InspectorTarget.Asset, focus.Target);
        project.Browser.ClearSelection();                        // the asset is gone: back to the entity
        Assert.Equal(InspectorTarget.Entity, focus.Target);

        focus.Detach();
        project.Browser.Click("res://notes.txt");
        Assert.Equal(InspectorTarget.Entity, focus.Target);     // it no longer follows
    }
}
