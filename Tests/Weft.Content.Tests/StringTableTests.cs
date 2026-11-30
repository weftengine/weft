using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Localization;
using Weft.Content.Packages;
using Weft.Content.Packs;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>String tables (<c>.wloc</c>): reading and writing, the schema, plural forms and placeholders, hostile input, the UID, moves and the cooked pack.</summary>
public class StringTableTests
{
    /// <summary>Keeps the images a record names as they are, so that the project has an import (and a cooked pack has its index) without any native library.</summary>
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

        public void Write(string path, string text) => _folder.Write(path, text);

        public string Read(string path) => File.ReadAllText(Path.Combine(_folder.Root, path));

        public ImportReport Import() => new AssetImporter(Files, [new FileImporter()]).Run();

        public AssetUid UidOf(string path) => AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(_folder.Root, path)));

        public void Dispose() => _folder.Dispose();
    }

    // The document of the manual. The source file of a test may have been checked out with CRLF line ends: a fixture is compared with LF ones.
    private static string Example => """
        <Strings version="1" uid="uid://4k2m9x7q1w3ze" lang="fr">
          <String id="menu.play" note="The button of the main menu.">Jouer</String>
          <String id="menu.quit">Quitter</String>
          <Plural id="inventory.coins" note="{count} is the number of coins the player holds.">
            <Form category="one">{count} pièce</Form>
            <Form category="other">{count} pièces</Form>
          </Plural>
          <String id="hud.braces">Utilise {{ et }} pour une accolade, {player}.</String>
        </Strings>
        """.ReplaceLineEndings("\n");

    private static StringTable Parse(string text) => StringTable.Parse(text, "fr.wloc");

    private static string Refusal(string text) => Assert.Throws<ContentException>(() => Parse(text)).Message;

    private static string Doc(string body = "", string attributes = "lang=\"en\"") => $"<Strings {attributes}>{body}</Strings>";

    // ---- The format ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ItIsAnAuthoredFormatInTheTableWithItsSchemaEmbedded()
    {
        AssetFormat format = AssetFormats.Strings;

        Assert.Same(format, AssetFormats.Find("res://text/fr.WLOC"));
        Assert.Equal(AssetFormKind.Authored, format.Kind);
        Assert.Equal("Strings", format.RootElement);
        Assert.Equal(1, format.Version);
        Assert.Equal(CookRule.Xml, format.Cook);
        Assert.Contains(".wloc", AuthoredAssets.Extensions);
        Assert.True(AuthoredAssets.IsAuthored("res://text/fr.wloc"));
        Assert.Equal([".wloc"], AssetFormats.ExtensionsOfType("strings"));
        using Stream? schema = typeof(StringTable).Assembly.GetManifestResourceStream(format.SchemaResource!);
        Assert.NotNull(schema);
    }

    [Fact]
    public void TheDocumentOfTheManualReadsAsItIsWritten()
    {
        StringTable table = Parse(Example);

        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), table.Uid);
        Assert.Equal(1, table.Version);
        Assert.Equal("fr", table.Language);
        Assert.Equal(["menu.play", "menu.quit", "inventory.coins", "hud.braces"], table.Entries.Select(e => e.Id));

        StringEntry play = table.Find("menu.play")!;
        Assert.Equal("Jouer", play.Text);
        Assert.Equal("The button of the main menu.", play.Note);
        Assert.False(play.IsPlural);
        Assert.Empty(play.Forms);
        Assert.Empty(play.Placeholders);

        StringEntry coins = table.Find("inventory.coins")!;
        Assert.True(coins.IsPlural);
        Assert.Equal([new PluralForm(PluralCategory.One, "{count} pièce"), new PluralForm(PluralCategory.Other, "{count} pièces")], coins.Forms);
        Assert.Equal("{count} pièces", coins.Text); // the other form is what a lookup without a number gives
        Assert.Equal(["count"], coins.Placeholders);
        Assert.Equal("{count} pièce", coins.Form(PluralCategory.One));
        Assert.Equal("{count} pièces", coins.Form(PluralCategory.Few)); // a category the entry has no form for is other

        StringEntry braces = table.Find("hud.braces")!;
        Assert.Equal(["player"], braces.Placeholders);
        Assert.Equal("Utilise {{ et }} pour une accolade, {player}.", braces.Text); // the text is stored as written: filling in is done where text is shown
        Assert.Null(table.Find("nothing"));
        Assert.True(table.Contains("menu.quit"));
        Assert.Equal(4, table.Count);
    }

    [Fact]
    public void WhatIsLeftOutHasItsDefault()
    {
        StringTable table = Parse(Doc("<String id=\"a\">x</String>"));

        Assert.True(table.Uid.IsNone);
        Assert.Equal(1, table.Version);
        Assert.Equal("", table.Find("a")!.Note);
        Assert.Empty(Parse(Doc()).Entries);
    }

    [Fact]
    public void ATextIsTrimmedKeepsItsInnerWhiteSpaceAndMayBeEmpty()
    {
        StringTable table = Parse(Doc("<String id=\"a\">  one\n  two\tthree  </String><String id=\"b\"/><String id=\"c\">  </String><String id=\"d\"><![CDATA[<b>bold</b> & more]]></String>"));

        Assert.Equal("one\n  two\tthree", table.Find("a")!.Text);
        Assert.Equal("", table.Find("b")!.Text);
        Assert.Equal("", table.Find("c")!.Text);
        Assert.Equal("<b>bold</b> & more", table.Find("d")!.Text);
    }

    [Fact]
    public void ABomAndCommentsAreFine()
    {
        string text = "\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!-- english -->\n<Strings lang=\"en\">\n  <!-- first --><String id=\"a\">A</String>\n  <String id=\"b\">B</String>\n</Strings>\n";

        Assert.Equal(2, Parse(text).Count);
        Assert.Equal(2, StringTable.Parse(Encoding.UTF8.GetBytes(text), "en.wloc").Count);
    }

    [Fact]
    public void ATableWritesAndReadsBackTheSame()
    {
        var original = new StringTable("zh-Hans-CN",
        [
            new StringEntry("a.b-c:d/e", "A <tag> & \"quotes\"\nsecond line\twith a tab", "a note with <angle> brackets & \"quotes\"\nand a line"),
            new StringEntry("count", [new PluralForm(PluralCategory.Other, "{n} 个"), new PluralForm(PluralCategory.Zero, "无 {n}"), new PluralForm(PluralCategory.Many, "{n} 个")], "n"),
            new StringEntry("empty", ""),
            new StringEntry("braces", "{{literal}} {x} {x} {y_2}"),
        ])
        { Uid = AssetUid.Parse("uid://4k2m9x7q1w3ze") };

        string xml = original.ToXml();
        StringTable back = Parse(xml);

        Assert.Equal(original.Uid, back.Uid);
        Assert.Equal("zh-Hans-CN", back.Language);
        Assert.Equal(original.Entries.Select(e => (e.Id, e.Text, e.Note, e.IsPlural)), back.Entries.Select(e => (e.Id, e.Text, e.Note, e.IsPlural)));
        Assert.Equal(original.Find("count")!.Forms, back.Find("count")!.Forms);
        Assert.Equal(["x", "y_2"], back.Find("braces")!.Placeholders);
        Assert.Equal(xml, back.ToXml());
        Assert.Equal([PluralCategory.Zero, PluralCategory.Many, PluralCategory.Other], back.Find("count")!.Forms.Select(f => f.Category)); // in the order of the categories, whatever order they were given in
        Assert.Contains("<String id=\"empty\"/>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void TheManualsDocumentWritesBackAsItIsWritten()
    {
        Assert.Equal(Example + "\n", Parse(Example).ToXml().Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Fact]
    public void TheDefaultsAreNotWritten()
    {
        string xml = new StringTable("en", [new StringEntry("a", "A")]).ToXml();

        Assert.DoesNotContain("uid", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("note", xml, StringComparison.Ordinal);
        Assert.Contains("version=\"1\"", xml, StringComparison.Ordinal);
    }

    // ---- Languages ----------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("en", true)]
    [InlineData("fil", true)]
    [InlineData("pt-BR", true)]
    [InlineData("es-419", true)]
    [InlineData("zh-Hans", true)]
    [InlineData("zh-Hans-CN", true)]
    [InlineData("", false)]
    [InlineData("e", false)]
    [InlineData("english", false)]
    [InlineData("EN", false)]
    [InlineData("en-us", false)]
    [InlineData("en_US", false)]
    [InlineData("pt-br", false)]
    [InlineData("zh-hans", false)]
    [InlineData("zh-CN-Hans", false)]
    [InlineData("en-US-x-twain", false)]
    [InlineData("en-", false)]
    [InlineData("-en", false)]
    [InlineData("en-1234", false)]
    [InlineData("zh-Hans-CN-x", false)]
    [InlineData("é", false)]
    public void ALanguageTagIsTheCanonicalFormOfBcp47(string tag, bool valid) => Assert.Equal(valid, StringTable.IsValidLanguage(tag));

    [Theory]
    [InlineData("zh-Hans-CN", "zh-Hans")]
    [InlineData("zh-Hans", "zh")]
    [InlineData("pt-BR", "pt")]
    [InlineData("fr", null)]
    public void TheBaseLanguageIsTheTagWithoutItsLastPart(string tag, string? expected) => Assert.Equal(expected, StringTable.BaseLanguage(tag));

    // ---- The schema and the rules of the entries --------------------------------------------------------------------------------

    [Theory]
    [InlineData("<Strings/>", "lang")]
    [InlineData("<Strings lang=\"EN\"/>", "EN")]
    [InlineData("<Strings lang=\"en_US\"/>", "en_US")]
    [InlineData("<Strings lang=\"english\"/>", "english")]
    [InlineData("<Strings lang=\"en\" uid=\"uid://nope\"/>", "nope")]
    [InlineData("<Strings lang=\"en\" version=\"0\"/>", "version")]
    [InlineData("<Strings lang=\"en\" version=\"one\"/>", "one")]
    [InlineData("<Strings lang=\"en\" default=\"true\"/>", "default")]
    [InlineData("<Strings lang=\"en\"><String>x</String></Strings>", "id")]
    [InlineData("<Strings lang=\"en\"><String id=\"\">x</String></Strings>", "id")]
    [InlineData("<Strings lang=\"en\"><String id=\"has space\">x</String></Strings>", "has space")]
    [InlineData("<Strings lang=\"en\"><String id=\"-a\">x</String></Strings>", "-a")]
    [InlineData("<Strings lang=\"en\"><String id=\"é\">x</String></Strings>", "é")]
    [InlineData("<Strings lang=\"en\"><String id=\"a{b}\">x</String></Strings>", "a{b}")]
    [InlineData("<Strings lang=\"en\"><String id=\"a\" comment=\"c\">x</String></Strings>", "comment")]
    [InlineData("<Strings lang=\"en\"><String id=\"a\"><B>x</B></String></Strings>", "<String>")]
    [InlineData("<Strings lang=\"en\"><Entry id=\"a\">x</Entry></Strings>", "Entry")]
    [InlineData("<Strings lang=\"en\"><Plural id=\"a\"><Form>x</Form></Plural></Strings>", "category")]
    [InlineData("<Strings lang=\"en\"><Plural id=\"a\"><Form category=\"several\">x</Form></Plural></Strings>", "several")]
    [InlineData("<Strings lang=\"en\"><Plural id=\"a\"><Form category=\"One\">x</Form></Plural></Strings>", "One")]
    [InlineData("<Strings lang=\"en\"><Plural id=\"a\"><String id=\"b\">x</String></Plural></Strings>", "String")]
    [InlineData("<Strings lang=\"en\"><Plural id=\"a\"/></Strings>", "Form")]
    [InlineData("<Strings lang=\"en\"><Form category=\"other\">x</Form></Strings>", "Form")]
    public void TheSchemaRefusesWhatItDoesNotDescribe(string text, string mention)
    {
        string message = Refusal(text);

        Assert.Contains(mention, message, StringComparison.Ordinal);
        Assert.Contains("fr.wloc", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADocumentThatIsNotAStringTableOrIsNewerIsRefused()
    {
        Assert.Contains("not a string table", Refusal("<Curve><Key time=\"0\" value=\"0\"/></Curve>"), StringComparison.Ordinal);
        Assert.Contains("version 2", Refusal(Doc(attributes: "version=\"2\" lang=\"en\"")), StringComparison.Ordinal);
    }

    [Fact]
    public void AnIdIsUsedOnceAcrossStringsAndPluralsAndTheMessageSaysWhere()
    {
        string twice = Refusal("<Strings lang=\"en\">\n<String id=\"a\">1</String>\n<String id=\"b\">2</String>\n<String id=\"a\">3</String>\n</Strings>");
        string across = Refusal("<Strings lang=\"en\">\n<String id=\"a\">1</String>\n<Plural id=\"a\"><Form category=\"other\">2</Form></Plural>\n</Strings>");

        Assert.Contains("line 4", twice, StringComparison.Ordinal);
        Assert.Contains("'a' is used twice", twice, StringComparison.Ordinal);
        Assert.Contains("line 2", twice, StringComparison.Ordinal); // where the first one is
        Assert.Contains("'a' is used twice", across, StringComparison.Ordinal);
        Assert.Contains("line 3", across, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new StringTable("en", [new StringEntry("a", "1"), new StringEntry("a", "2")]));
    }

    [Fact]
    public void IdsAreCaseSensitive()
    {
        StringTable table = Parse(Doc("<String id=\"Play\">1</String><String id=\"play\">2</String>"));

        Assert.Equal("1", table.Find("Play")!.Text);
        Assert.Equal("2", table.Find("play")!.Text);
        Assert.Null(table.Find("PLAY"));
    }

    // ---- Plural forms -------------------------------------------------------------------------------------------------------------

    [Fact]
    public void EveryPluralCategoryIsReadAndStoredButNotChosen()
    {
        string forms = string.Concat(Enum.GetValues<PluralCategory>().Select(c => StringEntry.CategoryName(c)).Select(c => $"<Form category=\"{c}\">{c} {{n}}</Form>"));

        StringEntry entry = Parse(Doc($"<Plural id=\"a\">{forms}</Plural>")).Find("a")!;

        Assert.Equal(Enum.GetValues<PluralCategory>(), entry.Forms.Select(f => f.Category));
        Assert.All(entry.Forms, f => Assert.Equal($"{StringEntry.CategoryName(f.Category)} {{n}}", f.Text));
        Assert.Equal("other {n}", entry.Text);
        Assert.Equal("few {n}", entry.Form(PluralCategory.Few));
        Assert.True(StringEntry.TryParseCategory("few", out PluralCategory few));
        Assert.Equal(PluralCategory.Few, few);
        Assert.False(StringEntry.TryParseCategory("Few", out _));
    }

    [Fact]
    public void APluralEntryMayHaveOnlyTheOtherForm()
    {
        StringEntry entry = Parse(Doc("<Plural id=\"a\"><Form category=\"other\">{n} items</Form></Plural>")).Find("a")!;

        Assert.True(entry.IsPlural);
        Assert.Single(entry.Forms);
        Assert.Equal("{n} items", entry.Form(PluralCategory.One));
    }

    [Fact]
    public void APluralEntryNeedsTheOtherFormAndEachCategoryOnce()
    {
        Assert.Contains("'other' form", Refusal(Doc("<Plural id=\"a\"><Form category=\"one\">x</Form></Plural>")), StringComparison.Ordinal);
        Assert.Contains("'one' twice", Refusal(Doc("<Plural id=\"a\"><Form category=\"one\">x</Form><Form category=\"one\">y</Form><Form category=\"other\">z</Form></Plural>")), StringComparison.Ordinal);
        Assert.Contains("line 2", Refusal("<Strings lang=\"en\">\n<Plural id=\"a\"><Form category=\"few\">x</Form></Plural></Strings>"), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new StringEntry("a", Array.Empty<PluralForm>()));
        Assert.Throws<ArgumentException>(() => new StringEntry("a", [new PluralForm(PluralCategory.One, "x")]));
        Assert.Throws<ArgumentException>(() => new StringEntry("a", [new PluralForm(PluralCategory.Other, "x"), new PluralForm(PluralCategory.Other, "y")]));
        Assert.Throws<ArgumentException>(() => new StringEntry("a", [new PluralForm((PluralCategory)99, "x"), new PluralForm(PluralCategory.Other, "y")]));
    }

    [Fact]
    public void AllTheFormsOfAnEntryUseTheSamePlaceholders()
    {
        string different = Refusal(Doc("<Plural id=\"coins\"><Form category=\"one\">a coin</Form><Form category=\"other\">{count} coins</Form></Plural>"));
        string renamed = Refusal(Doc("<Plural id=\"coins\"><Form category=\"one\">{n} coin</Form><Form category=\"other\">{count} coins</Form></Plural>"));
        string extra = Refusal(Doc("<Plural id=\"coins\"><Form category=\"one\">{count} {who}</Form><Form category=\"other\">{count} coins</Form></Plural>"));

        Assert.Contains("'one' form of 'coins'", different, StringComparison.Ordinal);
        Assert.Contains("same placeholders", different, StringComparison.Ordinal);
        Assert.Contains("{count}", different, StringComparison.Ordinal);
        Assert.Contains("(none)", different, StringComparison.Ordinal);
        Assert.Contains("{n}", renamed, StringComparison.Ordinal);
        Assert.Contains("{count}, {who}", extra, StringComparison.Ordinal);
        Assert.Contains("fr.wloc (line 1)", different, StringComparison.Ordinal);

        // The same names in another order, and a name used twice, are the same placeholders.
        Assert.Equal(["a", "b"], Parse(Doc("<Plural id=\"p\"><Form category=\"one\">{b} {a} {b}</Form><Form category=\"other\">{a} and {b}</Form></Plural>")).Find("p")!.Placeholders);
    }

    // ---- Placeholders -------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("{name}", new[] { "name" })]
    [InlineData("a {x} b {y} c {x}", new[] { "x", "y" })]
    [InlineData("{b}{a}", new[] { "a", "b" })]
    [InlineData("{_}{A1_b}", new[] { "A1_b", "_" })]
    [InlineData("{{", new string[0])]
    [InlineData("}}", new string[0])]
    [InlineData("{{x}}", new string[0])]
    [InlineData("{{{x}}}", new[] { "x" })]
    [InlineData("{x}}}", new[] { "x" })]
    [InlineData("no placeholders at all", new string[0])]
    public void PlaceholdersAreFoundByName(string text, string[] expected) =>
        Assert.Equal(expected, new StringEntry("a", text).Placeholders);

    [Theory]
    [InlineData("{", "never closed")]
    [InlineData("a {name", "never closed")]
    [InlineData("{a {b}", "never closed")]
    [InlineData("{a{b}}", "never closed")]
    [InlineData("}", "no opening brace")]
    [InlineData("x } y", "no opening brace")]
    [InlineData("{a}}", "no opening brace")]
    [InlineData("{}", "has no name")]
    [InlineData("{ name }", "not a placeholder name")]
    [InlineData("{1}", "not a placeholder name")]
    [InlineData("{na-me}", "not a placeholder name")]
    [InlineData("{é}", "not a placeholder name")]
    [InlineData("{count:d}", "not a placeholder name")]
    public void BracesMustBalanceAndNamesMustBeNames(string text, string mention)
    {
        string message = Assert.Throws<ArgumentException>(() => new StringEntry("a", text)).Message;
        string fromDocument = Refusal(Doc($"<String id=\"a\">{text.Replace("&", "&amp;", StringComparison.Ordinal)}</String>"));

        Assert.Contains(mention, message, StringComparison.Ordinal);
        Assert.Contains(mention, fromDocument, StringComparison.Ordinal);
        Assert.Contains("'a'", fromDocument, StringComparison.Ordinal);
        Assert.Contains("fr.wloc", fromDocument, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePlaceholderNameHasALimit()
    {
        Assert.Equal([new string('a', StringEntry.MaxPlaceholderLength)], new StringEntry("a", "{" + new string('a', StringEntry.MaxPlaceholderLength) + "}").Placeholders);
        Assert.Contains("not a placeholder name", Assert.Throws<ArgumentException>(() => new StringEntry("a", "{" + new string('a', StringEntry.MaxPlaceholderLength + 1) + "}")).Message, StringComparison.Ordinal);
    }

    // ---- Hostile input ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AnIdTextAndNoteOverTheirLimitsAreRefused()
    {
        string longId = new('a', StringEntry.MaxIdLength + 1);
        string longText = new('x', StringEntry.MaxTextLength + 1);
        string longNote = new('n', StringEntry.MaxNoteLength + 1);

        Assert.NotEmpty(Refusal(Doc($"<String id=\"{longId}\">x</String>")));
        Assert.NotEmpty(Refusal(Doc($"<String id=\"a\">{longText}</String>")));
        Assert.NotEmpty(Refusal(Doc($"<Plural id=\"a\"><Form category=\"other\">{longText}</Form></Plural>")));
        Assert.NotEmpty(Refusal(Doc($"<String id=\"a\" note=\"{longNote}\">x</String>")));
        Assert.Throws<ArgumentException>(() => new StringEntry(longId, "x"));
        Assert.Throws<ArgumentException>(() => new StringEntry("a", longText));
        Assert.Throws<ArgumentException>(() => new StringEntry("a", "x", longNote));

        // And the most each may have is fine.
        StringTable full = Parse(Doc($"<String id=\"{new string('a', StringEntry.MaxIdLength)}\" note=\"{new string('n', StringEntry.MaxNoteLength)}\">{new string('x', StringEntry.MaxTextLength)}</String>"));
        Assert.Equal(StringEntry.MaxTextLength, full.Entries[0].Text.Length);
    }

    [Fact]
    public void ControlCharactersAreRefusedEvenInACookedDocumentThatSkipsTheXmlParser()
    {
        foreach (string text in new[] { "a\u0001b", "a\u0000b", "a\u001Fb", "a\u007Fb", "a\u0085b", "a\u009Fb", "a\rb", "a\uFFFEb", "a\uFFFFb" })
        {
            XmlNode root = XmlNode.Parse(Doc("<String id=\"a\">x</String><Plural id=\"p\"><Form category=\"other\">x</Form></Plural>"));
            root.Children[0].Text = text;
            Assert.Contains("not allowed", Assert.Throws<ContentException>(() => StringTable.Parse(XmlBinary.Write(root), "c.wloc")).Message, StringComparison.Ordinal);

            root = XmlNode.Parse(Doc("<Plural id=\"p\"><Form category=\"other\">x</Form></Plural>"));
            root.Children[0].Children[0].Text = text;
            Assert.Contains("not allowed", Assert.Throws<ContentException>(() => StringTable.Parse(XmlBinary.Write(root), "c.wloc")).Message, StringComparison.Ordinal);

            root = XmlNode.Parse(Doc("<String id=\"a\">x</String>"));
            root.Children[0].SetAttribute("note", text);
            Assert.Contains("not allowed", Assert.Throws<ContentException>(() => StringTable.Parse(XmlBinary.Write(root), "c.wloc")).Message, StringComparison.Ordinal);
        }

        Assert.Equal("a\nb\tc 😀", new StringEntry("a", "a\nb\tc 😀").Text); // a line break, a tab and a pair of surrogates are fine
        Assert.Throws<ArgumentException>(() => new StringEntry("a", "a\uD800b")); // a surrogate with no pair is not
        Assert.Throws<ArgumentException>(() => new StringEntry("a", "a\uDC00\uD800b"));
        Assert.Throws<ArgumentException>(() => new StringEntry("a\u0001", "x"));
    }

    [Fact]
    public void ControlCharactersInTextDocumentsAreRefusedByTheParser()
    {
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse(Doc("<String id=\"a\">a\u0001b</String>"))));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse(Doc("<String id=\"a\">a&#1;b</String>"))));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse(Doc("<String id=\"a\">a\u007Fb</String>")))); // the parser lets DEL through: the table does not
    }

    [Fact]
    public void ACookedDocumentThatIsNotTrimmedIsReadTrimmed()
    {
        XmlNode root = XmlNode.Parse(Doc("<String id=\"a\">x</String>"));
        root.Children[0].Text = " x ";

        Assert.Equal("x", StringTable.Parse(XmlBinary.Write(root), "c.wloc").Find("a")!.Text);
        Assert.Throws<ArgumentException>(() => new StringEntry("a", " x ")); // an entry made in code does not take what a file cannot keep
        Assert.Throws<ArgumentException>(() => new StringEntry("a", "x\n"));
    }

    [Fact]
    public void ADocumentOverTheSizeLimitIsRefusedBeforeItIsParsed()
    {
        string text = Doc() + new string(' ', StringTable.MaxBytes);

        Assert.Contains("larger than", Refusal(text), StringComparison.Ordinal);
        Assert.Contains("larger than", Assert.Throws<ContentException>(() => StringTable.Parse(Encoding.UTF8.GetBytes(text).AsSpan(), "c.wloc")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadNeverReadsMoreThanTheLimit()
    {
        using var project = new Project();
        project.Write("big.wloc", Doc() + new string('x', StringTable.MaxBytes));
        project.Write("small.wloc", Doc("<String id=\"a\">x</String>"));

        Assert.Contains("larger than", Assert.Throws<ContentException>(() => StringTable.Load(project.Files, "res://big.wloc")).Message, StringComparison.Ordinal);
        Assert.Single(StringTable.Load(project.Files, "res://small.wloc").Entries);
        Assert.Throws<FileNotFoundException>(() => StringTable.Load(project.Files, "res://missing.wloc"));
    }

    [Fact]
    public void TheMostEntriesAreFineAndOneMoreIsRefused()
    {
        static string Strings(int count) => string.Concat(Enumerable.Range(0, count).Select(i => $"<String id=\"k{i}\">v</String>"));

        string full = Doc(Strings(StringTable.MaxEntries));
        Assert.True(full.Length < StringTable.MaxBytes); // the entry limit, not the size limit, is what stops the next one

        Assert.Equal(StringTable.MaxEntries, Parse(full).Count);
        Assert.Contains("more than the", Refusal(Doc(Strings(StringTable.MaxEntries + 1))), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new StringTable("en", Enumerable.Range(0, StringTable.MaxEntries + 1).Select(i => new StringEntry("k" + i, "v"))));
    }

    [Fact]
    public void DeeplyNestedAndDoctypeDocumentsAreRefused()
    {
        string deep = "<Strings lang=\"en\">" + string.Concat(Enumerable.Repeat("<A>", 500)) + string.Concat(Enumerable.Repeat("</A>", 500)) + "</Strings>";

        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse(deep)));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse("<!DOCTYPE Strings [<!ENTITY x \"boom\">]><Strings lang=\"en\"><String id=\"a\">&x;</String></Strings>")));
    }

    [Fact]
    public void ANotWellFormedDocumentIsAContentError() =>
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => Parse("<Strings lang=\"en\"><String id=\"a\">x</Strings>")));

    [Fact]
    public void GarbageIsAContentErrorNotACrash()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Example));

        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => StringTable.Parse(cooked.AsSpan(0, cooked.Length - 3), "c.wloc")));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => StringTable.Parse([0xFF, 0xFE, 0x00, 0x01], "c.wloc")));
        Assert.IsAssignableFrom<ContentException>(Record.Exception(() => StringTable.Parse([], "c.wloc")));
    }

    [Fact]
    public void ARandomlyDamagedDocumentIsNeverAnythingButAContentError()
    {
        var random = new Random(11);
        byte[] text = Encoding.UTF8.GetBytes(Example);
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Example));
        foreach (byte[] source in new[] { text, cooked })
        {
            for (int i = 0; i < 400; i++)
            {
                byte[] damaged = (byte[])source.Clone();
                for (int k = random.Next(1, 4); k > 0; k--)
                {
                    damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
                }

                Exception? error = Record.Exception(() => StringTable.Parse(damaged, "c.wloc"));
                Assert.True(error is null or ContentException, error?.ToString());
            }
        }
    }

    // ---- The UID, moves, the cooked pack --------------------------------------------------------------------------------------------

    private static Project WithTable()
    {
        var project = new Project();
        project.Write("text/fr.wloc", "<Strings version=\"1\" lang=\"fr\">\n  <String id=\"menu.play\">Jouer</String>\n</Strings>\n");
        project.Write("ui/logo.png", "logo");
        project.Write("data/menu.wdat", "<Menu version=\"1\" title=\"x\" strings=\"res://text/fr.wloc\"/>\n");
        project.Import();
        AssetUid table = project.Assets.UidOf("res://text/fr.wloc");
        project.Write("data/menu.wdat", project.Read("data/menu.wdat").Replace("res://text/fr.wloc", $"res://text/fr.wloc|{table}", StringComparison.Ordinal));
        return project;
    }

    [Fact]
    public void ImportGivesATableItsUidInTheDocumentAndKeepsWhatWasWritten()
    {
        using Project project = WithTable();

        AssetUid uid = project.UidOf("text/fr.wloc");

        Assert.False(uid.IsNone);
        Assert.Equal(uid, StringTable.Load(project.Files, "res://text/fr.wloc").Uid);
        Assert.Equal(uid, project.Assets.UidOf("res://text/fr.wloc"));
        Assert.StartsWith("<Strings version=\"1\"", project.Read("text/fr.wloc"), StringComparison.Ordinal);
        Assert.Contains($"uid=\"{uid}\"", project.Read("text/fr.wloc"), StringComparison.Ordinal);
        Assert.Contains("lang=\"fr\"", project.Read("text/fr.wloc"), StringComparison.Ordinal);
        Assert.Equal("res://text/fr.wloc", project.Assets.Resolve(AssetRef.FromUid(uid)));
    }

    [Fact]
    public void TheUidStaysWhenTheFileIsImportedAgainOrMovedAndWhatNamesItFollows()
    {
        using Project project = WithTable();
        AssetUid uid = project.UidOf("text/fr.wloc");
        string before = project.Read("data/menu.wdat");

        project.Import();
        MoveReport moved = project.Assets.Move("res://text/fr.wloc", "res://text/lang/fr.wloc");

        Assert.True(moved.Applied);
        Assert.Equal(uid, project.UidOf("text/lang/fr.wloc"));
        Assert.Equal(uid, StringTable.Load(project.Files, "res://text/lang/fr.wloc").Uid);
        Assert.Equal("res://text/lang/fr.wloc", project.Assets.Resolve(AssetRef.FromUid(uid)));
        Assert.Equal(["res://data/menu.wdat"], moved.References.Documents);
        Assert.Equal(before.Replace("res://text/fr.wloc|", "res://text/lang/fr.wloc|", StringComparison.Ordinal), project.Read("data/menu.wdat"));
    }

    [Fact]
    public void ATableMovedByHandIsFoundByItsUid()
    {
        using Project project = WithTable();
        AssetUid uid = project.UidOf("text/fr.wloc");
        Directory.CreateDirectory(Path.Combine(project.Root, "elsewhere"));
        File.Move(Path.Combine(project.Root, "text", "fr.wloc"), Path.Combine(project.Root, "elsewhere", "f.wloc"));
        project.Assets.Refresh();

        Assert.Equal("res://elsewhere/f.wloc", project.Assets.Resolve(new AssetRef("res://text/fr.wloc", uid)));
    }

    [Fact]
    public void ACookedPackHoldsATableAsBinaryXmlThatReadsBackTheSame()
    {
        using Project project = WithTable();
        using var outFolder = new TempFolder();
        string output = Path.Combine(outFolder.Root, "game.wpak");

        PackReport report = GamePacker.Pack(new PackRequest { Folder = project.Root, Output = output, Cooked = true });

        using var pack = PackSource.Open(report.Parts[0]);
        var files = new VirtualFileSystem();
        files.Mount("res://", pack);
        byte[] cooked = files.ReadAllBytes("res://text/fr.wloc");
        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(3, report.CookedDocuments); // the table, the data record and the UID list

        StringTable fromPack = StringTable.Load(files, "res://text/fr.wloc");
        StringTable fromFolder = StringTable.Load(project.Files, "res://text/fr.wloc");
        Assert.Equal(fromFolder.ToXml(), fromPack.ToXml());
        Assert.Equal("Jouer", fromPack.Find("menu.play")!.Text);
        Assert.Equal(project.UidOf("text/fr.wloc"), fromPack.Uid);
        Assert.Equal(fromPack.Uid, AuthoredAssets.ReadUid(cooked));
    }

    [Fact]
    public void ATableParsedFromCookedBytesIsTheOneParsedFromText()
    {
        byte[] cooked = XmlBinary.Write(XmlNode.Parse(Example));

        StringTable fromCooked = StringTable.Parse(cooked, "c.wloc");

        Assert.True(XmlBinary.IsBinary(cooked));
        Assert.Equal(Parse(Example).ToXml(), fromCooked.ToXml());
        Assert.Equal(Parse(Example).Find("inventory.coins")!.Forms, fromCooked.Find("inventory.coins")!.Forms);
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), AuthoredAssets.ReadUid(cooked));
    }
}

/// <summary>Merging the tables of several packages (<see cref="StringTables"/>): the order, what is reported, the fallback chain and loading from folders and packages. One class, because the log is shared by all tests.</summary>
public class StringTablesTests
{
    private sealed class Sink : ILogSink
    {
        public List<string> Infos { get; } = [];

        public List<string> Warnings { get; } = [];

        public void Write(in LogEntry entry)
        {
            if (entry.Category != "Strings")
            {
                return;
            }

            lock (Infos)
            {
                (entry.Level == LogLevel.Warning ? Warnings : Infos).Add(entry.Message);
            }
        }
    }

    private static StringTable Table(string language, params (string Id, string Text)[] entries) =>
        new(language, entries.Select(e => new StringEntry(e.Id, e.Text)));

    // ---- Merging ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ALaterTableOfTheSameLanguageReplacesTheEarlierOnesIdsAndKeepsTheRest()
    {
        var tables = new StringTables();
        tables.Add("core", Table("en", ("play", "Play"), ("quit", "Quit"), ("options", "Options")));
        tables.Add("patch", Table("en", ("quit", "Exit"), ("credits", "Credits")));

        Assert.Equal("Play", tables.Get("en", "play"));
        Assert.Equal("Exit", tables.Get("en", "quit"));
        Assert.Equal("Options", tables.Get("en", "options"));
        Assert.Equal("Credits", tables.Get("en", "credits"));
        Assert.Equal(["play", "quit", "options", "credits"], tables.Ids("en")); // in the order they first appeared
        Assert.Equal("core", tables.SourceOf("en", "play"));
        Assert.Equal("patch", tables.SourceOf("en", "quit"));
        Assert.Null(tables.SourceOf("en", "nothing"));
        Assert.Null(tables.SourceOf("fr", "play"));
    }

    [Fact]
    public void TheOrderOfAddingDecidesNotTheOrderOfTheIds()
    {
        var forward = new StringTables();
        forward.Add("a", Table("en", ("k", "from a")));
        forward.Add("b", Table("en", ("k", "from b")));
        var backward = new StringTables();
        backward.Add("b", Table("en", ("k", "from b")));
        backward.Add("a", Table("en", ("k", "from a")));

        Assert.Equal("from b", forward.Get("en", "k"));
        Assert.Equal("from a", backward.Get("en", "k"));
    }

    [Fact]
    public void ThreeTablesReplaceOneAnotherInOrder()
    {
        var tables = new StringTables();
        tables.Add("core", Table("en", ("k", "1")));
        tables.Add("mod_a", Table("en", ("k", "2")));
        IReadOnlyList<StringOverride> last = tables.Add("mod_b", Table("en", ("k", "3")));

        Assert.Equal("3", tables.Get("en", "k"));
        Assert.Equal([new StringOverride("en", "k", "mod_a", "mod_b")], last);
        Assert.Equal([new StringOverride("en", "k", "core", "mod_a"), new StringOverride("en", "k", "mod_a", "mod_b")], tables.Overrides);
    }

    [Fact]
    public void AReplacedEntryIsReplacedWholeWithItsFormsAndItsNote()
    {
        var tables = new StringTables();
        tables.Add("core", new StringTable("en", [new StringEntry("coins", [new PluralForm(PluralCategory.One, "{n} coin"), new PluralForm(PluralCategory.Other, "{n} coins")], "old note")]));
        tables.Add("mod", new StringTable("en", [new StringEntry("coins", "gold")]));

        StringEntry entry = tables.Find("en", "coins")!;

        Assert.False(entry.IsPlural);
        Assert.Equal("gold", entry.Text);
        Assert.Equal("", entry.Note);
    }

    [Fact]
    public void TablesOfOtherLanguagesDoNotMergeAndWhatIsReplacedIsReported()
    {
        var tables = new StringTables();
        var sink = new Sink();
        Log.AddSink(sink);
        try
        {
            tables.Add("core", Table("en", ("a", "A"), ("b", "B")));
            tables.Add("core", Table("fr", ("a", "A fr")));
            IReadOnlyList<StringOverride> none = tables.Add("mod", Table("en-GB", ("a", "A gb")));
            IReadOnlyList<StringOverride> two = tables.Add("mod", Table("en", ("a", "A2"), ("c", "C"), ("b", "B2")));

            Assert.Empty(none);
            Assert.Equal([new StringOverride("en", "a", "core", "mod"), new StringOverride("en", "b", "core", "mod")], two); // in the order of the table that replaced
            Assert.Equal(two, tables.Overrides);
            Assert.Equal(["en", "en-GB", "fr"], tables.Languages);
            Assert.Equal("A fr", tables.Get("fr", "a"));
            Assert.Equal("A gb", tables.Get("en-GB", "a"));
            Assert.Equal("A2", tables.Get("en", "a"));
            Assert.Contains(sink.Infos, m => m.Contains("mod replaces 2 strings of en", StringComparison.Ordinal));
            Assert.DoesNotContain(sink.Infos, m => m.Contains("replaces 1 string", StringComparison.Ordinal));
        }
        finally
        {
            Log.RemoveSink(sink);
        }
    }

    [Fact]
    public void AnEmptyTableAddsALanguageAndNothingElse()
    {
        var tables = new StringTables();
        tables.Add("core", Table("de"));

        Assert.Equal(["de"], tables.Languages);
        Assert.Empty(tables.Ids("de"));
        Assert.Null(tables.Get("de", "x"));
    }

    // ---- The fallback chain -------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("pt-BR", new[] { "pt-BR", "pt", "en" })]
    [InlineData("zh-Hans-CN", new[] { "zh-Hans-CN", "zh-Hans", "zh", "en" })]
    [InlineData("fr", new[] { "fr", "en" })]
    [InlineData("en", new[] { "en" })]
    [InlineData("en-GB", new[] { "en-GB", "en" })]
    [InlineData("pt_BR", new[] { "pt-BR", "pt", "en" })]
    public void TheChainEndsWithEnglishWhenTheGameNamesNoDefault(string language, string[] expected) => Assert.Equal(expected, new StringTables().Chain(language));

    [Fact]
    public void TheGamesDefaultLanguageEndsTheChainInsteadOfEnglish()
    {
        var tables = new StringTables("de-AT");

        Assert.Equal("de-AT", tables.DefaultLanguage);
        Assert.Equal(["fr-CA", "fr", "de-AT", "de"], tables.Chain("fr-CA"));
        Assert.Equal(["de-AT", "de"], tables.Chain("de-AT"));
        Assert.Equal(["de", "de-AT"], tables.Chain("de")); // the default is tried after the language itself, with the language it is a kind of
        Assert.Equal("en", new StringTables().DefaultLanguage);
        Assert.Throws<ArgumentException>(() => new StringTables("german"));
    }

    [Fact]
    public void ALookupTriesTheExactLanguageThenItsBaseThenTheDefaultThenNothing()
    {
        var tables = new StringTables("de");
        tables.Add("core", Table("de", ("a", "de a"), ("b", "de b"), ("c", "de c"), ("d", "de d")));
        tables.Add("core", Table("pt", ("a", "pt a"), ("b", "pt b"), ("c", "pt c")));
        tables.Add("core", Table("pt-BR", ("a", "pt-BR a"), ("b", "pt-BR b")));
        tables.Add("core", Table("en", ("e", "en e")));

        Assert.Equal("pt-BR a", tables.Get("pt-BR", "a"));
        Assert.Equal("pt-BR b", tables.Get("pt-BR", "b"));
        Assert.Equal("pt c", tables.Get("pt-BR", "c")); // the base language
        Assert.Equal("de d", tables.Get("pt-BR", "d")); // the game's default
        Assert.Null(tables.Get("pt-BR", "e")); // English is not tried when the game has another default
        Assert.Null(tables.Get("pt-BR", "nothing"));
        Assert.Equal("pt a", tables.Get("pt-PT", "a")); // a region that has no table of its own
        Assert.Equal("de d", tables.Get("ja", "d"));
        Assert.Equal("pt-BR a", tables.Get("PT-br", "a")); // case does not matter
        Assert.Equal("pt-BR a", tables.Get("pt_BR", "a")); // nor does the underscore of a system's name
    }

    [Fact]
    public void WithoutADefaultEnglishIsTheLastResort()
    {
        var tables = new StringTables();
        tables.Add("core", Table("en", ("a", "a en")));
        tables.Add("core", Table("fr", ("b", "b fr")));

        Assert.Equal("a en", tables.Get("fr-CA", "a"));
        Assert.Equal("b fr", tables.Get("fr-CA", "b"));
        Assert.Equal("a en", tables.Get("ja", "a"));
        Assert.Null(tables.Get("ja", "b"));
    }

    [Fact]
    public void AMergedEntryIsFoundThroughTheChainAndAPluralGivesItsForm()
    {
        var tables = new StringTables();
        tables.Add("core", new StringTable("en", [new StringEntry("coins", [new PluralForm(PluralCategory.One, "{n} coin"), new PluralForm(PluralCategory.Other, "{n} coins")])]));
        tables.Add("core", new StringTable("fr", [new StringEntry("coins", [new PluralForm(PluralCategory.One, "{n} pièce"), new PluralForm(PluralCategory.Other, "{n} pièces")])]));

        Assert.Equal("{n} pièces", tables.Get("fr-CA", "coins"));
        Assert.Equal("{n} pièce", tables.Get("fr-CA", "coins", PluralCategory.One));
        Assert.Equal("{n} pièces", tables.Get("fr-CA", "coins", PluralCategory.Few));
        Assert.Equal("{n} coin", tables.Get("ja", "coins", PluralCategory.One));
        Assert.Null(tables.Get("ja", "nothing", PluralCategory.One));
        Assert.True(tables.Find("fr-CA", "coins")!.IsPlural);
    }

    // ---- Loading ------------------------------------------------------------------------------------------------------------------

    private sealed class Game : IDisposable
    {
        private readonly TempFolder _res = new();
        private readonly TempFolder _user = new();

        public Game()
        {
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(_res.Root));
            Files.Mount("user://", new DirectorySource(_user.Root, writable: true));
        }

        public VirtualFileSystem Files { get; }

        public void Res(string path, string text) => _res.Write(path, text);

        public void User(string path, string text) => _user.Write(path, text);

        public void Dispose()
        {
            _res.Dispose();
            _user.Dispose();
        }
    }

    private static string Mod(string id, string inner = "") => $"<Mod id=\"{id}\" version=\"1.0.0\">{inner}</Mod>";

    private static string Loc(string language, string body) => $"<Strings lang=\"{language}\">{body}</Strings>";

    [Fact]
    public void PackagesAddTheirTablesInTheOrderTheyLoadAndALaterOneWins()
    {
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core"));
        game.Res("packages/core/text/en.wloc", Loc("en", "<String id=\"play\">Play</String><String id=\"quit\">Quit</String>"));
        game.Res("packages/core/text/fr.wloc", Loc("fr", "<String id=\"play\">Jouer</String>"));
        game.User("mods/patch/mod.wmod", Mod("patch", "<Dependency id=\"core\"/>"));
        game.User("mods/patch/en.wloc", Loc("en", "<String id=\"quit\">Leave</String>"));
        game.User("mods/other/mod.wmod", Mod("other", "<Dependency id=\"patch\"/>"));
        game.User("mods/other/more/en.wloc", Loc("en", "<String id=\"quit\">Bye</String><String id=\"extra\">Extra</String>"));
        using var set = PackageSet.Load(game.Files);
        Assert.Equal(["core", "patch", "other"], set.LoadOrder.Select(p => p.Id));

        StringTables tables = StringTables.Load(game.Files, set);

        Assert.Empty(tables.Problems);
        Assert.Equal(["en", "fr"], tables.Languages);
        Assert.Equal("Play", tables.Get("en", "play"));
        Assert.Equal("Bye", tables.Get("en", "quit"));
        Assert.Equal("Extra", tables.Get("en", "extra"));
        Assert.Equal("Jouer", tables.Get("fr", "play"));
        Assert.Equal("Bye", tables.Get("fr", "quit")); // not in French: the game's English, as merged
        Assert.Equal([new StringOverride("en", "quit", "core", "patch"), new StringOverride("en", "quit", "patch", "other")], tables.Overrides);
        Assert.Equal("other", tables.SourceOf("en", "quit"));
    }

    [Fact]
    public void FilesOfOnePackageAreAddedInTheOrderOfTheirPaths()
    {
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core"));
        game.Res("packages/core/text/b.wloc", Loc("en", "<String id=\"k\">b</String>"));
        game.Res("packages/core/text/a.wloc", Loc("en", "<String id=\"k\">a</String>"));
        game.Res("packages/core/text/c/z.wloc", Loc("en", "<String id=\"k\">z</String>"));
        using var set = PackageSet.Load(game.Files);

        StringTables tables = StringTables.Load(game.Files, set);

        Assert.Equal("z", tables.Get("en", "k")); // "text/a.wloc", "text/b.wloc", "text/c/z.wloc"
        Assert.Equal(2, tables.Overrides.Count);
    }

    [Fact]
    public void ABrokenFileIsLeftOutAndReportedAndTheOthersLoad()
    {
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core"));
        game.Res("packages/core/ok.wloc", Loc("en", "<String id=\"a\">A</String>"));
        game.Res("packages/core/broken.wloc", Loc("en", "<String id=\"a\">{oops</String>"));
        game.Res("packages/core/not_xml.wloc", "hello");
        game.Res("packages/core/notes.txt", "not a table");
        using var set = PackageSet.Load(game.Files);
        var sink = new Sink();
        Log.AddSink(sink);
        StringTables tables;
        try
        {
            tables = StringTables.Load(game.Files, set);
        }
        finally
        {
            Log.RemoveSink(sink);
        }

        Assert.Equal("A", tables.Get("en", "a"));
        Assert.Equal(2, tables.Problems.Count);
        Assert.Contains(tables.Problems, p => p.Contains("broken.wloc", StringComparison.Ordinal) && p.Contains("never closed", StringComparison.Ordinal));
        Assert.Contains(tables.Problems, p => p.Contains("not_xml.wloc", StringComparison.Ordinal));
        Assert.Equal(2, sink.Warnings.Count);
    }

    [Fact]
    public void FoldersWithoutATableOrThatDoNotExistAreFine()
    {
        using var game = new Game();
        game.Res("a/nothing.txt", "x");
        game.Res("b/en.WLOC", Loc("en", "<String id=\"k\">upper case extension</String>"));

        StringTables tables = StringTables.Load(game.Files, [("a", "res://a"), ("missing", "res://missing"), ("b", "res://b")], "en");

        Assert.Equal("upper case extension", tables.Get("en", "k"));
        Assert.Equal("b", tables.SourceOf("en", "k"));
    }
}
