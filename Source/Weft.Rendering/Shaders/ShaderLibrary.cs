using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Graphics.Shaders;

namespace Weft.Rendering.Shaders;

/// <summary>
/// Where renderers get their shaders. <see cref="Load"/> takes the compiled artifact of a shader module when its project was imported (<see cref="ShaderImporter"/>), which is how a shipped game
/// and a mod that ships its shaders work: the Slang compiler is never loaded. A module without an artifact is compiled, as in development, if the compiler is there, and the error says what to
/// do when it is not. The engine's own shaders are mounted as <c>shaders://</c> (<see cref="Standard"/>); a mod's are at <c>mod://id/…</c>, with their artifacts in <c>mod://id/imported</c>.
/// The library remembers which files each module it loaded was made from, so that when files change (<see cref="NotifyChanged"/>, from <c>HotReloader.ShadersChanged</c> or a
/// <see cref="VfsWatcher"/>) it can say which modules are out of date (<see cref="ModulesChanged"/>): <see cref="ReloadablePipelines{T}"/> rebuilds on that. It is thread safe.
/// </summary>
public sealed class ShaderLibrary
{
    private readonly ContentLoader _content;
    private readonly ShaderCompilerOptions _options;
    private readonly Func<ShaderCompilerOptions, ShaderCompiler> _createCompiler;
    private readonly Dictionary<string, ShaderCompiler> _compilers = [];
    private readonly Dictionary<(string Module, string Variant), IReadOnlyList<string>> _loaded = []; // what each variant that was loaded was made from: one can import files that another does not
    private readonly Dictionary<string, string> _errors = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    /// <param name="files">The file system the shaders are read from.</param>
    /// <param name="options">The compiler's options, for shaders that have to be compiled.</param>
    /// <param name="createCompiler">Makes the compiler (tests replace it); the default is <see cref="ShaderCompiler"/>.</param>
    /// <param name="canCompile">Says whether shaders without an artifact can be compiled; by default whether the compiler library loads.</param>
    public ShaderLibrary(VirtualFileSystem files, ShaderCompilerOptions? options = null, Func<ShaderCompilerOptions, ShaderCompiler>? createCompiler = null, bool? canCompile = null)
    {
        Files = files;
        _content = new ContentLoader(files);
        _options = options ?? new ShaderCompilerOptions();
        _createCompiler = createCompiler ?? (o => new ShaderCompiler(o));
        CanCompile = canCompile ?? (createCompiler is not null || ShaderCompiler.IsAvailable);
    }

    public VirtualFileSystem Files { get; }

    /// <summary>True when shaders without an artifact can be compiled: the compiler library is there.</summary>
    public bool CanCompile { get; }

    /// <summary>Raised, on the thread that called <see cref="NotifyChanged"/>, with the modules that were loaded and depend on a file that changed.</summary>
    public event Action<IReadOnlyCollection<string>>? ModulesChanged;

    /// <summary>Raised, on the thread that called <see cref="NotifyChanged"/>, with the virtual paths of the files that changed, whether or not a module was made from them: for what reads shader files that are not modules (a material's shader).</summary>
    public event Action<IReadOnlyCollection<string>>? FilesChanged;

    /// <summary>The compile errors of the shaders that are being rebuilt and could not be, one message per group of pipelines; empty when everything is as the files say. The dev overlay shows them.</summary>
    public IReadOnlyList<string> Errors
    {
        get
        {
            lock (_lock)
            {
                return [.. _errors.Values];
            }
        }
    }

    /// <summary>The engine's shaders: the <c>Shaders</c> folder next to the program, as <c>shaders://</c>.</summary>
    public static ShaderLibrary Standard(string? cacheDirectory = null, string? shaderDirectory = null)
    {
        var files = new VirtualFileSystem();
        MountEngineShaders(files, shaderDirectory is null ? null : [shaderDirectory]);
        return new ShaderLibrary(files, new ShaderCompilerOptions { CacheDirectory = cacheDirectory });
    }

    /// <summary>
    /// Mounts the engine's shaders as <c>shaders://</c>. With <paramref name="directories"/> null that is the <c>Shaders</c> folder of the program (<see cref="ProgramShaders"/>), or, with <paramref name="sources"/>, the folders
    /// of the shaders' own sources when the program runs from the repository, so that editing them is what the running program sees.
    /// </summary>
    public static void MountEngineShaders(VirtualFileSystem files, IEnumerable<string>? directories = null, bool sources = false)
    {
        foreach (string directory in directories ?? (sources ? SourceFolders() : []).DefaultIfEmpty(ProgramShaders(AppContext.BaseDirectory)))
        {
            files.Mount("shaders://", new DirectorySource(directory));
        }
    }

    /// <summary>
    /// The shaders of a program in <paramref name="programDirectory"/>: the <c>Shaders</c> folder next to it, or in the bundle of a game exported for a Mac (<c>Name.app/Contents/MacOS</c>, which holds code only)
    /// <c>Contents/Resources/Shaders</c>.
    /// </summary>
    internal static string ProgramShaders(string programDirectory)
    {
        string next = Path.Combine(programDirectory, "Shaders");
        string bundled = Path.GetFullPath(Path.Combine(programDirectory, "..", "Resources", "Shaders"));
        return !Directory.Exists(next) && Directory.Exists(bundled) ? bundled : next;
    }

    /// <summary>The folder with the engine's pass shaders (<c>forward.slang</c> and what it includes) as a program that compiles finds them: the <c>Shaders</c> folder next to it, else the source folder when it runs from the repository. Null when there is none.</summary>
    internal static string? EngineShaderFolder()
    {
        string next = Path.Combine(AppContext.BaseDirectory, "Shaders");
        return File.Exists(Path.Combine(next, "forward.slang")) ? next : SourceFolders().FirstOrDefault(f => File.Exists(Path.Combine(f, "forward.slang")));
    }

    /// <summary>The folders of the shaders' sources (<c>Source/Weft.Rendering/Shaders</c>, <c>Source/Weft.DevTools/Shaders</c>, <c>Source/Weft.UI/Shaders</c>) above the program, or none when it does not run from the repository.</summary>
    private static IEnumerable<string> SourceFolders()
    {
        for (string? directory = AppContext.BaseDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            string rendering = Path.Combine(directory, "Source", "Weft.Rendering", "Shaders");
            if (Directory.Exists(rendering))
            {
                yield return rendering;
                string devTools = Path.Combine(directory, "Source", "Weft.DevTools", "Shaders");
                if (Directory.Exists(devTools))
                {
                    yield return devTools;
                }

                string ui = Path.Combine(directory, "Source", "Weft.UI", "Shaders");
                if (Directory.Exists(ui))
                {
                    yield return ui;
                }

                yield break;
            }
        }
    }

    /// <summary>Reads the artifact indexes again (after an import).</summary>
    public void Refresh()
    {
        lock (_lock)
        {
            _content.Refresh();
        }
    }

    /// <summary>The module at <paramref name="path"/> (<c>shaders://forward.slang</c>), in the variant that <paramref name="defines"/> names, with the code for <paramref name="backend"/> (a device's <c>ShaderBackend</c>).</summary>
    /// <exception cref="ShaderCompileException">It has no artifact and cannot be compiled, or it does not compile.</exception>
    public CompiledShader Load(string path, IReadOnlyDictionary<string, string>? defines = null, ShaderBackend backend = ShaderBackend.Spirv)
    {
        string canonical = VfsPath.Normalize(path);
        string variant = ShaderBundle.VariantKey(defines ?? new Dictionary<string, string>());
        string moduleName = Path.GetFileNameWithoutExtension(canonical);

        string? artifact;
        IReadOnlyList<string> artifactDependencies = [];
        lock (_lock)
        {
            artifact = _content.ArtifactPathFor(canonical);
            if (artifact is not null)
            {
                artifactDependencies = _content.ArtifactDependenciesFor(canonical);
            }
        }

        Exception? artifactProblem = null;
        if (artifact is not null)
        {
            try
            {
                return Remember(canonical, variant, ShaderBundle.Read(Files.ReadAllBytes(artifact), variant, artifactDependencies, backend: backend));
            }
            catch (Exception e) when (e is ShaderCompileException or InvalidDataException or IOException)
            {
                artifactProblem = e;
            }
        }

        if (!Files.FileExists(canonical))
        {
            throw artifactProblem as ShaderCompileException
                ?? ShaderCompileException.Unavailable(moduleName, $"Shader '{canonical}' has neither a compiled artifact nor a source{(artifactProblem is null ? "" : ": " + artifactProblem.Message)}.");
        }

        if (!CanCompile)
        {
            throw ShaderCompileException.Unavailable(moduleName, $"Shader '{canonical}' has no usable compiled artifact{(artifactProblem is null ? "" : " (" + artifactProblem.Message + ")")} and this build does not have the shader compiler. Import its folder with Weft.Runtime --import.");
        }

        ShaderCompiler compiler = CompilerFor(variant, defines, backend);
        return Remember(canonical, variant, Files.TryGetPhysicalPath(canonical) is { } physical
            ? compiler.CompileFile(physical)
            : compiler.CompileSource(moduleName, Files.ReadAllText(canonical), canonical));
    }

    /// <summary>
    /// Compiles Slang <paramref name="source"/> that does not come from a file: a module made at run time (a material's shader put together with an engine shader). Its <c>#include</c>s are looked
    /// for next to <paramref name="includeNextTo"/>, a file of this library. The files it ends up depending on are remembered under <paramref name="moduleName"/>, so that <see cref="ModulesChanged"/> names it
    /// when one of them changes; <see cref="Forget"/> takes it out again.
    /// </summary>
    /// <param name="moduleName">The module's name: in diagnostics, in the cache, and in <see cref="ModulesChanged"/>.</param>
    /// <param name="source">The Slang source text.</param>
    /// <param name="includeNextTo">A virtual path of a shader file (<c>shaders://forward.slang</c>) whose folder holds the files the source includes.</param>
    /// <param name="backend">The code to make (a device's <c>ShaderBackend</c>).</param>
    /// <param name="watchedAs">The name the files it depends on are remembered under, and <see cref="ModulesChanged"/> names it by; <paramref name="moduleName"/> when null. A caller that makes the same module more than once gives each a name of its own, so that freeing one does not forget the other.</param>
    /// <param name="defines">Preprocessor defines to compile with (none by default).</param>
    /// <exception cref="ShaderCompileException">The compiler is not there, <paramref name="includeNextTo"/> is not a file on disk, or the source does not compile.</exception>
    public CompiledShader CompileSource(string moduleName, string source, string includeNextTo, ShaderBackend backend = ShaderBackend.Spirv, string? watchedAs = null, IReadOnlyDictionary<string, string>? defines = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleName);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrEmpty(includeNextTo);
        if (!CanCompile)
        {
            throw ShaderCompileException.Unavailable(moduleName, $"Cannot compile '{moduleName}': this build does not have the shader compiler.");
        }

        string physical = Files.TryGetPhysicalPath(includeNextTo)
            ?? throw ShaderCompileException.Unavailable(moduleName, $"Cannot compile '{moduleName}': '{includeNextTo}' is not a file on disk, so there is no folder to include from.");
        // The folder of that file is searched for the includes; the module itself is a file of its own name there that does not exist (so that it can include a file of the folder that has the name of the pass it is for).
        string directory = Path.GetDirectoryName(physical)!;
        ShaderCompiler compiler = CompilerFor(ShaderBundle.VariantKey(defines ?? new Dictionary<string, string>()), defines, backend, directory);
        string module = VfsPath.Normalize(watchedAs ?? moduleName);
        try
        {
            return Remember(module, "", compiler.CompileSource(moduleName, source, Path.Combine(directory, moduleName + ".slang")));
        }
        catch (ShaderCompileException)
        {
            // A module that has not compiled yet has no list of the files it read: the one it is put together with and the files beside it (what it can include) are what fixing it would change, so that a
            // change to one of them rebuilds what is made from it. A list from an earlier compile that worked is the precise one and stays.
            RememberIfNew(module, [includeNextTo, .. Directory.EnumerateFiles(directory, "*" + AssetFormats.Slang.Extension)]);
            throw;
        }
    }

    /// <summary>
    /// The code for one pass of the custom material shader whose file is <paramref name="shaderPath"/> (a <c>.slang</c> or a <c>.vshd</c>) from the artifact its project's import made (<see cref="MaterialShaderArtifact"/>), or null with
    /// <paramref name="problem"/> saying why not (null when there is no artifact at all). The artifact has to be made from <paramref name="sourceKey"/> when the source is known, and, where the compiler is there to
    /// compile instead (a development build, which has the engine's shader files), from the engine shaders as they are now: an artifact is then only a cache that is looked at. Without the compiler it is what the game has,
    /// and is taken as it is. The module is remembered as <paramref name="module"/> (unless that is null: a look that builds nothing), depending on the engine's shader files, so that <see cref="ModulesChanged"/> names it when one changes.
    /// </summary>
    internal CompiledShader? LoadMaterialArtifact(string shaderPath, string? module, MaterialShaderPass pass, ShaderBackend backend, string? sourceKey, out string? problem)
    {
        problem = null;
        string canonical = VfsPath.Normalize(shaderPath);
        string? artifact;
        IReadOnlyList<string> dependencies;
        lock (_lock)
        {
            artifact = _content.ArtifactPathFor(canonical);
            dependencies = artifact is null ? [] : _content.ArtifactDependenciesFor(canonical);
        }

        if (artifact is null)
        {
            return null;
        }

        CompiledShader shader;
        try
        {
            shader = ShaderBundle.Read(Files.ReadAllBytes(artifact), MaterialShaderArtifact.Variant(pass), dependencies, backend: backend);
        }
        catch (Exception e) when (e is ShaderCompileException or InvalidDataException or IOException)
        {
            problem = $"its compiled artifact {artifact} cannot be used: {e.Message}";
            return null;
        }

        (string source, string engine) = MaterialShaderArtifact.Keys(shader.ModuleName);
        string? engineFolder = Files.TryGetPhysicalPath(MaterialShaderCompiler.EngineShaders + MaterialShaderCompiler.FileOf(pass)) is { } file ? Path.GetDirectoryName(file) : null;
        if (sourceKey is not null && source != sourceKey)
        {
            problem = $"its compiled artifact {artifact} was made from another version of the shader: import the game again";
            return null;
        }

        if (CanCompile && engineFolder is not null && engine != MaterialShaderCompiler.EngineKey(engineFolder))
        {
            problem = $"its compiled artifact {artifact} was made with other engine shaders: import the game again";
            return null;
        }

        if (module is null)
        {
            return shader;
        }

        lock (_lock)
        {
            _loaded[(VfsPath.Normalize(module), "")] = [.. dependencies, .. engineFolder is null ? [] : Directory.EnumerateFiles(engineFolder, "*" + AssetFormats.Slang.Extension)];
        }

        return shader;
    }

    /// <summary>Stops remembering what the module that <see cref="CompileSource"/> made under <paramref name="moduleName"/> depends on.</summary>
    internal void Forget(string moduleName)
    {
        lock (_lock)
        {
            _loaded.Remove((VfsPath.Normalize(moduleName), ""));
        }
    }

    /// <summary>
    /// Says that these files changed (virtual paths, as <c>HotReloader.ShadersChanged</c> reports them): the artifact indexes are read again, and <see cref="ModulesChanged"/> is raised with the
    /// loaded modules that are one of the files or were made from one.
    /// </summary>
    public void NotifyChanged(IEnumerable<string> paths)
    {
        List<string> changed = [.. paths.Select(VfsPath.Normalize)];
        if (changed.Count == 0)
        {
            return;
        }

        var spellings = new HashSet<string>(changed, StringComparer.Ordinal);
        foreach (string path in changed)
        {
            if (Files.TryGetPhysicalPath(path) is { } physical)
            {
                spellings.Add(Path.GetFullPath(physical));
            }
        }

        var affected = new HashSet<string>(StringComparer.Ordinal);
        lock (_lock)
        {
            _content.Refresh();
            foreach (((string module, _), IReadOnlyList<string> dependencies) in _loaded)
            {
                if (spellings.Contains(module) || dependencies.Any(d => spellings.Contains(d) || (Path.IsPathRooted(d) && spellings.Contains(Path.GetFullPath(d)))))
                {
                    affected.Add(module);
                }
            }
        }

        if (affected.Count > 0)
        {
            ModulesChanged?.Invoke(affected);
        }

        FilesChanged?.Invoke(changed);
    }

    /// <summary>Records (or, with null, clears) the error of the group of pipelines called <paramref name="group"/>.</summary>
    internal void SetError(string group, string? message)
    {
        lock (_lock)
        {
            if (message is null)
            {
                _errors.Remove(group);
            }
            else
            {
                _errors[group] = message;
            }
        }
    }

    private void RememberIfNew(string module, IReadOnlyList<string> dependencies)
    {
        lock (_lock)
        {
            _loaded.TryAdd((module, ""), dependencies);
        }
    }

    private CompiledShader Remember(string module, string variant, CompiledShader shader)
    {
        lock (_lock)
        {
            _loaded[(module, variant)] = shader.Dependencies;
        }

        return shader;
    }

    private ShaderCompiler CompilerFor(string variant, IReadOnlyDictionary<string, string>? defines, ShaderBackend backend, string? includeDirectory = null)
    {
        lock (_lock)
        {
            string key = $"{(int)backend}:{variant}:{includeDirectory}";
            if (!_compilers.TryGetValue(key, out ShaderCompiler? compiler))
            {
                var merged = new Dictionary<string, string>(_options.Defines);
                foreach (KeyValuePair<string, string> define in defines ?? new Dictionary<string, string>())
                {
                    merged[define.Key] = define.Value;
                }

                _compilers[key] = compiler = _createCompiler(new ShaderCompilerOptions
                {
                    SearchPaths = includeDirectory is null ? _options.SearchPaths : [.. _options.SearchPaths, includeDirectory],
                    Defines = merged,
                    Optimization = _options.Optimization,
                    DebugInfo = _options.DebugInfo,
                    CacheDirectory = _options.CacheDirectory,
                    Backend = backend,
                });
            }

            return compiler;
        }
    }
}
