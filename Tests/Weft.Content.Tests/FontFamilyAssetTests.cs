using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Fonts;
using Weft.Content.Import;
using Weft.Content.Packs;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>Font family documents (<c>.wfnt</c>): reading and writing, the schema, the rules of faces and fallbacks, cycles and depth, hostile input, the UID, moves and the cooked pack.</summary>
public class FontFamilyAssetTests
{
    /// <summary>Keeps the images a project names as they are, so that the project has an import (and a cooked pack has its index) without any native library.</summary>
    private sealed class FileImporter : IAssetImporter
    {
        public string Name => "file";

        public IReadOnlyList<string> Extensions { get; } = [".png"];

        public string Fingerprint => "1";

        public ImportResult? Import(ImportContext context) => new(context.Bytes.ToArray(), ".up");
    }

    private sealed class Project : IDisposable
    {
        private readonly TempFolder _folder = new();

        public Project()
        {
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(_folder.Root, writable: true));
            Assets = new AssetDatabase(Files);
        }

        public VirtualFileSystem Files { get; }

        public AssetDatabase Assets { get; }

        public string Root => _folder.Root;

        public void Write(string path, string text) => _folder.Write(path, text.ReplaceLineEndings("\n"));

        public string Read(string path) => File.ReadAllText(Path.Combine(_folder.Root, path)).ReplaceLineEndings("\n");

        public ImportReport Import() => new AssetImporter(Files, [new FileImporter()]).Run();

        public AssetUid UidOf(string path) => AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(_folder.Root, path)));

        public void Dispose() => _folder.Dispose();
    }

    // The document of the manual.
    private const string Example = """
        <FontFamily version="1" uid="uid://4k2m9x7q1w3ze" name="Game Sans">
          <Face file="res://fonts/GameSans-Regular.ttf"/>
          <Face file="res://fonts/GameSans-Bold.ttf" weight="bold"/>
          <Face file="res://fonts/GameSans-Italic.ttf" style="italic"/>
          <Fallback ref="res://fonts/cjk.wfnt"/>
          <Fallback ref="res://fonts/Emoji.otf"/>
        </FontFamily>
        """;

    private static FontFamilyAsset Parse(string text) => FontFamilyAsset.Parse(text.ReplaceLineEndings("\n"), "f.wfnt");

    private static string Refusal(string text) => Assert.Throws<ContentException>(() => Parse(text)).Message;

    private static string Doc(string attributes = "name=\"Game\"", string children = "<Face file=\"res://a.ttf\"/>") => $"<FontFamily {attributes}>{children}</FontFamily>";

    private static string Family(string name, string faces, string fallbacks = "", string uid = "") =>
        $"<FontFamily version=\"1\"{(uid.Length > 0 ? $" uid=\"{uid}\"" : "")} name=\"{name}\">{faces}{fallbacks}</FontFamily>";

    // ---- The format ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ItIsAnAuthoredFormatInTheTableWithItsSchemaEmbedded()
    {
        AssetFormat format = AssetFormats.FontFamily;

        Assert.Same(format, AssetFormats.Find("res://fonts/Game.WFNT"));
        Assert.Equal(AssetFormKind.Authored, format.Kind);
        Assert.Equal("FontFamily", format.RootElement);
        Assert.Equal(1, format.Version);
        Assert.Equal(CookRule.Xml, format.Cook);
        Assert.Contains(".wfnt", AuthoredAssets.Extensions);
        Assert.True(AuthoredAssets.IsAuthored("res://fonts/game.wfnt"));
        Assert.Equal([".wfnt"], AssetFormats.ExtensionsOfType("font"));
        using Stream? schema = typeof(FontFamilyAsset).Assembly.GetManifestResourceStream(format.SchemaResource!);
        Assert.NotNull(schema);
    }

    [Fact]
    public void TheDocumentOfTheManualReadsAsItIsWritten()
    {
        FontFamilyAsset asset = Parse(Example);

        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), asset.Uid);
        Assert.Equal(1, asset.Version);
        Assert.Equal("Game Sans", asset.Name);
        Assert.Equal(
            [
                new FontFace(FontWeight.Regular, FontStyle.Normal, AssetRef.FromPath("res://fonts/GameSans-Regular.ttf")),
                new FontFace(FontWeight.Bold, FontStyle.Normal, AssetRef.FromPath("res://fonts/GameSans-Bold.ttf")),
                new FontFace(FontWeight.Regular, FontStyle.Italic, AssetRef.FromPath("res://fonts/GameSans-Italic.ttf")),
            ],
            asset.Faces);
        Assert.Equal([AssetRef.FromPath("res://fonts/cjk.wfnt"), AssetRef.FromPath("res://fonts/Emoji.otf")], asset.Fallbacks);
    }

    [Fact]
    public void WhatIsLeftOutHasItsDefault()
    {
        FontFamilyAsset asset = Parse(Doc());

        Assert.True(asset.Uid.IsNone);
        Assert.Equal(1, asset.Version);
        Assert.Equal(new FontFace(FontWeight.Regular, FontStyle.Normal, AssetRef.FromPath("res://a.ttf")), Assert.Single(asset.Faces));
        Assert.Empty(asset.Fallbacks);
    }

    [Fact]
    public void AFaceCanNameItsFontByUidOrByPathAndUid()
    {
        FontFamilyAsset asset = Parse(Doc(children: "<Face file=\"uid://4k2m9x7q1w3ze\"/><Face file=\"res://b.otf|uid://5k2m9x7q1w3ze\" weight=\"bold\"/>"));

        Assert.Equal(AssetRef.FromUid(AssetUid.Parse("uid://4k2m9x7q1w3ze")), asset.Faces[0].File);
        Assert.Equal(new AssetRef("res://b.otf", AssetUid.Parse("uid://5k2m9x7q1w3ze")), asset.Faces[1].File);
    }

    [Fact]
    public void ABomAndCommentsAreFine()
    {
        string text = "﻿<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!-- a family -->\n<FontFamily name=\"Game\">\n  <!-- regular --><Face file=\"res://a.ttf\"/>\n</FontFamily>\n";

        Assert.Single(Parse(text).Faces);
        Assert.Single(FontFamilyAsset.Parse(Encoding.UTF8.GetBytes(text), "f.wfnt").Faces);
    }

    [Fact]
    public void ADocumentWritesAndReadsBackTheSame()
    {
        var original = new FontFamilyAsset(
            "Noto Sans JP-2",
            [
                new FontFace(FontWeight.Bold, FontStyle.Italic, new AssetRef("res://f/b i.ttf", AssetUid.Parse("uid://4k2m9x7q1w3ze"))),
                new FontFace(FontWeight.Regular, FontStyle.Normal, AssetRef.FromPath("res://f/r.otf")),
            ],
            [AssetRef.FromPath("res://f/other.wfnt"), AssetRef.FromUid(AssetUid.Parse("uid://5k2m9x7q1w3ze"))])
        {
            Uid = AssetUid.Parse("uid://6k2m9x7q1w3ze"),
        };

        string xml = original.ToXml();
        FontFamilyAsset back = Parse(xml);

        Assert.Equal(original.Uid, back.Uid);
        Assert.Equal(original.Name, back.Name);
        Assert.Equal(original.Faces, back.Faces);
        Assert.Equal(original.Fallbacks, back.Fallbacks);
        Assert.Equal(xml, back.ToXml());
        Assert.Contains("weight=\"bold\"", xml, StringComparison.Ordinal);
        Assert.Contains("style=\"italic\"", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDefaultsAreNotWritten()
    {
        string xml = new FontFamilyAsset("Game", [new FontFace(FontWeight.Regular, FontStyle.Normal, AssetRef.FromPath("res://a.ttf"))]).ToXml();

        Assert.DoesNotContain("weight", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("style", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("uid", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("Fallback", xml, StringComparison.Ordinal);
    }

    // ---- The schema and the rules of faces and fallbacks --------------------------------------------------------------------------

    [Theory]
    [InlineData("<FontFamily name=\"G\"/>", "Face")]
    [InlineData("<FontFamily><Face file=\"res://a.ttf\"/></FontFamily>", "name")]
    [InlineData("<FontFamily name=\"\"><Face file=\"res://a.ttf\"/></FontFamily>", "name")]
    [InlineData("<FontFamily name=\" G\"><Face file=\"res://a.ttf\"/></FontFamily>", "name")]
    [InlineData("<FontFamily name=\"G \"><Face file=\"res://a.ttf\"/></FontFamily>", "name")]
    [InlineData("<FontFamily name=\"G'\"><Face file=\"res://a.ttf\"/></FontFamily>", "name")]
    [InlineData("<FontFamily name=\"G,H\"><Face file=\"res://a.ttf\"/></FontFamily>", "name")]
    [InlineData("<FontFamily name=\"G;H\"><Face file=\"res://a.ttf\"/></FontFamily>", "name")]
    [InlineData("<FontFamily name=\"G{\"><Face file=\"res://a.ttf\"/></FontFamily>", "name")]
    [InlineData("<FontFamily name=\"G&#9;H\"><Face file=\"res://a.ttf\"/></FontFamily>", "name")]
    [InlineData("<FontFamily name=\"G\"><Face/></FontFamily>", "file")]
    [InlineData("<FontFamily name=\"G\"><Face file=\"\"/></FontFamily>", "file")]
    [InlineData("<FontFamily name=\"G\"><Face file=\"res://a.ttf\" weight=\"light\"/></FontFamily>", "light")]
    [InlineData("<FontFamily name=\"G\"><Face file=\"res://a.ttf\" weight=\"700\"/></FontFamily>", "700")]
    [InlineData("<FontFamily name=\"G\"><Face file=\"res://a.ttf\" style=\"oblique\"/></FontFamily>", "oblique")]
    [InlineData("<FontFamily name=\"G\"><Face file=\"res://a.ttf\" size=\"12\"/></FontFamily>", "size")]
    [InlineData("<FontFamily name=\"G\"><Face file=\"res://a.ttf\"/><Fallback/></FontFamily>", "ref")]
    [InlineData("<FontFamily name=\"G\"><Face file=\"res://a.ttf\"/><Glyph/></FontFamily>", "Glyph")]
    [InlineData("<FontFamily name=\"G\" uid=\"uid://nope\"><Face file=\"res://a.ttf\"/></FontFamily>", "nope")]
    [InlineData("<FontFamily name=\"G\" size=\"12\"><Face file=\"res://a.ttf\"/></FontFamily>", "size")]
    [InlineData("<FontFamily name=\"G\" version=\"0\"><Face file=\"res://a.ttf\"/></FontFamily>", "version")]
    [InlineData("<FontFamily name=\"G\" version=\"one\"><Face file=\"res://a.ttf\"/></FontFamily>", "one")]
    public void TheSchemaRefusesWhatItDoesNotDescribe(string text, string mention)
    {
        string message = Refusal(text);

        Assert.Contains(mention, message, StringComparison.Ordinal);
        Assert.Contains("f.wfnt", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADocumentThatIsNotAFontFamilyOrIsNewerIsRefused()
    {
        Assert.Contains("not a font family", Refusal("<Curve><Key time=\"0\" value=\"0\"/></Curve>"), StringComparison.Ordinal);
        Assert.Contains("version 2", Refusal(Doc("name=\"G\" version=\"2\"")), StringComparison.Ordinal);
    }

    [Fact]
    public void AFaceNeedsAFontFileAndAFallbackAFamilyOrAFontFile()
    {
        string face = Refusal(Doc(children: "<Face file=\"res://a.png\"/>"));
        string family = Refusal(Doc(children: "<Face file=\"res://a.wfnt\"/>"));
        string fallback = Refusal(Doc(children: "<Face file=\"res://a.ttf\"/><Fallback ref=\"res://a.png\"/>"));

        Assert.Contains("not the kind of file", face, StringComparison.Ordinal);
        Assert.Contains("line 1", face, StringComparison.Ordinal);
        Assert.Contains(".ttf or .otf", family, StringComparison.Ordinal);
        Assert.Contains("not the kind of file", fallback, StringComparison.Ordinal);
        Assert.Contains(".wfnt", fallback, StringComparison.Ordinal);
        Assert.Contains("not an asset reference", Refusal(Doc(children: "<Face file=\"uid://zzz\"/>")), StringComparison.Ordinal);
        Assert.Contains("not an asset reference", Refusal(Doc(children: "<Face file=\"a|b|c\"/>")), StringComparison.Ordinal);
    }

    [Fact]
    public void AWeightAndAStyleHaveOneFaceAndTheMessageSaysWhere()
    {
        string message = Refusal("<FontFamily name=\"G\">\n<Face file=\"res://a.ttf\"/>\n<Face file=\"res://b.ttf\" weight=\"bold\"/>\n<Face file=\"res://c.ttf\" weight=\"regular\" style=\"normal\"/>\n</FontFamily>");

        Assert.Contains("line 4", message, StringComparison.Ordinal);
        Assert.Contains("line 2", message, StringComparison.Ordinal);
        Assert.Contains("regular normal", message, StringComparison.Ordinal);
        Assert.Equal(4, Parse(Doc(children: "<Face file=\"res://a.ttf\"/><Face file=\"res://b.ttf\" weight=\"bold\"/><Face file=\"res://c.ttf\" style=\"italic\"/><Face file=\"res://d.ttf\" weight=\"bold\" style=\"italic\"/>")).Faces.Count);
    }

    [Fact]
    public void TheMostFallbacksAreFineAndOneMoreIsRefused()
    {
        string Fallbacks(int count) => string.Concat(Enumerable.Range(0, count).Select(i => $"<Fallback ref=\"res://f{i}.ttf\"/>"));

        Assert.Equal(FontFamilyAsset.MaxFallbacks, Parse(Doc(children: "<Face file=\"res://a.ttf\"/>" + Fallbacks(FontFamilyAsset.MaxFallbacks))).Fallbacks.Count);
        Assert.NotEmpty(Refusal(Doc(children: "<Face file=\"res://a.ttf\"/>" + Fallbacks(FontFamilyAsset.MaxFallbacks + 1))));
    }

    [Fact]
    public void ANameIsOneRCSSCanCarry()
    {
        Assert.True(FontFamilyAsset.IsValidName("Game"));
        Assert.True(FontFamilyAsset.IsValidName("Noto Sans CJK JP"));
        Assert.True(FontFamilyAsset.IsValidName("Pixel_Font-2.1+"));
        Assert.True(FontFamilyAsset.IsValidName("ゴシック"));
        Assert.True(FontFamilyAsset.IsValidName(new string('a', FontFamilyAsset.MaxNameLength)));
        Assert.False(FontFamilyAsset.IsValidName(new string('a', FontFamilyAsset.MaxNameLength + 1)));
        Assert.False(FontFamilyAsset.IsValidName(""));
        Assert.False(FontFamilyAsset.IsValidName(" a"));
        Assert.False(FontFamilyAsset.IsValidName("a "));
        Assert.False(FontFamilyAsset.IsValidName("a\"b"));
        Assert.False(FontFamilyAsset.IsValidName("a'b"));
        Assert.False(FontFamilyAsset.IsValidName("a,b"));
        Assert.False(FontFamilyAsset.IsValidName("a;b"));
        Assert.False(FontFamilyAsset.IsValidName("a\nb"));
        Assert.False(FontFamilyAsset.IsValidName("a\u0000b"));
    }

    [Fact]
    public void TheConstructorAppliesTheSameRules()
    {
        FontFace face = new(FontWeight.Regular, FontStyle.Normal, AssetRef.FromPath("res://a.ttf"));

        Assert.Throws<ArgumentException>(() => new FontFamilyAsset("a;b", [face]));
        Assert.Throws<ArgumentException>(() => new FontFamilyAsset("G", []));
        Assert.Throws<ArgumentException>(() => new FontFamilyAsset("G", [face, face]));
        Assert.Throws<ArgumentException>(() => new FontFamilyAsset("G", [new FontFace(FontWeight.Regular, FontStyle.Normal, AssetRef.FromPath("res://a.png"))]));
        Assert.Throws<ArgumentException>(() => new FontFamilyAsset("G", [new FontFace(FontWeight.Regular, FontStyle.Normal, default)]));
        Assert.Throws<ArgumentException>(() => new FontFamilyAsset("G", [face], [AssetRef.FromPath("res://a.png")]));
        Assert.Throws<ArgumentException>(() => new FontFamilyAsset("G", [face], Enumerable.Repeat(AssetRef.FromPath("res://a.ttf"), FontFamilyAsset.MaxFallbacks + 1)));
        Assert.Throws<ArgumentNullException>(() => new FontFamilyAsset(null!, [face]));
    }

    [Fact]
    public void ANotWellFormedDocumentIsAContentError() =>
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse("<FontFamily name=\"G\"><Face file=\"res://a.ttf\"></FontFamily>")));

    // ---- Hostile input ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ADocumentOverTheSizeLimitIsRefusedBeforeItIsParsed()
    {
        string text = Doc() + new string(' ', FontFamilyAsset.MaxBytes);

        Assert.Contains("larger than", Refusal(text), StringComparison.Ordinal);
        Assert.Contains("larger than", Assert.Throws<ContentException>(() => FontFamilyAsset.Parse(Encoding.UTF8.GetBytes(text).AsSpan(), "f.wfnt")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadNeverReadsMoreThanTheLimit()
    {
        using var project = new Project();
        project.Write("big.wfnt", Doc() + new string('x', FontFamilyAsset.MaxBytes));
        project.Write("small.wfnt", Doc());

        Assert.Contains("larger than", Assert.Throws<ContentException>(() => FontFamilyAsset.Load(project.Files, "res://big.wfnt")).Message, StringComparison.Ordinal);
        Assert.Single(FontFamilyAsset.Load(project.Files, "res://small.wfnt").Faces);
        Assert.Throws<FileNotFoundException>(() => FontFamilyAsset.Load(project.Files, "res://missing.wfnt"));
    }

    [Fact]
    public void ManyFacesAndLongTextsAreRefused()
    {
        string manyFaces = Doc(children: string.Concat(Enumerable.Repeat("<Face file=\"res://a.ttf\"/>", 5000)));
        string longName = Doc($"name=\"{new string('a', 5000)}\"");
        string longRef = Doc(children: $"<Face file=\"res://{new string('a', 5000)}.ttf\"/>");

        Assert.NotEmpty(Refusal(manyFaces));
        Assert.NotEmpty(Refusal(longName));
        Assert.NotEmpty(Refusal(longRef));
    }

    [Fact]
    public void DeeplyNestedAndDoctypeDocumentsAreRefused()
    {
        string deep = "<FontFamily name=\"G\"><Face file=\"res://a.ttf\">" + string.Concat(Enumerable.Repeat("<A>", 500)) + string.Concat(Enumerable.Repeat("</A>", 500)) + "</Face></FontFamily>";

        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse(deep)));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse("<!DOCTYPE FontFamily [<!ENTITY x \"res://a.ttf\">]><FontFamily name=\"G\"><Face file=\"&x;\"/></FontFamily>")));
    }

    [Fact]
    public void GarbageIsAContentErrorNotACrash()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Doc()));

        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => FontFamilyAsset.Parse(cooked.AsSpan(0, cooked.Length - 3), "f.wfnt")));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => FontFamilyAsset.Parse([0xFF, 0xFE, 0x00, 0x01], "f.wfnt")));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => FontFamilyAsset.Parse([], "f.wfnt")));
    }

    [Fact]
    public void ARandomlyDamagedDocumentIsNeverAnythingButAContentError()
    {
        var random = new Random(11);
        byte[] text = Encoding.UTF8.GetBytes(Example.ReplaceLineEndings("\n"));
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Example.ReplaceLineEndings("\n")));
        foreach (byte[] source in new[] { text, cooked })
        {
            for (int i = 0; i < 300; i++)
            {
                byte[] damaged = (byte[])source.Clone();
                for (int k = random.Next(1, 4); k > 0; k--)
                {
                    damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
                }

                Exception? error = Record.Exception(() => FontFamilyAsset.Parse(damaged, "f.wfnt"));
                Assert.True(error is null or ContentException, error?.ToString());
            }
        }
    }

    [Fact]
    public void ControlCharactersInACookedNameAreRefused()
    {
        XmlNode node = XmlNode.Parse(Doc());
        node.SetAttribute("name", "bad\nname");
        byte[] cooked = XmlBinary.Write(node);

        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => FontFamilyAsset.Parse(cooked, "f.wfnt")));
    }

    // ---- Resolving: fallbacks, cycles and depth -----------------------------------------------------------------------------------

    private static void WriteFonts(Project project, params string[] names)
    {
        foreach (string name in names)
        {
            project.Write("fonts/" + name, "font " + name);
        }
    }

    private static string Face(string name, string attributes = "") => $"<Face file=\"res://fonts/{name}\" {attributes}/>";

    private static string Fallback(string name) => $"<Fallback ref=\"res://fonts/{name}\"/>";

    [Fact]
    public void AFamilyResolvesToItsFacesAndItsFallbacksInOrder()
    {
        using var project = new Project();
        WriteFonts(project, "game-r.ttf", "game-b.ttf", "cjk-r.ttf", "cjk-b.otf", "emoji.otf", "sym.ttf");
        project.Write("fonts/game.wfnt", Family("Game", Face("game-r.ttf") + Face("game-b.ttf", "weight=\"bold\""), Fallback("cjk.wfnt") + Fallback("emoji.otf")));
        project.Write("fonts/cjk.wfnt", Family("CJK", Face("cjk-r.ttf") + Face("cjk-b.otf", "weight=\"bold\""), Fallback("sym.ttf")));

        FontFamilyPlan plan = FontFamilies.Resolve(project.Assets, "res://fonts/game.wfnt");

        Assert.Equal("Game", plan.Name);
        Assert.Equal(
            [
                new PlannedFace("Game", FontWeight.Regular, FontStyle.Normal, "res://fonts/game-r.ttf", false),
                new PlannedFace("Game", FontWeight.Bold, FontStyle.Normal, "res://fonts/game-b.ttf", false),
                new PlannedFace("CJK", FontWeight.Regular, FontStyle.Normal, "res://fonts/cjk-r.ttf", true),
                new PlannedFace("CJK", FontWeight.Bold, FontStyle.Normal, "res://fonts/cjk-b.otf", true),
                new PlannedFace("Game fallback 1", FontWeight.Regular, FontStyle.Normal, "res://fonts/sym.ttf", true),
                new PlannedFace("Game fallback 2", FontWeight.Regular, FontStyle.Normal, "res://fonts/emoji.otf", true),
            ],
            plan.Faces);
    }

    [Fact]
    public void AFamilyReachedTwoWaysIsInThePlanOnce()
    {
        using var project = new Project();
        WriteFonts(project, "a.ttf", "b.ttf", "c.ttf", "d.ttf");
        project.Write("fonts/a.wfnt", Family("A", Face("a.ttf"), Fallback("b.wfnt") + Fallback("c.wfnt")));
        project.Write("fonts/b.wfnt", Family("B", Face("b.ttf"), Fallback("d.wfnt")));
        project.Write("fonts/c.wfnt", Family("C", Face("c.ttf"), Fallback("d.wfnt") + Fallback("b.ttf")));
        project.Write("fonts/d.wfnt", Family("D", Face("d.ttf")));

        FontFamilyPlan plan = FontFamilies.Resolve(project.Assets, "res://fonts/a.wfnt");

        Assert.Equal(["res://fonts/a.ttf", "res://fonts/b.ttf", "res://fonts/d.ttf", "res://fonts/c.ttf"], plan.Faces.Select(f => f.Path));
    }

    [Fact]
    public void AFallbackIsFoundByItsUidAfterItMoved()
    {
        using var project = new Project();
        WriteFonts(project, "a.ttf", "b.ttf");
        project.Write("fonts/a.wfnt", Family("A", Face("a.ttf"), "<Fallback ref=\"res://fonts/b.wfnt|uid://4k2m9x7q1w3ze\"/>"));
        project.Write("elsewhere/b.wfnt", Family("B", "<Face file=\"res://fonts/b.ttf\"/>", uid: "uid://4k2m9x7q1w3ze"));
        project.Assets.Refresh();

        FontFamilyPlan plan = FontFamilies.Resolve(project.Assets, "res://fonts/a.wfnt");

        Assert.Equal(["A", "B"], plan.Faces.Select(f => f.Family));
    }

    [Fact]
    public void ACycleIsRefusedWhateverItsLength()
    {
        using var project = new Project();
        WriteFonts(project, "a.ttf", "b.ttf", "c.ttf");
        project.Write("fonts/self.wfnt", Family("Self", Face("a.ttf"), Fallback("self.wfnt")));
        project.Write("fonts/a.wfnt", Family("A", Face("a.ttf"), Fallback("b.wfnt")));
        project.Write("fonts/b.wfnt", Family("B", Face("b.ttf"), Fallback("c.wfnt")));
        project.Write("fonts/c.wfnt", Family("C", Face("c.ttf"), Fallback("a.wfnt")));

        string self = Assert.Throws<ContentException>(() => FontFamilies.Resolve(project.Assets, "res://fonts/self.wfnt")).Message;
        string loop = Assert.Throws<ContentException>(() => FontFamilies.Resolve(project.Assets, "res://fonts/a.wfnt")).Message;
        string entered = Assert.Throws<ContentException>(() => FontFamilies.Resolve(project.Assets, "res://fonts/b.wfnt")).Message;

        Assert.Contains("circle", self, StringComparison.Ordinal);
        Assert.Contains("Self -> Self", self, StringComparison.Ordinal);
        Assert.Contains("A -> B -> C -> A", loop, StringComparison.Ordinal);
        Assert.Contains("B -> C -> A -> B", entered, StringComparison.Ordinal);
    }

    [Fact]
    public void ACycleIsFoundByUidWhenThePathsDiffer()
    {
        using var project = new Project();
        WriteFonts(project, "a.ttf", "b.ttf");
        project.Write("fonts/a.wfnt", Family("A", Face("a.ttf"), "<Fallback ref=\"res://fonts/b.wfnt\"/>", uid: "uid://4k2m9x7q1w3ze"));
        project.Write("fonts/b.wfnt", Family("B", Face("b.ttf"), "<Fallback ref=\"res://old/a.wfnt|uid://4k2m9x7q1w3ze\"/>"));
        project.Assets.Refresh();

        Assert.Contains("circle", Assert.Throws<ContentException>(() => FontFamilies.Resolve(project.Assets, "res://fonts/a.wfnt")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AChainIsRefusedWhenItIsTooDeep()
    {
        using var project = new Project();
        int levels = FontFamilies.MaxDepth + 2;
        for (int i = 0; i < levels; i++)
        {
            WriteFonts(project, $"f{i}.ttf");
            project.Write($"fonts/l{i}.wfnt", Family($"L{i}", Face($"f{i}.ttf"), i + 1 < levels ? Fallback($"l{i + 1}.wfnt") : ""));
        }

        // The family that is asked for and MaxDepth families below it are fine; one more is not.
        Assert.Equal(FontFamilies.MaxDepth + 1, FontFamilies.Resolve(project.Assets, "res://fonts/l1.wfnt").Faces.Count);
        string message = Assert.Throws<ContentException>(() => FontFamilies.Resolve(project.Assets, "res://fonts/l0.wfnt")).Message;

        Assert.Contains("deep", message, StringComparison.Ordinal);
        Assert.Contains("L0", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingFileOrAWrongKindOfFallbackIsRefusedWithTheFamilysName()
    {
        using var project = new Project();
        WriteFonts(project, "a.ttf");
        project.Write("fonts/nofont.wfnt", Family("N", Face("missing.ttf")));
        project.Write("fonts/nofallback.wfnt", Family("N", Face("a.ttf"), Fallback("missing.wfnt")));
        project.Write("fonts/brokenfallback.wfnt", Family("N", Face("a.ttf"), Fallback("broken.wfnt")));
        project.Write("fonts/broken.wfnt", "<FontFamily name=\"B\"/>");

        Assert.Contains("does not exist", Assert.Throws<ContentException>(() => FontFamilies.Resolve(project.Assets, "res://fonts/nofont.wfnt")).Message, StringComparison.Ordinal);
        string fallback = Assert.Throws<ContentException>(() => FontFamilies.Resolve(project.Assets, "res://fonts/nofallback.wfnt")).Message;
        Assert.Contains("does not exist", fallback, StringComparison.Ordinal);
        Assert.Contains("nofallback.wfnt", fallback, StringComparison.Ordinal);
        Assert.Contains("broken.wfnt", Assert.Throws<ContentException>(() => FontFamilies.Resolve(project.Assets, "res://fonts/brokenfallback.wfnt")).Message, StringComparison.Ordinal);
        Assert.Throws<FileNotFoundException>(() => FontFamilies.Resolve(project.Assets, "res://fonts/absent.wfnt"));
    }

    [Fact]
    public void APlanOfTooManyFontFilesIsRefused()
    {
        using var project = new Project();
        int families = 5;
        string fallbacks = "";
        for (int i = 0; i < families; i++)
        {
            fallbacks += Fallback($"f{i}.wfnt");
            string files = string.Concat(Enumerable.Range(0, 16).Select(j => $"<Fallback ref=\"res://fonts/x{i}_{j}.ttf\"/>"));
            for (int j = 0; j < 16; j++)
            {
                project.Write($"fonts/x{i}_{j}.ttf", "x");
            }

            project.Write($"fonts/f{i}.wfnt", Family($"F{i}", Face("x" + i + "_0.ttf"), files));
        }

        project.Write("fonts/main.wfnt", Family("Main", Face("x0_0.ttf"), fallbacks));

        Assert.Contains("more than", Assert.Throws<ContentException>(() => FontFamilies.Resolve(project.Assets, "res://fonts/main.wfnt")).Message, StringComparison.Ordinal);
    }

    // ---- The UID, moves, the cooked pack --------------------------------------------------------------------------------------------

    private static Project WithFamily()
    {
        var project = new Project();
        WriteFonts(project, "game-r.ttf", "game-b.ttf", "emoji.otf");
        project.Write("fonts/game.wfnt", "<FontFamily version=\"1\" name=\"Game\">\n  <Face file=\"res://fonts/game-r.ttf\"/>\n  <Face file=\"res://fonts/game-b.ttf\" weight=\"bold\"/>\n  <Fallback ref=\"res://fonts/emoji.otf\"/>\n</FontFamily>\n");
        project.Write("ui/goblin.png", "goblin");
        project.Write("data/menu.wdat", "<Menu version=\"1\" font=\"res://fonts/game.wfnt\"/>\n");
        project.Import();
        AssetUid family = project.Assets.UidOf("res://fonts/game.wfnt");
        project.Write("data/menu.wdat", project.Read("data/menu.wdat").Replace("res://fonts/game.wfnt", $"res://fonts/game.wfnt|{family}", StringComparison.Ordinal));
        return project;
    }

    [Fact]
    public void ImportGivesAFamilyItsUidInTheDocumentAndKeepsWhatWasWritten()
    {
        using Project project = WithFamily();

        AssetUid uid = project.UidOf("fonts/game.wfnt");

        Assert.False(uid.IsNone);
        Assert.Equal(uid, FontFamilyAsset.Load(project.Files, "res://fonts/game.wfnt").Uid);
        Assert.Equal(uid, project.Assets.UidOf("res://fonts/game.wfnt"));
        Assert.StartsWith("<FontFamily version=\"1\"", project.Read("fonts/game.wfnt"), StringComparison.Ordinal);
        Assert.Contains($"uid=\"{uid}\"", project.Read("fonts/game.wfnt"), StringComparison.Ordinal);
        Assert.Equal("res://fonts/game.wfnt", project.Assets.Resolve(AssetRef.FromUid(uid)));
    }

    [Fact]
    public void TheUidStaysWhenTheFileIsImportedAgainOrMovedAndWhatNamesItFollows()
    {
        using Project project = WithFamily();
        AssetUid uid = project.UidOf("fonts/game.wfnt");
        string before = project.Read("data/menu.wdat");

        project.Import();
        MoveReport moved = project.Assets.Move("res://fonts/game.wfnt", "res://fonts/ui/game.wfnt");

        Assert.True(moved.Applied);
        Assert.Equal(uid, project.UidOf("fonts/ui/game.wfnt"));
        Assert.Equal(uid, FontFamilyAsset.Load(project.Files, "res://fonts/ui/game.wfnt").Uid);
        Assert.Equal("res://fonts/ui/game.wfnt", project.Assets.Resolve(AssetRef.FromUid(uid)));
        Assert.Equal(["res://data/menu.wdat"], moved.References.Documents);
        Assert.Equal(before.Replace("res://fonts/game.wfnt|", "res://fonts/ui/game.wfnt|", StringComparison.Ordinal), project.Read("data/menu.wdat"));
    }

    [Fact]
    public void MovingAFontFileRewritesTheFaceAndTheFallbackThatNameIt()
    {
        using Project project = WithFamily();
        AssetUid uid = project.UidOf("fonts/game.wfnt");

        MoveReport face = project.Assets.Move("res://fonts/game-b.ttf", "res://fonts/bold/GameBold.ttf");
        MoveReport fallback = project.Assets.Move("res://fonts/emoji.otf", "res://fonts/emoji/Emoji.otf");

        Assert.True(face.Applied);
        Assert.True(fallback.Applied);
        Assert.Equal(["res://fonts/game.wfnt"], face.References.Documents);
        Assert.Equal(["res://fonts/game.wfnt"], fallback.References.Documents);
        FontFamilyAsset asset = FontFamilyAsset.Load(project.Files, "res://fonts/game.wfnt");
        Assert.Equal(uid, asset.Uid);
        Assert.Equal("res://fonts/game-r.ttf", asset.Faces[0].File.Path);
        Assert.Equal("res://fonts/bold/GameBold.ttf", asset.Faces[1].File.Path);
        Assert.Equal(FontWeight.Bold, asset.Faces[1].Weight);
        Assert.Equal("res://fonts/emoji/Emoji.otf", asset.Fallbacks[0].Path);
        Assert.Equal(["res://fonts/game-r.ttf", "res://fonts/bold/GameBold.ttf", "res://fonts/emoji/Emoji.otf"], FontFamilies.Resolve(project.Assets, "res://fonts/game.wfnt").Faces.Select(f => f.Path));
    }

    [Fact]
    public void MovingAFamilyRewritesTheFallbackOfAnother()
    {
        using var project = new Project();
        WriteFonts(project, "a.ttf", "b.ttf");
        project.Write("fonts/a.wfnt", Family("A", Face("a.ttf"), Fallback("b.wfnt")));
        project.Write("fonts/b.wfnt", Family("B", Face("b.ttf")));
        project.Import();

        MoveReport moved = project.Assets.Move("res://fonts/b.wfnt", "res://fonts/more/b.wfnt");

        Assert.Equal(["res://fonts/a.wfnt"], moved.References.Documents);
        Assert.Contains("res://fonts/more/b.wfnt", project.Read("fonts/a.wfnt"), StringComparison.Ordinal);
        Assert.Equal(["A", "B"], FontFamilies.Resolve(project.Assets, "res://fonts/a.wfnt").Faces.Select(f => f.Family));
    }

    [Fact]
    public void AFamilyMovedByHandIsFoundByItsUid()
    {
        using Project project = WithFamily();
        AssetUid uid = project.UidOf("fonts/game.wfnt");
        Directory.CreateDirectory(Path.Combine(project.Root, "elsewhere"));
        File.Move(Path.Combine(project.Root, "fonts", "game.wfnt"), Path.Combine(project.Root, "elsewhere", "g.wfnt"));
        project.Assets.Refresh();

        Assert.Equal("res://elsewhere/g.wfnt", project.Assets.Resolve(new AssetRef("res://fonts/game.wfnt", uid)));
    }

    [Fact]
    public void ACookedPackHoldsAFamilyAsBinaryXmlThatReadsBackTheSameAndResolves()
    {
        using Project project = WithFamily();
        using var outFolder = new TempFolder();
        string output = Path.Combine(outFolder.Root, "game.wpak");

        PackReport report = GamePacker.Pack(new PackRequest { Folder = project.Root, Output = output, Cooked = true });

        using var pack = PackSource.Open(report.Parts[0]);
        var files = new VirtualFileSystem();
        files.Mount("res://", pack);
        byte[] cooked = files.ReadAllBytes("res://fonts/game.wfnt");
        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(3, report.CookedDocuments); // the family, the data record and the UID list

        FontFamilyAsset fromPack = FontFamilyAsset.Load(files, "res://fonts/game.wfnt");
        FontFamilyAsset fromFolder = FontFamilyAsset.Load(project.Files, "res://fonts/game.wfnt");
        Assert.Equal(fromFolder.ToXml(), fromPack.ToXml());
        Assert.Equal(project.UidOf("fonts/game.wfnt"), fromPack.Uid);
        Assert.Equal(fromPack.Uid, AuthoredAssets.ReadUid(cooked));
        FontFamilyPlan plan = FontFamilies.Resolve(new AssetDatabase(files), "res://fonts/game.wfnt");
        Assert.Equal(FontFamilies.Resolve(project.Assets, "res://fonts/game.wfnt"), plan, new PlanComparer());
        Assert.Equal(3, plan.Faces.Count);
    }

    private sealed class PlanComparer : IEqualityComparer<FontFamilyPlan>
    {
        public bool Equals(FontFamilyPlan? x, FontFamilyPlan? y) => x is not null && y is not null && x.Name == y.Name && x.Faces.SequenceEqual(y.Faces);

        public int GetHashCode(FontFamilyPlan obj) => obj.Name.GetHashCode(StringComparison.Ordinal);
    }

    [Fact]
    public void AFamilyParsedFromCookedBytesIsTheOneParsedFromText()
    {
        string text = Example.ReplaceLineEndings("\n");
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(text));

        FontFamilyAsset fromCooked = FontFamilyAsset.Parse(cooked, "f.wfnt");

        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(Parse(text).ToXml(), fromCooked.ToXml());
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), AuthoredAssets.ReadUid(cooked));
    }
}
