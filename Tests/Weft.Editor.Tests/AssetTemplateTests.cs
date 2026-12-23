using System;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.Audio;
using Weft.Content.Curves;
using Weft.Content.Data;
using Weft.Content.Effects;
using Weft.Content.Fonts;
using Weft.Content.Graphs;
using Weft.Content.Localization;
using Weft.Content.Materials;
using Weft.Content.PhysicsMaterials;
using Weft.Core.Assets;
using Weft.Native.Tests;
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
        string graph = Make(rig, "visual_shader");
        string animationGraph = Make(rig, "animation_graph");
        string soundEvent = Make(rig, "sound_event");
        string effect = Make(rig, "effect");

        Assert.Equal(["res://New Scene.wscn", "res://New Prefab.wprf", "res://New Material.wmat", "res://New Data.wdat", "res://New Curve.wcur", "res://New Strings.wloc", "res://New Font.wfnt", "res://New Physics Material.wphy", "res://New Visual Shader.vshd", "res://New Animation Graph.wagh", "res://New Sound Event.wsfx", "res://New Effect.wfx"],
            new[] { scene, prefab, material, data, curve, strings, font, physics, graph, animationGraph, soundEvent, effect });
        foreach (string path in new[] { scene, prefab, material, data, curve, strings, font, physics, graph, animationGraph, soundEvent, effect })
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
        SoundEventAsset sound = SoundEventAsset.Load(files, soundEvent);
        Assert.False(sound.Uid.IsNone);
        Assert.Empty(sound.Clips);
        Assert.Equal("sfx", sound.Bus);
        EffectAsset puff = EffectAsset.Load(files, effect);
        Assert.False(puff.Uid.IsNone);
        EmitterDesc emitter = Assert.Single(puff.Emitters);
        Assert.True(emitter.Loop);
        Assert.Equal(ParticleBlend.Additive, emitter.Blend);
        GraphDocument document = GraphDocument.Load(files, graph);
        Assert.Equal(AssetFormats.VisualShader, document.Format);
        Assert.Contains(document.Nodes, n => n.Type == "output.surface");
    }

    [Fact]
    public void ASoundEventTemplateMatchesTheFormatsSchemaAndTheMenuOffersIt()
    {
        using var rig = new ProjectRig(schema: s_schema);
        rig.Project.Browser.Navigate("res://");
        var files = rig.Project.Session.Files!;

        Assert.Contains(AssetTemplates.All, t => t.Id == "sound_event" && t.Label == "Sound event" && t.Format == AssetFormats.SoundEvent && !t.NeedsOption);
        string path = Make(rig, "sound_event");
        Assert.Equal("res://New Sound Event.wsfx", path);
        Assert.Contains(rig.Project.Browser.Entries, e => e.Path == path && e.Format == AssetFormats.SoundEvent && e.Icon == BrowserIcon.SoundEvent && e.IsAuthored);
        Assert.Equal("soundevent", AssetKinds.TypeOfPath(path));

        // The document is what the format's schema accepts, read as text or as the cooked XML a pack holds.
        using System.IO.Stream stream = typeof(AssetFormats).Assembly.GetManifestResourceStream(AssetFormats.SoundEvent.SchemaResource!)!;
        using var reader = new StreamReader(stream);
        var schema = new Weft.Content.Xml.SchemaSet();
        schema.LoadText(reader.ReadToEnd(), "sfx.xsd");
        byte[] bytes = files.ReadAllBytes(path);
        Assert.Equal(AssetFormats.SoundEvent.Version, AuthoredDocument.Read(bytes, AssetFormats.SoundEvent, path, schema).Version);
        Assert.Equal(SoundEventAsset.Load(files, path).Uid, AuthoredDocument.Read(Weft.Content.Xml.XmlBinary.Write(Weft.Content.Xml.XmlFile.Read(bytes, path)), AssetFormats.SoundEvent, path, schema).Uid);
    }

    [Fact]
    public void AParticleEffectTemplateMatchesTheFormatsSchemaAndTheMenuOffersIt()
    {
        using var rig = new ProjectRig(schema: s_schema);
        rig.Project.Browser.Navigate("res://");
        var files = rig.Project.Session.Files!;

        Assert.Contains(AssetTemplates.All, t => t.Id == "effect" && t.Label == "Particle effect" && t.Format == AssetFormats.Effect && !t.NeedsOption);
        string path = Make(rig, "effect");
        Assert.Equal("res://New Effect.wfx", path);
        Assert.Contains(rig.Project.Browser.Entries, e => e.Path == path && e.Format == AssetFormats.Effect && e.Icon == BrowserIcon.Effect && e.IsAuthored);
        Assert.Equal("effect", AssetKinds.TypeOfPath(path));

        // The document is what the format's schema accepts, read as text or as the cooked XML a pack holds.
        using System.IO.Stream stream = typeof(AssetFormats).Assembly.GetManifestResourceStream(AssetFormats.Effect.SchemaResource!)!;
        using var reader = new StreamReader(stream);
        var schema = new Weft.Content.Xml.SchemaSet();
        schema.LoadText(reader.ReadToEnd(), "effect.xsd");
        byte[] bytes = files.ReadAllBytes(path);
        Assert.Equal(AssetFormats.Effect.Version, AuthoredDocument.Read(bytes, AssetFormats.Effect, path, schema).Version);
        Assert.Equal(EffectAsset.Load(files, path).Uid, AuthoredDocument.Read(Weft.Content.Xml.XmlBinary.Write(Weft.Content.Xml.XmlFile.Read(bytes, path)), AssetFormats.Effect, path, schema).Uid);
    }

    [Fact]
    public void AVisualShaderAndAnAnimationGraphStartFromTheirRegistryInTheirOwnFormat()
    {
        using var rig = new ProjectRig(schema: s_schema);
        rig.Project.Browser.Navigate("res://");
        var files = rig.Project.Session.Files!;

        GraphDocument shader = GraphDocument.Load(files, Make(rig, "visual_shader"));
        GraphDocument animation = GraphDocument.Load(files, Make(rig, "animation_graph"));

        Assert.Equal(AssetFormats.VisualShader, shader.Format);
        Assert.Contains(shader.Nodes, n => n.Type == MaterialGraphRegistry.SurfaceOutput);
        Assert.Equal(AssetFormats.AnimationGraph, animation.Format);
        Assert.Contains(animation.Nodes, n => n.Type == "output.pose");
        foreach (GraphDocument graph in new[] { shader, animation })
        {
            Assert.False(graph.Uid.IsNone);
            Assert.Equal(graph.Format.Version, graph.Version);
        }

        Assert.NotEqual(shader.Uid, animation.Uid);
        Assert.StartsWith("<VisualShader", files.ReadAllText("res://New Visual Shader.vshd").Replace("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void TheScriptAndShaderTemplatesWriteTheirTextAsItIsWithNoUid()
    {
        using var rig = new ProjectRig(schema: s_schema);
        rig.Project.Browser.Navigate("res://");

        string shader = Make(rig, "shader");
        rig.Project.Browser.Navigate("mod://scene");   // a script is made in a package: in the game's root it asks which
        string script = Make(rig, "script");

        Assert.Equal(["mod://scene/New Script.luau", "res://New Shader.slang"], [script, shader]);
        Assert.Equal(AssetTemplates.ScriptText.ReplaceLineEndings("\n") + "\n", File.ReadAllText(Path.Combine(rig.Root, "game", "packages", "scene", "New Script.luau")));   // LF, even from a CRLF checkout
        Assert.Equal(AssetTemplates.ShaderText.ReplaceLineEndings("\n") + "\n", File.ReadAllText(Path.Combine(rig.Root, "game", "New Shader.slang")));
    }

    [Fact]
    public void TheScriptTemplateIsABehaviourThatRotatesItsEntity()
    {
        // The text the menu writes, run on its own: a session of its own cannot start while the project's is open (RmlUi has one state per process).
        string text;
        using (var rig = new ProjectRig(schema: s_schema))
        {
            rig.Project.Browser.Navigate("mod://scene");
            Make(rig, "script");
            text = File.ReadAllText(Path.Combine(rig.Root, "game", "packages", "scene", "New Script.luau"));
        }

        string dir = Directory.CreateTempSubdirectory("weft-script-template").FullName;
        try
        {
            string file = Path.Combine(dir, "main.luau");
            File.WriteAllText(file, text);
            RunAndCheck(file);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void RunAndCheck(string file)
    {
        // A behaviour module: an entry script that adds it to an entity and runs frames.
        string main = Path.Combine(Path.GetDirectoryName(file)!, "entry.luau");
        File.WriteAllText(main, "local spinner = world:create_entity('spinner')\nworld:set(spinner, world:component('Transform'), { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })\nworld:add_behaviour(spinner, require('./main'), { speed = 180 })\n");
        using Weft.Host.ScriptSession session = Weft.Host.ScriptSession.Start(main.Replace('\\', '/'));   // a compile or runtime error throws
        Weft.Ecs.World world = session.World;
        Weft.Reflection.Entity spinner = world.Lookup("spinner");
        Assert.False(spinner.IsNull);
        System.Numerics.Quaternion before = world.Get<Weft.Ecs.Transform>(spinner).Rotation;

        for (int i = 0; i < 10; i++)
        {
            session.Progress(1f / 60f);
            session.EndFrame();
        }

        Assert.NotEqual(before, world.Get<Weft.Ecs.Transform>(spinner).Rotation);   // its on_update ran
    }

    [Fact]
    public void TheShaderTemplateIsAMaterialShaderThatCompilesThroughTheImporter()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
        using var rig = new ProjectRig(schema: s_schema);
        rig.Project.Browser.Navigate("res://");
        string shader = Make(rig, "shader");
        string text = rig.Project.Session.Files!.ReadAllText(shader);

        Assert.True(MaterialShaderSyntax.IsMaterialShader(text));
        Assert.False(MaterialShaderSyntax.HasEntryPoint(text));
        ImportedProject.Mark(rig.Project);

        byte[] bundle = File.ReadAllBytes(Path.Combine(rig.Root, "game", "imported", "New Shader.slang.wshd"));
        Assert.Equal(["forward", "depth", "shadow", "forwardrt"], Weft.Graphics.Shaders.ShaderBundle.Variants(bundle));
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
