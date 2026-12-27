using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Animation;
using Weft.Content.Tests;
using Weft.Editor.Assets;
using Weft.Editor.Inspector;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>A skeleton document made in the editor from a model.</summary>
[Collection("editor")]
public sealed class SkeletonEditorTests : IDisposable
{
    private readonly ProjectRig _rig = new();
    private readonly AssetTemplate _template = AssetTemplates.Find("skeleton")!;

    public SkeletonEditorTests()
    {
        RigGltf hero = new(new("Hips", -1, Vector3.UnitY), new("Hand.R", 0, Vector3.UnitX)) { Mesh = true };
        _rig.Write("game/people/hero.gltf", Encoding.UTF8.GetString(hero.ToBytes()));
        _rig.Write("game/people/hero.gltf.wimp", "<Import><Socket name=\"palm\" node=\"Hand.R\" position=\"0 0.25 0\"/></Import>");
        Assert.Empty(new Weft.Content.Import.AssetImporter(_rig.Project.Session.World.Files!).Run().Failed);
        _rig.Write("game/broken.glb", "not a model");
        _rig.Project.Browser.Navigate("res://people");
    }

    public void Dispose() => _rig.Dispose();

    [Fact]
    public void ASkeletonIsMadeFromAModelWithItsSocketsAndCalledAsIt()
    {
        AssetBrowserModel browser = _rig.Project.Browser;
        string? path = browser.Create(_template, new TemplateOption("res://people/hero.gltf", "hero"));
        Assert.True(path is not null, browser.Notice);
        Assert.Equal("res://people/hero.wskl", path);
        browser.CancelPrompt();
        var skeleton = SkeletonAsset.Load(_rig.Project.Session.Files!, path);
        Assert.Equal(["Hips", "Hand.R"], skeleton.Joints.Select(j => j.Name));
        Assert.Equal(Vector3.UnitX, skeleton.Joints[1].Position);
        Assert.Equal(("palm", "Hand.R", new Vector3(0, 0.25f, 0)), (skeleton.Sockets[0].Name, skeleton.Sockets[0].Node, skeleton.Sockets[0].Position));
        Assert.Equal(skeleton.Uid, _rig.Project.Session.World.Assets!.UidOf(path));
        Assert.Equal((BrowserIcon.Skeleton, "Skeleton"), (browser.Entries.Single(e => e.Path == path).Icon, browser.Entries.Single(e => e.Path == path).KindLabel));

        Assert.Equal("res://people/hero 2.wskl", browser.Create(_template, new TemplateOption("res://people/hero.gltf", "hero"))); // one that is there is not written over
    }

    [Fact]
    public void TheModelASkeletonIsMadeFromUsesItUnlessItHasOne()
    {
        AssetBrowserModel browser = _rig.Project.Browser;
        string? path = browser.CreateSkeletonOf("res://people/hero.gltf");
        Assert.True(path is not null && browser.Notice.Length == 0, browser.Notice);
        browser.CancelPrompt();
        var settings = new ImportSettingsModel(_rig.Project, "res://people/hero.gltf");
        string reference = _rig.Project.Session.World.Assets!.RefOf(path).ToString();
        Assert.Equal(reference, settings.Field("skeleton")!.Text);
        Assert.DoesNotContain("<Socket", settings.SidecarText, StringComparison.Ordinal); // it is the skeleton's now: one of the model's own would go before it
        Assert.Equal("palm", SkeletonAsset.Load(_rig.Project.Session.Files!, path).Sockets.Single().Name);
        Assert.True(System.Threading.SpinWait.SpinUntil(() => { _rig.Project.Update(0f); settings.Update(); return !settings.IsImporting && LoadSkeleton() == reference; }, TimeSpan.FromSeconds(30)));

        Assert.Equal("res://people/hero 2.wskl", browser.CreateSkeletonOf("res://people/hero.gltf"));
        Assert.Equal(reference, new ImportSettingsModel(_rig.Project, "res://people/hero.gltf").Field("skeleton")!.Text);

        string LoadSkeleton() => new Weft.Content.Import.ContentLoader(_rig.Project.Session.Files!).LoadAnimations("res://people/hero.gltf").Skeleton.ToString();
    }

    [Fact]
    public void TheSkeletonOfAModelIsChosenInItsImportSettings()
    {
        _rig.Write("game/people/person.wskl", "<Skeleton version=\"1\" uid=\"uid://0123456789abc\"><Joint name=\"Hips\"/></Skeleton>");
        _rig.Project.Session.World.Assets!.Refresh();
        var model = new ImportSettingsModel(_rig.Project, "res://people/hero.gltf");
        var ui = new FakeInspectorUi();
        ImportSettingsView.DrawForm(ui, model);
        Assert.Equal("None", ui.Drawn.Single(w => w.Label == "Skeleton").Text);

        ui.AssetDropTo["Skeleton"] = "res://people/person.wskl";
        ImportSettingsView.DrawForm(ui, model);
        Assert.Equal("res://people/person.wskl|uid://0123456789abc", model.Field("skeleton")!.Text);
        Assert.True(model.Dirty && model.IsValid, string.Join(" ", model.Problems));
        Assert.Contains("skeleton=\"res://people/person.wskl|uid://0123456789abc\"", model.Candidate(), StringComparison.Ordinal);

        _ = ui.AssetDropTo.Remove("Skeleton");
        _ = ui.AssetClear.Add("Skeleton");
        ImportSettingsView.DrawForm(ui, model);
        Assert.False(model.Dirty);
    }

    [Fact]
    public void AModelWithoutJointsLeavesNoFileAndSaysWhy()
    {
        AssetBrowserModel browser = _rig.Project.Browser;
        _rig.Write("game/people/crate.gltf", Encoding.UTF8.GetString(new RigGltf().ToBytes()));
        foreach (string model in new[] { "res://people/crate.gltf", "res://broken.glb" })
        {
            Assert.Null(browser.Create(_template, new TemplateOption(model, model)));
            Assert.Contains("could not be made", browser.Notice, StringComparison.Ordinal);
        }

        Assert.Empty(Directory.GetFiles(Path.Combine(_rig.Root, "game"), "*.wskl", SearchOption.AllDirectories));
    }

    [Fact]
    public void TheModelsToChooseFromAreThoseThatMayHaveJoints()
    {
        AssetCatalog catalog = _rig.Project.Catalog;
        Assert.NotEmpty(_rig.Project.Browser.OptionsOf(_template));
        Assert.True(System.Threading.SpinWait.SpinUntil(() => catalog.KnownJointsOf("res://people/hero.gltf") is not null && catalog.KnownJointsOf("res://broken.glb") is not null, TimeSpan.FromSeconds(20)));
        Assert.Equal(["Hips", "Hand.R"], catalog.KnownJointsOf("res://people/hero.gltf"));
        Assert.Equal(["res://people/hero.gltf"], _template.Options!(new TemplateContext(_rig.Project)).Select(o => o.Value)); // the broken one has been read by now
    }
}
