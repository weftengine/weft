using System;
using Weft.Content.Assets;
using Weft.Content.FileSystem;

namespace Weft.Content.Terrain;

/// <summary>
/// The names of the map files of a terrain. A terrain <c>hills.wter</c> keeps its maps beside it as <c>hills.heights.png</c> (16-bit grey), <c>hills.splat.png</c> and <c>hills.splat2.png</c> (RGBA layer weights) and
/// <c>hills.holes.png</c> (grey): what the editor writes and what a new terrain names. The document may name other files, as one that was renamed does: <see cref="TerrainMapFinder"/> knows those too. A map is part of the terrain: the
/// importer does not take it as a texture (it has no <c>.wimp</c> and no artifact), the editor lists it as a terrain map and not as a texture to pick, and a pack holds it as it is.
/// </summary>
public static class TerrainMaps
{
    /// <summary>The end of the name of a heightmap.</summary>
    public const string HeightsSuffix = ".heights.png";

    /// <summary>The end of the name of the weights of layers 0 to 3.</summary>
    public const string SplatSuffix = ".splat.png";

    /// <summary>The end of the name of the weights of layers 4 to 7.</summary>
    public const string Splat2Suffix = ".splat2.png";

    /// <summary>The end of the name of a map of holes.</summary>
    public const string HolesSuffix = ".holes.png";

    private static readonly string[] s_suffixes = [HeightsSuffix, SplatSuffix, Splat2Suffix, HolesSuffix];

    /// <summary>The endings of the names of terrain maps.</summary>
    public static ReadOnlySpan<string> Suffixes => s_suffixes;

    /// <summary>
    /// Whether the name of <paramref name="path"/> ends like a terrain map (not case-sensitive), and the path without that ending: what the <c>.wter</c> that owns it is the name of. A name alone does not make a map:
    /// <see cref="IsMapOf"/> also asks for the document.
    /// </summary>
    /// <param name="path">A path or a file name.</param>
    /// <param name="stem">The path without the ending of a map, or empty when the name is not one.</param>
    public static bool TryGetStem(string path, out string stem)
    {
        ArgumentNullException.ThrowIfNull(path);
        foreach (string suffix in s_suffixes)
        {
            if (path.Length > suffix.Length && path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && path[path.Length - suffix.Length - 1] is not ('/' or '\\'))
            {
                stem = path[..^suffix.Length];
                return true;
            }
        }

        stem = "";
        return false;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a map of a terrain: a PNG named like one whose <c>.wter</c> (the same name, beside it) <paramref name="exists"/>. Such a file is not a texture.
    /// </summary>
    /// <param name="path">The path of a file, as <paramref name="exists"/> understands it.</param>
    /// <param name="exists">Whether a file exists at a path.</param>
    public static bool IsMapOf(string path, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(exists);
        return TryGetStem(path, out string stem) && exists(stem + AssetFormats.Terrain.Extension);
    }

    /// <summary>Whether <paramref name="path"/> is a map of a terrain in <paramref name="files"/>, by its name or because a <c>.wter</c> beside it names it. For more than a few files, use one <see cref="TerrainMapFinder"/>.</summary>
    public static bool IsMapOf(string path, VirtualFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(files);
        return new TerrainMapFinder(files).IsMap(path);
    }

    /// <summary>The name of the heightmap of the terrain whose document is <paramref name="terrainPath"/> (<c>hills.wter</c> gives <c>hills.heights.png</c>), in the same folder.</summary>
    public static string HeightsOf(string terrainPath) => Replace(terrainPath, HeightsSuffix);

    /// <summary>The name of the first splat map (<c>hills.splat.png</c>) of the terrain whose document is <paramref name="terrainPath"/>.</summary>
    public static string SplatOf(string terrainPath) => Replace(terrainPath, SplatSuffix);

    /// <summary>The name of the second splat map (<c>hills.splat2.png</c>) of the terrain whose document is <paramref name="terrainPath"/>.</summary>
    public static string Splat2Of(string terrainPath) => Replace(terrainPath, Splat2Suffix);

    /// <summary>The name of the map of holes (<c>hills.holes.png</c>) of the terrain whose document is <paramref name="terrainPath"/>.</summary>
    public static string HolesOf(string terrainPath) => Replace(terrainPath, HolesSuffix);

    private static string Replace(string terrainPath, string suffix)
    {
        ArgumentNullException.ThrowIfNull(terrainPath);
        string extension = AssetFormats.Terrain.Extension;
        return (terrainPath.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? terrainPath[..^extension.Length] : terrainPath) + suffix;
    }
}
