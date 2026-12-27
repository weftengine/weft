using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Reflection;

namespace Weft.Rendering;

/// <summary>
/// The materials that entities and scripts load (<see cref="ModelRenderer.Material"/> is an id from here; scripts see this as <c>materials</c>).
/// A <c>.wmat</c> document is loaded once per path and resolved through its parent chain; its files are read on a worker thread the first time it is drawn after <see cref="Attach"/>, and until it is on the GPU
/// what it is for is drawn with the model's own material.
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
    private readonly List<Entry> _loading = [];
    private readonly TaskScheduler _workers = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, maxConcurrencyLevel: 2).ConcurrentScheduler;
    private SceneRenderer? _renderer;
    private MaterialTextures? _textures;
    private volatile bool _stopping;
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

        /// <summary>The reading of the material on a worker thread, from when it is asked for until the render thread has taken what was read; null when there is none.</summary>
        public Task<Reading>? Loading { get; set; }

        /// <summary>The files that changed while it was read: when it is made from one of them, what was read is out of date.</summary>
        public List<string> Changed { get; } = [];

        public bool Removed { get; set; }

        public bool IsMadeFrom(string path, HashSet<string> files, List<AssetRef> missing, AssetDatabase assets) => Path == path || files.Contains(path) || missing.Exists(reference => assets.Resolve(reference) == path);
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
        _stopping = false;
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

        // What is being read is waited for (what has not started ends at once) and thrown away.
        _stopping = true;
        foreach (Entry entry in _loading)
        {
            Release(entry.Loading!.GetAwaiter().GetResult());
            entry.Loading = null;
            entry.Changed.Clear();
        }

        _loading.Clear();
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

    /// <summary>
    /// The material with that id on the GPU, or null if unknown, detached, failed to load, or not there yet: the first time it is asked for, a worker thread starts reading its files, and <see cref="BeginFrame"/> puts it on the GPU
    /// when it has them. This never waits.
    /// </summary>
    public GpuMaterialResource? Find(uint id)
    {
        if (!_materials.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (IsWanted(entry) && entry.Loading is null)
        {
            string path = entry.Path!;
            MaterialTextures shared = _textures!;
            entry.Loading = Task.Factory.StartNew(() => ReadOnWorker(path, shared), CancellationToken.None, TaskCreationOptions.DenyChildAttach, _workers);
            _loading.Add(entry);
        }

        return entry.Resource;
    }

    /// <summary>As <see cref="Find"/>, but reads the material here, or waits for the worker that is reading it, and puts it on the GPU: null only if it is unknown, detached or failed to load.</summary>
    public GpuMaterialResource? FindBlocking(uint id)
    {
        if (!_materials.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Loading is not null)
        {
            Finish(entry);
        }

        if (IsWanted(entry))
        {
            Make(entry, Read(entry.Path!, _textures!));
        }

        return entry.Resource;
    }

    private bool IsWanted(Entry entry) => entry.Resource is null && !entry.Failed && entry.Path is not null && _renderer is not null;

    /// <summary>How long a frame may go on putting materials on the GPU, in milliseconds, once it has done one (default 2): the others wait for the next frame.</summary>
    public double CreationBudgetMilliseconds { get; set; } = 2;

    /// <summary>Once a frame, on the render thread, before the frame asks for its materials (<see cref="RenderWorld"/> does it as it gathers): puts the materials the workers have read on the GPU, within <see cref="CreationBudgetMilliseconds"/>.</summary>
    public void BeginFrame()
    {
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < _loading.Count;)
        {
            if (!_loading[i].Loading!.IsCompleted)
            {
                i++;
                continue;
            }

            Finish(_loading[i]); // takes it off the list
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > CreationBudgetMilliseconds)
            {
                return;
            }
        }
    }

    /// <summary>Waits until the materials that are being read are read, and puts them all on the GPU, for a picture to keep. False when <paramref name="timeout"/> passed first. On the render thread.</summary>
    public bool WaitForLoads(TimeSpan timeout)
    {
        if (!Task.WaitAll([.. _loading.Select(e => e.Loading!)], timeout))
        {
            return false;
        }

        while (_loading.Count > 0)
        {
            Finish(_loading[0]);
        }

        return true;
    }

    /// <summary>Takes what a worker read (waiting for it if it must) and puts it on the GPU, unless the material was removed or its files changed meanwhile: then it is read again when it is next asked for.</summary>
    private void Finish(Entry entry)
    {
        Reading reading = entry.Loading!.GetAwaiter().GetResult();
        entry.Loading = null;
        _loading.Remove(entry);
        bool outOfDate = entry.Changed.Exists(path => entry.IsMadeFrom(path, reading.Files, reading.Missing, _content.Assets));
        entry.Changed.Clear();
        if (entry.Removed || outOfDate)
        {
            Release(reading);
            return;
        }

        Make(entry, reading);
    }

    private void Make(Entry entry, Reading reading)
    {
        Follow(entry, reading);
        try
        {
            entry.Resource = Create(_renderer!, reading);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            entry.Failed = true;
            Log.Error("Materials", $"{entry.Path} does not load: {exception.Message}");
        }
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
            if (entry.Loading is not null)
            {
                entry.Changed.Add(canonical); // what it is made from is known when it is read
                continue;
            }

            if (entry.Path is null || !entry.IsMadeFrom(canonical, entry.Files, entry.Missing, _content.Assets))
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

        entry.Removed = true;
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

    /// <summary>For tests: whether what a worker reads for the material is there, waiting for a frame to take it.</summary>
    internal bool IsRead(uint id) => _materials[id].Loading is { IsCompleted: true };

    /// <summary>For tests: called on a worker thread just before it reads a material, with its path.</summary>
    internal Action<string>? WorkerHook { get; set; }

    private Reading ReadOnWorker(string path, MaterialTextures shared)
    {
        WorkerHook?.Invoke(path);
        return _stopping ? new Reading(path) : Read(path, shared); // nobody wants it when the library is being detached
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
