using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Content.Import;
using Weft.Graphics.Shaders;

namespace Weft.Rendering.Shaders;

/// <summary>
/// Slang modules into <see cref="ShaderBundle"/>s (<c>.wshd</c>): each module with entry points is compiled to SPIR-V (Vulkan) and to Metal shading language (Metal), with its reflection, once without defines and once for each
/// <c>&lt;Variant&gt;</c> its <c>.wimp</c> lists. The files the compiler read (<c>import</c>, <c>#include</c>) are the artifact's dependencies, so editing a library re-imports every shader
/// that uses it, and the library is not imported on its own. A module with no <c>[shader(…)]</c> entry point is not an asset: it only serves the others.
/// <para>
/// A <em>material shader</em> (a <c>.slang</c> file that defines <c>evaluateMaterialGraph</c> and has no entry point, or a material graph, <c>.wgph</c> of the kind <c>material</c>, compiled to Slang) is put together with each
/// of the engine's passes (<see cref="MaterialShaderCompiler.Compose"/>) and compiled for both backends, into one bundle that has a variant for each pass (<see cref="MaterialShaderArtifact"/>). Its key is the source's, and
/// the fingerprint holds the engine shaders it is put together with: a change to <c>forward.slang</c>, <c>depth.slang</c>, <c>shadow.slang</c> or what they include imports it again. A game with no shader compiler draws a
/// material with such a shader from this artifact (<see cref="MaterialShaderCompiler.Compile"/>).
/// </para>
/// </summary>
public sealed class ShaderImporter : IAssetImporter
{
    private readonly int _optimization;
    private readonly string? _engineShaders;

    /// <param name="optimization">Slang's optimization level.</param>
    /// <param name="engineShaders">The folder with the engine's pass shaders, which material shaders are put together with; null looks for it the way a program that compiles does.</param>
    public ShaderImporter(int optimization = 1, string? engineShaders = null)
    {
        _optimization = optimization;
        _engineShaders = engineShaders ?? ShaderLibrary.EngineShaderFolder();
    }

    public string Name => "shader";

    public IReadOnlyList<string> Extensions { get; } = [.. AssetFormats.ExtensionsOfType("shader"), AssetFormats.Graph.Extension];

    /// <summary>Slang's version, the optimization level, the ABI the code is for, and the engine shaders material shaders are put together with: a new compiler, a new engine layout or an edited engine shader imports again.</summary>
    public string Fingerprint => $"material shaders 1; slang {ShaderCompiler.CompilerVersion}; abi {ShaderAbi.Version}; opt {_optimization}; engine {(_engineShaders is { } folder ? MaterialShaderCompiler.EngineKey(folder) : "none")}";

    /// <summary>Whether the file is a shader module with an entry point, a material shader, or a material graph: a library module and the other kinds of graph (animation, logic) are not assets.</summary>
    public bool Takes(string source, byte[] bytes)
    {
        if (AssetFormats.Graph.Matches(source))
        {
            return MaterialGraphOf(bytes, source) is not null;
        }

        string text = System.Text.Encoding.UTF8.GetString(bytes);
        return text.Contains("[shader(", StringComparison.Ordinal) || IsMaterialShader(text);
    }

    public ImportResult? Import(ImportContext context)
    {
        if (AssetFormats.Graph.Matches(context.Source))
        {
            // A graph that does not compile has no artifact: every material that uses it says so when it is loaded.
            return MaterialGraphOf(context.Bytes, context.Source) is { Success: true } graph ? ImportMaterialShader(context, graph.SlangSource) : null;
        }

        string text = System.Text.Encoding.UTF8.GetString(context.Bytes);
        if (!text.Contains("[shader(", StringComparison.Ordinal))
        {
            return IsMaterialShader(text) ? ImportMaterialShader(context, text) : null;
        }

        if (context.PhysicalPath(context.SourcePath) is not { } physical || context.PhysicalRoot is not { } root)
        {
            throw new ContentException($"Shader '{context.Source}' is not a file in a folder: the compiler reads its imports from disk. Import the folder.");
        }

        var variants = new List<(string, IReadOnlyList<CompiledShader>)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var dependencies = new HashSet<string>(StringComparer.Ordinal);
        IEnumerable<IReadOnlyDictionary<string, string>> defineSets =
            [new Dictionary<string, string>(), .. context.Settings.Variants.Select(v => v.Defines)];
        foreach (IReadOnlyDictionary<string, string> defines in defineSets)
        {
            string key = ShaderBundle.VariantKey(defines);
            if (!seen.Add(key))
            {
                continue;
            }

            // Every backend: a shader that does not compile for one of them is an error of the shader, found here and not on the machine of someone who has a Mac.
            var backends = new List<CompiledShader>();
            foreach (ShaderBackend backend in new[] { ShaderBackend.Spirv, ShaderBackend.Msl })
            {
                var compiler = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [root], Defines = defines, Optimization = _optimization, Backend = backend });
                try
                {
                    backends.Add(compiler.CompileFile(physical));
                }
                catch (ShaderCompileException e)
                {
                    throw new ContentException(backend == ShaderBackend.Spirv ? e.Message : $"{e.Message} (compiling for {backend})");
                }
            }

            variants.Add((key, backends));
            foreach (string dependency in backends.SelectMany(b => b.Dependencies))
            {
                dependencies.Add(dependency);
            }
        }

        foreach (string dependency in dependencies)
        {
            if (RelativeToProject(root, dependency) is { } relative)
            {
                context.Depend("res://" + relative);
            }
        }

        return new ImportResult(ShaderBundle.Write(Path.GetFileNameWithoutExtension(context.Source), variants), AssetFormats.Shader.Extension);
    }

    private static bool IsMaterialShader(string text) => text.Contains("evaluateMaterialGraph(", StringComparison.Ordinal);

    /// <summary>The material graph's compiled Slang, or null when the file is not a material graph (a graph of another kind, or a file that is not a graph).</summary>
    private static MaterialGraphCompileResult? MaterialGraphOf(byte[] bytes, string source)
    {
        try
        {
            GraphDocument graph = GraphDocument.Parse(bytes, source);
            return graph.Kind == MaterialGraphRegistry.Kind ? MaterialGraphCompiler.Compile(graph) : null;
        }
        catch (ContentException)
        {
            return null;
        }
    }

    private ImportResult ImportMaterialShader(ImportContext context, string source)
    {
        string folder = _engineShaders ?? throw new ContentException($"'{context.Source}' is a material shader: it is put together with the engine's shaders (forward.slang and the other passes), and the folder with them was not found next to the program.");
        string sourceKey = MaterialShaderCompiler.SourceKey(source);
        string engineKey = MaterialShaderCompiler.EngineKey(folder);
        string[] searchPaths = context.PhysicalRoot is { } root ? [folder, root] : [folder];
        var passes = new List<(MaterialShaderPass, IReadOnlyList<CompiledShader>)>();
        var dependencies = new HashSet<string>(StringComparer.Ordinal);
        foreach (MaterialShaderPass pass in MaterialShaderCompiler.Passes)
        {
            var backends = new List<CompiledShader>();
            string module = MaterialShaderCompiler.ModuleName(sourceKey, pass);
            foreach (ShaderBackend backend in new[] { ShaderBackend.Spirv, ShaderBackend.Msl })
            {
                var compiler = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = searchPaths, Optimization = _optimization, Backend = backend });
                try
                {
                    backends.Add(compiler.CompileSource(module, MaterialShaderCompiler.Compose(source, pass), Path.Combine(folder, module + ".slang")));
                }
                catch (ShaderCompileException e)
                {
                    throw new ContentException($"{e.Message} (the material shader {context.Source}, put together with {MaterialShaderCompiler.FileOf(pass)}{(backend == ShaderBackend.Spirv ? "" : $", compiling for {backend}")})");
                }
            }

            passes.Add((pass, backends));
            dependencies.UnionWith(backends.SelectMany(b => b.Dependencies));
        }

        if (context.PhysicalRoot is { } projectRoot)
        {
            foreach (string dependency in dependencies)
            {
                if (RelativeToProject(projectRoot, dependency) is { } relative)
                {
                    context.Depend("res://" + relative);
                }
            }
        }

        return new ImportResult(MaterialShaderArtifact.Write(sourceKey, engineKey, passes), AssetFormats.Shader.Extension);
    }

    /// <summary>
    /// The path of a file the compiler read, relative to the project (the index names files that way), or null when it is not part of the project. The compiler may name a file through
    /// another route to the same place (macOS temporary folders are behind a symbolic link), so a path that is not under the root as written is looked for by its longest tail that
    /// exists in the project with the same contents.
    /// </summary>
    private static string? RelativeToProject(string root, string file)
    {
        string relative = Path.GetRelativePath(root, file);
        if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
        {
            return relative.Replace(Path.DirectorySeparatorChar, '/');
        }

        string[] segments = file.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            string tail = string.Join(Path.DirectorySeparatorChar, segments[i..]);
            string candidate = root + Path.DirectorySeparatorChar + tail;
            if (File.Exists(candidate) && File.Exists(file) && File.ReadAllBytes(candidate).AsSpan().SequenceEqual(File.ReadAllBytes(file)))
            {
                return string.Join('/', segments[i..]);
            }
        }

        return null;
    }
}
