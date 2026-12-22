using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Weft.Core.Graphics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>The depth prepass's or a shadow pass's pipelines, by cull mode (0 culls back faces, 1 is for double-sided materials): for opaque geometry (the vertex shader only) and for alpha-masked geometry (which also discards the holes).</summary>
internal sealed record DepthPipelines(Pipeline[] Opaque, Pipeline[] Mask)
{
    /// <summary>Makes the four pipelines of a pass from its vertex and mask fragment shader; <paramref name="name"/> is the pass ("Depth", "Shadow"), <paramref name="suffix"/> says whose (empty for the engine's own).</summary>
    public static DepthPipelines Create(GraphicsDevice device, PipelineScope scope, ShaderCode vertex, ShaderCode fragment, string name, string suffix = "")
    {
        var opaque = new Pipeline[2];
        var mask = new Pipeline[2];
        for (int doubleSided = 0; doubleSided < 2; doubleSided++)
        {
            CullMode cull = doubleSided == 1 ? CullMode.None : CullMode.Back;
            string sides = doubleSided == 1 ? " (double sided)" : "";
            opaque[doubleSided] = scope.Add(device.CreateGraphicsPipeline(
                new GraphicsPipelineDescription(vertex, null, [], PixelFormat.D32Sfloat, CullMode: cull, DepthTest: true, DepthWrite: true), name + sides + suffix));
            mask[doubleSided] = scope.Add(device.CreateGraphicsPipeline(
                new GraphicsPipelineDescription(vertex, fragment, [], PixelFormat.D32Sfloat, CullMode: cull, DepthTest: true, DepthWrite: true), name + " mask" + sides + suffix));
        }

        return new DepthPipelines(opaque, mask);
    }
}

/// <summary>The forward pass's pipelines, by cull mode (0 culls back faces, 1 is for double-sided materials): for opaque and alpha-masked geometry, and for blended geometry.</summary>
internal sealed record ForwardPipelines(Pipeline[] Opaque, Pipeline[] Blend)
{
    /// <summary>Makes the four pipelines of the forward pass from its vertex and fragment shader; <paramref name="suffix"/> says whose (empty for the engine's own).</summary>
    public static ForwardPipelines Create(GraphicsDevice device, PipelineScope scope, ShaderCode vertex, ShaderCode fragment, string suffix = "")
    {
        var opaque = new Pipeline[2];
        var blend = new Pipeline[2];
        for (int doubleSided = 0; doubleSided < 2; doubleSided++)
        {
            CullMode cull = doubleSided == 1 ? CullMode.None : CullMode.Back;
            string sides = doubleSided == 1 ? " (double sided)" : "";
            opaque[doubleSided] = scope.Add(device.CreateGraphicsPipeline(
                new GraphicsPipelineDescription(vertex, fragment, [PixelFormat.R16G16B16A16Sfloat], PixelFormat.D32Sfloat, CullMode: cull, DepthTest: true), "Forward" + sides + suffix));
            blend[doubleSided] = scope.Add(device.CreateGraphicsPipeline(
                new GraphicsPipelineDescription(vertex, fragment, [PixelFormat.R16G16B16A16Sfloat], PixelFormat.D32Sfloat, CullMode: cull, DepthTest: true, Blend: BlendMode.Alpha), "Forward blend" + sides + suffix));
        }

        return new ForwardPipelines(opaque, blend);
    }
}

/// <summary>
/// The pipelines of one custom material shader. <see cref="Forward"/> always; <see cref="Depth"/> and <see cref="Shadow"/> only for an alpha-masked material (their fragment shaders evaluate the shader's alpha, so
/// that the prepass and the shadows cut out what the forward pass does); an opaque or blended material keeps the engine's depth and shadow pipelines. <see cref="ForwardRt"/> is the forward pass of the variant that traces
/// rays (<c>WEFT_RT</c>: shadows and reflections), made only on a device that can trace rays.
/// </summary>
internal sealed record CustomPipelines(ForwardPipelines Forward, DepthPipelines? Depth, DepthPipelines? Shadow, ForwardPipelines? ForwardRt = null);

/// <summary>Which engine pass a material's shader is put together with.</summary>
internal enum MaterialShaderPass
{
    /// <summary>The forward pass (<c>forward.slang</c>): the shader gives the whole surface.</summary>
    Forward,

    /// <summary>The depth prepass (<c>depth.slang</c>): the shader gives the alpha that the mask tests.</summary>
    Depth,

    /// <summary>The shadow passes (<c>shadow.slang</c>): the shader gives the alpha that the mask tests.</summary>
    Shadow,

    /// <summary>The forward pass of the variant that traces rays (<c>forward.slang</c> with <c>WEFT_RT</c>): what <see cref="Forward"/> is, with the shadows and the reflections that the frame traces.</summary>
    ForwardRt,
}

/// <summary>The shader of a material as the renderer builds it.</summary>
/// <param name="Path">The shader's file (a <c>.slang</c> or a <c>.vshd</c>), a canonical virtual path: the artifact of an imported project is looked for under it, and it names the shader in messages.</param>
/// <param name="Source">The Slang source that defines <c>evaluateMaterialGraph</c>, or null when the game only has the compiled artifact (<see cref="MaterialShader.Precompiled"/>).</param>
internal sealed record MaterialShaderSource(string Path, string? Source);

/// <summary>
/// Puts a material's shader (Slang that defines <c>evaluateMaterialGraph</c>, see <c>Docs/manual/graphics/custom-material-shaders.md</c>) together with an engine pass and compiles them. The one place that
/// makes a material shader's code: <see cref="Compile"/> takes the artifact of the import first (<see cref="MaterialShaderArtifact"/>), which is how a shipped game, with no shader compiler, draws one, and compiles
/// only when there is none; the importer (<see cref="ShaderImporter"/>) makes that artifact from <see cref="Compose"/>, so that the two are the same code.
/// </summary>
internal static partial class MaterialShaderCompiler
{
    /// <summary>The file of the engine's shaders that the module is made next to: its folder is where the includes are found.</summary>
    internal const string EngineShaders = "shaders://";

    /// <summary>The passes a material shader is made for, in the order of an artifact.</summary>
    internal static readonly MaterialShaderPass[] Passes = [MaterialShaderPass.Forward, MaterialShaderPass.Depth, MaterialShaderPass.Shadow, MaterialShaderPass.ForwardRt];

    /// <summary>The preprocessor defines a pass is compiled with: <c>WEFT_RT</c> for the forward pass that traces rays, none for the others (the define is the compiler's option, not a line of the source, so that the material's lines keep their numbers).</summary>
    public static IReadOnlyDictionary<string, string> DefinesOf(MaterialShaderPass pass) =>
        pass == MaterialShaderPass.ForwardRt ? new Dictionary<string, string> { [SceneRenderer.RayDefine] = "1" } : new Dictionary<string, string>();

    /// <summary>The Slang module for a pass: the material's source, then <c>USE_MATERIAL_GRAPH</c> (which makes the pass call <c>evaluateMaterialGraph</c>), then the pass's own file. The material's lines keep their numbers in diagnostics.</summary>
    public static string Compose(string materialSource, MaterialShaderPass pass) =>
        $"{materialSource}\n#define USE_MATERIAL_GRAPH 1\n#include \"{FileOf(pass)}\"\n";

    /// <summary>The name of the module made for <paramref name="pass"/> from the shader with the key <paramref name="key"/>: what <see cref="ShaderLibrary.ModulesChanged"/> names.</summary>
    public static string ModuleName(string key, MaterialShaderPass pass) => $"material-{key}-{FileOf(pass)}" + (pass == MaterialShaderPass.ForwardRt ? "-rt" : "");

    /// <summary>
    /// The name a build of <see cref="ModuleName"/> is watched under (<see cref="ShaderLibrary.ModulesChanged"/> names it): the module's, or, with an <paramref name="instance"/> (one <see cref="CustomShader"/>), one that is
    /// its own, so that two builds of the same module (an opaque and a masked material, two renderers on one library, a shader made again) never forget or report each other's.
    /// </summary>
    public static string WatchedName(string key, MaterialShaderPass pass, string? instance = null) => instance is null ? ModuleName(key, pass) : ModuleName(key, pass) + "#" + instance;

    /// <summary>What identifies a shader's source: a hash of its text. An artifact says which source it was made from by it.</summary>
    public static string SourceKey(string source) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..24];

    /// <summary>
    /// What identifies the engine shaders a material shader is put together with: a hash of the files the passes are made of (<c>forward.slang</c>, <c>depth.slang</c>, <c>shadow.slang</c> and, from their <c>#include</c>s,
    /// what they include in turn), by name, in order. A change to one of them changes it; a change to another shader of the folder (the dev tools' or the UI's, which a published program has beside these and a run from the
    /// repository has in folders of their own) does not, so the import and the renderer agree whichever folder they look at. It is worked out again only when one of those files changed (its length or time), not each time
    /// it is asked.
    /// </summary>
    public static string EngineKey(string folder)
    {
        string full = System.IO.Path.GetFullPath(folder);
        if (s_engineKeys.TryGetValue(full, out EngineKeyEntry? known) && known.Stamps.All(StampIsCurrent))
        {
            return known.Key;
        }

        List<string> files = IncludeClosure(full);
        List<(string File, long Length, long Ticks)> stamps = [.. files.Select(f => (f, new FileInfo(f))).Select(p => (p.f, p.Item2.Exists ? p.Item2.Length : -1L, p.Item2.Exists ? p.Item2.LastWriteTimeUtc.Ticks : 0L))];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(System.IO.Path.GetRelativePath(full, file).Replace('\\', '/') + "\n"));
            hash.AppendData(File.ReadAllBytes(file));
        }

        string key = Convert.ToHexString(hash.GetHashAndReset())[..24];
        if (s_engineKeys.Count > MaxEngineKeys)
        {
            s_engineKeys.Clear();
        }

        s_engineKeys[full] = new EngineKeyEntry(stamps, key);
        return key;

        static bool StampIsCurrent((string File, long Length, long Ticks) stamp)
        {
            var info = new FileInfo(stamp.File);
            return info.Exists ? info.Length == stamp.Length && info.LastWriteTimeUtc.Ticks == stamp.Ticks : stamp.Length < 0;
        }
    }

    private const int MaxEngineKeys = 32;

    private sealed record EngineKeyEntry(IReadOnlyList<(string File, long Length, long Ticks)> Stamps, string Key);

    private static readonly ConcurrentDictionary<string, EngineKeyEntry> s_engineKeys = new(StringComparer.Ordinal);

    /// <summary>The files of the pass shaders in <paramref name="folder"/> and what they include, directly or not, in order; a file that is named and not there is left out (the key then changes when it appears).</summary>
    private static List<string> IncludeClosure(string folder)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(Passes.Select(p => System.IO.Path.Combine(folder, FileOf(p))));
        while (pending.Count > 0)
        {
            string file = pending.Pop();
            if (!File.Exists(file) || !found.Add(file))
            {
                continue;
            }

            foreach (Match include in IncludeLine().Matches(File.ReadAllText(file)))
            {
                pending.Push(System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(file)!, include.Groups["file"].Value)));
            }
        }

        return [.. found];
    }

    [GeneratedRegex("""^[ \t]*#[ \t]*include[ \t]+"(?<file>[^"\r\n]+)""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex IncludeLine();

    /// <summary>
    /// The shader's code for a pass: from the artifact of the import when there is a usable one, else compiled from the source. A usable artifact is the project's own (it is looked for under the shader's file), made
    /// from this source (when the source is known) and, where the compiler is there to say, from these engine shaders.
    /// </summary>
    /// <param name="instance">Whose build it is (<see cref="WatchedName"/>); null for a build that is nobody's.</param>
    /// <exception cref="ShaderCompileException">There is no usable artifact and the shader cannot be compiled (the compiler is not there, or there is no source), or it does not compile; the message names the shader.</exception>
    public static CompiledShader Compile(ShaderLibrary shaders, ShaderBackend backend, string key, MaterialShaderSource shader, MaterialShaderPass pass, string? instance = null)
    {
        string module = ModuleName(key, pass);
        string watched = WatchedName(key, pass, instance);
        if (shaders.LoadMaterialArtifact(shader.Path, watched, pass, backend, shader.Source is null ? null : SourceKey(shader.Source), out string? why) is { } artifact)
        {
            return artifact;
        }

        string reason = why ?? "it has no compiled artifact";
        if (shader.Source is null)
        {
            throw ShaderCompileException.Unavailable(module, $"The material shader {shader.Path} is not in the game as source and has no usable compiled artifact ({reason}). Import the game with Weft.Runtime --import where the shader compiler is, then export it again.");
        }

        if (!shaders.CanCompile)
        {
            throw ShaderCompileException.Unavailable(module, $"The material shader {shader.Path} cannot be used: {reason}, and this build does not have the shader compiler. Import the game with Weft.Runtime --import where it is, then export it again.");
        }

        return shaders.CompileSource(module, Compose(shader.Source, pass), EngineShaders + FileOf(pass), backend, watched, DefinesOf(pass));
    }

    /// <summary>
    /// Why the renderer cannot draw with the shader, or null when it can: there is no usable artifact and nothing to compile it with (the compiler is not there, or the game has no source). A look, nothing is built.
    /// </summary>
    public static string? Unusable(ShaderLibrary shaders, ShaderBackend backend, MaterialShaderSource shader)
    {
        if (shaders.CanCompile && shader.Source is not null)
        {
            return null;
        }

        if (shaders.LoadMaterialArtifact(shader.Path, null, MaterialShaderPass.Forward, backend, shader.Source is null ? null : SourceKey(shader.Source), out string? why) is not null)
        {
            return null;
        }

        return (shader.Source is null ? "the game has only its compiled artifact, and " : "this build does not have the shader compiler, and ") + (why ?? "it has no compiled artifact");
    }

    /// <summary>The engine's file for a pass.</summary>
    internal static string FileOf(MaterialShaderPass pass) => pass switch
    {
        MaterialShaderPass.Depth => "depth.slang",
        MaterialShaderPass.Shadow => "shadow.slang",
        _ => "forward.slang",   // the forward pass, and the variant of it that traces rays
    };
}

/// <summary>
/// The compiled form of a material shader (<c>x.slang.wshd</c>, <c>x.vshd.wshd</c> in <c>imported/</c>), a <see cref="ShaderBundle"/> with one variant for each pass (<c>forward</c>, <c>depth</c>, <c>shadow</c>; SPIR-V and Metal
/// shading language in each). Its module name says what it was made from: <c>sourceKey/engineKey</c> (<see cref="MaterialShaderCompiler.SourceKey"/> of the Slang source, <see cref="MaterialShaderCompiler.EngineKey"/> of the engine shaders).
/// </summary>
internal static class MaterialShaderArtifact
{
    /// <summary>The variant of a pass.</summary>
    public static string Variant(MaterialShaderPass pass) => pass.ToString().ToLowerInvariant();

    /// <summary>The module name of an artifact made from these.</summary>
    public static string Name(string sourceKey, string engineKey) => sourceKey + "/" + engineKey;

    /// <summary>The source and the engine shaders an artifact says it was made from.</summary>
    public static (string Source, string Engine) Keys(string moduleName)
    {
        int slash = moduleName.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? (moduleName, "") : (moduleName[..slash], moduleName[(slash + 1)..]);
    }

    /// <summary>The artifact for the code of each pass, each compiled for every backend in its list.</summary>
    public static byte[] Write(string sourceKey, string engineKey, IReadOnlyList<(MaterialShaderPass Pass, IReadOnlyList<CompiledShader> Backends)> passes) =>
        ShaderBundle.Write(Name(sourceKey, engineKey), [.. passes.Select(p => (Variant(p.Pass), p.Backends))]);
}

/// <summary>
/// One custom material shader's pipelines, shared by every material that has the same source and is counted by them: it is freed when the last one lets go (<see cref="Release"/>). They are built on another
/// thread (<see cref="ReloadablePipelines{T}"/>), and rebuilt there when an engine shader they include changes; until a build has finished <see cref="Current"/> is null and the materials draw with
/// the engine's own shading.
/// </summary>
internal sealed class CustomShader : IDisposable
{
    private readonly CustomShaderCache _owner;
    private readonly ReloadablePipelines<CustomPipelines> _pipelines;
    private readonly ShaderLibrary _library;
    private static int s_instances;

    private readonly string _name;
    private readonly string[] _modules;

    internal CustomShader(CustomShaderCache owner, ShaderLibrary library, GraphicsDevice device, string key, MaterialShaderSource shader, bool masked)
    {
        _owner = owner;
        _library = library;
        Key = key;
        string label = shader.Path;

        // Everything this registers in the library (the files its modules depend on, its error) is under a name that is its own: the same source is built for an opaque and a masked material, by several renderers that
        // share a library (the editor's viewport and its thumbnails), and again after it was freed, and none of them may forget or clear what another registered.
        string instance = Interlocked.Increment(ref s_instances).ToString(CultureInfo.InvariantCulture);
        _name = $"Material shader {label} ({key}#{instance})";
        // The forward pass always; the depth and shadow passes for a masked material (they cut out what it does); the forward pass that traces rays on a device that can.
        MaterialShaderPass[] passes = [.. MaterialShaderCompiler.Passes.Where(p => p switch
        {
            MaterialShaderPass.Depth or MaterialShaderPass.Shadow => masked,
            MaterialShaderPass.ForwardRt => device.SupportsRayQuery,
            _ => true,
        })];
        _modules = [.. Array.ConvertAll(passes, pass => MaterialShaderCompiler.WatchedName(key, pass, instance))];
        string suffix = " [" + label + "]";
        ShaderBackend backend = device.ShaderBackend;
        _pipelines = new ReloadablePipelines<CustomPipelines>(library, _name, _modules, scope =>
        {
            CompiledShader forward = MaterialShaderCompiler.Compile(library, backend, key, shader, MaterialShaderPass.Forward, instance);
            ForwardPipelines forwardPipelines = ForwardPipelines.Create(device, scope, forward.Code("forwardVs"), forward.Code("forwardFs"), suffix);

            // The forward pass that traces rays (shadows, reflections): only a device that can trace rays has a use for it (and its shader a way to be compiled for).
            ForwardPipelines? forwardRtPipelines = null;
            if (device.SupportsRayQuery)
            {
                CompiledShader forwardRt = MaterialShaderCompiler.Compile(library, backend, key, shader, MaterialShaderPass.ForwardRt, instance);
                forwardRtPipelines = ForwardPipelines.Create(device, scope, forwardRt.Code("forwardVs"), forwardRt.Code("forwardFs"), suffix + " (ray tracing)");
            }

            if (!masked)
            {
                return new CustomPipelines(forwardPipelines, null, null, forwardRtPipelines);
            }

            CompiledShader depth = MaterialShaderCompiler.Compile(library, backend, key, shader, MaterialShaderPass.Depth, instance);
            CompiledShader shadow = MaterialShaderCompiler.Compile(library, backend, key, shader, MaterialShaderPass.Shadow, instance);
            return new CustomPipelines(
                forwardPipelines,
                DepthPipelines.Create(device, scope, depth.Code("depthVs"), depth.Code("depthMaskFs"), "Depth", suffix),
                DepthPipelines.Create(device, scope, shadow.Code("shadowVs"), shadow.Code("shadowMaskFs"), "Shadow", suffix),
                forwardRtPipelines);
        }, buildInBackground: true);
    }

    /// <summary>What identifies this shader in the cache: its source and whether its material is alpha-masked.</summary>
    internal string Key { get; }

    /// <summary>How many materials hold it.</summary>
    internal int References { get; set; }

    /// <summary>The pipelines to draw with, or null while the first build has not been applied (or has failed: then the error is in <see cref="ShaderLibrary.Errors"/>).</summary>
    internal CustomPipelines? Current => _pipelines.Ready;

    /// <summary>Whether a build is running.</summary>
    internal bool IsBuilding => _pipelines.IsBuilding;

    /// <summary>Lets go of the shader: the pipelines are freed, once the frames that may use them are done, when no material holds it any more.</summary>
    public void Release() => _owner.Release(this);

    /// <summary>Nothing holds the shader: it does not rebuild for a change to an engine shader any more (it is about to be freed, and freeing it would have to wait for the build).</summary>
    internal void Retire() => _pipelines.Pause();

    /// <summary>A material holds the shader again, before it was freed: it follows changes again, and rebuilds now for one that came while it was retired.</summary>
    internal void Revive() => _pipelines.Resume();

    /// <summary>Waits until the build in progress is done (the thumbnails, which draw once and keep the picture, and tests); <see cref="CustomShaderCache.Apply"/> then makes it current.</summary>
    internal void WaitUntilBuilt() => _pipelines.WaitForPending();

    internal bool Apply(Frame frame) => _pipelines.Apply(frame);

    /// <summary>Frees the pipelines at once: the GPU must be done with them.</summary>
    public void Dispose()
    {
        _pipelines.Dispose();
        foreach (string module in _modules)
        {
            _library.Forget(module);
        }

        _library.SetError(_name, null);
    }
}

/// <summary>
/// The custom material shaders of one renderer, by source: materials with the same shader share one build. <see cref="Acquire"/> and <see cref="CustomShader.Release"/> count the materials that hold one; the
/// renderer calls <see cref="Apply"/> at the start of each frame, which makes finished builds current and frees the shaders no material holds any more through <see cref="Frame.Defer"/> (the frames in flight
/// may still draw with them). Used from the thread that renders.
/// </summary>
internal sealed class CustomShaderCache(GraphicsDevice device, ShaderLibrary shaders) : IPipelineGroup
{
    private readonly Dictionary<string, CustomShader> _shaders = new(StringComparer.Ordinal);
    private readonly List<CustomShader> _retired = [];
    private bool _disposed;

    /// <summary>How many shaders are held by a material.</summary>
    internal int Count => _shaders.Count;

    /// <summary>How many shaders no material holds that are waiting to be freed by the next frame.</summary>
    internal int Retired => _retired.Count;

    /// <summary>The shader for a material (alpha-masked or not), counted as held by it: started to be built if it is new. Shaders with the same source are one; a shader that is only its artifact is one by its file.</summary>
    internal CustomShader Acquire(MaterialShaderSource source, bool masked)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string key = (source.Source is { } text ? MaterialShaderCompiler.SourceKey(text) : "artifact-" + MaterialShaderCompiler.SourceKey(source.Path)) + (masked ? "m" : "o");
        if (!_shaders.TryGetValue(key, out CustomShader? shader))
        {
            int retired = _retired.FindIndex(r => r.Key == key);
            if (retired >= 0)
            {
                // A shader nothing held, that has not been freed yet (a material was reloaded, and made again from the same source): it is the same build, which is held again, not a second build of the same source.
                shader = _retired[retired];
                _retired.RemoveAt(retired);
                shader.Revive();
            }
            else
            {
                shader = new CustomShader(this, shaders, device, key, source, masked);
            }

            _shaders[key] = shader;
        }

        shader.References++;
        return shader;
    }

    internal void Release(CustomShader shader)
    {
        if (_disposed || --shader.References > 0)
        {
            return;
        }

        _shaders.Remove(shader.Key);
        shader.Retire();
        _retired.Add(shader);
    }

    /// <summary>Call at the start of a frame: finished builds become current, and the shaders nothing holds are given to <paramref name="frame"/> to free (one still being built is kept for a later frame).</summary>
    public void Apply(Frame frame)
    {
        foreach (CustomShader shader in _shaders.Values)
        {
            shader.Apply(frame);
        }

        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            if (!_retired[i].IsBuilding)
            {
                frame.Defer(_retired[i]);
                _retired.RemoveAt(i);
            }
        }
    }

    /// <summary>Waits until every build in progress is done.</summary>
    public void WaitForPending()
    {
        foreach (CustomShader shader in _shaders.Values.Concat(_retired))
        {
            shader.WaitUntilBuilt();
        }
    }

    /// <summary>Frees every shader at once: the GPU must be done with them.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (CustomShader shader in _shaders.Values)
        {
            shader.Dispose();
        }

        foreach (CustomShader shader in _retired)
        {
            shader.Dispose();
        }

        _shaders.Clear();
        _retired.Clear();
    }
}
