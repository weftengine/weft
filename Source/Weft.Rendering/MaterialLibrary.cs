using System;
using System.Collections.Generic;
using System.IO;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Materials;
using Weft.Core.Logging;
using Weft.Reflection;

namespace Weft.Rendering;

/// <summary>
/// The materials that entities and scripts load (<see cref="ModelRenderer.Material"/> is an id from here; scripts see this as <c>materials</c>).
/// A <c>.wmat</c> document is loaded once per path, resolved through its parent chain, and uploaded to the GPU on first use after <see cref="Attach"/>.
/// Reloading a parent <c>.wmat</c> or a referenced texture updates all affected child materials in place under their existing ids.
/// </summary>
[WeftClass]
public sealed partial class MaterialLibrary : EngineObject, IDisposable
{
    private readonly VirtualFileSystem _files;
    private readonly ContentLoader _content;
    private readonly Dictionary<string, uint> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, Entry> _materials = [];
    private SceneRenderer? _renderer;
    private TextureCaps _caps;
    private uint _next = 1;

    private sealed class Entry(string? path)
    {
        public string? Path { get; } = path;

        public GpuMaterialResource? Resource { get; set; }

        public HashSet<string> Chain { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Textures { get; } = new(StringComparer.Ordinal);

        public string? ShaderPath { get; set; }

        public bool Failed { get; set; }
    }

    /// <param name="files">Where <c>.wmat</c> documents are read from.</param>
    /// <param name="content">Resolves asset paths, UIDs, and loads referenced textures.</param>
    public MaterialLibrary(VirtualFileSystem files, ContentLoader content)
    {
        _files = files;
        _content = content;
    }

    /// <summary>True once materials can be put on the GPU.</summary>
    public bool IsAttached => _renderer is not null;

    /// <summary>How many materials have an id.</summary>
    public int Count => _materials.Count;

    /// <summary>The virtual paths of the materials loaded by path.</summary>
    public IReadOnlyCollection<string> Paths => _byPath.Keys;

    /// <summary>Lets materials go on the GPU of <paramref name="renderer"/>; <paramref name="caps"/> are the compressed texture formats it samples.</summary>
    public void Attach(SceneRenderer renderer, TextureCaps caps)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        Detach();
        _renderer = renderer;
        _caps = caps;
    }

    /// <summary>Frees the GPU side (before the device goes away). The ids stay, and the materials come back on the next <see cref="Attach"/>.</summary>
    public void Detach()
    {
        if (_renderer is { } renderer)
        {
            renderer.Device.WaitIdle();
        }

        foreach (Entry entry in _materials.Values)
        {
            entry.Resource?.DisposeAfterWaitIdle();
            entry.Resource = null;
            entry.Chain.Clear();
            entry.Textures.Clear();
            entry.Failed = false;
        }

        _renderer = null;
    }

    /// <summary>
    /// The id of the <c>.wmat</c> material at <paramref name="path"/> (or its <c>uid://…</c>), which is the same for every call with that path.
    /// The file has to exist; whether it is valid shows when it is first drawn.
    /// </summary>
    [Method]
    public uint Load(string path)
    {
        path = _content.ResolveAssetPath(path);
        string canonical = VfsPath.Normalize(path);
        if (_byPath.TryGetValue(canonical, out uint id))
        {
            return id;
        }

        if (!_files.FileExists(canonical) && _content.ArtifactPathFor(canonical) is null)
        {
            throw new FileNotFoundException($"There is no material file at {path}.");
        }

        id = _next++;
        _materials[id] = new Entry(canonical);
        _byPath[canonical] = id;
        return id;
    }

    /// <summary>Puts a material made in code on the GPU and returns its id. Requires <see cref="Attach"/>.</summary>
    public uint Add(MaterialData material, IReadOnlyList<TextureData>? textures = null)
    {
        SceneRenderer renderer = _renderer ?? throw new InvalidOperationException("Attach a renderer first.");
        uint id = _next++;
        _materials[id] = new Entry(null) { Resource = renderer.CreateMaterial(material, textures) };
        return id;
    }

    /// <summary>The material with that id on the GPU, or null if unknown, detached, or failed to load.</summary>
    public GpuMaterialResource? Find(uint id)
    {
        if (!_materials.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Resource is null && !entry.Failed && entry.Path is not null && _renderer is { } renderer)
        {
            try
            {
                entry.Resource = BuildResource(renderer, entry.Path, entry.Chain, entry.Textures, out string? shaderPath);
                entry.ShaderPath = shaderPath;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                entry.Failed = true;
                Log.Error("Materials", $"{entry.Path} does not load: {exception.Message}");
            }
        }

        return entry.Resource;
    }

    /// <summary>The path the material <paramref name="id"/> was loaded from, or null if unknown or added in code.</summary>
    public string? PathOf(uint id)
    {
        foreach ((string path, uint known) in _byPath)
        {
            if (known == id)
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>The id of the material loaded from <paramref name="path"/>, or 0.</summary>
    public uint IdOf(string path) => _byPath.TryGetValue(VfsPath.Normalize(path), out uint id) ? id : 0;

    /// <summary>
    /// Reloads the material at <paramref name="path"/> and any loaded child material whose parent chain includes it, swapping their GPU resources in place under the same ids.
    /// Returns true when at least one material matched.
    /// </summary>
    public bool Reload(string path)
    {
        string canonical = VfsPath.Normalize(path);
        var targets = new List<Entry>();
        foreach (Entry entry in _materials.Values)
        {
            if (entry.Path == canonical || entry.Chain.Contains(canonical))
            {
                targets.Add(entry);
            }
        }

        if (targets.Count == 0)
        {
            return false;
        }

        foreach (Entry entry in targets)
        {
            ReloadEntry(entry);
        }

        return true;
    }

    /// <summary>Reloads any loaded material that references <paramref name="texturePath"/>. Returns the number of materials reloaded.</summary>
    public int ReloadByTexture(string texturePath)
    {
        string canonical = VfsPath.Normalize(texturePath);
        int reloaded = 0;
        foreach (Entry entry in _materials.Values)
        {
            if (entry.Path is not null && entry.Textures.Contains(canonical))
            {
                ReloadEntry(entry);
                reloaded++;
            }
        }

        return reloaded;
    }

    /// <summary>Reloads any loaded material that references <paramref name="shaderPath"/>. Returns the number of materials reloaded.</summary>
    public int ReloadByShader(string shaderPath)
    {
        string canonical = VfsPath.Normalize(shaderPath);
        string? companionSlang = Weft.Content.Assets.AssetFormats.Graph.Matches(canonical) ? Path.ChangeExtension(canonical, Weft.Content.Assets.AssetFormats.Slang.Extension) : null;
        int reloaded = 0;
        foreach (Entry entry in _materials.Values)
        {
            if (entry.Path is not null && (entry.ShaderPath == canonical || (companionSlang is not null && entry.ShaderPath == companionSlang)))
            {
                ReloadEntry(entry);
                reloaded++;
            }
        }

        return reloaded;
    }

    /// <summary>Frees a material; entities that still name its id fall back to the model's own materials. Returns false when there was none.</summary>
    public bool Remove(uint id)
    {
        if (!_materials.Remove(id, out Entry? entry))
        {
            return false;
        }

        if (entry.Path is not null)
        {
            _byPath.Remove(entry.Path);
        }

        entry.Resource?.Dispose();
        return true;
    }

    public void Dispose() => Destroy();

    protected override void OnDestroyed()
    {
        Detach();
        _materials.Clear();
        _byPath.Clear();
    }

    private void ReloadEntry(Entry entry)
    {
        entry.Failed = false;
        if (entry.Resource is null || _renderer is not { } renderer || entry.Path is null)
        {
            return;
        }

        var chain = new HashSet<string>(StringComparer.Ordinal);
        var textures = new HashSet<string>(StringComparer.Ordinal);
        GpuMaterialResource fresh = BuildResource(renderer, entry.Path, chain, textures, out string? shaderPath);
        GpuMaterialResource old = entry.Resource;
        entry.Resource = fresh;
        entry.ShaderPath = shaderPath;
        entry.Chain.Clear();
        entry.Chain.UnionWith(chain);
        entry.Textures.Clear();
        entry.Textures.UnionWith(textures);
        old.Dispose();
    }

    private GpuMaterialResource BuildResource(SceneRenderer renderer, string path, HashSet<string> chain, HashSet<string> trackedTextures, out string? shaderPath)
    {
        MaterialAsset asset = MaterialAsset.Load(_files, path);
        ResolvedMaterial resolved = asset.Resolve(_content.Assets, path);
        chain.Clear();
        foreach (string item in resolved.Chain)
        {
            chain.Add(VfsPath.Normalize(item));
        }

        trackedTextures.Clear();
        var loadedTextures = new Dictionary<string, TextureData>(StringComparer.Ordinal);
        foreach (MaterialTextureSlot slot in MaterialMapper.TextureSlots)
        {
            if (resolved.Texture(slot.Name) is not { } textureRef)
            {
                continue;
            }

            string? resolvedPath = _content.Assets.Resolve(textureRef.Ref);
            if (resolvedPath is null)
            {
                Log.Warn("Materials", $"{path}: texture '{slot.Name}' ({textureRef.Ref}) could not be resolved and was skipped.");
                continue;
            }

            string canonicalTex = VfsPath.Normalize(resolvedPath);
            trackedTextures.Add(canonicalTex);
            try
            {
                loadedTextures[slot.Name] = _content.LoadTexture(canonicalTex, slot.Srgb, _caps);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Log.Warn("Materials", $"{path}: texture '{slot.Name}' ({canonicalTex}) failed to load: {exception.Message}");
            }
        }

        shaderPath = null;
        string? shaderSource = null;
        if (!resolved.Shader.IsEmpty && _content.Assets.Resolve(resolved.Shader) is { } resolvedShaderPath && _files.FileExists(resolvedShaderPath))
        {
            shaderPath = VfsPath.Normalize(resolvedShaderPath);
            if (Weft.Content.Assets.AssetFormats.Graph.Matches(shaderPath))
            {
                Weft.Content.Graphs.GraphDocument graph = Weft.Content.Graphs.GraphDocument.Load(_files, shaderPath);
                MaterialGraphCompileResult compiled = MaterialGraphCompiler.Compile(graph);
                if (compiled.Success)
                {
                    shaderSource = compiled.SlangSource;
                    foreach (Weft.Content.Graphs.GraphNode node in graph.Nodes)
                    {
                        if (node.Type != "texture.sample" || node.FindProperty("texture") is not { IsRef: true, Ref.IsEmpty: false } texProp)
                        {
                            continue;
                        }

                        string slot = node.FindProperty("slot")?.Value ?? "baseColor";
                        if (loadedTextures.ContainsKey(slot))
                        {
                            continue;
                        }

                        if (_content.Assets.Resolve(texProp.Ref) is { } nodeTexPath)
                        {
                            string canonicalNodeTex = VfsPath.Normalize(nodeTexPath);
                            trackedTextures.Add(canonicalNodeTex);
                            try
                            {
                                loadedTextures[slot] = _content.LoadTexture(canonicalNodeTex, slot is "baseColor" or "emissive", _caps);
                            }
                            catch (Exception exception) when (exception is not OutOfMemoryException)
                            {
                                Log.Warn("Materials", $"{path}: graph texture '{slot}' ({canonicalNodeTex}) failed to load: {exception.Message}");
                            }
                        }
                    }
                }
                else
                {
                    Log.Warn("Materials", $"{path}: material graph '{shaderPath}' failed to compile: {string.Join("; ", compiled.Diagnostics)}");
                }
            }
            else if (Weft.Content.Assets.AssetFormats.Slang.Matches(shaderPath))
            {
                shaderSource = _files.ReadAllText(shaderPath);
            }
        }

        (MaterialData materialData, List<TextureData> textures) = MaterialMapper.ToMaterialData(resolved, path, loadedTextures);
        return renderer.CreateMaterial(materialData, textures, shaderSource, shaderPath);
    }
}
