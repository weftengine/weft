using System;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.Curves;
using Weft.Content.Data;
using Weft.Content.Fonts;
using Weft.Content.Graphs;
using Weft.Content.Localization;
using Weft.Content.Materials;
using Weft.Content.PhysicsMaterials;
using Weft.Core.Assets;
using Weft.Editor.Assets;
using Weft.Host.Editing;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The <b>New</b> menu: every template writes a document that its own reader accepts, with a UID, built through the document class's writer; the ones that need something to point at say so.</summary>
[Collection("editor")]
public sealed class AssetTemplateTests
{
    // Monster can start empty; Enemy has a field it cannot do without, so no empty record of it is valid.
    private static readonly string s_schema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
          <xs:element name="Monster">
            <xs:complexType>
              <xs:attribute name="health" type="xs:int" default="10"/>
            </xs:complexType>
          </xs:element>
          <xs:element name="Enemy">
            <xs:complexType>
              <xs:attribute name="name" type="xs:string" use="required"/>
            </xs:complexType>
          </xs:element>
        </xs:schema>
        """.ReplaceLineEndings("\n");

    private static string Make(ProjectRig rig, string id, string? option = null)
    {
        AssetBrowserModel browser = rig.Project.Browser;
        AssetTemplate template = AssetTemplates.Find(id)!;
        TemplateOption? choice = option is null ? (template.NeedsOption ? (browser.OptionsOf(template) is [var first, ..] ? first : null) : null) : new TemplateOption(option, option);
        Assert.True(browser.BeginNew(template, choice), browser.Notice);
        string? path = browser.AcceptPrompt();
        Assert.True(path is not null, browser.Notice);
        return path!;
    }

    [Fact]
    public void EveryTemplateWritesADocumentItsOwnReaderAcceptsAndGivesItAUid()
    {
        using var rig = new ProjectRig(schema: s_schema);
        rig.Write("game/shaders/lit.slang", "// a shader");
        rig.Write("game/fonts/body.ttf", "not a real font: only the reference is checked");
        EditorProject project = rig.Project;
        project.Browser.Navigate("res://");
        var files = project.Session.Files!;

        string scene = Make(rig, "scene");
        string prefab = Make(rig, "prefab");
        string material = Make(rig, "material");
        string data = Make(rig, "data");
        string curve = Make(rig, "curve");
        string strings = Make(rig, "strings");
        string font = Make(rig, "font");
        string physics = Make(rig, "physics_material");
        string graph = Make(rig, "graph");

        Assert.Equal(["res://New Scene.wscn", "res://New Prefab.wprf", "res://New Material.wmat", "res://New Data.wdat", "res://New Curve.wcur", "res://New Strings.wloc", "res://New Font.wfnt", "res://New Physics Material.wphy", "res://New Graph.wgph"],
            new[] { scene, prefab, material, data, curve, strings, font, physics, graph });
        foreach (string path in new[] { scene, prefab, material, data, curve, strings, font, physics, graph })
        {
            Assert.StartsWith("<?xml", File.ReadAllText(Path.Combine(rig.Root, "game", path["res://".Length..])), StringComparison.Ordinal);
            AssetUid uid = AuthoredAssets.ReadUid(files.ReadAllBytes(path));
            Assert.False(uid.IsNone, path);
            Assert.Equal(uid, project.Session.World.Assets!.UidOf(path));                  // the database was told the files are new
            Assert.False(Path.Exists(Path.Combine(rig.Root, "game", path["res://".Length..] + ".wimp")));   // an authored file has no sidecar
        }

        var compiled = Weft.Content.Materials.MaterialGraphCompiler.Compile(Weft.Content.Graphs.GraphDocument.Load(files, graph));
        Assert.True(compiled.Success, string.Join('\n', compiled.Diagnostics));

        project.OpenScene(scene);                                                           // an empty scene that opens
        Assert.Empty(rig.World.Roots());
        project.History.Execute(PrefabCommands.Instantiate(project.WorldRef, prefab));      // a prefab with one entity, named after its file
        Assert.Equal("New Prefab", rig.World.GetName(rig.World.Roots().Single()));

        MaterialAsset materialDocument = MaterialAsset.Load(files, material);
        Assert.True(materialDocument.Shader.IsEmpty);
        Assert.Equal("Monster", DataAsset.Load(files, data, project.Session.Schemas).Type);
        Assert.Equal(2, CurveAsset.Load(files, curve).Curve.Keys.Count);
        StringTable table = StringTable.Parse(files.ReadAllText(strings), strings);
        Assert.Equal("en", table.Language);
        FontFamilyAsset family = FontFamilyAsset.Parse(files.ReadAllText(font), font);
        Assert.Equal("body", family.Name);
        Assert.Equal("res://fonts/body.ttf", Assert.Single(family.Faces).File.Path);
        PhysicsMaterialAsset surface = PhysicsMaterialAsset.Parse(files.ReadAllText(physics), physics);
        Assert.Equal((float?)PhysicsMaterialAsset.DefaultFriction, surface.Friction);
        GraphDocument document = GraphDocument.Load(files, graph);
        Assert.Equal("material", document.Kind);                                              // the first kind the format's documentation names
        Assert.Contains(document.Nodes, n => n.Type == "output.surface");
    }

    [Fact]
    public void ANodeGraphStartsFromTheRegistryOfItsKindOrEmpty()
    {
        using var rig = new ProjectRig(schema: s_schema);
        rig.Project.Browser.Navigate("res://");
        var files = rig.Project.Session.Files!;

        GraphDocument material = GraphDocument.Load(files, Make(rig, "graph", "material"));
        GraphDocument animation = GraphDocument.Load(files, Make(rig, "graph", "animation"));
        GraphDocument logic = GraphDocument.Load(files, Make(rig, "graph", "logic"));

        Assert.Equal("material", material.Kind);
        Assert.Contains(material.Nodes, n => n.Type == MaterialGraphRegistry.SurfaceOutput);
        Assert.Equal("animation", animation.Kind);
        Assert.Contains(animation.Nodes, n => n.Type == "output.pose");
        Assert.Equal(["logic"], [logic.Kind]);
        Assert.Empty(logic.Nodes);                                                           // a kind nobody owns starts empty
        foreach (GraphDocument graph in new[] { material, animation, logic })
        {
            Assert.False(graph.Uid.IsNone);
            Assert.Equal(AssetFormats.Graph.Version, graph.Version);
        }

        Assert.NotEqual(material.Uid, animation.Uid);
    }

    [Fact]
    public void AMaterialNeedsNoShaderWhileAFontFamilyNeedsAFontToPointAt()
    {
        using var rig = new ProjectRig(schema: s_schema);
        AssetBrowserModel browser = rig.Project.Browser;
        AssetTemplate material = AssetTemplates.Find("material")!;
        AssetTemplate font = AssetTemplates.Find("font")!;

        Assert.Null(browser.UnavailableReason(material));
        Assert.Contains(".ttf", browser.UnavailableReason(font), StringComparison.Ordinal);
        Assert.True(browser.BeginNew(material));
        string? materialPath = browser.AcceptPrompt();
        Assert.Equal("res://New Material.wmat", materialPath);
        Assert.True(MaterialAsset.Load(rig.Project.Session.Files!, materialPath!).Shader.IsEmpty);

        Assert.Null(browser.UnavailableReason(AssetTemplates.Find("scene")!));
        Assert.Null(browser.UnavailableReason(AssetTemplates.Find("strings")!));             // it asks for a language, and there are always some

        rig.Write("game/imported/fonts/cached.ttf", "x");                                      // the import cache offers nothing
        rig.Write("game/fonts/Body Text-Bold.otf", "x");
        rig.Project.NotifyAssetsChanged();
        Assert.Equal(["res://fonts/Body Text-Bold.otf"], browser.OptionsOf(font).Select(o => o.Value));

        Assert.True(browser.BeginNew(font, browser.OptionsOf(font)[0]));
        Assert.Equal("res://New Font.wfnt", browser.AcceptPrompt());
        FontFamilyAsset family = FontFamilyAsset.Parse(File.ReadAllText(Path.Combine(rig.Root, "game", "New Font.wfnt")), "font");
        Assert.Equal("Body Text-Bold", family.Name);
    }

    [Fact]
    public void ADataRecordIsOfferedOnlyForTheTypesThatCanStartEmpty()
    {
        using (var rig = new ProjectRig(schema: s_schema))
        {
            AssetBrowserModel browser = rig.Project.Browser;
            AssetTemplate data = AssetTemplates.Find("data")!;

            Assert.Equal(["Monster"], browser.OptionsOf(data).Select(o => o.Value));
            string path = Make(rig, "data");
            Assert.Contains("<Monster", File.ReadAllText(Path.Combine(rig.Root, "game", "New Data.wdat")), StringComparison.Ordinal);
            Assert.Equal("res://New Data.wdat", path);
        }

        using var bare = new ProjectRig();                                                     // a game with no schemas declares no types
        Assert.NotNull(bare.Project.Browser.UnavailableReason(AssetTemplates.Find("data")!));
        Assert.Contains("type", bare.Project.Browser.UnavailableReason(AssetTemplates.Find("data")!), StringComparison.Ordinal);
    }

    [Fact]
    public void ANameGetsItsExtensionAndANumberWhenItIsTaken()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = rig.Project.Browser;
        AssetTemplate curve = AssetTemplates.Find("curve")!;

        Assert.True(browser.BeginNew(curve));
        Assert.Equal("New Curve", browser.Prompt!.Text);
        Assert.Equal(".wcur", browser.Prompt.Suffix);
        Assert.Equal("New Curve.wcur", browser.Prompt.FileName);
        Assert.Equal("New curve", browser.Prompt.Title);
        Assert.Equal("res://New Curve.wcur", browser.AcceptPrompt());

        Assert.True(browser.BeginNew(curve));
        Assert.Equal("New Curve 2", browser.Prompt!.Text);
        browser.Prompt.Text = "New Curve.wcur";
        Assert.Contains("already", browser.Prompt.Problem, StringComparison.Ordinal);
        browser.Prompt.Text = "ease.WCUR";                                                      // the extension is there already, in any case
        Assert.Equal("ease.WCUR", browser.Prompt.FileName);
        Assert.Equal("res://ease.WCUR", browser.AcceptPrompt());
        browser.Navigate("res://");

        // In the folder that is shown.
        Assert.True(browser.BeginNewFolder());
        browser.Prompt!.Text = "curves";
        Assert.Equal("res://curves", browser.AcceptPrompt());
        Assert.True(browser.Navigate("res://curves"));
        Assert.True(browser.BeginNew(curve));
        browser.Prompt!.Text = "linear";
        Assert.Equal("res://curves/linear.wcur", browser.AcceptPrompt());
        Assert.True(File.Exists(Path.Combine(rig.Root, "game", "curves", "linear.wcur")));
        Assert.Equal(["res://curves/linear.wcur"], browser.Selected);
    }

    [Fact]
    public void ATemplateThatFailsLeavesNothingBehind()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = rig.Project.Browser;
        var broken = new AssetTemplate("broken", "Broken", AssetFormats.Curve, "Broken", null, null, null, (context, path, _) =>
        {
            context.Files.WriteAllText(path, "half a document");
            throw new ContentException("the writer gave up");
        });

        Assert.True(browser.BeginNew(broken));
        Assert.Null(browser.AcceptPrompt());
        Assert.Contains("the writer gave up", browser.Notice, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(rig.Root, "game", "Broken.wcur")));
        Assert.Null(browser.Prompt);
        Assert.Empty(browser.Selected);
    }
}
