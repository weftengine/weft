using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Weft.Content;
using Weft.Content.Import;
using Weft.Editor.Assets;
using Weft.Host.Editing;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>
/// The table the import settings panel draws and validates from, held to <c>import.xsd</c> and to the importer's own reader (<see cref="ImportSettings.Parse"/>): a setting added to the schema and not to the table, a
/// default or a limit that differs, a word the table takes and the reader refuses, all fail here, so the panel cannot drift from the schema.
/// </summary>
public sealed class ImportSettingTableTests
{
    private static readonly XNamespace Xs = "http://www.w3.org/2001/XMLSchema";

    private static XElement Schema()
    {
        using Stream stream = typeof(ImportSettings).Assembly.GetManifestResourceStream("Import/import.xsd")!;
        return XDocument.Load(stream).Root!;
    }

    [Fact]
    public void EverySettingThatNamesAnAssetHasAListOfThem() =>
        Assert.All(ImportSettingTable.All.Where(static setting => setting.Kind == ImportSettingKind.Asset), static setting => Assert.NotEmpty(AssetKinds.ExtensionsOf(setting.AssetType!)));

    private static XElement ImportElement() => Schema().Elements(Xs + "element").Single(e => (string?)e.Attribute("name") == "Import");

    private static IEnumerable<XElement> RootAttributes() => ImportElement().Element(Xs + "complexType")!.Elements(Xs + "attribute");

    private static XElement? Restriction(XElement attribute) => attribute.Descendants(Xs + "restriction").FirstOrDefault();

    // What the schema says an attribute's type is, reduced to what the table has kinds for.
    private static (ImportSettingKind Kind, string[] Words, double? Min, double? Max) TypeOf(XElement attribute)
    {
        string? type = (string?)attribute.Attribute("type");
        XElement? restriction = Restriction(attribute);
        string baseName = type ?? (string?)restriction?.Attribute("base") ?? "xs:string";
        string[] words = restriction is null ? [] : [.. restriction.Elements(Xs + "enumeration").Select(e => (string)e.Attribute("value")!)];
        double? min = restriction?.Element(Xs + "minInclusive") is { } lo ? double.Parse((string)lo.Attribute("value")!, CultureInfo.InvariantCulture) : null;
        double? max = restriction?.Element(Xs + "maxInclusive") is { } hi ? double.Parse((string)hi.Attribute("value")!, CultureInfo.InvariantCulture) : null;
        ImportSettingKind kind = baseName switch
        {
            "xs:boolean" => ImportSettingKind.Bool,
            "xs:integer" => ImportSettingKind.Whole,
            "xs:float" => ImportSettingKind.Number,
            "xs:nonNegativeInteger" => ImportSettingKind.Count,
            "xs:string" when words.Length > 0 => ImportSettingKind.Choice,
            "xs:string" when (string?)attribute.Attribute("name") == "skeleton" => ImportSettingKind.Asset,
            _ => throw new InvalidOperationException($"The test does not know the schema type {baseName} (of {(string?)attribute.Attribute("name")}): give the table a kind for it."),
        };
        return (kind, words, min, max);
    }

    // The rows of the tables of the manual's page (| `name` | `default` | ...), under the heading the settings of an importer have.
    [Theory]
    [InlineData("model", "## Model settings", 3)]
    [InlineData("image", "## Texture settings", 10)]
    public void TheManualNamesTheSettingsThatThereAre(string importer, string heading, int count)
    {
        string? folder = AppContext.BaseDirectory;
        while (folder is not null && !File.Exists(Path.Combine(folder, "Weft.slnx")))
        {
            folder = Path.GetDirectoryName(folder);
        }

        Assert.NotNull(folder);
        string[] rows = [.. File.ReadAllLines(Path.Combine(folder, "Docs", "manual", "assets", "import.md")).SkipWhile(l => l != heading).Skip(1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal)).Where(l => l.StartsWith("| `", StringComparison.Ordinal))];
        Assert.True(rows.Length >= count, $"{heading}: {rows.Length} settings");
        foreach (string row in rows)
        {
            string[] words = row.Split('`');
            ImportSettingDef? setting = ImportSettingTable.Find(importer, words[1]);
            Assert.True(setting is not null, $"import.md names the setting '{words[1]}' of a {importer}, which there is not");
            Assert.Equal(setting.Default ?? "", setting.IsOptional ? "" : words[3]);
        }
    }

    [Fact]
    public void EveryAttributeOfTheSchemaIsInTheTableOrWrittenByTheImporter()
    {
        string[] inSchema = [.. RootAttributes().Select(a => (string)a.Attribute("name")!)];
        string[] inTable = [.. ImportSettingTable.All.Select(d => d.Name), .. ImportSettingTable.WrittenByImporter];
        Assert.Empty(inSchema.Except(inTable));   // an attribute the schema has and the panel does not know
        Assert.Empty(inTable.Except(inSchema));   // a setting the panel offers that the schema does not have
        Assert.Equal(ImportSettingTable.All.Count, ImportSettingTable.All.Select(d => d.Name).Distinct().Count());
    }

    [Fact]
    public void TheDefaultsKindsWordsAndLimitsAreTheSchemas()
    {
        foreach (ImportSettingDef def in ImportSettingTable.All)
        {
            XElement attribute = RootAttributes().Single(a => (string)a.Attribute("name")! == def.Name);
            (ImportSettingKind kind, string[] words, double? min, double? max) = TypeOf(attribute);
            Assert.True(kind == def.Kind, $"{def.Name}: the schema's type is {kind}, the table's {def.Kind}.");
            Assert.Equal((string?)attribute.Attribute("default"), def.Default);
            Assert.Equal(words, def.Choices);
            if (def.Kind != ImportSettingKind.Count)
            {
                Assert.Equal(min, def.Min);
                Assert.Equal(max, def.Max);
            }

            Assert.False(string.IsNullOrWhiteSpace(def.Help), def.Name);
            Assert.False(string.IsNullOrWhiteSpace(def.Label), def.Name);
        }
    }

    [Fact]
    public void EachSettingIsForTheImporterTheSchemaDescribesItFor()
    {
        foreach (ImportSettingDef def in ImportSettingTable.All)
        {
            XElement attribute = RootAttributes().Single(a => (string)a.Attribute("name")! == def.Name);
            string documentation = attribute.Descendants(Xs + "documentation").Single().Value;
            Assert.StartsWith(ImportSettingTable.ImporterPrefixes[def.Importer], documentation, StringComparison.Ordinal);
        }

        Assert.All(ImportSettingTable.Elements, e => Assert.Contains(e.Importer, ImportSettingTable.ImporterPrefixes.Keys));
        // The importers of the table are the engine's.
        foreach (string importer in ImportSettingTable.ImporterPrefixes.Keys)
        {
            Assert.Contains(importer, Weft.Host.ScriptSession.Importers.Select(i => i.Name));
        }
    }

    [Fact]
    public void EveryElementOfTheSchemaIsInTheTable()
    {
        string[] inSchema = [.. ImportElement().Descendants(Xs + "sequence").First().Elements(Xs + "element").Select(e => (string)e.Attribute("name")!)];
        Assert.Equal([.. inSchema.Order(StringComparer.Ordinal)], [.. ImportSettingTable.Elements.Select(e => e.Name).Order(StringComparer.Ordinal)]);
        Assert.Contains(ImportSettingTable.Elements, e => e is { Name: "SubAsset", WrittenByImporter: true });
    }

    // How each setting is read back from ImportSettings, in the text the table writes it in: proof that the reader reads the attribute the table names.
    private static readonly Dictionary<string, Func<ImportSettings, string>> s_read = new()
    {
        ["srgb"] = s => Bool(s.Srgb),
        ["normalMap"] = s => Bool(s.NormalMap),
        ["compression"] = s => s.Compression == TextureCompression.None ? "none" : "uastc",
        ["maxSize"] = s => s.MaxTextureSize == 0 ? "none" : s.MaxTextureSize.ToString(CultureInfo.InvariantCulture),
        ["rdo"] = s => Bool(s.RdoEnabled),
        ["mips"] = s => Bool(s.Mips),
        ["group"] = s => s.Group.ToString().ToLowerInvariant(),
        ["lodBias"] = s => s.LodBias.ToString(CultureInfo.InvariantCulture),
        ["channels"] = s => s.Channels == Weft.Content.Textures.WtexChannels.R ? "r" : "rgba",
        ["alphaCoverage"] = s => Bool(s.AlphaCoverage),
        ["alphaCutoff"] = s => s.AlphaCutoff.ToString("R", CultureInfo.InvariantCulture),
        ["optimize"] = s => Bool(s.Optimize),
        ["skeleton"] = s => s.Skeleton.ToString(),
        ["preload"] = s => s.Preload == SoundPreload.Pcm ? "pcm" : "source",
        ["stream"] = s => Bool(s.Stream),
        ["loopStart"] = s => s.LoopStart?.ToString(CultureInfo.InvariantCulture) ?? "",
        ["loopEnd"] = s => s.LoopEnd?.ToString(CultureInfo.InvariantCulture) ?? "",
    };

    private static string Bool(bool value) => value ? "true" : "false";

    private static ImportSettings Read(string name, string value) => ImportSettings.Parse($"<Import {name}=\"{value}\"/>", "test.wimp");

    private static bool Accepted(string name, string value)
    {
        try
        {
            _ = Read(name, value);
            return true;
        }
        catch (ContentException)
        {
            return false;
        }
    }

    [Fact]
    public void EverySettingIsReadByTheImporterAndItsDefaultIsWhatTheImporterUses()
    {
        Assert.Equal([.. s_read.Keys.Order(StringComparer.Ordinal)], [.. ImportSettingTable.All.Select(d => d.Name).Order(StringComparer.Ordinal)]);
        var none = ImportSettings.Parse("<Import/>", "test.wimp");
        foreach (ImportSettingDef def in ImportSettingTable.All)
        {
            Assert.Equal(def.CanonicalDefault, s_read[def.Name](none));
        }
    }

    [Fact]
    public void WhatTheTableTakesIsWhatTheImportersReaderTakes()
    {
        foreach (ImportSettingDef def in ImportSettingTable.All)
        {
            var probes = new List<string>();
            switch (def.Kind)
            {
                case ImportSettingKind.Bool:
                    probes.AddRange(["true", "false", "1", "0", "yes", "TRUE", "2"]);
                    break;
                case ImportSettingKind.Choice:
                    probes.AddRange(def.Choices);
                    probes.AddRange(["bogus", def.Choices[0].ToUpperInvariant()]);
                    break;
                case ImportSettingKind.Whole:
                    probes.AddRange([Num(def.Min!.Value), Num(def.Max!.Value), "0", Num(def.Min.Value - 1), Num(def.Max.Value + 1), "1.5", "abc"]);
                    break;
                case ImportSettingKind.Number:
                    probes.AddRange([Num(def.Min!.Value), Num(def.Max!.Value), "0.25", Num(def.Min.Value - 0.5), Num(def.Max.Value + 0.5), "abc", "NaN"]);
                    break;
                case ImportSettingKind.Asset:
                    probes.AddRange(["res://a.wskl", "people/a.wskl", "uid://0123456789abc", "res://a.wskl|uid://0123456789abc", "res://a.glb", "uid://a.wskl", "a|b|c", "a"]);
                    break;
                default:
                    probes.AddRange(["0", "1", "240000", "-1", "1.5", "abc"]);
                    break;
            }

            foreach (string probe in probes)
            {
                bool table = def.Check(probe, out _) is null;
                bool reader = Accepted(def.Name, probe);
                Assert.True(table == reader, $"{def.Name}=\"{probe}\": the table says {(table ? "valid" : "invalid")}, the importer's reader says {(reader ? "valid" : "invalid")}.");
                if (table)
                {
                    _ = def.Check(probe, out string canonical);
                    Assert.Equal(canonical, s_read[def.Name](Read(def.Name, canonical)));   // what the table writes is what the importer reads back
                }
            }
        }
    }

    /// <summary>
    /// The spellings next to the plain ones, where a reader and a table written apart tend to differ (white space, a sign, leading zeros, an exponent, another culture's digits and separators). The table may be kinder than the
    /// reader to what is typed (it trims, and it writes the canonical form, which is all the file ever gets), but it may never refuse what the reader takes, and what it writes must be what the reader takes.
    /// </summary>
    [Fact]
    public void TheSpellingsNextToThePlainOnesAgreeWhereItMatters()
    {
        var disagreements = new List<string>();
        foreach (ImportSettingDef def in ImportSettingTable.All)
        {
            string[] probes = def.Kind switch
            {
                ImportSettingKind.Bool => [" true", "true ", "True", "falSe", "+1", "-0", "", "t"],
                ImportSettingKind.Choice => [" " + def.Choices[0], def.Choices[0] + " ", ""],
                ImportSettingKind.Whole => [" 3", "3 ", "+3", "03", "-0", "1e1", "0x10", "\u0663", "3,0", "", "2147483648"],
                ImportSettingKind.Number => [" 0.25", "0.25 ", "+0.25", ".5", "5.", "1e-1", "0,25", "\u0660.5", "Infinity", "-Infinity", "", "1e400"],
                ImportSettingKind.Asset => [" res://a.wskl", "a.wskl ", "A.WSKL", "", " uid://0123456789abc", "a.wskl|"],
                _ => [" 10", "10 ", "+10", "010", "1e2", "\u0661\u0660", "", "9223372036854775808"],
            };
            foreach (string probe in probes)
            {
                bool table = def.Check(probe, out string canonical) is null;
                bool reader = Accepted(def.Name, probe);
                if (reader && !table && def.Kind == ImportSettingKind.Count && probe == "9223372036854775808")
                {
                    // The one known difference: the reader clamps a count over what a sound can have to int.MaxValue and the table refuses it, which is the safe way round (the form shows the value as one to fix).
                    Assert.Equal("2147483647", s_read[def.Name](Read(def.Name, probe)));
                    continue;
                }

                if (reader && !table)
                {
                    disagreements.Add($"{def.Name}=\"{probe}\": the importer's reader takes it, the table refuses it.");
                }

                if (table && canonical.Length > 0 && !Accepted(def.Name, canonical))   // (an empty one is not written: the attribute is taken out)
                {
                    disagreements.Add($"{def.Name}=\"{probe}\": the table writes \"{canonical}\", which the importer's reader refuses.");
                }

                if (reader && table && s_read[def.Name](Read(def.Name, probe)) != canonical)
                {
                    disagreements.Add($"{def.Name}=\"{probe}\": the table makes it \"{canonical}\", the reader reads {s_read[def.Name](Read(def.Name, probe))}.");
                }
            }
        }

        Assert.True(disagreements.Count == 0, string.Join("\n", disagreements));
    }

    private static string Num(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    [Fact]
    public void AProblemNamesTheSettingAndWhatIsAllowed()
    {
        ImportSettingDef lod = ImportSettingTable.Find("image", "lodBias")!;
        Assert.Equal("lodBias is 12: it has to be a whole number from -8 to 8.", lod.Check("12", out _));
        Assert.Equal("lodBias is 'two': it has to be a whole number from -8 to 8.", lod.Check("two", out _));
        Assert.Equal("compression is 'zip': it has to be one of uastc, none.", ImportSettingTable.Find("image", "compression")!.Check("zip", out _));
        Assert.Equal("srgb is 'maybe': it has to be true or false.", ImportSettingTable.Find("image", "srgb")!.Check("maybe", out _));
        Assert.Equal("alphaCutoff is 1.5: it has to be a number from 0 to 1.", ImportSettingTable.Find("image", "alphaCutoff")!.Check("1.5", out _));
        Assert.Equal("srgb needs a value (true or false).", ImportSettingTable.Find("image", "srgb")!.Check("  ", out _));
        Assert.Null(ImportSettingTable.Find("sound", "loopStart")!.Check("", out string empty));
        Assert.Equal("", empty);
    }
}
