using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Import;
using Weft.Content.Materials;
using Weft.Content.Packs;
using Weft.Core.Assets;
using Weft.Graphics.Shaders;
using Weft.Native.Tests;
using Weft.Rendering.Shaders;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The compiled form of a custom material shader (<c>Docs/manual/graphics/custom-material-shaders.md</c>): the import makes it for each of the engine's passes and both backends and keys it by the source, the engine shaders and the
/// graph; a library with no shader compiler loads it as the compiler would have made it; a cooked pack carries it; and when it is missing the error names the shader. Needs the Slang library (to import) but no GPU.
/// </summary>
public sealed class MaterialShaderArtifactTests : IDisposable
{
    private const string ShaderPath = "res://shaders/green.slang";

    private readonly string _root = Directory.CreateTempSubdirectory("weft-material-artifact").FullName;
    private readonly string _engine = Directory.CreateTempSubdirectory("weft-material-artifact-engine").FullName;
    private readonly VirtualFileSystem _files = new();

    public MaterialShaderArtifactTests()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
        foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Shaders"), "*.slang"))
        {
            File.Copy(file, Path.Combine(_engine, Path.GetFileName(file)));
        }

        _files.Mount("res://", new DirectorySource(_root, writable: true));
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_engine, recursive: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>A material shader that gives one flat color.</summary>
    private static string Flat(string color) => $$"""
        #include "common.slang"

        MaterialGraphOutput evaluateMaterialGraph(Material material, float3 worldPos, float3 worldNormal, float3 viewDir, float2 uv0, float2 uv1)
        {
            MaterialGraphOutput o;
            o.baseColor = float3({{color}});
            o.alpha = 1.0;
            o.metallic = 0.0;
            o.roughness = 0.5;
            o.normal = worldNormal;
            o.occlusion = 1.0;
            o.emissive = float3(0.0, 0.0, 0.0);
            return o;
        }
        """;

    private static string GraphText(string color)
    {
        GraphDocument graph = MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New());
        GraphNode node = graph.Nodes.Single(n => n.Id == "color");
        return new GraphDocument
        {
            Uid = graph.Uid,
            Format = graph.Format,
            Links = graph.Links,
            Nodes = [.. graph.Nodes.Select(n => n == node ? n with { Properties = [GraphProperty.Text("value", color)] } : n)],
        }.ToXml();
    }

    private void Write(string path, string text)
    {
        string full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private ShaderImporter Importer() => new(engineShaders: _engine);

    private ImportReport Import() => new AssetImporter(_files, [Importer()]).Run();

    private ShaderLibrary Library(bool? canCompile = null, Func<ShaderCompilerOptions, ShaderCompiler>? createCompiler = null, VirtualFileSystem? files = null)
    {
        VirtualFileSystem game = files ?? _files;
        if (!game.DirectoryExists("shaders://"))
        {
            game.Mount("shaders://", new DirectorySource(_engine));
        }

        return new ShaderLibrary(game, createCompiler: createCompiler, canCompile: canCompile);
    }

    private static IEnumerable<string> VariantsOf(byte[] bundle) => ShaderBundle.Variants(bundle);

    [Fact]
    public void ImportingMakesTheCompiledCodeOfEveryPassForBothBackendsFromASlangFileAndFromAGraph()
    {
        Write("shaders/green.slang", Flat("0.0, 1.0, 0.0"));
        Write("graphs/color.vshd", GraphText("0 1 0 1"));
        Write("graphs/other.wagh", AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        Write("shaders/library.slang", "float helper() { return 1.0; }\n");

        ImportReport report = Import();

        Assert.True(report.Success, string.Join("\n", report.Failed));
        Assert.Equal(["graphs/color.vshd", "shaders/green.slang"], report.Imported.Order(StringComparer.Ordinal)); // no animation graph, no library module
        foreach (string artifact in new[] { "res://imported/shaders/green.slang.wshd", "res://imported/graphs/color.vshd.wshd" })
        {
            byte[] bundle = _files.ReadAllBytes(artifact);
            Assert.Equal(["forward", "depth", "shadow", "forwardrt"], VariantsOf(bundle));
            foreach (ShaderBackend backend in new[] { ShaderBackend.Spirv, ShaderBackend.Msl })
            {
                Assert.Equal(["forwardFs", "forwardVs"], ShaderBundle.Read(bundle, "forward", backend: backend).EntryPoints.Order(StringComparer.Ordinal));
                Assert.Equal(["depthMaskFs", "depthVs"], ShaderBundle.Read(bundle, "depth", backend: backend).EntryPoints.Order(StringComparer.Ordinal));
                Assert.Equal(["shadowMaskFs", "shadowVs"], ShaderBundle.Read(bundle, "shadow", backend: backend).EntryPoints.Order(StringComparer.Ordinal));
            }
        }

        var importer = new AssetImporter(_files, [Importer()]);
        Assert.Equal(AssetStatus.UpToDate, importer.StatusOf("shaders/green.slang"));
        Assert.Equal(AssetStatus.NotImportable, importer.StatusOf("graphs/other.wagh"));
        Assert.Equal(AssetStatus.NotImportable, importer.StatusOf("shaders/library.slang"));

        // An authored graph keeps its UID in its file and gets no sidecar.
        Assert.False(File.Exists(Path.Combine(_root, "graphs", "color.vshd.wimp")));
        Assert.False(AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(_root, "graphs", "color.vshd"))).IsNone);
    }

    [Fact]
    public void AModuleThatOnlyMentionsTheFunctionInACommentIsNotAMaterialShaderAndOneWithEntryPointsIsAnOrdinaryShader()
    {
        Write("shaders/mention.slang", "// see evaluateMaterialGraph(Material material) in green.slang\nfloat helper() { return 1.0; }\n");
        Write("shaders/pass.slang", "[shader(\"compute\")] [numthreads(1, 1, 1)] void cs() { }\n// MaterialGraphOutput evaluateMaterialGraph(Material material) { }\n");
        var importer = new AssetImporter(_files, [Importer()]);

        Assert.Equal(AssetStatus.NotImportable, importer.StatusOf("shaders/mention.slang"));
        Assert.False(Importer().Takes("shaders/mention.slang", System.Text.Encoding.UTF8.GetBytes("/* evaluateMaterialGraph( */ float x;")));

        // An ordinary shader is compiled as it is: its artifact is not a material shader's (no variant for each pass).
        ImportReport report = Import();
        Assert.Equal(["shaders/pass.slang"], report.Imported);
        Assert.DoesNotContain("forward", VariantsOf(_files.ReadAllBytes("res://imported/shaders/pass.slang.wshd")));
    }

    [Fact]
    public void AMaterialShaderMayIncludeTheEnginesShadersOnlyAndAProjectFileIsAnErrorOfTheImportNotOfTheGame()
    {
        // A live compile (the editor, a development run) looks for includes in the engine's shader folder alone, so the import must not be more generous: a shader that compiled at import and not in the editor would
        // work in the shipped game and break when it is edited, and an edit to the file it included would leave a stale artifact in use.
        Write("shaders/noise.slang", "float noise(float2 p) { return frac(sin(dot(p, float2(12.9898, 78.233))) * 43758.5453); }\n");
        Write("shaders/uses.slang", "#include \"shaders/noise.slang\"\n" + Flat("0.0, 1.0, 0.0"));

        ImportReport report = Import();

        (string source, string message) = Assert.Single(report.Failed);
        Assert.Equal("shaders/uses.slang", source);
        Assert.Contains("noise.slang", message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "imported", "shaders", "uses.slang.wshd")));
    }

    [Fact]
    public void AnEditToTheSourceToTheEngineShaderItIncludesOrToTheGraphImportsItAgainAndNothingElseDoes()
    {
        Write("shaders/green.slang", Flat("0.0, 1.0, 0.0"));
        Write("graphs/color.vshd", GraphText("0 1 0 1"));
        Assert.Equal(2, Import().Imported.Count);
        Assert.Equal(2, Import().UpToDate.Count);

        Write("shaders/green.slang", Flat("0.0, 0.5, 0.0"));
        Assert.Equal(["shaders/green.slang"], Import().Imported);
        Assert.Empty(Import().Imported);

        // common.slang is not what the pass is, but the pass includes it: the artifacts are made with it.
        File.AppendAllText(Path.Combine(_engine, "common.slang"), "\n// an edit\n");
        ImportReport included = Import();
        Assert.Equal(["graphs/color.vshd", "shaders/green.slang"], included.Imported.Order(StringComparer.Ordinal));
        Assert.Empty(Import().Imported);

        string before = Path.Combine(_root, "imported", "graphs", "color.vshd.wshd");
        byte[] artifact = File.ReadAllBytes(before);
        Write("graphs/color.vshd", GraphText("1 0 0 1"));
        Assert.Equal(["graphs/color.vshd"], Import().Imported);
        Assert.NotEqual(MaterialShaderArtifact.Keys(ShaderBundle.Read(artifact, "forward").ModuleName).Source, MaterialShaderArtifact.Keys(ShaderBundle.Read(File.ReadAllBytes(before), "forward").ModuleName).Source);
    }

    [Fact]
    public void ALibraryWithNoCompilerLoadsTheArtifactAndAnyOtherSourceOrNoArtifactIsRefusedBySayingWhichShaderCannotBeUsed()
    {
        string source = Flat("0.0, 1.0, 0.0");
        Write("shaders/green.slang", source);
        Assert.True(Import().Success);
        ShaderLibrary library = Library(canCompile: false);

        foreach (ShaderBackend backend in new[] { ShaderBackend.Spirv, ShaderBackend.Msl })
        {
            foreach (MaterialShaderPass pass in MaterialShaderCompiler.Passes)
            {
                CompiledShader compiled = MaterialShaderCompiler.Compile(library, backend, "k", new MaterialShaderSource(ShaderPath, source), pass);
                Assert.Equal(backend, compiled.Backend);
                Assert.NotEmpty(compiled.EntryPoints);
            }
        }

        Assert.Null(MaterialShaderCompiler.Unusable(library, ShaderBackend.Spirv, new MaterialShaderSource(ShaderPath, source)));

        // The source was edited after the import: the artifact is not its.
        var edited = new MaterialShaderSource(ShaderPath, Flat("1.0, 0.0, 0.0"));
        var stale = Assert.Throws<ShaderCompileException>(() => MaterialShaderCompiler.Compile(library, ShaderBackend.Spirv, "k", edited, MaterialShaderPass.Forward));
        Assert.Contains(ShaderPath, stale.Message, StringComparison.Ordinal);
        Assert.Contains("another version", stale.Message, StringComparison.Ordinal);
        Assert.Contains("does not have the shader compiler", stale.Message, StringComparison.Ordinal);
        Assert.Contains("another version", MaterialShaderCompiler.Unusable(library, ShaderBackend.Spirv, edited)!, StringComparison.Ordinal);

        // A shader that was never imported.
        var never = new MaterialShaderSource("res://shaders/never.slang", source);
        var missing = Assert.Throws<ShaderCompileException>(() => MaterialShaderCompiler.Compile(library, ShaderBackend.Spirv, "k", never, MaterialShaderPass.Forward));
        Assert.Contains("res://shaders/never.slang", missing.Message, StringComparison.Ordinal);
        Assert.Contains("no compiled artifact", missing.Message, StringComparison.Ordinal);
        Assert.Contains("--import", missing.Message, StringComparison.Ordinal);
        Assert.NotNull(MaterialShaderCompiler.Unusable(library, ShaderBackend.Spirv, never));

        // Where the compiler is, a shader with no artifact is simply compiled.
        Assert.Null(MaterialShaderCompiler.Unusable(Library(canCompile: true), ShaderBackend.Spirv, never));
    }

    [Fact]
    public void WhereTheCompilerIsTheArtifactIsTakenFirstAndItIsOnlyACacheThatIsLookedAt()
    {
        string source = Flat("0.0, 1.0, 0.0");
        Write("shaders/green.slang", source);
        Assert.True(Import().Success);
        ShaderLibrary library = Library(createCompiler: _ => throw new InvalidOperationException("the compiler was started"));

        CompiledShader compiled = MaterialShaderCompiler.Compile(library, ShaderBackend.Spirv, "k", new MaterialShaderSource(ShaderPath, source), MaterialShaderPass.Depth);
        Assert.NotEmpty(compiled.EntryPoints);

        // The engine shaders changed since the import (the artifact is not made with these): it is compiled again.
        File.AppendAllText(Path.Combine(_engine, "common.slang"), "\n// an edit\n");
        var error = Assert.Throws<InvalidOperationException>(() => MaterialShaderCompiler.Compile(library, ShaderBackend.Spirv, "k", new MaterialShaderSource(ShaderPath, source), MaterialShaderPass.Depth));
        Assert.Equal("the compiler was started", error.Message);
        Assert.Null(MaterialShaderCompiler.Unusable(Library(canCompile: false), ShaderBackend.Spirv, new MaterialShaderSource(ShaderPath, source))); // without the compiler it is taken as it is
    }

    [Fact]
    public void TheEngineKeyIsTheSameForTheShadersFolderOfAPublishedProgramAndForTheSourceFoldersOfAWatchedRunFromTheRepository()
    {
        // A published program has the engine's shaders in one folder, with the dev tools' and the UI's beside the renderer's. A run from the repository mounts the renderer's source folder alone as shaders:// (the others
        // are mounted beside it, but are not in its folder): the import (which uses the first) and the renderer (which looks at the second) have to agree on what the material modules are made of.
        File.WriteAllText(Path.Combine(_engine, "imgui.slang"), "// the dev tools' shader");
        File.WriteAllText(Path.Combine(_engine, "ui.slang"), "// the UI's shader");
        string renderer = Directory.CreateTempSubdirectory("weft-material-artifact-renderer").FullName;
        try
        {
            foreach (string file in Directory.GetFiles(_engine, "*.slang").Where(f => Path.GetFileName(f) is not ("imgui.slang" or "ui.slang")))
            {
                File.Copy(file, Path.Combine(renderer, Path.GetFileName(file)));
            }

            string source = Flat("0.0, 1.0, 0.0");
            Write("shaders/green.slang", source);
            Assert.True(Import().Success);
            var watched = new VirtualFileSystem();
            watched.Mount("shaders://", new DirectorySource(renderer));
            watched.Mount("res://", new DirectorySource(_root));
            var library = new ShaderLibrary(watched, createCompiler: _ => throw new InvalidOperationException("the compiler was started"));

            CompiledShader compiled = MaterialShaderCompiler.Compile(library, ShaderBackend.Spirv, "k", new MaterialShaderSource(ShaderPath, source), MaterialShaderPass.Forward);

            Assert.NotEmpty(compiled.EntryPoints);
            Assert.Equal(MaterialShaderCompiler.EngineKey(_engine), MaterialShaderCompiler.EngineKey(renderer));

            // What a material module cannot depend on does not change it, and what it includes does.
            string before = MaterialShaderCompiler.EngineKey(_engine);
            File.AppendAllText(Path.Combine(_engine, "ui.slang"), "\n// an edit\n");
            File.AppendAllText(Path.Combine(_engine, "tonemap.slang"), "\n// an edit\n");
            Assert.Equal(before, MaterialShaderCompiler.EngineKey(_engine));
            File.AppendAllText(Path.Combine(_engine, "bsdf.slang"), "\n// an edit\n");     // forward.slang includes common.slang, which includes it
            Assert.NotEqual(before, MaterialShaderCompiler.EngineKey(_engine));
        }
        finally
        {
            Directory.Delete(renderer, recursive: true);
        }
    }

    [Fact]
    public void ACookedPackCarriesTheArtifactsAndTheGraphStaysAsADocumentWhileTheSlangSourceIsReplaced()
    {
        string source = Flat("0.0, 1.0, 0.0");
        Write("shaders/green.slang", source);
        Write("graphs/color.vshd", GraphText("0 1 0 1"));
        Write("materials/slang.wmat", "<Material version=\"1\" shader=\"res://shaders/green.slang\"/>");
        Write("materials/graph.wmat", "<Material version=\"1\" shader=\"res://graphs/color.vshd\"/>");
        Assert.True(Import().Success);
        string pack = Path.Combine(_engine, "game.wpak");
        GamePacker.Pack(new PackRequest { Folder = _root, Output = pack, Cooked = true });

        using PackSource packed = PackSource.Open(pack);
        var game = new VirtualFileSystem();
        game.Mount("res://", packed);
        Assert.False(game.FileExists("res://shaders/green.slang")); // replaced by its artifact
        Assert.True(game.FileExists("res://imported/shaders/green.slang.wshd"));
        Assert.True(game.FileExists("res://graphs/color.vshd")); // an authored document is its own source: cooked, and still there
        Assert.True(game.FileExists("res://imported/graphs/color.vshd.wshd"));

        // What the game resolves: the Slang file is only its artifact, the graph is compiled as ever and finds its artifact by what it compiles to.
        var content = new ContentLoader(game);
        ShaderLibrary library = Library(canCompile: false, files: game);
        MaterialShader fromSlang = MaterialShader.Resolve(game, content.Assets, MaterialAsset.Load(game, "res://materials/slang.wmat").Resolve(content.Assets, "res://materials/slang.wmat"), p => content.ArtifactPathFor(p) is not null)!;
        MaterialShader fromGraph = MaterialShader.Resolve(game, content.Assets, MaterialAsset.Load(game, "res://materials/graph.wmat").Resolve(content.Assets, "res://materials/graph.wmat"), p => content.ArtifactPathFor(p) is not null)!;
        Assert.True(fromSlang.Precompiled);
        Assert.Null(fromSlang.Source);
        Assert.Empty(fromSlang.Problems);
        Assert.False(fromGraph.Precompiled);
        Assert.NotNull(fromGraph.Source);

        foreach (MaterialShader shader in new[] { fromSlang, fromGraph })
        {
            foreach (MaterialShaderPass pass in MaterialShaderCompiler.Passes)
            {
                CompiledShader compiled = MaterialShaderCompiler.Compile(library, ShaderBackend.Spirv, "k", new MaterialShaderSource(shader.Path, shader.Source), pass);
                Assert.Equal(0x07230203u, BitConverter.ToUInt32(compiled.Spirv(compiled.EntryPoints[0]), 0));
            }
        }
    }
}
