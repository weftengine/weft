using System;
using System.IO;
using System.Linq;
using Weft.Content.Import;
using Weft.Native.Tests;
using Weft.Rendering.Shaders;
using Xunit;

namespace Weft.Export.Tests;

/// <summary>
/// The export's check of the materials whose custom shader has no compiled artifact (<see cref="MaterialShaderExportCheck"/>): a game shipped without the shader compiler would draw them with the standard
/// shading, so the check says so before anything is written. Needs the Slang library (the importer's fingerprint is its version) but compiles nothing in the cases that fail.
/// </summary>
public sealed class MaterialShaderExportCheckTests : IDisposable
{
    private const string Shader = """
        #include "common.slang"

        MaterialGraphOutput evaluateMaterialGraph(Material material, float3 worldPos, float3 worldNormal, float3 viewDir, float2 uv0, float2 uv1)
        {
            MaterialGraphOutput o;
            o.baseColor = float3(0.0, 1.0, 0.0);
            o.alpha = 1.0;
            o.metallic = 0.0;
            o.roughness = 0.5;
            o.normal = worldNormal;
            o.occlusion = 1.0;
            o.emissive = float3(0.0, 0.0, 0.0);
            return o;
        }
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("weft-material-export-check").FullName;
    private readonly string _engine = Directory.CreateTempSubdirectory("weft-material-export-check-engine").FullName;

    public MaterialShaderExportCheckTests()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
        foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Shaders"), "*.slang"))
        {
            File.Copy(file, Path.Combine(_engine, Path.GetFileName(file)));
        }
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_engine, recursive: true);
        GC.SuppressFinalize(this);
    }

    private IAssetImporter[] Importers => [new ShaderImporter(engineShaders: _engine)];

    private void Write(string relative, string text)
    {
        string full = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private void WriteGame()
    {
        Write("shaders/green.slang", Shader);
        Write("materials/green.wmat", "<Material version=\"1\" shader=\"res://shaders/green.slang\"/>");
        Write("materials/plain.wmat", "<Material version=\"1\"/>");
        Write("data/ignored.wmat", "<Material version=\"1\" shader=\"res://shaders/green.slang\"/>");
    }

    [Fact]
    public void AMaterialWhoseShaderWasNeverImportedIsAProblemWhereTheExportCannotCompileItAndNotWhereItCan()
    {
        WriteGame();

        // Cooked: the export imports in a copy, which needs the compiler.
        Assert.Empty(MaterialShaderExportCheck.Problems(_root, Importers, cooked: true, canCompile: true, cancellation: TestContext.Current.CancellationToken));
        string problem = Assert.Single(MaterialShaderExportCheck.Problems(_root, Importers, cooked: true, canCompile: false, cancellation: TestContext.Current.CancellationToken));
        Assert.Contains("materials/green.wmat", problem, StringComparison.Ordinal);
        Assert.Contains("shaders/green.slang", problem, StringComparison.Ordinal);
        Assert.Contains("no compiled artifact", problem, StringComparison.Ordinal);
        Assert.Contains("--import", problem, StringComparison.Ordinal);

        // Not cooked: the files are packed as they are, so the artifact has to be there already.
        string packed = Assert.Single(MaterialShaderExportCheck.Problems(_root, Importers, cooked: false, canCompile: true, cancellation: TestContext.Current.CancellationToken));
        Assert.Contains("not cooked", packed, StringComparison.Ordinal);
    }

    [Fact]
    public void AnImportedShaderIsFineAndAnEditAfterwardsIsAProblemAgain()
    {
        WriteGame();
        var files = new Weft.Content.FileSystem.VirtualFileSystem();
        files.Mount("res://", new Weft.Content.FileSystem.DirectorySource(_root, writable: true));
        Assert.True(new AssetImporter(files, Importers).Run().Success);

        foreach (bool cooked in new[] { true, false })
        {
            Assert.Empty(MaterialShaderExportCheck.Problems(_root, Importers, cooked, canCompile: false, cancellation: TestContext.Current.CancellationToken));
        }

        Write("shaders/green.slang", Shader.Replace("0.0, 1.0, 0.0", "0.0, 0.5, 0.0", StringComparison.Ordinal));
        string stale = Assert.Single(MaterialShaderExportCheck.Problems(_root, Importers, cooked: true, canCompile: false, cancellation: TestContext.Current.CancellationToken));
        Assert.Contains("out of date", stale, StringComparison.Ordinal);
        Assert.Single(MaterialShaderExportCheck.Problems(_root, Importers, cooked: false, canCompile: true, cancellation: TestContext.Current.CancellationToken));
        Assert.Empty(MaterialShaderExportCheck.Problems(_root, Importers, cooked: true, canCompile: true, cancellation: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ASlangFileThatIsNotAMaterialShaderIsAProblemWhateverTheExportCanDo()
    {
        Write("shaders/odd.slang", "// no evaluateMaterialGraph in here\n");
        Write("materials/odd.wmat", "<Material version=\"1\" shader=\"res://shaders/odd.slang\"/>");

        string problem = Assert.Single(MaterialShaderExportCheck.Problems(_root, Importers, cooked: true, canCompile: true, cancellation: TestContext.Current.CancellationToken));

        Assert.Contains("materials/odd.wmat", problem, StringComparison.Ordinal);
        Assert.Contains("evaluateMaterialGraph", problem, StringComparison.Ordinal);
    }
}
