using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Import;
using Weft.Content.FileSystem;
using Weft.Content.Terrain;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Rendering;

/// <summary>
/// The terrains that entities name (<see cref="Terrain.Asset"/> is an id from here; scripts see this as <c>terrain</c> and ask it for the ground under a point). A <c>.wter</c> document is given an id by path, read the
/// first time something needs it (with its maps), and read again when its file or a map it names changes, under the same id: <see cref="RevisionOf"/> then counts up, and what was made from the ground (a
/// physics body, a GPU texture) is made again. A file that does not load is logged once and is no ground; the old ground stays when an edit of a loaded one does not load. Everything runs on the thread that updates the session.
/// </summary>
[WeftClass]
public sealed partial class TerrainLibrary : EngineObject, IDisposable
{
    private readonly VirtualFileSystem _files;
    private readonly ContentLoader _content;
    private readonly Dictionary<string, uint> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, Entry> _terrains = [];
    private readonly Dictionary<string, (int Length, int Hash)> _written = new(StringComparer.Ordinal);
    private uint _next = 1;
    private Query<Terrain>? _query; // of World, made when something is first asked and kept: a script asks for the ground under each of its units in each frame
    private readonly List<(Entity Entity, Terrain Terrain)> _components = [];
    private readonly List<Placed> _placed = [];
    private readonly EachAction<Terrain> _collect;

    private sealed class Entry(string path)
    {
        public string Path { get; } = path;

        public TerrainData? Data { get; set; }

        public bool Failed { get; set; }

        public uint Revision { get; set; } = 1;

        public uint MaterialsRevision { get; set; }

        // The files the terrain was made from besides its own: a change to one of them reads it again.
        public HashSet<string> Maps { get; } = new(StringComparer.Ordinal);

        // The files of its layers' materials: the ground stays when one changes.
        public HashSet<string> Materials { get; } = new(StringComparer.Ordinal);
    }

    /// <param name="files">Where <c>.wter</c> documents and the maps they name are read from.</param>
    /// <param name="content">Resolves asset paths and UIDs.</param>
    public TerrainLibrary(VirtualFileSystem files, ContentLoader content)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(content);
        _files = files;
        _content = content;
        _collect = (Entity entity, ref Terrain terrain) => _components.Add((entity, terrain));
    }

    /// <summary>The world whose <see cref="Terrain"/> components the questions of scripts are about (set by the session); null before there is one, when nothing is asked of.</summary>
    public World? World
    {
        get;
        set
        {
            if (!ReferenceEquals(field, value))
            {
                _query?.Dispose();
                _query = null;
                field = value;
            }
        }
    }

    /// <summary>The files terrains and their maps are read from.</summary>
    public VirtualFileSystem Files => _files;

    /// <summary>How many terrains have an id.</summary>
    public int Count => _terrains.Count;

    /// <summary>The virtual paths of the terrains loaded by path.</summary>
    public IReadOnlyCollection<string> Paths => _byPath.Keys;

    /// <summary>
    /// The id of the <c>.wter</c> terrain at <paramref name="path"/> (or its <c>uid://…</c>), which is the same for every call with that path. The file has to exist; whether it is a valid terrain shows when it is first
    /// used (the log says).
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
            throw new FileNotFoundException($"There is no terrain file at {path}.");
        }

        id = _next++;
        _terrains[id] = new Entry(canonical);
        _byPath[canonical] = id;
        return id;
    }

    /// <summary>
    /// Gives the terrain at <paramref name="path"/> the ground <paramref name="data"/> (made or edited elsewhere, an editor's unsaved edits carried from one session to the next) instead of reading its files, and returns its id. An
    /// entry the library already has for the path keeps its id and takes the ground.
    /// </summary>
    /// <param name="path">The <c>.wter</c> file.</param>
    /// <param name="data">The ground.</param>
    public uint Preload(string path, TerrainData data)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(data);
        string canonical = VfsPath.Normalize(_content.ResolveAssetPath(path));
        if (!_byPath.TryGetValue(canonical, out uint id))
        {
            id = _next++;
            _terrains[id] = new Entry(canonical);
            _byPath[canonical] = id;
        }

        Entry entry = _terrains[id];
        entry.Data = data;
        entry.Failed = false;
        entry.Revision++;
        NoteFiles(entry, data.Asset);
        return id;
    }

    /// <summary>The terrains whose ground has changes that are not in their files (see <see cref="TerrainData.IsModified"/>): their paths and ground.</summary>
    public IReadOnlyList<(string Path, TerrainData Data)> Modified()
    {
        var found = new List<(string, TerrainData)>();
        foreach (Entry entry in _terrains.Values)
        {
            if (entry.Data is { IsModified: true } data)
            {
                found.Add((entry.Path, data));
            }
        }

        return found;
    }

    /// <summary>Throws away the unsaved changes of every terrain: the ground is read from its files again the next time something asks for it, under the same id.</summary>
    public void DiscardUnsaved()
    {
        foreach (Entry entry in _terrains.Values)
        {
            if (entry.Data is { IsModified: true })
            {
                entry.Data = null;
                entry.Failed = false;
                entry.Revision++;
            }
        }
    }

    /// <summary>
    /// Writes the terrain at <paramref name="path"/> if it has unsaved changes: the maps that changed (<see cref="TerrainData.Save"/>) and, when painting gave it a map it did not have, its document. The files are remembered as
    /// the library's own: the change the hot reloader sees in them is not read again (see <see cref="Reload"/>), so the ground in memory is not replaced by its own copy. Returns the paths written.
    /// </summary>
    /// <param name="path">The <c>.wter</c> file of a loaded terrain.</param>
    public IReadOnlyList<string> Save(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string canonical = VfsPath.Normalize(_content.ResolveAssetPath(path));
        if (!_byPath.TryGetValue(canonical, out uint id) || _terrains[id].Data is not { IsModified: true } data)
        {
            return [];
        }

        // The maps first: when one is not written, the document on the disk does not name a map that is not there.
        var written = new List<string>(data.Save(_files, canonical));
        if (data.IsDocumentModified)
        {
            _files.WriteAllText(canonical, data.Asset.ToXml());
            data.MarkDocumentSaved();
            written.Add(canonical);
        }

        Entry entry = _terrains[id];
        NoteFiles(entry, data.Asset);

        foreach (string file in written)
        {
            _written[file] = Fingerprint(_files.ReadAllBytes(file));
        }

        return written;
    }

    /// <summary>Writes every terrain that has unsaved changes (see <see cref="Save(string)"/>). Returns the paths written.</summary>
    public IReadOnlyList<string> SaveAll()
    {
        var written = new List<string>();
        foreach ((string path, _) in Modified())
        {
            written.AddRange(Save(path));
        }

        return written;
    }

    private static (int Length, int Hash) Fingerprint(byte[] bytes)
    {
        var hash = new HashCode();
        hash.AddBytes(bytes);
        return (bytes.Length, hash.ToHashCode());
    }

    // Whether the file at the path is what Save wrote last (the hot reloader reports our own writes too).
    private bool IsOwnWrite(string path)
    {
        if (!_written.Remove(path, out (int Length, int Hash) known))
        {
            return false;
        }

        try
        {
            return Fingerprint(_files.ReadAllBytes(path)) == known;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>The ground with that id, read now if it has not been; null when there is none (0, or an id nobody has) or its file does not load (once, with the reason in the log).</summary>
    public TerrainData? Find(uint id)
    {
        if (!_terrains.TryGetValue(id, out Entry? entry))
        {
            return null;
        }

        if (entry.Data is null && !entry.Failed)
        {
            try
            {
                entry.Data = Read(entry);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                entry.Failed = true;
                Log.Error("Terrain", $"{entry.Path} does not load: {exception.Message}");
            }
        }

        return entry.Data;
    }

    /// <summary>How many times the terrain with that id was read (1 for the first time): it changes when the file or a map it names was read again. 0 for an id nobody has.</summary>
    public uint RevisionOf(uint id) => _terrains.TryGetValue(id, out Entry? entry) ? entry.Revision : 0;

    /// <summary>A number that changes when the layers' materials have to be looked up again: the terrain was read again, or the file of a material it names changed. 0 for an id nobody has.</summary>
    public uint MaterialsRevisionOf(uint id) => _terrains.TryGetValue(id, out Entry? entry) ? entry.Revision + entry.MaterialsRevision : 0;

    /// <summary>The path the terrain <paramref name="id"/> was loaded from, or null for an id the library does not know: what a scene saves instead of the number.</summary>
    public string? PathOf(uint id) => _terrains.TryGetValue(id, out Entry? entry) ? entry.Path : null;

    /// <summary>The id of the terrain loaded from <paramref name="path"/>, or 0.</summary>
    public uint IdOf(string path) => _byPath.TryGetValue(VfsPath.Normalize(path), out uint id) ? id : 0;

    /// <summary>
    /// Reads again every loaded terrain that is the file at <paramref name="path"/> or has it as a map, under the same ids; the revision of each goes up. For a material the ground stays, and only
    /// <see cref="MaterialsRevisionOf"/> goes up. A terrain that no longer loads keeps its old ground (the
    /// error is logged). Returns true when at least one terrain matched.
    /// </summary>
    public bool Reload(string path)
    {
        string canonical = VfsPath.Normalize(path);
        bool any = false;
        if (IsOwnWrite(canonical))
        {
            return true; // what Save wrote: the ground in memory is that already
        }

        foreach (Entry entry in _terrains.Values)
        {
            if (entry.Path != canonical && !entry.Maps.Contains(canonical))
            {
                if (entry.Materials.Contains(canonical))
                {
                    any = true;
                    entry.MaterialsRevision++;
                }

                continue;
            }

            any = true;
            if (entry.Data is { IsModified: true })
            {
                // Unsaved edits are not thrown away for a file that changed: the next Save writes them over it.
                Log.Warn("Terrain", $"{canonical} changed on disk, but {entry.Path} has unsaved edits: they stay, and saving writes them over the file.");
                entry.Revision++;
                continue;
            }

            bool known = entry.Data is not null || entry.Failed;
            try
            {
                TerrainData? data = known ? Read(entry) : null;
                entry.Data = data ?? entry.Data;
                entry.Failed = false;
                entry.Revision++;
                Log.Info("Terrain", $"{entry.Path} read again");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Log.Error("Terrain", $"{entry.Path} not read again, {(entry.Data is null ? "it stays out" : "the old one stays")}: {exception.Message}");
            }
        }

        return any;
    }

    // Reads the terrain's file and the maps it names, and notes the files it depends on.
    private TerrainData Read(Entry entry)
    {
        TerrainAsset asset = TerrainAsset.Load(_files, entry.Path);
        NoteFiles(entry, asset);
        return TerrainData.Load(_files, entry.Path, asset);
    }

    private void NoteFiles(Entry entry, TerrainAsset asset)
    {
        entry.Maps.Clear();
        entry.Maps.UnionWith(asset.MapPaths(entry.Path));
        entry.Materials.Clear();
        foreach (AssetRef reference in asset.MaterialRefs)
        {
            if (PathOf(reference) is { } material)
            {
                entry.Materials.Add(material);
            }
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
            return null; // a UID nothing has: the terrain's layer says so when it is drawn
        }
    }

    /// <summary>The path of the material of a layer of <paramref name="data"/>, as a virtual path, or null when the terrain has no such layer or the reference does not resolve.</summary>
    /// <param name="data">The ground.</param>
    /// <param name="layer">The layer, 0 to 7.</param>
    public string? MaterialPathOf(TerrainData data, int layer)
    {
        ArgumentNullException.ThrowIfNull(data);
        return (uint)layer < (uint)data.Asset.Layers.Count ? PathOf(data.Asset.Layers[layer].Material) : null;
    }

    // ---- What scripts ask of the ground ----------------------------------------------------------------------------------------------

    // The terrain components that are on and have ground: the entity, the place of its -x/-z corner in the world, and the ground.
    private readonly record struct Placed(Entity Entity, Double3 Origin, TerrainData Data);

    private List<Placed> PlacedTerrains()
    {
        _placed.Clear();
        if (World is not { } world)
        {
            return _placed;
        }

        _query ??= world.Query<Terrain>();
        _components.Clear();
        _query.Each(_collect);
        foreach ((Entity entity, Terrain terrain) in _components)
        {
            if (!terrain.Disabled && Find(terrain.Asset) is { } data)
            {
                _placed.Add(new Placed(entity, world.ComputeWorldTransform(entity).Position, data));
            }
        }

        return _placed;
    }

    /// <summary>
    /// The terrain with the highest ground under the point (<paramref name="x"/>, <paramref name="z"/>) of the world, or, when <paramref name="only"/> is an entity, that entity's terrain if the point is over it. A point is
    /// over a terrain when it is inside its square (the edge counts).
    /// </summary>
    /// <param name="x">World x.</param>
    /// <param name="z">World z.</param>
    /// <param name="only">An entity with a <see cref="Terrain"/>, or none to look at all of them.</param>
    /// <param name="entity">The entity of the terrain found.</param>
    /// <param name="origin">The world position of its -x/-z corner.</param>
    /// <param name="data">Its ground.</param>
    /// <param name="height">The world height of the ground at the point.</param>
    public bool TryLocate(double x, double z, Entity only, out Entity entity, out Double3 origin, out TerrainData data, out double height)
    {
        entity = default;
        origin = default;
        data = null!;
        height = double.NegativeInfinity;
        if (!double.IsFinite(x) || !double.IsFinite(z))
        {
            return false; // no comparison below is true for a NaN: it would be over every terrain
        }

        bool found = false;
        foreach (Placed placed in PlacedTerrains())
        {
            double localX = x - placed.Origin.X;
            double localZ = z - placed.Origin.Z;
            if ((!only.IsNull && placed.Entity != only) || localX < 0 || localZ < 0 || localX > placed.Data.Size || localZ > placed.Data.Size)
            {
                continue;
            }

            double top = placed.Origin.Y + placed.Data.HeightAt((float)localX, (float)localZ);
            if (!found || top > height)
            {
                found = true;
                entity = placed.Entity;
                origin = placed.Origin;
                data = placed.Data;
                height = top;
            }
        }

        return found;
    }

    /// <summary>
    /// The height of the ground at the point (<paramref name="x"/>, <paramref name="z"/>) of the world: the highest terrain's if several lie under it, bilinear between the heights. Nothing (nil) where no terrain is: a point outside
    /// every terrain has no ground, it is not clamped to an edge.
    /// </summary>
    /// <param name="x">World x.</param>
    /// <param name="z">World z.</param>
    /// <param name="entity">Look only at the terrain of this entity (an entity with a <c>Terrain</c> component); none looks at them all.</param>
    [Method]
    public double? HeightAt(double x, double z, Entity entity = default) => TryLocate(x, z, entity, out _, out _, out _, out double height) ? height : null;

    /// <summary>The unit normal of the ground at the point (<paramref name="x"/>, <paramref name="z"/>) of the world, pointing up; nil where no terrain is. Flat ground is (0, 1, 0).</summary>
    /// <param name="x">World x.</param>
    /// <param name="z">World z.</param>
    /// <param name="entity">Look only at the terrain of this entity; none looks at them all.</param>
    [Method]
    public Vector3? NormalAt(double x, double z, Entity entity = default) =>
        TryLocate(x, z, entity, out _, out Double3 origin, out TerrainData data, out _) ? data.NormalAt((float)(x - origin.X), (float)(z - origin.Z)) : null;

    /// <summary>
    /// The layer with the greatest weight at the point (<paramref name="x"/>, <paramref name="z"/>) of the world, for a footstep or an impact that depends on what the ground is: its number (0 for the first layer of the
    /// terrain), its weight (0 to 1: how much of the ground there is that layer) and its material's path. All nil where no terrain is; the path is nil for a terrain with no layers (unpainted ground is layer 0).
    /// </summary>
    /// <param name="x">World x.</param>
    /// <param name="z">World z.</param>
    /// <param name="entity">Look only at the terrain of this entity; none looks at them all.</param>
    [Method]
    public (int? Layer, float? Weight, string? Material) LayerAt(double x, double z, Entity entity = default)
    {
        if (!TryLocate(x, z, entity, out _, out Double3 origin, out TerrainData data, out _))
        {
            return (null, null, null);
        }

        (int layer, float weight) = data.LayerAt((float)(x - origin.X), (float)(z - origin.Z));
        return (layer, weight, MaterialPathOf(data, layer));
    }

    /// <summary>Forgets every terrain.</summary>
    public void Dispose() => Destroy();

    /// <summary>Forgets every terrain.</summary>
    protected override void OnDestroyed()
    {
        World = null;
        _terrains.Clear();
        _byPath.Clear();
    }
}
