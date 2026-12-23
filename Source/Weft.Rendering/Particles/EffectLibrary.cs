using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Weft.Content;
using Weft.Content.Curves;
using Weft.Content.Effects;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Reflection;

namespace Weft.Rendering;

/// <summary>
/// The particle effects that entities and scripts load (<see cref="ParticleEmitter.Effect"/> is an id from here; scripts see this as <c>effects</c>, and play effects with it). A <c>.wfx</c> document is given an id by
/// path, read the first time something needs it (with the curves it names), and read again when its file or one it names changes, under the same id: <see cref="RevisionOf"/> then counts up, and the instances playing
/// it begin again. A file that does not load is logged once and plays nothing; its old effect stays when an edit of a loaded one does not load. Everything runs on the thread that updates the session.
/// </summary>
[WeftClass]
public sealed partial class EffectLibrary : EngineObject, IDisposable
{
    private readonly VirtualFileSystem _files;
    private readonly ContentLoader _content;
    private readonly Dictionary<string, uint> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, Entry> _effects = [];
    private uint _next = 1;

    private sealed class Entry(string path)
    {
        public string Path { get; } = path;

        public EffectAsset? Asset { get; set; }

        public bool Failed { get; set; }

        public uint Revision { get; set; } = 1;

        // The files the effect was made from besides its own (curves, textures): a change to one of them reloads it.
        public HashSet<string> Dependencies { get; } = new(StringComparer.Ordinal);
    }

    /// <param name="files">Where <c>.wfx</c> documents (and the curves they name) are read from.</param>
    /// <param name="content">Resolves asset paths and UIDs.</param>
    public EffectLibrary(VirtualFileSystem files, ContentLoader content)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(content);
        _files = files;
        _content = content;
    }

    /// <summary>The system that plays the effects of the world (set by <see cref="ParticleSystem"/> when it is made); null before there is one.</summary>
    public ParticleSystem? Particles { get; set; }

    /// <summary>How many effects have an id.</summary>
    public int Count => _effects.Count;

    /// <summary>The virtual paths of the effects loaded by path.</summary>
    public IReadOnlyCollection<string> Paths => _byPath.Keys;

    /// <summary>
    /// The id of the <c>.wfx</c> effect at <paramref name="path"/> (or its <c>uid://…</c>), which is the same for every call with that path. The file has to exist; whether it is a valid effect shows when it is first
    /// played (the log says).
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

        if (!_files.FileExists(canonical))
        {
            throw new FileNotFoundException($"There is no effect file at {path}.");
        }

        id = _next++;
        _effects[id] = new Entry(canonical);
        _byPath[canonical] = id;
        return id;
    }

    /// <summary>The effect with that id, read now if it has not been; null when there is none (0, or an id nobody has) or its file does not load (once, with the reason in the log).</summary>
    public EffectAsset? Find(uint id)
    {
        if (!_effects.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Asset is null && !entry.Failed)
        {
            try
            {
                entry.Asset = Read(entry);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                entry.Failed = true;
                Log.Error("Effects", $"{entry.Path} does not load: {exception.Message}");
            }
        }

        return entry.Asset;
    }

    /// <summary>
    /// How many times the effect with that id was read (1 for the first time): it changes when the file, or a curve it names, was read again. 0 for an id nobody has. A system that plays the effect begins it again when this changes.
    /// </summary>
    public uint RevisionOf(uint id) => _effects.TryGetValue(id, out Entry? entry) ? entry.Revision : 0;

    /// <summary>The path the effect <paramref name="id"/> was loaded from, or null for an id the library does not know: what a scene saves instead of the number.</summary>
    public string? PathOf(uint id) => _effects.TryGetValue(id, out Entry? entry) ? entry.Path : null;

    /// <summary>The id of the effect loaded from <paramref name="path"/>, or 0.</summary>
    public uint IdOf(string path) => _byPath.TryGetValue(VfsPath.Normalize(path), out uint id) ? id : 0;

    /// <summary>
    /// Reads again every loaded effect that is the file at <paramref name="path"/> or names it (a curve, a texture), under the same ids; the revision of each goes up, so the effects playing begin again. An effect that no longer
    /// loads keeps its old version (the error is logged). Returns true when at least one effect matched.
    /// </summary>
    public bool Reload(string path)
    {
        string canonical = VfsPath.Normalize(path);
        bool any = false;
        foreach (Entry entry in _effects.Values)
        {
            if (entry.Path != canonical && !entry.Dependencies.Contains(canonical))
            {
                continue;
            }

            any = true;
            bool known = entry.Asset is not null || entry.Failed;
            try
            {
                EffectAsset? asset = known ? Read(entry) : null;
                entry.Asset = asset ?? entry.Asset;
                entry.Failed = false;
                entry.Revision++;
                Log.Info("Effects", $"{entry.Path} read again");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Log.Error("Effects", $"{entry.Path} not read again, {(entry.Asset is null ? "it stays out" : "the old one stays")}: {exception.Message}");
            }
        }

        return any;
    }

    // Reads the effect's file and the curves it names, and notes the files it depends on.
    private EffectAsset Read(Entry entry)
    {
        EffectAsset asset = EffectAsset.Load(_files, entry.Path);
        entry.Dependencies.Clear();
        foreach (AssetRef reference in asset.CurveRefs)
        {
            NoteDependency(entry, reference);
        }

        foreach (AssetRef reference in asset.TextureRefs)
        {
            NoteDependency(entry, reference);
        }

        return asset.Resolve(reference => LoadCurve(entry.Path, reference));
    }

    private void NoteDependency(Entry entry, AssetRef reference)
    {
        if (PathOf(reference) is { } path)
        {
            entry.Dependencies.Add(path);
        }
    }

    private string? PathOf(AssetRef reference)
    {
        try
        {
            return VfsPath.Normalize(_content.ResolveAssetPath(reference.HasPath ? reference.Path : reference.Uid.ToString()));
        }
        catch (ContentException)
        {
            return null; // a UID nothing has: the file that names it says so when it is read
        }
    }

    private Curve? LoadCurve(string effectPath, AssetRef reference)
    {
        try
        {
            return CurveAsset.Load(_files, PathOf(reference) ?? throw new ContentException($"{reference} is not a file of the game")).Curve;
        }
        catch (Exception exception) when (exception is ContentException or IOException)
        {
            Log.Warn("Effects", $"{effectPath}: the curve {reference} does not load, the emitter keeps a constant 1: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// The texture an emitter names, read from the game's files for a GPU that samples the formats <paramref name="caps"/> says: colour, so sRGB when the file is a plain image. Null when it does not resolve or read (the problem is
    /// logged, and the emitter draws the engine's dot). The renderer calls it when an instance of the effect starts.
    /// </summary>
    internal TextureData? LoadTexture(AssetRef reference, TextureCaps caps)
    {
        string? path = PathOf(reference);
        if (path is null)
        {
            Log.Warn("Effects", $"The texture {reference} of an emitter is not a file of the game: the emitter draws the engine's dot.");
            return null;
        }

        try
        {
            return _content.LoadTexture(path, true, caps);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Warn("Effects", $"The texture {path} of an emitter does not load, the emitter draws the engine's dot: {exception.Message}");
            return null;
        }
    }

    // ---- What scripts do with effects -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Plays an effect once at a place: makes an entity there, with a <c>Transform</c> and a <c>ParticleEmitter</c> that destroys the entity when the effect has finished (it should not loop, or it plays for ever).
    /// <paramref name="effect"/> is an id from <see cref="Load"/> or a path (loaded for you).
    /// </summary>
    /// <param name="effect">An effect id, or the path of a <c>.wfx</c> file.</param>
    /// <param name="position">Where, in the world.</param>
    /// <param name="rotation">How the emitter is turned: its up (the way a cone or a box points) follows it. None is no turn.</param>
    /// <returns>The entity that plays it.</returns>
    [Method]
    public Entity Play(Value effect, Double3 position, Quaternion rotation = default)
    {
        uint id = effect.Kind == ValueKind.String ? Load(effect.ToStringValue()) : effect.ToUInt32();
        if (id == 0 || !_effects.ContainsKey(id))
        {
            throw new ValueException($"{id} is not an effect: use an id from effects:load or the path of a .wfx file.");
        }

        return System().Play(id, position, rotation);
    }

    /// <summary>Plays the entity's effect from its start again, removing the particles it has alive.</summary>
    /// <param name="entity">An entity with a <c>ParticleEmitter</c>.</param>
    [Method]
    public void Restart(Entity entity) => System().Restart(entity);

    /// <summary>Stops the entity's effect spawning, so that what is alive plays out; with <paramref name="clear"/> every particle goes at once. <c>restart</c> plays it again.</summary>
    /// <param name="entity">An entity with a <c>ParticleEmitter</c>.</param>
    /// <param name="clear">True removes the particles alive too.</param>
    [Method]
    public void Stop(Entity entity, bool clear = false) => System().Stop(entity, clear);

    /// <summary>True while the entity's effect has not finished: it is still spawning, or a particle it spawned is alive. A paused effect is playing; an entity with no effect is not.</summary>
    /// <param name="entity">An entity with a <c>ParticleEmitter</c>.</param>
    [Method]
    public bool IsPlaying(Entity entity) => System().IsPlaying(entity);

    private ParticleSystem System() => Particles ?? throw new InvalidOperationException("There is no particle system to play effects in.");

    /// <summary>Forgets every effect.</summary>
    public void Dispose() => Destroy();

    /// <summary>Forgets every effect.</summary>
    protected override void OnDestroyed()
    {
        _effects.Clear();
        _byPath.Clear();
    }
}
