using System;
using System.Collections.Generic;
using System.IO;
using Weft.Content.Import;
using Xunit;

namespace Weft.Export.Tests;

/// <summary>
/// The exporter checks the materials' custom shaders itself (<see cref="MaterialShaderExportCheck"/>), so that whoever calls it, the editor's Export window or <c>Weft.Runtime --export</c>, gets the
/// same answer, and an export that would ship a material that cannot be drawn is refused before anything is written.
/// </summary>
public sealed class ExporterShaderCheckTests
{
    private const string GameXml = "<Game name=\"Shaded Game\" organization=\"Test Studio\" version=\"1.0.0\" executable=\"ShadedGame\" identifier=\"org.test.shadedgame\"/>";

    /// <summary>Takes every <c>.slang</c> file, like the shader importer does for a material shader, and makes a fixed artifact.</summary>
    private sealed class FakeShaderImporter : IAssetImporter
    {
        public string Name => "shader";

        public IReadOnlyList<string> Extensions { get; } = [".slang"];

        public string Fingerprint => "1";

        public ImportResult? Import(ImportContext context) => new([1, 2, 3], ".wshd");
    }

    private static Scratch Game(out string game, out string runtime)
    {
        var scratch = new Scratch();
        scratch.Write("game/game.wgam", GameXml);
        scratch.Write("game/packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"/>");
        scratch.Write("game/packages/core/main.luau", "print('hi')");
        scratch.Write("game/shaders/green.slang", "MaterialGraphOutput evaluateMaterialGraph(Material material) { }");
        scratch.Write("game/materials/green.wmat", "<Material version=\"1\" shader=\"res://shaders/green.slang\"/>");
        game = scratch.Path("game");
        runtime = FakeRuntime.Make(scratch, new ExportTarget("linux", "x64"));
        return scratch;
    }

    [Fact]
    public void AnExportOfAMaterialWhoseShaderWasNeverImportedIsRefusedByTheExporterBeforeAnythingIsWritten()
    {
        using Scratch scratch = Game(out string game, out string runtime);
        string output = scratch.Path("out");
        var options = new ExportOptions
        {
            GameFolder = game,
            OutputFolder = output,
            Target = new ExportTarget("linux", "x64"),
            RuntimeDirectory = runtime,
            Cooked = false,
            Importers = [new FakeShaderImporter()],
        };

        ExportException e = Assert.Throws<ExportException>(() => GameExporter.Export(options));

        Assert.Contains("materials/green.wmat", e.Message, StringComparison.Ordinal);
        Assert.Contains("no compiled artifact", e.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }
}
