using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.FileSystem;

namespace Weft.Content.Terrain;

/// <summary>
/// Tells which files are maps of a terrain and of which one, from what the <c>.wter</c> documents name (a terrain that was renamed keeps the names of its maps). It looks at the documents beside the file and reads those of a
/// folder once, so make a new one for each pass over the files.
/// </summary>
/// <param name="files">The files of the game.</param>
public sealed class TerrainMapFinder(VirtualFileSystem files)
{
    private readonly Dictionary<string, List<(string Terrain, IReadOnlyList<string> Maps)>> _folders = new(StringComparer.Ordinal);

    /// <summary>
    /// The maps the terrain document at <paramref name="terrainPath"/> names, as virtual paths, whether they exist or not; empty for a document that cannot be read.
    /// </summary>
    public static IReadOnlyList<string> MapsOf(VirtualFileSystem files, string terrainPath)
    {
        ArgumentNullException.ThrowIfNull(files);
        try
        {
            return TerrainAsset.Load(files, terrainPath).MapPaths(terrainPath);
        }
        catch (Exception e) when (e is ContentException or VfsException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Whether the file at <paramref name="path"/> is a map of a terrain, and so not a texture: a PNG that a <c>.wter</c> beside it names, or that is named like a map of one beside it
    /// (<see cref="TerrainMaps.IsMapOf(string, Func{string, bool})"/>).
    /// </summary>
    public bool IsMap(string path) =>
        path is not null && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && (TerrainMaps.IsMapOf(path, files.FileExists) || TerrainsOf(path).Any());

    /// <summary>The <c>.wter</c> documents beside the file at <paramref name="path"/> that name it.</summary>
    public IEnumerable<string> TerrainsOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string folder = VfsPath.DirectoryOf(path);
        if (!_folders.TryGetValue(folder, out List<(string Terrain, IReadOnlyList<string> Maps)>? terrains))
        {
            terrains = [.. files.EnumerateFiles(folder, "*" + AssetFormats.Terrain.Extension).Select(t => (t, MapsOf(files, t)))];
            _folders.Add(folder, terrains);
        }

        return terrains.Where(t => t.Maps.Contains(path)).Select(t => t.Terrain);
    }
}
