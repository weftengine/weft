using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Rendering;

/// <summary>
/// The models that entities draw (<see cref="ModelRenderer.Model"/> is an id from here; scripts see this as <c>models</c>). A model is loaded once per path whatever the number of entities
/// that show it, and reloaded in place when its file changes, so entities keep their id. Ids are never reused.
/// </summary>
/// <remarks>
/// Ids are handed out as soon as a path names a readable file, even before there is a GPU: a game's scripts run first and the renderer comes later (or never, in a headless run). The model is
/// read and put on the GPU the first time something asks for it after <see cref="Attach"/>; a file that does not load is logged once and draws nothing until it is reloaded.
/// Everything runs on the thread that renders.
/// </remarks>
[WeftClass]
public sealed partial class ModelLibrary : EngineObject, IDisposable
{
    private readonly VirtualFileSystem _files;
    private readonly ContentLoader _content;
    private readonly Dictionary<string, uint> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, Entry> _models = [];
    private SceneRenderer? _renderer;
    private ContentOptions _options = new();
    private uint _next = 1;

    private sealed class Entry(string? path)
    {
        public string? Path { get; } = path;

        public GpuModel? Model { get; set; }

        /// <summary>The model's box, measured from the file when it is first asked for (a picking ray needs it with no GPU).</summary>
        public (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)? Bounds { get; set; }

        /// <summary>The boxes of the model's mesh instances, read from the file when they are first asked for (picking needs them with no GPU).</summary>
        public IReadOnlyList<ModelPart>? Parts { get; set; }

        /// <summary>The names of the model's materials, read from the file when they are first asked for (the inspector needs them with no GPU).</summary>
        public IReadOnlyList<string>? MaterialNames { get; set; }

        /// <summary>Cached skins and animation clips for headless evaluation before a GPU is attached.</summary>
        public (IReadOnlyList<SkinData> Skins, IReadOnlyList<AnimationClipData> Animations)? Animation { get; set; }

        /// <summary>The file did not load; not tried again until it is reloaded.</summary>
        public bool Failed { get; set; }
    }

    /// <param name="files">Where models are read from.</param>
    /// <param name="content">Reads them (imported ones when there is an artifact).</param>
    public ModelLibrary(VirtualFileSystem files, ContentLoader content)
    {
        _files = files;
        _content = content;
    }

    /// <summary>True once models can be put on the GPU.</summary>
    public bool IsAttached => _renderer is not null;

    /// <summary>How many models have an id.</summary>
    public int Count => _models.Count;

    /// <summary>The virtual paths of the models loaded by path.</summary>
    public IReadOnlyCollection<string> Paths => _byPath.Keys;

    /// <summary>Lets models go on the GPU of <paramref name="renderer"/>; <paramref name="caps"/> are the compressed texture formats it samples.</summary>
    public void Attach(SceneRenderer renderer, TextureCaps caps)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        Detach();
        _renderer = renderer;
        _options = new ContentOptions { TextureCaps = caps };
    }

    /// <summary>Frees the GPU side (before the device goes away). The ids stay, and the models come back on the next <see cref="Attach"/>.</summary>
    public void Detach()
    {
        foreach (Entry entry in _models.Values)
        {
            entry.Model?.Dispose();
            entry.Model = null;
            entry.Failed = false;
        }

        _renderer = null;
    }

    /// <summary>
    /// The id of the model at <paramref name="path"/>, which is the same for every call with that path. <paramref name="path"/> may also be the <c>uid://…</c> of a model, which is the file that has it.
    /// The file has to exist (or, in a game that shipped only its imported artifacts, be an imported one); whether it is a model shows when it is first drawn.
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
            throw new System.IO.FileNotFoundException($"There is no model file at {path}.");
        }

        id = _next++;
        _models[id] = new Entry(canonical);
        _byPath[canonical] = id;
        return id;
    }

    /// <summary>Puts a model made in code on the GPU and returns its id. There has to be a renderer (<see cref="Attach"/>).</summary>
    public uint Add(ModelData model)
    {
        ArgumentNullException.ThrowIfNull(model);
        SceneRenderer renderer = _renderer ?? throw new InvalidOperationException("Attach a renderer first.");
        uint id = _next++;
        _models[id] = new Entry(null)
        {
            Model = renderer.CreateModel(model),
            Animation = (model.Skins, model.Animations),
            MaterialNames = [.. model.Materials.Select(m => m.Name)],
        };
        return id;
    }

    /// <summary>The model with that id on the GPU, or null: there is none (0, or one that was removed), there is no renderer, or its file does not load.</summary>
    public GpuModel? Find(uint id)
    {
        if (!_models.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Model is null && !entry.Failed && entry.Path is not null && _renderer is { } renderer)
        {
            try
            {
                entry.Model = renderer.CreateModel(_content.LoadModel(entry.Path, _options));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                entry.Failed = true;
                Log.Error("Models", $"{entry.Path} does not load: {exception.Message}");
            }
        }

        return entry.Model;
    }

    /// <summary>
    /// The box of the model in its own space, for picking and framing: from the model on the GPU when it is there, otherwise measured from the file once (the file is read, but nothing is put on the
    /// GPU). Null for an id the library does not know or a file that does not load.
    /// </summary>
    public (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)? BoundsOf(uint id)
    {
        if (!_models.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Model is { } onGpu)
        {
            return (onGpu.BoundsMin, onGpu.BoundsMax);
        }

        if (entry.Bounds is null && !entry.Failed && entry.Path is not null)
        {
            try
            {
                ModelData data = _content.LoadModel(entry.Path, _options);
                entry.Bounds = (data.BoundsMin, data.BoundsMax);
                entry.MaterialNames ??= [.. data.Materials.Select(m => m.Name)];
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                entry.Failed = true;
                Log.Error("Models", $"{entry.Path} does not load: {exception.Message}");
            }
        }

        return entry.Bounds;
    }

    /// <summary>
    /// The names of the materials of model <paramref name="id"/>, in slot order (what <see cref="MaterialSlots"/> overrides one by one), or null for an id the library does not know or a file that does not
    /// load. From the model on the GPU when it is there, otherwise read from the file once (nothing is put on the GPU).
    /// </summary>
    public IReadOnlyList<string>? MaterialNamesOf(uint id)
    {
        if (!_models.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Model is { } onGpu)
        {
            return onGpu.MaterialNames;
        }

        if (entry.MaterialNames is null && !entry.Failed && entry.Path is not null)
        {
            try
            {
                ModelData data = _content.LoadModel(entry.Path, _options);
                entry.Bounds ??= (data.BoundsMin, data.BoundsMax);
                entry.MaterialNames = [.. data.Materials.Select(m => m.Name)];
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                entry.Failed = true;
                Log.Error("Models", $"{entry.Path} does not load: {exception.Message}");
            }
        }

        return entry.MaterialNames;
    }

    /// <summary>
    /// The mesh instances of model <paramref name="id"/>, each with its box and the material slot it is drawn with, for finding what is under a pointer; null for an id the library does not know or a
    /// file that does not load. From the model on the GPU when it is there, otherwise read from the file once (nothing is put on the GPU).
    /// </summary>
    public IReadOnlyList<ModelPart>? PartsOf(uint id)
    {
        if (!_models.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Model is { } onGpu)
        {
            return onGpu.Parts;
        }

        if (entry.Parts is null && !entry.Failed && entry.Path is not null)
        {
            try
            {
                ModelData data = _content.LoadModel(entry.Path, _options);
                entry.Parts = ModelPart.Of(data);
                entry.Bounds ??= (data.BoundsMin, data.BoundsMax);
                entry.MaterialNames ??= [.. data.Materials.Select(m => m.Name)];
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                entry.Failed = true;
                Log.Error("Models", $"{entry.Path} does not load: {exception.Message}");
            }
        }

        return entry.Parts;
    }

    /// <summary>How many material slots model <paramref name="id"/> has (the materials its meshes use, which a <see cref="MaterialSlots"/> can replace); 0 for a model that is not known or does not load.</summary>
    [Method]
    public int SlotCount(uint model) => MaterialNamesOf(model)?.Count ?? 0;

    /// <summary>The name of slot <paramref name="index"/> (counted from 0) of model <paramref name="model"/>: the name of its material in the file; an empty string for a slot it does not have.</summary>
    [Method]
    public string SlotName(uint model, int index) => MaterialNamesOf(model) is { } names && (uint)index < (uint)names.Count ? names[index] : "";

    /// <summary>The index (counted from 0) of the first slot of model <paramref name="model"/> that is called <paramref name="name"/>, or -1 when it has none.</summary>
    [Method]
    public int SlotIndex(uint model, string name)
    {
        if (MaterialNamesOf(model) is not { } names)
        {
            return -1;
        }

        for (int i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Makes the material <paramref name="material"/> (an id from <c>materials:load</c>; 0 puts the slot back) the one that slot <paramref name="slot"/> of the model of <paramref name="entity"/> is drawn with:
    /// adds the entity's <see cref="MaterialSlots"/> when it has none. <paramref name="slot"/> is a slot's name (the first slot that has it) or its index counted from 0. Returns false, and changes nothing,
    /// when the entity has no <see cref="ModelRenderer"/>, or the model has no such slot (or it is beyond the <see cref="MaterialSlots.Capacity"/> that can be overridden).
    /// </summary>
    [Method]
    public bool SetMaterialSlot(World world, Entity entity, Value slot, uint material)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (!world.IsAlive(entity) || !world.TryGet(entity, out ModelRenderer renderer))
        {
            return false;
        }

        int index = slot.Kind == ValueKind.String ? SlotIndex(renderer.Model, slot.ToStringValue()) : slot.ToInt32();
        if (index < 0 || index >= MaterialSlots.Capacity || index >= SlotCount(renderer.Model))
        {
            return false;
        }

        ref MaterialSlots slots = ref world.Ensure<MaterialSlots>(entity);
        slots.Set(index, material);
        world.Modified<MaterialSlots>(entity);
        return true;
    }

    /// <summary>
    /// Returns the skins and animation clips of model <paramref name="id"/>, or <c>null</c> if the id is unknown or fails to load.
    /// Works both with a GPU attached and headlessly (loading from disk once if needed).
    /// </summary>
    public (IReadOnlyList<SkinData> Skins, IReadOnlyList<AnimationClipData> Animations)? AnimationDataOf(uint id)
    {
        if (!_models.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Model is { } onGpu)
        {
            return (onGpu.Skins, onGpu.Animations);
        }

        if (entry.Animation is null && !entry.Failed && entry.Path is not null)
        {
            try
            {
                ModelData data = _content.LoadModel(entry.Path, _options);
                entry.Bounds ??= (data.BoundsMin, data.BoundsMax);
                entry.MaterialNames ??= [.. data.Materials.Select(m => m.Name)];
                entry.Animation = (data.Skins, data.Animations);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                entry.Failed = true;
                Log.Error("Models", $"{entry.Path} does not load: {exception.Message}");
            }
        }

        return entry.Animation;
    }

    /// <summary>The path the model <paramref name="id"/> was loaded from, or null for an id the library does not know: what a scene saves instead of the number.</summary>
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

    /// <summary>The id of the model loaded from <paramref name="path"/>, or 0.</summary>
    public uint IdOf(string path) => _byPath.TryGetValue(VfsPath.Normalize(path), out uint id) ? id : 0;

    /// <summary>
    /// Reads the model at <paramref name="path"/> again, if it has an id, and swaps it in under the same id. The old one is freed once the new one is ready; when the file no longer
    /// loads the exception propagates and the old model stays. Returns false when the path has no id.
    /// </summary>
    public bool Reload(string path)
    {
        string canonical = VfsPath.Normalize(path);
        if (!_byPath.TryGetValue(canonical, out uint id))
        {
            return false;
        }

        Entry entry = _models[id];
        entry.Failed = false;
        entry.Animation = null;
        entry.Bounds = null;
        entry.Parts = null;
        entry.MaterialNames = null;
        if (entry.Model is null || _renderer is not { } renderer)
        {
            return true; // not on the GPU: the next draw reads the new file
        }

        GpuModel fresh = renderer.CreateModel(_content.LoadModel(canonical, _options));
        GpuModel old = entry.Model;
        entry.Model = fresh;
        old.Dispose();
        return true;
    }

    /// <summary>Frees a model; entities that still name its id draw nothing. Returns false when there was none.</summary>
    public bool Remove(uint id)
    {
        if (!_models.Remove(id, out Entry? entry))
        {
            return false;
        }

        if (entry.Path is not null)
        {
            _byPath.Remove(entry.Path);
        }

        entry.Model?.Dispose();
        return true;
    }

    public void Dispose() => Destroy();

    protected override void OnDestroyed()
    {
        Detach();
        _models.Clear();
        _byPath.Clear();
    }
}
