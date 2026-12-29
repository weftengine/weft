using System;
using System.Collections.Generic;
using Weft.Content.Environments;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Reflection;

namespace Weft.Rendering;

/// <summary>
/// The environment maps a <see cref="SkyEnvironment"/> names (<see cref="SkyEnvironment.Map"/> is an id from here; scripts see this as <c>environments</c>). A map is loaded once per path, and reloaded when
/// its file changes, so entities keep their id. Ids are never reused.
/// </summary>
/// <remarks>
/// As <see cref="ModelLibrary"/>: an id is handed out as soon as a path names a readable file; the map is read the first time something draws it, and a file that does not load is logged once and gives no
/// sky until it is reloaded. The renderer puts it on the GPU itself. Everything runs on the thread that renders.
/// </remarks>
[WeftClass]
public sealed partial class EnvironmentLibrary : EngineObject, IDisposable
{
    private readonly VirtualFileSystem _files;
    private readonly ContentLoader _content;
    private readonly Dictionary<string, uint> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, Entry> _maps = [];
    private uint _next = 1;

    private sealed class Entry(string? path)
    {
        public string? Path { get; } = path;

        public EnvironmentData? Data { get; set; }

        public bool Failed { get; set; }
    }

    /// <param name="files">Where maps are read from.</param>
    /// <param name="content">Reads them (imported ones when there is an artifact).</param>
    public EnvironmentLibrary(VirtualFileSystem files, ContentLoader content)
    {
        _files = files;
        _content = content;
    }

    /// <summary>How many maps have an id.</summary>
    public int Count => _maps.Count;

    /// <summary>
    /// The id of the environment map at <paramref name="path"/> (an <c>.hdr</c> or <c>.exr</c> picture, or its <c>uid://…</c>), which is the same for every call with that path. The file has to exist (or, in a game that shipped
    /// only its imported artifacts, be an imported one); whether it is an environment map shows when it is first drawn.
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
            throw new System.IO.FileNotFoundException($"There is no environment map file at {path}.");
        }

        id = _next++;
        _maps[id] = new Entry(canonical);
        _byPath[canonical] = id;
        return id;
    }

    /// <summary>Gives a map made in code (<see cref="EnvironmentData.FromRadiance"/>) an id.</summary>
    public uint Add(EnvironmentData map)
    {
        ArgumentNullException.ThrowIfNull(map);
        uint id = _next++;
        _maps[id] = new Entry(null) { Data = map };
        return id;
    }

    /// <summary>The map with that id, read now if it has not been; null when there is none (0, or one that was removed) or its file does not load.</summary>
    public EnvironmentData? Find(uint id)
    {
        if (!_maps.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Data is null && !entry.Failed && entry.Path is not null)
        {
            try
            {
                entry.Data = _content.LoadEnvironment(entry.Path);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                entry.Failed = true;
                Log.Error("Environments", $"{entry.Path} does not load: {exception.Message}");
            }
        }

        return entry.Data;
    }

    /// <summary>The path the map <paramref name="id"/> was loaded from, or null for an id the library does not know: what a scene saves instead of the number.</summary>
    public string? PathOf(uint id) => _maps.TryGetValue(id, out Entry? entry) ? entry.Path : null;

    /// <summary>The id of the map loaded from <paramref name="path"/>, or 0.</summary>
    public uint IdOf(string path) => _byPath.TryGetValue(VfsPath.Normalize(path), out uint id) ? id : 0;

    /// <summary>
    /// Reads the map at <paramref name="path"/> again, if it has an id, under the same id. When the file no longer loads the exception propagates and the old map stays. Returns false when the path has no id.
    /// </summary>
    public bool Reload(string path)
    {
        string canonical = VfsPath.Normalize(path);
        if (!_byPath.TryGetValue(canonical, out uint id))
        {
            return false;
        }

        Entry entry = _maps[id];
        entry.Failed = false;
        if (entry.Data is not null)
        {
            entry.Data = _content.LoadEnvironment(canonical);
        }

        return true;
    }

    /// <summary>Forgets a map; a sky that still names its id is not drawn. Returns false when there was none.</summary>
    public bool Remove(uint id)
    {
        if (!_maps.Remove(id, out Entry? entry))
        {
            return false;
        }

        if (entry.Path is not null)
        {
            _byPath.Remove(entry.Path);
        }

        return true;
    }

    /// <summary>Forgets every map.</summary>
    public void Dispose() => Destroy();

    /// <summary>Forgets every map.</summary>
    protected override void OnDestroyed()
    {
        _maps.Clear();
        _byPath.Clear();
    }
}
