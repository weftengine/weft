using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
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
/// that the prepass and the shadows cut out what the forward pass does); an opaque or blended material keeps the engine's depth and shadow pipelines.
/// </summary>
internal sealed record CustomPipelines(ForwardPipelines Forward, DepthPipelines? Depth, DepthPipelines? Shadow);

/// <summary>Which engine pass a material's shader is put together with.</summary>
internal enum MaterialShaderPass
{
    /// <summary>The forward pass (<c>forward.slang</c>): the shader gives the whole surface.</summary>
    Forward,

    /// <summary>The depth prepass (<c>depth.slang</c>): the shader gives the alpha that the mask tests.</summary>
    Depth,

    /// <summary>The shadow passes (<c>shadow.slang</c>): the shader gives the alpha that the mask tests.</summary>
    Shadow,
}

/// <summary>
/// Puts a material's shader (Slang that defines <c>evaluateMaterialGraph</c>, see <c>Docs/manual/graphics/custom-material-shaders.md</c>) together with an engine pass and compiles them. The one place that
/// makes a material shader's code: a build that ships it compiled ahead of time looks for the module here first.
/// </summary>
internal static class MaterialShaderCompiler
{
    /// <summary>The file of the engine's shaders that the module is made next to: its folder is where the includes are found.</summary>
    private const string EngineShaders = "shaders://";

    /// <summary>The Slang module for a pass: the material's source, then <c>USE_MATERIAL_GRAPH</c> (which makes the pass call <c>evaluateMaterialGraph</c>), then the pass's own file. The material's lines keep their numbers in diagnostics.</summary>
    public static string Compose(string materialSource, MaterialShaderPass pass) =>
        $"{materialSource}\n#define USE_MATERIAL_GRAPH 1\n#include \"{FileOf(pass)}\"\n";

    /// <summary>The name of the module made for <paramref name="pass"/> from the shader with the key <paramref name="key"/>: what <see cref="ShaderLibrary.ModulesChanged"/> names.</summary>
    public static string ModuleName(string key, MaterialShaderPass pass) => $"material-{key}-{FileOf(pass)}";

    /// <summary>Compiles the shader for <paramref name="pass"/>.</summary>
    /// <exception cref="ShaderCompileException">The compiler is not there, or the module does not compile (the message says where).</exception>
    public static CompiledShader Compile(ShaderLibrary shaders, ShaderBackend backend, string key, string materialSource, MaterialShaderPass pass) =>
        shaders.CompileSource(ModuleName(key, pass), Compose(materialSource, pass), EngineShaders + FileOf(pass), backend);

    private static string FileOf(MaterialShaderPass pass) => pass switch
    {
        MaterialShaderPass.Forward => "forward.slang",
        MaterialShaderPass.Depth => "depth.slang",
        _ => "shadow.slang",
    };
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
    private readonly string _name;
    private readonly string[] _modules;

    internal CustomShader(CustomShaderCache owner, ShaderLibrary library, GraphicsDevice device, string key, string label, string source, bool masked)
    {
        _owner = owner;
        _library = library;
        Key = key;
        _name = "Material shader " + label;
        MaterialShaderPass[] passes = masked ? [MaterialShaderPass.Forward, MaterialShaderPass.Depth, MaterialShaderPass.Shadow] : [MaterialShaderPass.Forward];
        _modules = [.. Array.ConvertAll(passes, pass => MaterialShaderCompiler.ModuleName(key, pass))];
        string suffix = " [" + label + "]";
        ShaderBackend backend = device.ShaderBackend;
        _pipelines = new ReloadablePipelines<CustomPipelines>(library, _name, _modules, scope =>
        {
            CompiledShader forward = MaterialShaderCompiler.Compile(library, backend, key, source, MaterialShaderPass.Forward);
            ForwardPipelines forwardPipelines = ForwardPipelines.Create(device, scope, forward.Code("forwardVs"), forward.Code("forwardFs"), suffix);
            if (!masked)
            {
                return new CustomPipelines(forwardPipelines, null, null);
            }

            CompiledShader depth = MaterialShaderCompiler.Compile(library, backend, key, source, MaterialShaderPass.Depth);
            CompiledShader shadow = MaterialShaderCompiler.Compile(library, backend, key, source, MaterialShaderPass.Shadow);
            return new CustomPipelines(
                forwardPipelines,
                DepthPipelines.Create(device, scope, depth.Code("depthVs"), depth.Code("depthMaskFs"), "Depth", suffix),
                DepthPipelines.Create(device, scope, shadow.Code("shadowVs"), shadow.Code("shadowMaskFs"), "Shadow", suffix));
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
internal sealed class CustomShaderCache(GraphicsDevice device, ShaderLibrary shaders) : IDisposable
{
    private readonly Dictionary<string, CustomShader> _shaders = new(StringComparer.Ordinal);
    private readonly List<CustomShader> _retired = [];
    private bool _disposed;

    /// <summary>How many shaders are held by a material.</summary>
    internal int Count => _shaders.Count;

    /// <summary>How many shaders no material holds that are waiting to be freed by the next frame.</summary>
    internal int Retired => _retired.Count;

    /// <summary>The shader with this source for a material (alpha-masked or not), counted as held by it: started to be built if it is new. <paramref name="label"/> names it in logs and pipelines.</summary>
    internal CustomShader Acquire(string label, string source, bool masked)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..24] + (masked ? "m" : "o");
        if (!_shaders.TryGetValue(key, out CustomShader? shader))
        {
            _shaders[key] = shader = new CustomShader(this, shaders, device, key, label, source, masked);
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
        _retired.Add(shader);
    }

    /// <summary>Call at the start of a frame: finished builds become current, and the shaders nothing holds are given to <paramref name="frame"/> to free (one still being built is kept for a later frame).</summary>
    internal void Apply(Frame frame)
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
    internal void WaitForPending()
    {
        foreach (CustomShader shader in _shaders.Values)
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
