using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Reflection;

namespace Weft.Rendering;

/// <summary>
/// The materials that entities and scripts load (<see cref="ModelRenderer.Material"/> is an id from here; scripts see this as <c>materials</c>).
/// A <c>.wmat</c> document is loaded once per path, resolved through its parent chain, and uploaded to the GPU on first use after <see cref="Attach"/>.
/// Materials that name the same texture file share it. Reloading a parent <c>.wmat</c>, a referenced texture or the material's custom shader (a <c>.vshd</c> visual shader or a <c>.slang</c> file, and the textures its graph names) updates all affected child
/// materials in place under their existing ids.
/// </summary>
[WeftClass]
public sealed partial class MaterialLibrary : EngineObject, IDisposable
{
    private readonly VirtualFileSystem _files;
    private readonly ContentLoader _content;
    private readonly Dictionary<string, uint> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, Entry> _materials = [];
    private SceneRenderer? _renderer;
    private MaterialTextures? _textures;
    private uint _next = 1;

    private sealed class Entry(string? path)
    {
        public string? Path { get; } = path;

        public GpuMaterialResource? Resource { get; set; }

        /// <summary>The files the material is made from: itself, its parents, its shader and its textures. When it failed, those it met before it did, the one it failed on included.</summary>
        public HashSet<string> Files { get; } = new(StringComparer.Ordinal);

        /// <summary>The references of the material that no file answers to yet: a file that appears may be the one.</summary>
        public List<AssetRef> Missing { get; } = [];

        public bool Failed { get; set; }
    }

    /// <summary>A material read from its files, with nothing on the GPU yet: it holds its textures until a resource takes them over.</summary>
    private sealed class Reading(string path)
    {
        public string Path { get; } = path;

        public HashSet<string> Files { get; } = new(StringComparer.Ordinal);

        public List<AssetRef> Missing { get; } = [];

        public ResolvedMaterial? Material { get; set; }

        public MaterialShader? Shader { get; set; }

        public Dictionary<string, MaterialTexture> Textures { get; } = new(StringComparer.Ordinal);

        /// <summary>Why the material could not be read, or null.</summary>
        public Exception? Error { get; set; }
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

    /// <summary>The textures the materials share, for tests.</summary>
    internal MaterialTextures? Textures => _textures;

    /// <summary>How many materials have an id.</summary>
    public int Count => _materials.Count;

    /// <summary>The virtual paths of the materials loaded by path.</summary>
    public IReadOnlyCollection<string> Paths => _byPath.Keys;

    /// <summary>
    /// Lets materials go on the GPU of <paramref name="renderer"/>; <paramref name="caps"/> are the compressed texture formats it samples. The library then follows the renderer's shader files
    /// (<see cref="Shaders.ShaderLibrary.FilesChanged"/>): that event is raised on the thread that calls <see cref="Shaders.ShaderLibrary.NotifyChanged"/> and reloads materials there, so it has to be the thread that renders and loads
    /// materials (the one that polls the hot reloader), not a file watcher's.
    /// </summary>
    public void Attach(SceneRenderer renderer, TextureCaps caps)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        Detach();
        _renderer = renderer;
        _textures = new MaterialTextures(key => _content.LoadTexture(key.Path, key.Srgb, caps));
        renderer.Shaders.FilesChanged += OnShaderFilesChanged;
    }

    /// <summary>Frees the GPU side (before the device goes away). The ids stay, and the materials come back on the next <see cref="Attach"/>.</summary>
    public void Detach()
    {
        if (_renderer is { } renderer)
        {
            renderer.Shaders.FilesChanged -= OnShaderFilesChanged;
            renderer.Device.WaitIdle();
        }

        foreach (Entry entry in _materials.Values)
        {
            entry.Resource?.DisposeAfterWaitIdle();
            entry.Resource = null;
            entry.Files.Clear();
            entry.Missing.Clear();
            entry.Failed = false;
        }

        _textures = null;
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
                Reading reading = Read(entry.Path, _textures!);
                Follow(entry, reading);
                entry.Resource = Create(renderer, reading);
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
    public string? PathOf(uint id) => _materials.TryGetValue(id, out Entry? entry) ? entry.Path : null;

    /// <summary>The id of the material loaded from <paramref name="path"/>, or 0.</summary>
    public uint IdOf(string path) => _byPath.TryGetValue(VfsPath.Normalize(path), out uint id) ? id : 0;

    /// <summary>
    /// Reloads the material at <paramref name="path"/> and any loaded material that is made from it (a child, a material whose custom shader it is: the <c>.vshd</c> or <c>.slang</c> file, or that has it as a texture) or that
    /// was waiting for it (its parent, its shader or a texture was not there), swapping their GPU resources in place under the same ids. One that does not load says so in the log and keeps what it had. Returns true when at
    /// least one material was reloaded.
    /// </summary>
    public bool Reload(string path) => ReloadByTexture(path) > 0;

    /// <summary>As <see cref="Reload"/>, and returns the number of materials reloaded.</summary>
    public int ReloadByTexture(string texturePath)
    {
        string canonical = VfsPath.Normalize(texturePath);
        _textures?.Forget(canonical);
        int reloaded = 0;
        foreach (Entry entry in _materials.Values)
        {
            if (entry.Path is null || !(entry.Path == canonical || entry.Files.Contains(canonical) || WaitsFor(entry, canonical)))
            {
                continue;
            }

            try
            {
                ReloadEntry(entry);
                reloaded++;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Log.Error("Materials", $"{entry.Path} not reloaded, the old one stays: {exception.Message}");
            }
        }

        return reloaded;
    }

    private bool WaitsFor(Entry entry, string canonical) => entry.Missing.Exists(reference => _content.Assets.Resolve(reference) == canonical);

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

        Reading reading = Read(entry.Path, _textures!);
        if (reading.Error is not null)
        {
            // The files it failed on are followed as well as the ones the old resource is made from.
            reading.Files.UnionWith(entry.Files);
        }

        Follow(entry, reading);
        GpuMaterialResource old = entry.Resource;
        entry.Resource = Create(renderer, reading);
        old.Dispose();
    }

    private static void Follow(Entry entry, Reading reading)
    {
        entry.Files.Clear();
        entry.Files.UnionWith(reading.Files);
        entry.Missing.Clear();
        entry.Missing.AddRange(reading.Missing);
    }

    /// <summary>A shader file that changed (<see cref="Shaders.ShaderLibrary.FilesChanged"/>): the materials that have it as their shader are made again.</summary>
    private void OnShaderFilesChanged(IReadOnlyCollection<string> paths)
    {
        foreach (string changed in paths)
        {
            if (Reload(changed))
            {
                Log.Info("HotReload", $"materials using the shader {changed} reloaded");
            }
        }
    }

    /// <summary>Reads the material, its shader and its textures. What goes wrong is in <see cref="Reading.Error"/>, with the files met until then: one that is fixed or added later brings the material back.</summary>
    private Reading Read(string path, MaterialTextures shared)
    {
        var reading = new Reading(path);
        try
        {
            ResolvedMaterial material = MaterialAsset.Load(_files, path).Resolve(_content.Assets, path, reading.Files, reading.Missing);
            reading.Material = material;

            // The custom shader, if there is one. A shader that does not work is warned about, once for this reading, and the material is shaded as one without a shader.
            MaterialShader? shader = MaterialShader.Resolve(_files, _content.Assets, material, file => _content.ArtifactPathFor(file) is not null);
            bool custom = shader is { Source: not null } or { Precompiled: true };
            foreach (MaterialTextureSlot slot in MaterialMapper.TextureSlots)
            {
                if (material.Texture(slot.Name) is not { } texture)
                {
                    continue;
                }

                if (_content.Assets.Resolve(texture.Ref) is { } file)
                {
                    ReadTexture(reading, shared, slot.Name, new MaterialTextureKey(VfsPath.Normalize(file), slot.Srgb, !custom));
                }
                else
                {
                    reading.Missing.Add(texture.Ref);
                    Log.Warn("Materials", $"{path}: texture '{slot.Name}' ({texture.Ref}) could not be resolved and was skipped.");
                }
            }

            if (shader is not null)
            {
                reading.Shader = shader;
                reading.Files.Add(shader.Path);
                reading.Missing.AddRange(shader.Missing);
                foreach (string problem in shader.Problems)
                {
                    Log.Warn("Materials", $"{path}: {problem}");
                }

                foreach (MaterialShaderTexture texture in shader.Textures)
                {
                    ReadTexture(reading, shared, texture.Slot, new MaterialTextureKey(texture.Path, texture.Srgb, !custom));
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            reading.Error = exception;
        }

        return reading;
    }

    private static void ReadTexture(Reading reading, MaterialTextures shared, string slot, MaterialTextureKey key)
    {
        reading.Files.Add(key.Path);
        MaterialTexture texture = shared.Acquire(key);
        try
        {
            texture.Read();
            reading.Textures[slot] = texture;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            texture.Release();
            Log.Warn("Materials", $"{reading.Path}: texture '{slot}' ({key.Path}) failed to load: {exception.Message}");
        }
    }

    /// <summary>Puts a material that was read on the GPU. Throws what reading it failed with, if it did.</summary>
    private static GpuMaterialResource Create(SceneRenderer renderer, Reading reading)
    {
        if (reading.Error is not null)
        {
            Release(reading);
            ExceptionDispatchInfo.Throw(reading.Error);
        }

        // A game with no shader compiler draws the shader from the artifact of the import: without one the material is drawn as one without a shader, and this says so, once for the material and not for every frame.
        MaterialShader? shader = reading.Shader;
        if (shader is not null && renderer.CustomShaderProblem(shader) is { } unusable)
        {
            Log.Warn("Materials", $"{reading.Path}: its shader {shader.Path} cannot be used, {unusable}: the material is drawn with the standard shading. Import the game (Weft.Runtime --import) before it is exported.");
            shader = shader with { Source = null, Precompiled = false };
        }

        (MaterialData material, List<MaterialTexture> textures) = MaterialMapper.ToMaterialData(reading.Material!, reading.Path, reading.Textures);
        return renderer.CreateSharingMaterial(material, textures, shader);
    }

    /// <summary>Lets go of the textures of a material that no resource will be made of.</summary>
    private static void Release(Reading reading)
    {
        foreach (MaterialTexture texture in reading.Textures.Values)
        {
            texture.Release();
        }

        reading.Textures.Clear();
    }
}
